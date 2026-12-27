using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record PrizrakMarket(string Symbol, IReadOnlyList<ScreenerBar> Setup,
    IReadOnlyList<ScreenerBar> Higher, ResearchFundingSeries Funding, ResearchSymbolFilters Filters);

public sealed record PrizrakReport(DateTimeOffset StartUtc, DateTimeOffset EndUtc, decimal InitialEquity,
    IReadOnlyList<string> Symbols, IReadOnlyList<PrizrakRun> Runs);

/// <summary>HourlyEquity starts at StartUtc, after that hour's fills, and includes the holding runoff.</summary>
public sealed record PrizrakRun(string Family, string Exit, decimal Stress, int Candidates,
    IReadOnlyDictionary<string, int> Skipped, IReadOnlyList<PrizrakTrade> Trades,
    IReadOnlyList<decimal> HourlyEquity, decimal Net, decimal ReturnPercent, decimal Gross,
    decimal Fees, decimal Spread, decimal Slippage, decimal Funding, decimal? WinRatePercent,
    decimal? ProfitFactor, decimal MaxDrawdownPercent, decimal MaxDrawdownQuote,
    DateTimeOffset? CapitalExhaustedAtUtc);

public sealed record PrizrakTrade(string Symbol, string Side, DateTimeOffset EntryUtc, DateTimeOffset ExitUtc,
    decimal Quantity, decimal EntryReference, decimal EntryFill, decimal EntryNotional, decimal InitialStop,
    decimal LastStop, decimal? Target, decimal Gross, decimal Net, decimal Fees, decimal Spread,
    decimal Slippage, decimal Funding, int FundingEvents, bool Collision, string Reason,
    IReadOnlyList<PrizrakExitLeg> Legs);

public sealed record PrizrakExitLeg(DateTimeOffset TimeUtc, decimal Quantity, decimal Reference,
    decimal Fill, string Role, decimal Gross, decimal ExecutionCosts);

internal sealed class NetHoldingTrace(decimal? secondTarget, bool trailAfterPartial)
{
    public decimal? SecondTarget { get; } = secondTarget;
    public bool TrailAfterPartial { get; } = trailAfterPartial;
    public decimal EntryCosts { get; set; }
    public List<PrizrakExitLeg> Legs { get; } = [];
    public List<(DateTimeOffset Time, decimal Payment)> Funding { get; } = [];
}

/// <summary>Development replay only. Every family, exit and stress cell owns a separate portfolio.</summary>
public static partial class PrizrakComparison
{
    public const int MaximumHours = 96;
    public const int MaximumOpen = 3;
    public const decimal GrossFraction = 1.5m;
    private const int WarmupHours = 145;

    private enum Study { Comparison, CMatrix, CValidation }

    private sealed record History(PrizrakMarket Market, ScreenerBar[] Bars, decimal?[] Atr,
        IReadOnlyList<PrizrakCFrame> Frames)
    {
        // Setup indices drive decisions. Execution, funding, slippage ATR and MTM stay hourly.
        public ScreenerBar[] HourlyBars { get; init; } = Bars;
        public IReadOnlyList<ScreenerBar>? Daily { get; init; }
        public int SetupHours => Daily is null ? 1 : 4;
    }

    private sealed record Candidate(History History, int Index, Direction Side, decimal ChannelStop,
        decimal NativeStop, decimal NativeTarget)
    {
        public string Symbol => History.Market.Symbol;
        public ScreenerBar Signal => History.Bars[Index];
        public int HourlyIndex => (Index + 1) * History.SetupHours - 1;
        public DateTimeOffset At => Signal.CloseTime.Value;
        public DateTimeOffset? RetestUtc { get; init; }
    }

