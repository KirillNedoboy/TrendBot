using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record PrizrakTimeframeCell(string Profile, int SetupHours, int HoldingHours,
    DateTimeOffset StartUtc, DateTimeOffset EndUtc, PrizrakC45Cell Result);

public sealed record PrizrakTimeframeReport(DateTimeOffset StartUtc, DateTimeOffset EndUtc, decimal InitialEquity,
    IReadOnlyList<string> Symbols, IReadOnlyList<PrizrakTimeframeCell> Cells);

public static partial class PrizrakComparison
{
    /// <summary>Offline matched 1H/4H and 4H/1D portfolios plus the original hourly mask-13 control.</summary>
    public static PrizrakTimeframeReport RunTimeframes(IReadOnlyList<PrizrakMarket> markets, DateTimeOffset dataStartUtc,
        DateTimeOffset dataEndUtc, ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing,
        IReadOnlyList<decimal> stressMultipliers, DonchianFlowSignalPolicy donchian,
        CancellationToken cancellationToken = default)
    {
        const int extendedHold = 4 * MaximumHours;
        ValidateArguments(markets, dataStartUtc, dataEndUtc, costs, sizing, stressMultipliers, donchian);
        DateTimeOffset start = dataStartUtc.AddDays(60), end = dataEndUtc.AddHours(-extendedHold);
        if (start >= end || dataStartUtc.Hour != 0 || dataEndUtc.Hour != 0)
        {
            throw new ArgumentException("Expected complete UTC days with a nonempty window after warmup and runoff.");
        }

        DateTimeOffset originalStart = dataStartUtc.AddDays(14), originalEnd = dataEndUtc.AddHours(-MaximumHours);
        // The original interval also validates hourly execution and funding through the last possible extended exit.
        CInputs inputs = PrepareCInputs(markets, originalStart, originalEnd, costs, sizing, stressMultipliers,
            donchian, Study.CValidation, cancellationToken);
        C45Decisions hourly = PrepareC45(inputs.Candidates, originalEnd, cancellationToken);
        List<PrizrakTimeframeCell> cells = [];
        AddProfile("parity", 1, 1, MaximumHours, originalStart, originalEnd, hourly, [13], [1m]);

        // Resolve replacements once. Both the retest and its first confirmation must be inside the matched window.
        C45Decisions matched = new(hourly.Source.Where(c => c.At >= start && c.At < end).ToArray(),
            hourly.Delayed.Where(c => c.RetestUtc >= start && c.At < end).ToArray(), hourly.Frames);
        int[] masks = [0, 4, 8, 9, 12, 13];
        AddProfile("hourly", 1, 1, MaximumHours, start, end, matched, masks, inputs.Stresses);

        List<Candidate> retests = [];
        foreach (History history in inputs.Histories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PrizrakMarket market = history.Market;
            ScreenerBar[] setup = market.Higher as ScreenerBar[] ?? market.Higher.ToArray();
            if (history.Bars[0].Bar.OpenTime.Value != dataStartUtc || history.Bars[^1].CloseTime.Value != dataEndUtc
                || setup[0].Bar.OpenTime.Value != dataStartUtc || setup[^1].CloseTime.Value != dataEndUtc)
            {
                throw new InvalidDataException($"{market.Symbol}: expected matching complete 1H and 4H archives.");
            }
            var daily = PrizrakResearch.DailyFromFourHour(setup);
            History four = new(market, setup, history.Atr, PrizrakResearch.CFrames(setup, daily))
            {
                HourlyBars = history.Bars,
                Daily = daily
            };
            foreach (PrizrakSignal signal in PrizrakResearch.Evaluate(setup, daily, market.Filters.TickSize))
            {
                if (signal.Variant != PrizrakVariant.Hybrid) continue;
                DateTimeOffset at = setup[signal.BarIndex].CloseTime.Value;
                if (at < start || at >= end) continue;
                retests.Add(new(four, signal.BarIndex, signal.Direction, C45Stop(four, signal.BarIndex, signal.Direction),
                    signal.Stop, signal.Target));
            }
        }
        Candidate[] ordered = retests.OrderBy(c => c.At).ThenBy(c => c.Symbol, StringComparer.Ordinal).ToArray();
        C45Decisions fourHour = PrepareC45(ordered, end, cancellationToken);
        AddProfile("four", 4, 4, MaximumHours, start, end, fourHour, masks, inputs.Stresses);
        AddProfile("ttl1", 4, 1, MaximumHours, start, end, fourHour, masks, inputs.Stresses);
        AddProfile("hold384", 4, 4, extendedHold, start, end, fourHour, masks, inputs.Stresses);
        return new(start, end, sizing.InitialEquityUsdt, inputs.Symbols, cells);

        void AddProfile(string name, int setupHours, int lifetime, int hold, DateTimeOffset from, DateTimeOffset to,
            C45Decisions streams, int[] selected, decimal[] stresses)
        {
            foreach (int mask in selected)
            {
                Candidate[] accepted = streams.Accepted(mask);
                foreach (decimal stress in stresses)
                {
                    PrizrakC45Cell result = SimulateC45(mask, "both", accepted, streams.Source.Length, from, to,
                        inputs.Passive.WithStressMultiplier(stress), sizing, 0.25m, lifetime, hold, cancellationToken);
                    cells.Add(new(name, setupHours, hold, from, to, result));
                }
            }
        }
    }
}
