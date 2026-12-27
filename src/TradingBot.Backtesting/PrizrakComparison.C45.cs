using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record PrizrakC45Cell(int Mask, string Direction, decimal OffsetAtr, int LifetimeHours, PrizrakRun Run)
{
    /// <summary>Original C retest and order decision cuts, each indexed by Run.Trades.</summary>
    public required IReadOnlyList<DateTimeOffset> SignalUtc { get; init; }
    public required IReadOnlyList<DateTimeOffset> SubmittedUtc { get; init; }
    public required int SourceCandidates { get; init; }
}

public sealed record PrizrakC45Report(DateTimeOffset StartUtc, DateTimeOffset EndUtc, decimal InitialEquity,
    IReadOnlyList<string> Symbols, IReadOnlyList<PrizrakC45Cell> Cells);

public static partial class PrizrakComparison
{
    [Flags]
    private enum C45Factor { Daily = 1, Trend = 2, Confirmation = 4, Asymmetry = 8 }

    /// <summary>Offline C 4+5 subsets. Mask -1 is the original market-entry C control.</summary>
    public static PrizrakC45Report RunC45(IReadOnlyList<PrizrakMarket> markets, DateTimeOffset startUtc,
        DateTimeOffset endUtc, ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing,
        IReadOnlyList<decimal> stressMultipliers, DonchianFlowSignalPolicy donchian, bool deep,
        CancellationToken cancellationToken = default)
    {
        CInputs inputs = PrepareCInputs(markets, startUtc, endUtc, costs, sizing, stressMultipliers,
            donchian, Study.CValidation, cancellationToken);
        C45Decisions streams = PrepareC45(inputs.Candidates, endUtc, cancellationToken);
        int longs = inputs.Candidates.Count(c => c.Side == Direction.Long);
        List<PrizrakC45Cell> cells = [];
        for (int mask = deep ? 0 : -1; mask < 16; mask++)
        {
            Candidate[] accepted = streams.Accepted(mask);
            AddPortfolio("both", accepted, inputs.Candidates.Length);
            AddPortfolio("long", accepted.Where(c => c.Side == Direction.Long).ToArray(), longs);
            AddPortfolio("short", accepted.Where(c => c.Side == Direction.Short).ToArray(), inputs.Candidates.Length - longs);

            void AddPortfolio(string direction, Candidate[] candidates, int source)
            {
                foreach (decimal stress in inputs.Stresses)
                {
                    cells.Add(SimulateC45(mask, direction, candidates, source, startUtc, endUtc,
                        (mask == -1 ? costs : inputs.Passive).WithStressMultiplier(stress), sizing,
                        deep ? 0.50m : 0.25m, deep ? 4 : 1, MaximumHours, cancellationToken));
                }
            }
        }
        return new(startUtc, endUtc, sizing.InitialEquityUsdt, inputs.Symbols, cells);
    }

    private sealed record C45Decisions(Candidate[] Source, Candidate[] Delayed,
        Dictionary<string, IReadOnlyList<PrizrakC45Frame>> Frames)
    {
        public Candidate[] Accepted(int mask)
        {
            if (mask <= 0) return Source;
            C45Factor changes = (C45Factor)mask;
            Candidate[] decisions = changes.HasFlag(C45Factor.Confirmation) ? Delayed : Source;
            return decisions.Where(c => C45Admits(Frames[c.Symbol][c.Index], c.Side, changes)).ToArray();
        }
    }