    public static PrizrakReport Run(IReadOnlyList<PrizrakMarket> markets, DateTimeOffset startUtc,
        DateTimeOffset endUtc, ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing,
        IReadOnlyList<decimal> stressMultipliers, DonchianFlowSignalPolicy donchian,
        CancellationToken cancellationToken = default)
    {
        ValidateArguments(markets, startUtc, endUtc, costs, sizing, stressMultipliers, donchian);
        Dictionary<string, List<Candidate>> groups = new(StringComparer.Ordinal)
        {
            ["Donchian"] = [],
            ["A"] = [],
            ["B"] = [],
            ["C"] = []
        };
        PrizrakMarket[] ordered = markets.OrderBy(m => m.Symbol, StringComparer.Ordinal).ToArray();
        foreach (PrizrakMarket market in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Collect(market, startUtc, endUtc, donchian, groups, cancellationToken);
        }

        List<PrizrakRun> runs = [];
        foreach ((string family, List<Candidate> candidates) in groups)
        {
            Candidate[] sorted = candidates.OrderBy(c => c.At).ThenBy(c => c.Symbol, StringComparer.Ordinal).ToArray();
            foreach (string exit in new[] { "common", "native" })
            {
                foreach (decimal multiplier in stressMultipliers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    runs.Add(Simulate(sorted, family, exit, startUtc, endUtc, costs.WithStressMultiplier(multiplier),
                        sizing, cancellationToken));
                }
            }
        }
        return new(startUtc, endUtc, sizing.InitialEquityUsdt, ordered.Select(m => m.Symbol).ToArray(), runs);
    }

    private static void ValidateArguments(IReadOnlyList<PrizrakMarket> markets, DateTimeOffset startUtc,
        DateTimeOffset endUtc, ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing,
        IReadOnlyList<decimal> stressMultipliers, DonchianFlowSignalPolicy donchian)
    {
        ArgumentNullException.ThrowIfNull(markets);
        ArgumentNullException.ThrowIfNull(costs);
        ArgumentNullException.ThrowIfNull(sizing);
        ArgumentNullException.ThrowIfNull(stressMultipliers);
        ArgumentNullException.ThrowIfNull(donchian);
        if (startUtc.Offset != TimeSpan.Zero || endUtc.Offset != TimeSpan.Zero || endUtc <= startUtc
            || startUtc.Ticks % TimeSpan.TicksPerHour != 0 || endUtc.Ticks % TimeSpan.TicksPerHour != 0)
        {
            throw new ArgumentException("Expected a nonempty UTC interval aligned to whole hours.", nameof(startUtc));
        }
        if (markets.Count == 0 || markets.DistinctBy(m => m.Symbol, StringComparer.OrdinalIgnoreCase).Count() != markets.Count)
        {
            throw new ArgumentException("Choose distinct, nonempty markets.", nameof(markets));
        }
        if (stressMultipliers.Count == 0 || stressMultipliers.Any(m => m <= 0m)
            || stressMultipliers.Distinct().Count() != stressMultipliers.Count)
        {
            throw new ArgumentException("Choose distinct positive stress multipliers.", nameof(stressMultipliers));
        }
    }

    private static History Collect(PrizrakMarket market, DateTimeOffset start, DateTimeOffset end,
        DonchianFlowSignalPolicy policy, Dictionary<string, List<Candidate>> groups, CancellationToken token,
        Study study = Study.Comparison)
    {
        ScreenerBar[] bars = market.Setup as ScreenerBar[] ?? market.Setup.ToArray();
        ValidateCoverage(market, start, end, study);
        bool matrix = study != Study.Comparison;
        History history = new(market, bars, SignalNetHoldingEvaluator.ComputeCausalRmaAtr(bars),
            matrix ? PrizrakResearch.CFrames(bars, market.Higher) : []);
        IReadOnlyList<PrizrakSignal> signals = PrizrakResearch.Evaluate(bars, market.Higher, market.Filters.TickSize);
        int next = 0;
        for (int i = 0; i < bars.Length && bars[i].CloseTime.Value < end; i++)
        {
            token.ThrowIfCancellationRequested();
            if (bars[i].CloseTime.Value < start) continue;
            CausalEventCursor cursor = new(bars[i].CloseTime, bars[i].StableSequence);
            DonchianFlowSignalResult result = DonchianFlowSignalEvaluator.Evaluate(
                new ArraySegment<ScreenerBar>(bars, i + 1 - WarmupHours, WarmupHours), cursor, policy);
            if (result.State != DonchianFlowSignalState.Ready
                || result.Lower13 is null || result.Upper13 is null || result.Lower89 is null || result.Upper89 is null)
            {
                throw new InvalidDataException($"{market.Symbol} {bars[i].CloseTime.Value:O}: {result.UnknownReason ?? "channel-unavailable"}");
            }
            decimal Stop(Direction side) => side == Direction.Long ? result.Lower13.Value : result.Upper13.Value;
            if (!matrix && result.Direction is { } side)
            {
                decimal target = side == Direction.Long ? result.Upper89.Value : result.Lower89.Value;
                groups["Donchian"].Add(new(history, i, side, Stop(side), Stop(side), target));
            }
            while (next < signals.Count && signals[next].BarIndex < i) next++;
            while (next < signals.Count && signals[next].BarIndex == i)
            {
                PrizrakSignal signal = signals[next++];
                if (matrix && signal.Variant != PrizrakVariant.Hybrid) continue;
                string family = signal.Variant switch
                {
                    PrizrakVariant.Center => "A",
                    PrizrakVariant.Flow => "B",
                    PrizrakVariant.Hybrid => "C",
                    _ => throw new InvalidDataException("Unknown Prizrak variant.")
                };
                groups[family].Add(new(history, i, signal.Direction, Stop(signal.Direction), signal.Stop, signal.Target));
            }
        }
        return history;
    }

