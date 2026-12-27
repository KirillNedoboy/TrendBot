using TradingBot.Core;

namespace TradingBot.Backtesting;

public enum ResearchHoldingExit { FixedTarget, PartialTargetTrailing13, Trailing13, Trailing21, Reverse55 }
public enum ResearchHoldingState { Closed, Censored, Ambiguous, Rejected, MissingPath }
public sealed record ResearchHoldingPolicy(string Version, ResearchHoldingExit Exit, TimeSpan MaximumHold,
    decimal PartialFraction, decimal? RoundTripCostPercent);
public sealed record ResearchHoldingOutcome(string PolicyVersion, ResearchHoldingState State,
    UtcTimestamp? EnteredAt, UtcTimestamp? ExitedAt, decimal? Entry, decimal? LastStop,
    decimal? GrossPriceReturnPercent, decimal? NetPriceReturnPercent, decimal? MaximumAdversePercent,
    decimal? MaximumFavorablePercent, decimal? DurationHours, string Reason)
{
    public bool ActualExecutionObserved { get; }
    public string ExcursionBasis => PolicyVersion == FilledSignalExitModels.Version
        ? "observed-held-price-bounds;intrabar-exit-bar-extrema-excluded"
        : "whole-OHLC-bar-extremum-bounds;intrabar-exit-bar-can-include-post-exit-prices";
}

public sealed record ResearchStopChange(UtcTimestamp EffectiveAt, UtcTimestamp EvidenceAvailableAt,
    string SourceEventId, decimal PreviousStop, decimal NextStop);
public sealed record ResearchHoldingTrace(ResearchHoldingOutcome Outcome, ImmutableValueList<ResearchStopChange> StopChanges);

public sealed record ResearchReversal(string SourceEventId, UtcTimestamp AvailableAt, long StableSequence);

/// <summary>OHLC path observations, not brokerage fills. Ambiguous ordering never becomes a profitable fill.</summary>
public static class SignalHoldingOutcomeObserver
{
    public static ResearchHoldingOutcome Observe(Direction direction, UtcTimestamp confirmedAt,
        decimal initialStop, decimal? target, IReadOnlyList<ScreenerBar> bars, ResearchHoldingPolicy policy) =>
        ObserveCore(direction, confirmedAt, initialStop, target, bars, policy, null);

    public static ResearchHoldingTrace ObserveWithTrace(Direction direction, UtcTimestamp confirmedAt,
        decimal initialStop, decimal? target, IReadOnlyList<ScreenerBar> bars, ResearchHoldingPolicy policy)
    {
        List<ResearchStopChange> changes = [];
        ResearchHoldingOutcome outcome = ObserveCore(direction, confirmedAt, initialStop, target, bars, policy, changes);
        return new(outcome, new(changes));
    }

