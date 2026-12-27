using TradingBot.Core;

namespace TradingBot.Backtesting;

[Flags]
public enum ResearchPrizrakReturn
{
    None = 0,
    Level = 1,
    Ema = 2,
    Both = Level | Ema,
}

public enum ResearchPrizrakPressure { Original, PriceOnly, Disabled }
public enum ResearchPrizrakTrail { Immediate, AfterClosedBars, AfterNewPivot, InitialStopOnly }

public sealed record ResearchPrizrakPolicy(
    ResearchPrizrakReturn EligibleReturns = ResearchPrizrakReturn.Both,
    ResearchPrizrakPressure Pressure = ResearchPrizrakPressure.Original,
    bool RequirePriceConfirmation = true,
    bool RequireVolumeConfirmation = true,
    bool ApplyDailyEntryGate = true,
    bool ApplyAsymmetricEntryGate = true,
    bool InvalidateOnCloseThroughLevel = false,
    bool ReplaceOnNewBreakout = false);

/// <summary>External seed from a closed bar on this exact setup timeline; no intra-bar decisions.</summary>
public sealed record ResearchPrizrakBreakout(int BarIndex, DateTimeOffset KnownUtc, Direction Side,
    decimal Level, decimal Extreme);

public sealed record ResearchPrizrakRetest(
    int BreakoutIndex, int RetestIndex, Direction Side, ResearchPrizrakReturn Class,
    decimal Level, decimal Center, decimal PriorExtreme, decimal DistanceFromLevelAtr, decimal PriorExcursionAtr,
    decimal ChannelStop);

public sealed record ResearchPrizrakDecision(
    ResearchPrizrakRetest Retest, int DecisionIndex, DateTimeOffset KnownUtc, decimal ChannelStop,
    bool DailyPass, bool AsymmetricEntryPass, bool PricePass, bool VolumePass);

public sealed record ResearchPrizrakResult(IReadOnlyList<ResearchPrizrakRetest> Retests,
    IReadOnlyList<ResearchPrizrakDecision> Decisions);

/// <summary>One decision-time observation, not evidence of venue tick validity between observations.</summary>
public readonly record struct ResearchPrizrakDecisionTick(string SourceId, string Symbol,
    DateTimeOffset CloseUtc, DateTimeOffset TickObservedUtc, decimal TickSize);

/// <summary>Isolated 1H/4H experiment; does not place entries, model fills, or alter C45 controls.</summary>
public static partial class ResearchPrizrak
{
    private const int Lookback = 55;
    private const int ConfirmationBars = 3;
    private const int StopChannelBars = 13;