    private static void ValidateCoverage(PrizrakMarket market, DateTimeOffset start, DateTimeOffset end, Study study)
    {
        DateTimeOffset lastExit = end.AddHours(MaximumHours - 1);
        CheckBars(market.Setup, 1, start.AddHours(-WarmupHours), lastExit.AddHours(1));
        // Each decision can use only the 4h bar already closed at the signal bar's open.
        DateTimeOffset finalSetupOpen = study == Study.Comparison ? end.AddHours(-2) : lastExit.AddHours(-1);
        CheckBars(market.Higher, 4, HigherCut(start.AddHours(-1)).AddHours(-15 * 4), HigherCut(finalSetupOpen));
        if (market.Funding.Symbol != market.Symbol || !market.Funding.CoversInterval(new(start), new(lastExit)))
        {
            throw new InvalidDataException($"{market.Symbol}: funding coverage mismatch.");
        }

        ResearchFundingRateObservation? prior = null;
        foreach (ResearchFundingRateObservation observation in market.Funding.Observations)
        {
            DateTimeOffset at = observation.SettlementTime.Value;
            if (at > lastExit) break;
            if (at > start && prior?.SettlementTime.Value.AddHours(observation.FundingIntervalHours) != at
                && !(study == Study.CValidation && prior is not null && IsSolFundingTransition(prior, observation)))
            {
                throw new InvalidDataException($"{market.Symbol}: missing funding settlement before {at:O}.");
            }
            prior = observation;
        }
        if (prior is null || prior.SettlementTime.Value.AddHours(prior.FundingIntervalHours) <= lastExit)
        {
            throw new InvalidDataException($"{market.Symbol}: missing final funding settlement.");
        }

        static DateTimeOffset HigherCut(DateTimeOffset open) => open.AddHours(-(open.Hour % 4));

        void CheckBars(IReadOnlyList<ScreenerBar> bars, int hours, DateTimeOffset first, DateTimeOffset last)
        {
            if (bars.Count == 0 || bars[0].Bar.OpenTime.Value > first || bars[^1].CloseTime.Value < last)
            {
                throw new InvalidDataException($"{market.Symbol}: incomplete {hours}h warmup or follow-up.");
            }
            TimeSpan step = TimeSpan.FromHours(hours);
            for (int i = 0; i < bars.Count; i++)
            {
                ScreenerBar bar = bars[i];
                if (bar.InstrumentId.Value != market.Symbol || bar.Bar.OpenTime.Value.Ticks % step.Ticks != 0
                    || bar.CloseTime.Value - bar.Bar.OpenTime.Value != step || bar.ClosedValueAvailableAt != bar.CloseTime
                    || (i > 0 && (bars[i - 1].CloseTime != bar.Bar.OpenTime || bars[i - 1].StableSequence >= bar.StableSequence)))
                {
                    throw new InvalidDataException($"{market.Symbol}: invalid {hours}h path at {bar.CloseTime.Value:O}.");
                }
            }
        }
    }