    private static C45Decisions PrepareC45(Candidate[] candidates, DateTimeOffset endUtc, CancellationToken cancellationToken)
    {
        Dictionary<string, IReadOnlyList<PrizrakC45Frame>> frames = new(StringComparer.Ordinal);
        List<Candidate> confirmed = [];
        foreach (var group in candidates.GroupBy(c => c.Symbol, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Candidate[] events = group.ToArray();
            History history = events[0].History;
            var context = history.Daily is { } daily
                ? PrizrakResearch.C45FourHourFrames(history.Bars, daily)
                : PrizrakResearch.C45Frames(history.Bars, history.Market.Higher);
            frames.Add(group.Key, context);
            // A new retest replaces the pending one even on the would-be confirmation close.
            // Resolve replacements before filtering by portfolio direction or entry context.
            for (int i = 0; i < events.Length; i++)
            {
                Candidate signal = events[i];
                int next = i + 1 < events.Length ? events[i + 1].Index : history.Bars.Length;
                if (C45Confirmation(history.Bars, history.Frames, context, signal.Index, signal.Side,
                    signal.ChannelStop, next, endUtc) is not { } index) continue;
                decimal stop = C45Stop(history, index, signal.Side);
                confirmed.Add(signal with { Index = index, RetestUtc = signal.At, ChannelStop = stop });
            }
        }

        Candidate[] delayed = confirmed.OrderBy(c => c.At).ThenBy(c => c.Symbol, StringComparer.Ordinal).ToArray();
        return new(candidates, delayed, frames);
    }

    private static decimal C45Stop(History history, int index, Direction side)
    {
        ScreenerBar decision = history.Bars[index];
        var (low, high) = DonchianFlowSignalEvaluator.PriorChannel(history.Bars, index, 13,
            new(decision.CloseTime, decision.StableSequence));
        return (side == Direction.Long ? low : high)
            ?? throw new InvalidDataException($"{history.Market.Symbol} {decision.CloseTime.Value:O}: channel-unavailable");
    }

    private static PrizrakC45Cell SimulateC45(int mask, string direction, Candidate[] candidates, int source,
        DateTimeOffset startUtc, DateTimeOffset endUtc, ResearchExecutionCostProfile profile, ResearchSizingPolicy sizing,
        decimal offset, int lifetime, int holdingHours, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool control = mask == -1;
        CFactor factors = control ? CFactor.None : CFactor.Adaptive | CFactor.Limit;
        List<DateTimeOffset> submissions = [], signals = [];
        PrizrakRun run = Simulate(candidates, "C", "common", startUtc, endUtc,
            profile, sizing, cancellationToken, factors, offset, lifetime, submissions, signals,
            !control && ((C45Factor)mask).HasFlag(C45Factor.Asymmetry), holdingHours);
        return new(mask, direction, control ? 0m : offset, control ? 0 : lifetime, run)
        {
            SubmittedUtc = submissions,
            SignalUtc = signals,
            SourceCandidates = source
        };
    }

    private static bool C45Admits(PrizrakC45Frame frame, Direction side, C45Factor changes) =>
        (!changes.HasFlag(C45Factor.Daily) || frame.Daily == side)
        && (!changes.HasFlag(C45Factor.Trend) || frame.Trend == side)
        && (!changes.HasFlag(C45Factor.Asymmetry) || (side == Direction.Long ? frame.LongPass : frame.ShortPass));

    internal static int? C45Confirmation(IReadOnlyList<ScreenerBar> bars, IReadOnlyList<PrizrakCFrame> regimes,
        IReadOnlyList<PrizrakC45Frame> frames, int retest, Direction side, decimal stop,
        int nextRetest, DateTimeOffset endUtc)
    {
        bool longSide = side == Direction.Long;
        Bar source = bars[retest].Bar;
        for (int i = retest + 1; i <= retest + 3 && i < nextRetest && i < bars.Count; i++)
        {
            Bar bar = bars[i].Bar;
            if (bars[i].CloseTime.Value >= endUtc || regimes[i].Regime != side
                || (longSide ? bar.Low.Value <= stop : bar.High.Value >= stop)) break;
            if (frames[i].HighVolume && (longSide ? bar.Close.Value > source.High.Value
                : bar.Close.Value < source.Low.Value)) return i;
        }
        return null;
    }
}
