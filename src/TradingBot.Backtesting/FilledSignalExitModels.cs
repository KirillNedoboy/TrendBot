using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>Reached and unknown are disjoint. Other levels are known not reached before the original stop.
/// Excursions on a terminal bar describe observed extrema only up to an unambiguously held price,
/// not the possibly post-exit extremes of that bar. Mark return is never realized return.</summary>
public sealed record FilledSignalExitResult(ResearchHoldingOutcome Holding, decimal? Target, decimal? ExitPrice,
    decimal? MarkPrice, UtcTimestamp? MarkedAt, decimal? MarkGrossPercent,
    IReadOnlyList<int> ReachedPercent, IReadOnlyList<int> UnknownPercent);

/// <summary>Alternative policies for an independently established fill. No setup, admission, notification,
/// trailing or rearm logic. As with the existing OHLC observer, unknown intrabar ordering is not a fill.</summary>
public static class FilledSignalExitModels
{
    public const string Version = "filled-signal-exits-v1";
    public static IReadOnlyList<string> Keys { get; } = Array.AsReadOnly(
        new[] { "fixed-tp-1pct", "fixed-tp-2pct", "fixed-tp-3pct", "fixed-tp-5pct", "time-exit-48h" });
    private static readonly int[] Levels = [1, 2, 3, 5];

    public static FilledSignalExitResult Observe(string policyKey, Direction direction, decimal entry,
        UtcTimestamp enteredAt, decimal initialStop, decimal? tickSize, IReadOnlyList<ScreenerBar> bars,
        UtcTimestamp asOf, bool entryAtBarOpen = true)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(enteredAt);
        ArgumentNullException.ThrowIfNull(asOf);
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        int percent = policyKey switch
        {
            "fixed-tp-1pct" => 1,
            "fixed-tp-2pct" => 2,
            "fixed-tp-3pct" => 3,
            "fixed-tp-5pct" => 5,
            "time-exit-48h" => 0,
            _ => throw new ArgumentOutOfRangeException(nameof(policyKey))
        };
        bool buy = direction == Direction.Long;
        SortedSet<int> hit = [], uncertain = [];
        decimal? target = null, last = null, mfe = null, mae = null;
        UtcTimestamp? marked = null;
        decimal Sign(decimal value) => buy ? value : -value;
        decimal Return(decimal price) => Sign(price - entry) / entry * 100m;
        bool Stopped(decimal price) => Sign(price - initialStop) <= 0m;
        bool Took(decimal price) => target is decimal take && Sign(price - take) >= 0m;
        if (asOf.Value < enteredAt.Value)
            return End(ResearchHoldingState.MissingPath, "model-entry-not-yet-available", null, null);
        if (entry <= 0m || initialStop <= 0m || Sign(entry - initialStop) <= 0m)
            return End(ResearchHoldingState.Rejected, "invalid-model-fill-stop-geometry", null, null);
        if (percent != 0)
        {
            if (tickSize is not > 0m)
                return End(ResearchHoldingState.MissingPath, "instrument-tick-unavailable", null, null);
            try
            {
                decimal raw = entry * (1m + Sign(percent / 100m));
                // The quoted threshold must actually deliver the requested gross price move.
                decimal units = raw / tickSize.Value;
                target = (buy ? decimal.Ceiling(units) : decimal.Floor(units)) * tickSize.Value;
            }
            catch (OverflowException)
            {
                return End(ResearchHoldingState.Rejected, "target-exceeds-decimal-geometry", null, null);
            }
            if (target <= 0m || Sign(target.Value - entry) <= 0m)
                return End(ResearchHoldingState.Rejected, "target-invalid-after-tick-rounding", null, null);
        }
        TimeSpan hold = TimeSpan.FromHours(percent == 0 ? 48 : 96);
        DateTimeOffset expectedOpen = enteredAt.Value;
        ScreenerBar? previous = null;
        last = entry;
        marked = enteredAt;
        mfe = mae = 0m;
        foreach (ScreenerBar bar in bars)
        {
            if (bar.CloseTime.Value <= enteredAt.Value) continue; // Never use the signal/fill bar's pre-fill extrema.
            if (bar.ClosedValueAvailableAt.Value > asOf.Value) break;
            DateTimeOffset openAt = bar.Bar.OpenTime.Value;
            if (openAt < enteredAt.Value && !entryAtBarOpen)
                return End(ResearchHoldingState.MissingPath, "entry-within-bar-order-unknown", null, null);
            if (openAt != expectedOpen || previous is not null &&
                (bar.InstrumentId != previous.InstrumentId ||
                 bar.CloseTime.Value - openAt != previous.CloseTime.Value - previous.Bar.OpenTime.Value ||
                 bar.ClosedValueAvailableAt.Value < previous.ClosedValueAvailableAt.Value))
                return End(ResearchHoldingState.MissingPath, "closed-path-gap-or-partition-change", null, null);
            decimal open = bar.Bar.Open.Value;
            // At a deadline-open tie, the pre-existing protective stop, then resting TP, take
            // precedence over the clock exit. A stop gap takes the open, not the old stop;
            // a favorable TP gap takes the resting limit without assuming price improvement.
            if (Stopped(open))
            {
                ObservePrice(open);
                return End(ResearchHoldingState.Closed, "gap-through-initial-stop", open, bar.Bar.OpenTime, true);
            }
            if (Took(open))
            {
                ObservePrice(target!.Value);
                // Market achieved the gap at the opening instant, but do not assume limit price improvement.
                ObserveLevels(open);
                return End(ResearchHoldingState.Closed, "target-open-conservative-reference", target, bar.Bar.OpenTime);
            }
            ObservePrice(open);
            if (openAt - enteredAt.Value >= hold)
                return End(ResearchHoldingState.Closed, "time-exit-first-eligible-open", open, bar.Bar.OpenTime);
            decimal adverse = buy ? bar.Bar.Low.Value : bar.Bar.High.Value;
            decimal favorable = buy ? bar.Bar.High.Value : bar.Bar.Low.Value;
            bool stop = Stopped(adverse), tp = Took(favorable);
            if (stop)
            {
                // Between open and stop, a favorable excursion could have happened first, or after closure.
                foreach (int level in Levels)
                    if (!hit.Contains(level) && Return(favorable) >= level) uncertain.Add(level);
                if (tp)
                    return End(ResearchHoldingState.Ambiguous, "same-bar-initial-stop-and-target", null, bar.CloseTime, true);
                ObservePrice(initialStop);
                return End(ResearchHoldingState.Closed, "initial-stop-intrabar", initialStop, bar.CloseTime, true);
            }
            if (tp)
            {
                ObservePrice(target!.Value);
                return End(ResearchHoldingState.Closed, "fixed-target-intrabar", target, bar.CloseTime);
            }
            ObservePrice(adverse);
            ObservePrice(favorable);
            last = bar.Close.Value;
            marked = bar.CloseTime;
            expectedOpen = bar.CloseTime.Value;
            previous = bar;
        }
        return End(ResearchHoldingState.Censored, "open-awaiting-next-observation", null, null);