    private static PrizrakRun Simulate(Candidate[] candidates, string family, string exit, DateTimeOffset start,
        DateTimeOffset end, ResearchExecutionCostProfile costs, ResearchSizingPolicy sizing, CancellationToken token,
        CFactor factors = CFactor.None, decimal offsetAtr = 0.25m, int lifetimeHours = 1,
        List<DateTimeOffset>? submittedUtc = null, List<DateTimeOffset>? signalUtc = null,
        bool asymmetricExit = false, int holdingHours = MaximumHours)
    {
        decimal initial = sizing.InitialEquityUsdt;
        decimal[] closed = new decimal[(int)(end - start).TotalHours + holdingHours + 1];
        decimal[] equity = new decimal[closed.Length];
        List<PrizrakTrade> trades = [];
        List<PrizrakTrade> open = [];
        Dictionary<string, int> skipped = new(StringComparer.Ordinal);
        void Skip(string reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;

        bool limit = factors.HasFlag(CFactor.Limit);
        Dictionary<string, Candidate> lastFill = new(StringComparer.Ordinal);
        List<(string Symbol, DateTimeOffset Expiry, decimal Notional)> missed = [];
        int cursor = 0;
        decimal priorCash = initial;
        DateTimeOffset? exhausted = null;
        foreach (Candidate c in candidates)
        {
            token.ThrowIfCancellationRequested();
            // Only finalized cuts can advance the cursor. Recheck this cut for costs of earlier
            // alphabetical entries. An exhausted account may only run off its existing holdings.
            int hour = (int)(c.At - start).TotalHours;
            while (exhausted is null && cursor < hour)
            {
                priorCash += closed[cursor];
                if (priorCash + equity[cursor] <= 0m) exhausted = start.AddHours(cursor);
                cursor++;
            }
            if (exhausted is not null || priorCash + closed[hour] + equity[hour] <= 0m)
            {
                exhausted ??= c.At;
                Skip("capital-exhausted");
                continue;
            }
            if (factors != CFactor.None && Filter(c, factors, lastFill) is { } reason)
            {
                Skip(reason);
                continue;
            }
            // A submitted order owns its slot and notional immediately, whether it
            // eventually expires or fills. Only completed cuts can release capacity.
            missed.RemoveAll(m => m.Expiry <= c.At);
            open.RemoveAll(t => t.ExitUtc <= c.At && t.EntryUtc < c.At);
            if (missed.Exists(m => m.Symbol == c.Symbol) || open.Exists(t => t.Symbol == c.Symbol))
            {
                Skip("symbol-busy");
                continue;
            }
            if (open.Count + missed.Count >= MaximumOpen)
            {
                Skip("position-cap");
                continue;
            }
            bool native = exit == "native";
            bool split = native && family is "A" or "B";
            decimal? target = native ? c.NativeTarget : null;
            if (target is { } goal && (goal <= 0m
                || (c.Side == Direction.Long ? goal <= c.Signal.Close.Value : goal >= c.Signal.Close.Value)))
            {
                Skip("rejected-target-not-ahead");
                continue;
            }

            ResearchHoldingExit kind = !native ? ResearchHoldingExit.Trailing21
                : family == "Donchian" ? ResearchHoldingExit.FixedTarget : ResearchHoldingExit.PartialTargetTrailing13;
            ResearchHoldingPolicy policy = new($"prizrak-{family}-{exit}-v1", kind, TimeSpan.FromHours(holdingHours), 0.5m, null);
            NetHoldingTrace trace = new(split ? target : null, native && family == "C");
            // Include enough prior bars for Trail21 plus the open that closes the latest possible fill.
            int offset = c.HourlyIndex - 20;
            int lifetime = limit ? Math.Min(lifetimeHours, (int)(end - c.At).TotalHours) : 1;
            int length = 21 + holdingHours + lifetime;
            bool adaptive = factors.HasFlag(CFactor.Adaptive);
            PrizrakCExecution? experiment = adaptive || limit
                ? new(c.History.Frames, c.Index, adaptive, limit, offsetAtr, lifetime, asymmetricExit,
                    c.History.SetupHours == 4 ? c.History.Bars : null) : null;
            ResearchNetHoldingOutcome outcome = SignalNetHoldingEvaluator.Evaluate(c.Side, c.Signal.CloseTime,
                native ? c.NativeStop : c.ChannelStop, split ? (c.Signal.Close.Value + target) / 2m : target,
                new ArraySegment<ScreenerBar>(c.History.HourlyBars, offset, length),
                new ArraySegment<decimal?>(c.History.Atr, offset, length), policy, costs, c.History.Market.Filters,
                sizing, c.History.Market.Funding, IntrabarCollisionPolicy.PessimisticStopFirst, trace, experiment);
            bool unfilled = limit && outcome.State == ResearchNetOutcomeState.Rejected && outcome.Reason == "limit-unfilled";
            if (outcome.State == ResearchNetOutcomeState.Rejected && !unfilled)
            {
                Skip("rejected-" + outcome.Reason);
                continue;
            }
            if (!unfilled && outcome.State != ResearchNetOutcomeState.Closed)
            {
                throw new InvalidDataException($"{c.Symbol} {c.At:O}: {outcome.State} {outcome.Reason}");
            }
            decimal reserved = missed.Sum(m => m.Notional) + open.Sum(t => t.EntryFill *
                (t.Quantity - t.Legs.Where(l => l.TimeUtc <= c.At).Sum(l => l.Quantity)));
            if (reserved + outcome.EntryNotional!.Value > initial * GrossFraction)
            {
                Skip("gross-cap");
                continue;
            }

            if (unfilled)
            {
                missed.Add((c.Symbol, c.At.AddHours(lifetime), outcome.EntryNotional.Value));
                Skip("rejected-limit-unfilled");
                continue;
            }

            PrizrakTrade trade = new(c.Symbol, c.Side.ToString(), outcome.EnteredAtUtc!.Value, outcome.ExitedAtUtc!.Value,
                outcome.Quantity!.Value, outcome.EntryReference!.Value, outcome.EntryFillPrice!.Value,
                outcome.EntryNotional.Value, outcome.InitialQuantizedStop!.Value, outcome.LastStop!.Value,
                target, outcome.GrossQuotePnl!.Value, outcome.NetQuotePnl!.Value,
                outcome.Costs.Fees, outcome.Costs.Spread, outcome.Costs.Slippage, outcome.Costs.Funding,
                outcome.FundingEventsApplied, outcome.IntrabarCollisionOccurred, outcome.Reason, trace.Legs);
            open.Add(trade);
            trades.Add(trade);
            submittedUtc?.Add(c.At);
            signalUtc?.Add(c.RetestUtc ?? c.At);
            if (factors.HasFlag(CFactor.OnePerCorrection)) lastFill[c.Symbol] = c;
            Mark(c, trade, trace, start, closed, equity, limit);
        }

        decimal cash = initial, peak = initial, maxLoss = 0m, maxLossPercent = 0m;
        for (int i = 0; i < equity.Length; i++)
        {
            cash += closed[i];
            equity[i] += cash;
            if (equity[i] <= 0m) exhausted ??= start.AddHours(i);
            peak = Math.Max(peak, equity[i]);
            decimal drawdown = peak - equity[i];
            maxLoss = Math.Max(maxLoss, drawdown);
            maxLossPercent = Math.Max(maxLossPercent, drawdown * 100m / peak);
        }
        decimal net = trades.Sum(t => t.Net);
        decimal wins = trades.Where(t => t.Net > 0m).Sum(t => t.Net);
        decimal losses = -trades.Where(t => t.Net < 0m).Sum(t => t.Net);
        return new(family, exit, costs.StressMultiplier, candidates.Length, skipped, trades, equity,
            net, net * 100m / initial, trades.Sum(t => t.Gross), trades.Sum(t => t.Fees),
            trades.Sum(t => t.Spread), trades.Sum(t => t.Slippage), trades.Sum(t => t.Funding),
            trades.Count == 0 ? null : 100m * trades.Count(t => t.Net > 0m) / trades.Count,
            losses == 0m ? null : wins / losses, maxLossPercent, maxLoss, exhausted);
    }

    private static void Mark(Candidate c, PrizrakTrade trade, NetHoldingTrace trace, DateTimeOffset start,
        decimal[] closed, decimal[] openPnl, bool limit)
    {
        int entry = (int)(trade.EntryUtc - start).TotalHours;
        int exit = (int)(trade.ExitUtc - start).TotalHours;
        closed[exit] += trade.Net;
        decimal realized = -trace.EntryCosts, quantity = trade.Quantity;
        int leg = 0, funding = 0;
        int signalHour = (int)(c.At - start).TotalHours;
        // A passive fill is only known at the close of the hour in which it occurs.
        for (int hour = limit ? entry + 1 : entry; hour < exit; hour++)
        {
            DateTimeOffset at = start.AddHours(hour);
            while (funding < trace.Funding.Count && trace.Funding[funding].Time <= at)
            {
                realized -= trace.Funding[funding++].Payment;
            }
            while (leg < trace.Legs.Count && trace.Legs[leg].TimeUtc <= at)
            {
                PrizrakExitLeg fill = trace.Legs[leg++];
                realized += fill.Gross - fill.ExecutionCosts;
                quantity -= fill.Quantity;
            }
            decimal mark = hour == entry ? trade.EntryReference : c.History.HourlyBars[c.HourlyIndex + hour - signalHour].Close.Value;
            decimal change = mark - trade.EntryReference;
            openPnl[hour] += realized + quantity * (c.Side == Direction.Long ? change : -change);
        }
    }
}
