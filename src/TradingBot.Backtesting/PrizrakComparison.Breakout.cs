using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record ConfirmedBreakoutWindow(string Name, DateTimeOffset StartUtc, DateTimeOffset EndUtc);
public sealed record CompressionControl(PriceContextFeatureConfiguration Features,
    SignalResearchStrategyPolicy Research, SignalPriceLevelPolicy Levels);
public sealed record ConfirmedBreakoutCell(string Window, string Strategy, DateTimeOffset StartUtc,
    DateTimeOffset EndUtc, IReadOnlyList<DateTimeOffset> SubmittedUtc, PrizrakRun Run);
public sealed record CompressionControlVeto(string Symbol, DateTimeOffset CloseUtc, string Reason);
public sealed record ConfirmedBreakoutReport(decimal InitialEquity, IReadOnlyList<string> Symbols,
    IReadOnlyList<ConfirmedBreakoutCell> Cells)
{
    public IReadOnlyList<CompressionControlVeto> CompressionVetoes { get; init; } = [];
}

public static partial class PrizrakComparison
{
    public static IReadOnlyList<ConfirmedBreakoutWindow> BreakoutWindows { get; } = Array.AsReadOnly<ConfirmedBreakoutWindow>(
    [
        new("development", new(2022, 3, 2, 0, 0, 0, TimeSpan.Zero), new(2024, 12, 28, 0, 0, 0, TimeSpan.Zero)),
        new("check", new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2026, 11, 15, 0, 0, 0, TimeSpan.Zero)),
        new("continuous", new(2022, 3, 2, 0, 0, 0, TimeSpan.Zero), new(2026, 11, 15, 0, 0, 0, TimeSpan.Zero))
    ]);

    public static ConfirmedBreakoutReport RunConfirmedBreakout(IReadOnlyList<PrizrakMarket> markets,
        ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing, DonchianFlowSignalPolicy donchian,
        CompressionControl compression, CancellationToken cancellationToken = default) =>
        ReplayBreakouts(markets, costs, sizing, donchian, compression, BreakoutWindows, cancellationToken);

    internal static ConfirmedBreakoutReport ReplayBreakouts(IReadOnlyList<PrizrakMarket> markets,
        ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing, DonchianFlowSignalPolicy donchian,
        CompressionControl compression, IReadOnlyList<ConfirmedBreakoutWindow> windows, CancellationToken token)
    {
        decimal[] stresses = [1m, 1.5m, 2m];
        DateTimeOffset first = windows.Min(w => w.StartUtc), end = windows.Max(w => w.EndUtc);
        ValidateArguments(markets, first, end, costs, sizing, stresses, donchian);
        ArgumentNullException.ThrowIfNull(compression);
        token.ThrowIfCancellationRequested();
        var passive = new ResearchExecutionCostProfile(costs.Version, costs.MakerFeeBps, costs.TakerFeeBps,
            costs.HalfSpreadBps, costs.Slippage, ResearchLiquidityRole.Maker, ResearchLiquidityRole.Taker,
            ResearchLiquidityRole.Taker, costs.StressMultiplier);
        var streams = new Dictionary<string, List<Candidate>>(StringComparer.Ordinal)
        {
            ["Expansion"] = [],
            ["Continuation"] = [],
            ["Retest"] = [],
            ["Donchian"] = [],
            ["Compression"] = [],
            ["C134"] = []
        };
        List<Candidate> retests = [];
        List<CompressionControlVeto> vetoes = [];
        var ordered = markets.OrderBy(m => m.Symbol, StringComparer.Ordinal).ToArray();
        foreach (PrizrakMarket market in ordered)
        {
            token.ThrowIfCancellationRequested();
            ValidateCoverage(market, first, end, Study.CValidation);
            ScreenerBar[] hourly = market.Setup.ToArray();
            if (hourly[0].Bar.OpenTime.Value.Hour != 0 || hourly[^1].CloseTime.Value.Hour != 0
                || market.Higher[0].Bar.OpenTime != hourly[0].Bar.OpenTime || market.Higher[^1].CloseTime != hourly[^1].CloseTime)
                throw new InvalidDataException($"{market.Symbol}: expected complete matching UTC days.");
            var atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
            History one = new(market, hourly, atr, []);
            CollectHourlyControls(one, first, end, donchian, compression, streams, vetoes, token);

            ScreenerBar[] setup = ConfirmedBreakoutStrategy.AggregateFourHour(hourly).ToArray();
            var daily = PrizrakResearch.DailyFromFourHour(setup);
            History four = new(market, setup, atr, PrizrakResearch.CFrames(setup, daily)) { HourlyBars = hourly, Daily = daily };
            foreach (PrizrakSignal signal in PrizrakResearch.Evaluate(setup, daily, market.Filters.TickSize))
            {
                DateTimeOffset at = setup[signal.BarIndex].CloseTime.Value;
                if (at >= first && at < end && signal.Variant == PrizrakVariant.Hybrid)
                    retests.Add(new(four, signal.BarIndex, signal.Direction, C45Stop(four, signal.BarIndex, signal.Direction),
                        signal.Stop, signal.Target));
            }
            foreach (ConfirmedBreakoutMode mode in Enum.GetValues<ConfirmedBreakoutMode>())
            {
                token.ThrowIfCancellationRequested();
                var frames = ConfirmedBreakoutStrategy.Evaluate(setup, mode);
                History history = new(market, setup, atr, frames.Select(f => f.Exit).ToArray())
                {
                    HourlyBars = hourly,
                    Daily = daily
                };
                List<Candidate> stream = streams[mode.ToString()];
                for (int i = 0; i < frames.Count && setup[i].CloseTime.Value < end; i++)
                {
                    if (frames[i].Signal is not { } side || setup[i].CloseTime.Value < first) continue;
                    if (frames[i].SetupIndex is not int source || source < 0 || source > i
                        || frames[i].InitialStop is not decimal stop || frames[i].Exit.Atr is not > 0m
                        || frames[i].Limit != setup[i].Close.Value + (side == Direction.Long ? -0.25m : 0.25m) * frames[i].Exit.Atr)
                        throw new InvalidDataException("Inconsistent breakout decision or passive price.");
                    stream.Add(new(history, i, side, stop, stop, 0m) { RetestUtc = setup[source].CloseTime.Value });
                }
            }
        }

        // A later retest can replace a pending one, never a prior confirmed decision.
        // Filtering both timestamps keeps pre-window indicators but no pre-window setups or orders.
        streams["C134"].AddRange(PrepareC45(Sort(retests), end, token).Accepted(13));
        List<ConfirmedBreakoutCell> cells = [];
        foreach (var (name, stream) in streams)
        {
            Candidate[] sorted = Sort(stream);
            bool limit = name is not ("Donchian" or "Compression");
            foreach (var window in windows)
            {
                var selected = sorted.Where(c => (c.RetestUtc ?? c.At) >= window.StartUtc && c.At < window.EndUtc).ToArray();
                foreach (decimal stress in stresses)
                {
                    token.ThrowIfCancellationRequested();
                    List<DateTimeOffset> submitted = [];
                    PrizrakRun run = Simulate(selected, name == "C134" ? "C" : name, name == "Donchian" ? "native" : "common",
                        window.StartUtc, window.EndUtc, (limit ? passive : costs).WithStressMultiplier(stress), sizing,
                        token, limit ? CFactor.Adaptive | CFactor.Limit : CFactor.None,
                        submittedUtc: submitted, asymmetricExit: limit);
                    cells.Add(new(window.Name, name, window.StartUtc, window.EndUtc, submitted, run));
                }
            }
        }
        return new(sizing.InitialEquityUsdt, ordered.Select(m => m.Symbol).ToArray(), cells) { CompressionVetoes = vetoes };

        static Candidate[] Sort(List<Candidate> source) =>
            source.OrderBy(c => c.At).ThenBy(c => c.Symbol, StringComparer.Ordinal).ToArray();
    }

    private static void CollectHourlyControls(History history, DateTimeOffset first, DateTimeOffset end,
        DonchianFlowSignalPolicy donchian, CompressionControl compression,
        Dictionary<string, List<Candidate>> streams, List<CompressionControlVeto> vetoes, CancellationToken token)
    {
        ScreenerBar[] bars = history.Bars;
        for (int i = WarmupHours - 1; i < bars.Length && bars[i].CloseTime.Value < end; i++)
        {
            token.ThrowIfCancellationRequested();
            if (bars[i].CloseTime.Value < first) continue;
            var result = DonchianFlowSignalEvaluator.Evaluate(new ArraySegment<ScreenerBar>(bars, i + 1 - WarmupHours, WarmupHours),
                new(bars[i].CloseTime, bars[i].StableSequence), donchian);
            if (result.State != DonchianFlowSignalState.Ready || result.Lower13 is null || result.Upper13 is null
                || result.Lower89 is null || result.Upper89 is null)
                throw new InvalidDataException($"{history.Market.Symbol} {bars[i].CloseTime.Value:O}: Donchian unavailable.");
            if (result.Direction is not { } side) continue;
            decimal stop = side == Direction.Long ? result.Lower13.Value : result.Upper13.Value;
            decimal target = side == Direction.Long ? result.Upper89.Value : result.Lower89.Value;
            streams["Donchian"].Add(new(history, i, side, stop, stop, target));
        }

        foreach (var cut in SignalResearchStrategyEvaluator.FindCompressionCuts(bars, history.Market.Higher,
            compression.Features, compression.Research, compression.Levels, first, end, token))
        {
            int i = cut.Index;
            if (cut.UnknownReason == "compression-htf-context-unavailable")
            {
                vetoes.Add(new(history.Market.Symbol, bars[i].CloseTime.Value, cut.UnknownReason));
                continue;
            }
            if (cut.Stop is not { } stop || cut.UnknownReason is not null)
                throw new InvalidDataException($"{history.Market.Symbol} {bars[i].CloseTime.Value:O}: compression stop unavailable.");
            streams["Compression"].Add(new(history, i, cut.Side, stop, stop, 0m)
            {
                RetestUtc = bars[i - 1].CloseTime.Value
            });
        }
    }
}