        void ObserveLevels(decimal price)
        {
            decimal value = Return(price);
            foreach (int level in Levels) if (value >= level) hit.Add(level);
        }
        void ObservePrice(decimal price)
        {
            decimal value = Return(price);
            mfe = Math.Max(mfe ?? 0m, value);
            mae = Math.Min(mae ?? 0m, value);
            ObserveLevels(price);
        }
        FilledSignalExitResult End(ResearchHoldingState state, string reason, decimal? exit, UtcTimestamp? at,
            bool stopObserved = false)
        {
            bool active = state == ResearchHoldingState.Censored;
            bool validEntry = state != ResearchHoldingState.Rejected && asOf.Value >= enteredAt.Value;
            decimal? gross = exit.HasValue ? Return(exit.Value) : null;
            if (!stopObserved) foreach (int level in Levels) if (!hit.Contains(level)) uncertain.Add(level);
            UtcTimestamp? until = at ?? (active ? marked : null);
            ResearchHoldingOutcome holding = new(Version, state, validEntry ? enteredAt : null, at,
                validEntry ? entry : null, initialStop, gross, null, mae, mfe,
                until is null ? null : (decimal)(until.Value - enteredAt.Value).TotalHours, reason);
            return new(holding, target, exit, active ? last : null, active ? marked : null,
                active && last.HasValue ? Return(last.Value) : null, hit.ToArray(), uncertain.Except(hit).ToArray());
        }
    }
}