    public static ResearchHoldingOutcome ObserveCausalReversal(Direction direction, UtcTimestamp confirmedAt,
        decimal initialStop, IReadOnlyList<ScreenerBar> bars, ResearchHoldingPolicy policy, ResearchReversal? reversal)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.Exit != ResearchHoldingExit.Reverse55 || reversal is not null
            && (reversal.AvailableAt.Value <= confirmedAt.Value
                || !bars.Any(bar => bar.Bar.EventId == reversal.SourceEventId
                    && bar.StableSequence == reversal.StableSequence
                    && bar.ClosedValueAvailableAt == reversal.AvailableAt)))
            throw new ArgumentException("A saved causal closed-bar reversal and unchanged initial protection are required.", nameof(reversal));
        return ObserveCore(direction, confirmedAt, initialStop, null, bars, policy, null, reversal, true);
    }

    private static ResearchHoldingOutcome ObserveCore(Direction direction, UtcTimestamp confirmedAt,
        decimal initialStop, decimal? target, IReadOnlyList<ScreenerBar> bars, ResearchHoldingPolicy policy,
        List<ResearchStopChange>? changes, ResearchReversal? reversal = null, bool externalReversal = false)
    {
        ArgumentNullException.ThrowIfNull(confirmedAt);
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(policy);
        if (!Enum.IsDefined(direction) || !Enum.IsDefined(policy.Exit) || string.IsNullOrWhiteSpace(policy.Version)
            || policy.MaximumHold <= TimeSpan.Zero || policy.PartialFraction is <= 0m or >= 1m
            || policy.RoundTripCostPercent is < 0m) throw new ArgumentException("Explicit valid holding policy required.");
        int first = -1;
        for (int i = 0; i < bars.Count; i++)
            if (bars[i].Bar.OpenTime.Value >= confirmedAt.Value) { first = i; break; }
        decimal? entry = null, stop = null, mae = null, mfe = null;
        UtcTimestamp? entered = null, exited = null;
        if (first < 0) return Result(ResearchHoldingState.Censored, null, "no-next-open");
        ScreenerBar opening = bars[first];
        if (opening.Bar.OpenTime.Value != confirmedAt.Value)
            return Result(ResearchHoldingState.MissingPath, null, "immediate-next-open-missing-under-zero-modeled-latency");
        entry = opening.Bar.Open.Value;
        entered = opening.Bar.OpenTime;
        stop = initialStop;
        bool longSide = direction == Direction.Long;
        if (initialStop <= 0m || Signed(entry.Value - initialStop) <= 0m
            || target is { } goal && Signed(goal - entry.Value) <= 0m)
            return Result(ResearchHoldingState.Rejected, null, "next-open-invalidates-predeclared-geometry");
        if (policy.Exit is ResearchHoldingExit.FixedTarget or ResearchHoldingExit.PartialTargetTrailing13 && target is null)
            return Result(ResearchHoldingState.Rejected, null, "fixed-structural-target-unavailable");
        decimal remaining = 1m, realized = 0m;
        UtcTimestamp? reverseAvailableAt = reversal?.AvailableAt;
        mae = 0m;
        mfe = 0m;
        for (int index = first; index < bars.Count; index++)
        {
            ScreenerBar bar = bars[index];
            if (bar.InstrumentId != opening.InstrumentId
                || bar.CloseTime.Value - bar.Bar.OpenTime.Value != opening.CloseTime.Value - opening.Bar.OpenTime.Value
                || index > first && bars[index - 1].CloseTime.Value != bar.Bar.OpenTime.Value)
                return Result(ResearchHoldingState.MissingPath, null, "gap-or-partition-change");
            decimal openReturn = Signed(bar.Bar.Open.Value - entry.Value) / entry.Value * 100m;
            mae = decimal.Min(mae.Value, openReturn);
            mfe = decimal.Max(mfe.Value, openReturn);
            bool reverseAtThisOpen = reverseAvailableAt is not null && bar.Bar.OpenTime.Value >= reverseAvailableAt.Value;
            if (bar.Bar.OpenTime.Value >= entered.Value + policy.MaximumHold || reverseAtThisOpen)
            {
                exited = bar.Bar.OpenTime;
                return Close(bar.Bar.Open.Value, reverseAtThisOpen
                    ? externalReversal ? "causal-reversal-next-open" : "reverse-55-next-open" : "declared-time-exit-next-open");
            }
            // Only the previous closed bar may alter the stop effective at this open.
            if (index > first && policy.Exit is ResearchHoldingExit.Trailing13 or ResearchHoldingExit.Trailing21 or ResearchHoldingExit.PartialTargetTrailing13)
            {
                int period = policy.Exit == ResearchHoldingExit.Trailing21 ? 21 : 13;
                ScreenerBar previous = bars[index - 1];
                (decimal? lower, decimal? upper) = DonchianFlowSignalEvaluator.PriorChannel(bars, index, period,
                    new(bar.Bar.OpenTime, previous.StableSequence));
                decimal? update = longSide ? lower : upper;
                if (update is > 0m)
                {
                    decimal before = stop!.Value;
                    stop = longSide ? decimal.Max(before, update.Value) : decimal.Min(before, update.Value);
                    if (stop != before && changes is not null)
                        changes.Add(new(bar.Bar.OpenTime, previous.ClosedValueAvailableAt, previous.Bar.EventId, before, stop.Value));
                }
            }
            decimal open = bar.Bar.Open.Value;
            bool openStop = longSide ? open <= stop : open >= stop;
            if (openStop) { exited = bar.Bar.OpenTime; return Close(open, "gap-through-stop-open-reference"); }
            bool openTarget = target is { } t && (longSide ? open >= t : open <= t);
            if (openTarget && policy.Exit is ResearchHoldingExit.FixedTarget or ResearchHoldingExit.PartialTargetTrailing13)
            {
                if (policy.Exit == ResearchHoldingExit.FixedTarget) { exited = bar.Bar.OpenTime; return Close(target!.Value, "target-open-conservative-reference"); }
                Partial(target!.Value);
                target = null;
            }
            decimal adverse = Signed((longSide ? bar.Bar.Low.Value : bar.Bar.High.Value) - entry.Value) / entry.Value * 100m;
            decimal favorable = Signed((longSide ? bar.Bar.High.Value : bar.Bar.Low.Value) - entry.Value) / entry.Value * 100m;
            mae = decimal.Min(mae.Value, adverse);
            mfe = decimal.Max(mfe.Value, favorable);
            bool stopHit = longSide ? bar.Bar.Low.Value <= stop : bar.Bar.High.Value >= stop;
            bool targetHit = target is { } take && policy.Exit is ResearchHoldingExit.FixedTarget or ResearchHoldingExit.PartialTargetTrailing13
                && (longSide ? bar.Bar.High.Value >= take : bar.Bar.Low.Value <= take);
            if (stopHit && targetHit)
            { exited = bar.CloseTime; return Result(ResearchHoldingState.Ambiguous, null, "same-bar-stop-target-order-unknown"); }
            if (stopHit) { exited = bar.CloseTime; return Close(stop!.Value, "intrabar-stop-price-reference-time-bounded-by-bar"); }
            if (targetHit)
            {
                if (policy.Exit == ResearchHoldingExit.FixedTarget) { exited = bar.CloseTime; return Close(target!.Value, "intrabar-target-price-reference-time-bounded-by-bar"); }
                Partial(target!.Value);
                target = null;
            }
            if (!externalReversal && policy.Exit == ResearchHoldingExit.Reverse55)
            {
                (decimal? lower, decimal? upper) = DonchianFlowSignalEvaluator.PriorChannel(bars, index, 55,
                    new(bar.ClosedValueAvailableAt, bar.StableSequence));
                if (longSide ? lower is { } l && bar.Bar.Low.Value < l : upper is { } u && bar.Bar.High.Value > u)
                    reverseAvailableAt ??= bar.ClosedValueAvailableAt;
            }
        }
        exited = bars[^1].CloseTime;
        return Result(ResearchHoldingState.Censored, null, remaining < 1m ? "partial-realization-with-open-remainder" : "follow-up-ended-before-exit");

        decimal Signed(decimal value) => longSide ? value : -value;
        void Partial(decimal price)
        {
            realized += policy.PartialFraction * Signed(price - entry.Value) / entry.Value * 100m;
            remaining -= policy.PartialFraction;
        }
        ResearchHoldingOutcome Close(decimal price, string reason) => Result(ResearchHoldingState.Closed,
            realized + remaining * Signed(price - entry.Value) / entry.Value * 100m, reason);
        ResearchHoldingOutcome Result(ResearchHoldingState state, decimal? gross, string reason) => new(policy.Version, state,
            entered, exited, entry, stop, gross, gross is { } value && policy.RoundTripCostPercent is { } costs ? value - costs : null,
            mae, mfe, entered is not null && exited is not null ? (decimal)(exited.Value - entered.Value).TotalHours : null, reason);
    }
}