    /// <summary>Setup bars must be available at their modeled close. A later retest supersedes an existing pending retest before same-close confirmation.</summary>
    public static ResearchPrizrakResult Evaluate(IReadOnlyList<ScreenerBar> bars, IReadOnlyList<ScreenerBar> higher,
        decimal tickSize, ResearchPrizrakPolicy policy, IReadOnlyList<ResearchPrizrakBreakout>? externalSeeds = null)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(higher);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tickSize);
        return EvaluateCore(bars, higher, tickSize, null, policy, externalSeeds);
    }

    /// <summary>Opt-in prospective 4H policy. Each pressure update uses only the tick observed
    /// for that bar's actual decision receipt. Never supplies fixed-tick historical evidence.</summary>
    public static ResearchPrizrakResult EvaluateDecisionTicksV1(IReadOnlyList<ScreenerBar> bars,
        IReadOnlyList<ScreenerBar> higher, IReadOnlyList<ResearchPrizrakDecisionTick> ticks, DateTimeOffset asOf,
        ResearchPrizrakPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(higher);
        ArgumentNullException.ThrowIfNull(ticks);
        ArgumentNullException.ThrowIfNull(policy);
        if (ticks.Count != bars.Count || asOf.Offset != TimeSpan.Zero)
            throw new ArgumentException("Require one timestamped tick per bar and a UTC decision cutoff.");

        var modeled = new ScreenerBar[bars.Count];
        var decisions = new (decimal Tick, DateTimeOffset KnownUtc)[bars.Count];
        var step = TimeSpan.FromHours(4);
        for (int i = 0; i < bars.Count; i++)
        {
            ScreenerBar input = bars[i];
            Bar bar = input.Bar;
            var tick = ticks[i];
            DateTimeOffset close = input.CloseTime.Value, known = input.ClosedValueAvailableAt.Value;
            if (close.UtcTicks % step.Ticks != 0 || close - bar.OpenTime.Value != step
                || (i != 0 && (bars[i - 1].CloseTime.Value != bar.OpenTime.Value
                    || input.InstrumentId != bars[0].InstrumentId || input.SourceId != bars[0].SourceId))
                || tick.SourceId != input.SourceId || tick.Symbol != input.InstrumentId.Value
                || tick.CloseUtc.Offset != TimeSpan.Zero || tick.CloseUtc != close || tick.TickSize <= 0
                || tick.TickObservedUtc.Offset != TimeSpan.Zero || tick.TickObservedUtc < close
                || tick.TickObservedUtc > known || known - close >= step || known > asOf)
                throw new ArgumentException("Unmatched, missing or noncausal 4H bar/tick evidence.", nameof(ticks));
            // The close-index engine is valid only when this receipt predates the next close.
            // Keep the unprojected availability for the decision exposed to callers.
            modeled[i] = new(input.SourceId, new(bar.EventId, bar.InstrumentId, bar.CloseTime, bar.OpenTime,
                bar.CloseTime, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume), input.QuoteVolume,
                bar.CloseTime, bar.CloseTime, input.StableSequence);
            decisions[i] = (tick.TickSize, known);
        }
        return EvaluateCore(modeled, higher, 0m, decisions, policy, null);
    }

    private static ResearchPrizrakResult EvaluateCore(IReadOnlyList<ScreenerBar> bars,
        IReadOnlyList<ScreenerBar> higher, decimal fixedTick, (decimal Tick, DateTimeOffset KnownUtc)[]? decisionTicks,
        ResearchPrizrakPolicy policy, IReadOnlyList<ResearchPrizrakBreakout>? externalSeeds, int firstDecision = 0)
    {
        if (policy.EligibleReturns is not (ResearchPrizrakReturn.Level or ResearchPrizrakReturn.Ema or ResearchPrizrakReturn.Both)
            || !Enum.IsDefined(policy.Pressure))
            throw new ArgumentException("Select a named return and pressure arm.", nameof(policy));
        var seeds = new Dictionary<int, ResearchPrizrakBreakout>();
        foreach (ResearchPrizrakBreakout seed in externalSeeds ?? [])
        {
            if ((uint)seed.BarIndex >= (uint)bars.Count
                || seed.KnownUtc != bars[seed.BarIndex].CloseTime.Value
                || !Enum.IsDefined(seed.Side) || seed.Level <= 0m
                || (seed.Side == Direction.Long ? seed.Extreme <= seed.Level : seed.Extreme >= seed.Level)
                || (seed.Side == Direction.Long ? seed.Extreme != bars[seed.BarIndex].Bar.High.Value
                    : seed.Extreme != bars[seed.BarIndex].Bar.Low.Value)
                || !seeds.TryAdd(seed.BarIndex, seed))
                throw new ArgumentException("Seed must identify a unique causal breakout close and its actual extreme.", nameof(externalSeeds));
        }
        if (bars.Count == 0) return new([], []);
        bool fourHour = bars[0].CloseTime.Value - bars[0].Bar.OpenTime.Value == TimeSpan.FromHours(4);
        RequireProvenance(bars, higher, fourHour);
        var frames = PrizrakResearch.CFrames(bars, higher);
        var context = fourHour ? PrizrakResearch.C45FourHourFrames(bars, higher) : PrizrakResearch.C45Frames(bars, higher);
        var pressure = new PressureState(firstDecision);
        ResearchPrizrakBreakout? active = null;
        ResearchPrizrakRetest? pending = null;
        List<ResearchPrizrakRetest> retests = [];
        List<ResearchPrizrakDecision> decisions = [];
        for (int i = firstDecision; i < bars.Count; i++)
        {
            ScreenerBar source = bars[i];
            Bar bar = source.Bar;
            PrizrakCFrame frame = frames[i];
            decimal signedPressure = policy.Pressure == ResearchPrizrakPressure.Disabled ? 0m
                : pressure.Advance(bars, i, frame, decisionTicks?[i].Tick ?? fixedTick, policy.Pressure == ResearchPrizrakPressure.Original);
            ResearchPrizrakBreakout? seed = externalSeeds is null ? NativeSeed(bars, i, frame.Regime) : seeds.GetValueOrDefault(i);
            if (seed?.Side != frame.Regime) seed = null;

            if (active is { } state)
            {
                bool isLong = state.Side == Direction.Long;
                var (low, high) = Channel(bars, i, Lookback);
                bool opposite = isLong ? bar.Low.Value < low : bar.High.Value > high;
                bool structureBreak = policy.InvalidateOnCloseThroughLevel
                    && (isLong ? bar.Close.Value < state.Level : bar.Close.Value > state.Level);
                if (frame.Regime != state.Side || i - state.BarIndex > Lookback || opposite || structureBreak)
                    active = null;
                else if (policy.ReplaceOnNewBreakout && seed is not null)
                    active = seed;
                else
                {
                    var kind = ClassifyReturn(bar, state.Level, frame.Center, state.Side);
                    bool directionalPressure = policy.Pressure == ResearchPrizrakPressure.Disabled
                        || (isLong ? signedPressure > 0m : signedPressure < 0m);
                    if ((kind & policy.EligibleReturns) != ResearchPrizrakReturn.None && directionalPressure
                        && (isLong ? state.Extreme > bar.Close.Value : state.Extreme < bar.Close.Value)
                        && frame.Atr is > 0m && i >= StopChannelBars)
                    {
                        var retest = new ResearchPrizrakRetest(state.BarIndex, i, state.Side, kind, state.Level,
                            frame.Center, state.Extreme, Math.Abs(bar.Close.Value - state.Level) / frame.Atr.Value,
                            Math.Abs(state.Extreme - state.Level) / frame.Atr.Value, Stop(bars, i, state.Side));
                        retests.Add(retest);
                        pending = retest;
                        active = null;
                    }
                    else
                    {
                        active = state with
                        {
                            Extreme = isLong ? Math.Max(state.Extreme, bar.High.Value)
                            : Math.Min(state.Extreme, bar.Low.Value)
                        };
                    }
                }
            }
            else
            {
                active = seed;
            }

            if (pending is not { } p) continue;
            bool sameBar = p.RetestIndex == i;
            bool waitForNextClose = policy.RequirePriceConfirmation || policy.RequireVolumeConfirmation;
            if (sameBar && waitForNextClose) continue;
            bool longSide = p.Side == Direction.Long;
            if (frame.Regime != p.Side || i - p.RetestIndex > ConfirmationBars
                || (!sameBar && (longSide ? bar.Low.Value <= p.ChannelStop : bar.High.Value >= p.ChannelStop)))
            {
                pending = null;
                continue;
            }
            Bar retestBar = bars[p.RetestIndex].Bar;
            bool price = !sameBar && (longSide ? bar.Close.Value > retestBar.High.Value : bar.Close.Value < retestBar.Low.Value);
            bool volume = context[i].HighVolume;
            if ((policy.RequirePriceConfirmation && !price) || (policy.RequireVolumeConfirmation && !volume)) continue;
            pending = null; // First qualifying close owns the decision, even if the independent entry gates veto it.
            bool daily = context[i].Daily == p.Side;
            bool asymmetry = longSide ? context[i].LongPass : context[i].ShortPass;
            decimal stop = Stop(bars, i, p.Side);
            if ((policy.ApplyDailyEntryGate && !daily) || (policy.ApplyAsymmetricEntryGate && !asymmetry)
                || (longSide ? stop >= bar.Close.Value : stop <= bar.Close.Value))
                continue;
            decisions.Add(new(p, i, decisionTicks?[i].KnownUtc ?? source.CloseTime.Value, stop, daily, asymmetry, price, volume));
        }
        return new(retests.AsReadOnly(), decisions.AsReadOnly());
    }

    private static void RequireProvenance(IReadOnlyList<ScreenerBar> bars,
        IReadOnlyList<ScreenerBar> higher, bool fourHour)
    {
        string source = bars[0].SourceId;
        if (bars.Any(bar => !string.Equals(bar.SourceId, source, StringComparison.Ordinal)))
            throw new ArgumentException("Mixed source in the setup series.", nameof(bars));
        if (higher.Count == 0 || higher.All(bar => string.Equals(bar.SourceId, source, StringComparison.Ordinal)))
            return;
        if (fourHour && higher.All(static bar => bar.SourceId == "prizrak-daily-from-4h"))
        {
            var derived = PrizrakResearch.DailyFromFourHour(bars)
                .ToDictionary(static bar => bar.CloseTime);
            if (higher.All(bar => derived.TryGetValue(bar.CloseTime, out var expected) && expected == bar))
                return;
        }
        throw new ArgumentException("HTF source must match the setup or be provably derived from it.", nameof(higher));
    }

    public static ResearchPrizrakReturn ClassifyReturn(Bar bar, decimal level, decimal center, Direction side)
    {
        ArgumentNullException.ThrowIfNull(bar);
        if (!Enum.IsDefined(side)) throw new ArgumentOutOfRangeException(nameof(side));
        bool Reclaims(decimal price) => side == Direction.Long
            ? bar.Low.Value <= price && bar.Close.Value >= price && bar.Close.Value > bar.Open.Value
            : bar.High.Value >= price && bar.Close.Value <= price && bar.Close.Value < bar.Open.Value;
        return (Reclaims(level) ? ResearchPrizrakReturn.Level : ResearchPrizrakReturn.None)
            | (Reclaims(center) ? ResearchPrizrakReturn.Ema : ResearchPrizrakReturn.None);
    }

    /// <summary>Pure post-close stop update; the caller must activate it no earlier than the next executable event.
    /// A newly confirmed favorable pivot must be signaled once, not inferred from a carried-forward price.</summary>
    public static decimal NextStop(Direction side, decimal currentStop, decimal bestClose, decimal close,
        PrizrakCFrame frame, ResearchSymbolFilters filters, ResearchPrizrakTrail trail,
        bool exitAsymmetry, int closedBarsSinceEntry, int waitBars, bool favorablePivotConfirmedSinceEntry)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentOutOfRangeException.ThrowIfNegative(closedBarsSinceEntry);
        ArgumentOutOfRangeException.ThrowIfNegative(waitBars);
        if (!Enum.IsDefined(side)) throw new ArgumentOutOfRangeException(nameof(side));
        if (!Enum.IsDefined(trail)) throw new ArgumentOutOfRangeException(nameof(trail));
        if (frame.Atr is not > 0m || trail == ResearchPrizrakTrail.InitialStopOnly
            || (trail == ResearchPrizrakTrail.AfterClosedBars && closedBarsSinceEntry < waitBars)
            || (trail == ResearchPrizrakTrail.AfterNewPivot && !favorablePivotConfirmedSinceEntry))
            return currentStop;
        if (trail != ResearchPrizrakTrail.AfterNewPivot)
            return PrizrakCExecution.Ratchet(side, currentStop, bestClose, close, frame, filters, exitAsymmetry);
        bool longSide = side == Direction.Long;
        decimal? pivot = longSide ? frame.PivotLow : frame.PivotHigh;
        if (!pivot.HasValue || (longSide ? pivot >= close : pivot <= close)) return currentStop;
        decimal candidate = pivot.Value + (longSide ? -0.15m : 0.15m) * frame.Atr.Value;
        candidate = filters.ConservativePrice(side, ResearchFillRole.Stop, candidate);
        return longSide ? Math.Max(currentStop, candidate) : Math.Min(currentStop, candidate);
    }

    private static ResearchPrizrakBreakout? NativeSeed(IReadOnlyList<ScreenerBar> bars, int index, Direction? side)
    {
        if (index < Lookback || !side.HasValue) return null;
        var (low, high) = Channel(bars, index, Lookback);
        ScreenerBar bar = bars[index];
        bool up = bar.Bar.High.Value > high, down = bar.Bar.Low.Value < low;
        if (up == down || (side == Direction.Long) != up) return null;
        return new(index, bar.CloseTime.Value, side.Value, up ? high : low, up ? bar.Bar.High.Value : bar.Bar.Low.Value);
    }

    private static (decimal Low, decimal High) Channel(IReadOnlyList<ScreenerBar> bars, int index, int count)
    {
        decimal low = decimal.MaxValue, high = decimal.MinValue;
        for (int i = Math.Max(0, index - count); i < index; i++)
        {
            low = Math.Min(low, bars[i].Bar.Low.Value);
            high = Math.Max(high, bars[i].Bar.High.Value);
        }
        return (low, high);
    }

    private static decimal Stop(IReadOnlyList<ScreenerBar> bars, int index, Direction side)
    {
        var (low, high) = Channel(bars, index, StopChannelBars);
        return side == Direction.Long ? low : high;
    }

    private sealed class PressureState(int firstDecision)
    {
        private const int Window = 50;
        private readonly decimal[] magnitude = new decimal[Window];
        private decimal volumeSum, buy, sell;

        public decimal Advance(IReadOnlyList<ScreenerBar> bars, int index, PrizrakCFrame frame, decimal tick, bool volumeWeighted)
        {
            Bar bar = bars[index].Bar;
            decimal close = bar.Close.Value;
            if (index == firstDecision)
            {
                // Prior raw volume can seed its rolling sum, but no historical state uses a fabricated tick.
                for (int i = Math.Max(0, index - Window + 1); i < index; i++)
                    volumeSum += bars[i].Bar.Volume.Value;
            }
            volumeSum += bar.Volume.Value;
            if (index > firstDecision && index >= Window)
                volumeSum -= bars[index - Window].Bar.Volume.Value;
            decimal weight = volumeWeighted && index >= Window - 1 && volumeSum > 0m
                ? Math.Clamp(bar.Volume.Value * Window / volumeSum, 0.25m, 2m) : 1m;
            decimal delta = index == 0 ? 0m : close - bars[index - 1].Close.Value;
            decimal signed = (0.40m * delta + 0.35m * (close - bar.Open.Value) + 0.25m * (close - frame.Center))
                * weight / Math.Max(frame.Atr ?? tick, tick);
            magnitude[index % Window] = Math.Abs(signed);
            decimal reference = magnitude.Max();
            decimal q = reference > 0m ? 100m * signed / reference : 0m;
            buy = index == firstDecision ? Math.Max(q, 0m) : buy + (Math.Max(q, 0m) - buy) * 2m / 6m;
            sell = index == firstDecision ? Math.Max(-q, 0m) : sell + (Math.Max(-q, 0m) - sell) * 2m / 6m;
            return buy - sell;
        }
    }
}

