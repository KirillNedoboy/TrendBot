using System.Text.Json.Serialization;

namespace TradingBot.Core;

/// <summary>Optional causal volatility-exhaustion and whipsaw guard for Donchian-flow breakouts.</summary>
public sealed record DonchianVolatilityGuard
{
    public int AtrPeriodBars { get; }
    public decimal MaxDailyRangeMultiple { get; }
    public decimal MaxWhipsawRangeAtr { get; }
    public decimal MaxWhipsawBodyRatio { get; }

    [JsonConstructor]
    public DonchianVolatilityGuard(int atrPeriodBars, decimal maxDailyRangeMultiple,
        decimal maxWhipsawRangeAtr, decimal maxWhipsawBodyRatio)
    {
        if (atrPeriodBars <= 0
            || maxDailyRangeMultiple <= 0m
            || maxWhipsawRangeAtr <= 0m
            || maxWhipsawBodyRatio <= 0m || maxWhipsawBodyRatio > 1m)
        {
            throw new ArgumentOutOfRangeException(nameof(atrPeriodBars),
                "Donchian volatility-guard parameters must be positive and valid.");
        }
        AtrPeriodBars = atrPeriodBars;
        MaxDailyRangeMultiple = maxDailyRangeMultiple;
        MaxWhipsawRangeAtr = maxWhipsawRangeAtr;
        MaxWhipsawBodyRatio = maxWhipsawBodyRatio;
    }
}

/// <summary>Explicit research settings for the Donchian-flow hypothesis.</summary>
public sealed record DonchianFlowSignalPolicy(
    decimal BodyFloor,
    int? StopChannelBars = null,
    int? TargetChannelBars = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DonchianVolatilityGuard? VolatilityGuard = null)
{
    public const string AlgorithmVersion = "donchian-flow-55-v1";
}

public enum DonchianFlowSignalState
{
    Ready,
    UnknownWarmup,
    UnknownConfiguration,
    UnknownQuality,
    UnknownZeroDenominator,
    UnknownOverflow
}

/// <summary>Passive result for one causal closed-bar cut; it does not represent an order.</summary>
public sealed record DonchianFlowSignalResult(
    DonchianFlowSignalState State,
    Direction? Direction,
    ScreenerBar? SignalBar,
    ScreenerBar? UpperAnchor,
    ScreenerBar? LowerAnchor,
    decimal? Upper55,
    decimal? Lower55,
    decimal? FastWma,
    decimal? SlowWma,
    decimal? VolumeMean,
    decimal? Lower13,
    decimal? Upper13,
    decimal? Lower21,
    decimal? Upper21,
    decimal? Lower89,
    decimal? Upper89,
    decimal? Lower144,
    decimal? Upper144,
    string? UnknownReason);

/// <summary>Closed-bar hypothesis based on the author's public description.</summary>
public static partial class DonchianFlowSignalEvaluator
{
    private const int ChannelBars = 55;
    private const int NormalizationBars = 10;
    private const int SlowBars = 34;
    private const int FastBars = 9;
    private const int VolumeBars = 20;
    private const int RequiredBars = ChannelBars + 1;

    public static ImmutableValueList<SignalIndicatorPoint> TraceIndicators(
        IReadOnlyList<ScreenerBar> bars, CausalEventCursor cursor, DonchianFlowSignalPolicy policy) =>
        TraceCoreIndicators(bars, cursor, policy, DonchianTrendModel.LiquidityFlow, DonchianEntryTrigger.WickBreak);

    public static ImmutableValueList<SignalIndicatorPoint> TraceVariantIndicators(
        IReadOnlyList<ScreenerBar> bars, CausalEventCursor cursor, DonchianResearchPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ContractGuard.RequireDefined(policy.TrendModel, nameof(policy));
        ContractGuard.RequireDefined(policy.Trigger, nameof(policy));
        return TraceCoreIndicators(bars, cursor, new(policy.BodyFloor), policy.TrendModel, policy.Trigger);
    }

    private static ImmutableValueList<SignalIndicatorPoint> TraceCoreIndicators(IReadOnlyList<ScreenerBar> bars,
        CausalEventCursor cursor, DonchianFlowSignalPolicy policy, DonchianTrendModel trend, DonchianEntryTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.BodyFloor <= 0m) return new([]);
        List<SignalIndicatorPoint> trace = [];
        int invalidThrough = -1;
        for (int end = 0; end < bars.Count; end++)
        {
            ScreenerBar bar = bars[end];
            TimeSpan duration = bar.CloseTime.Value - bar.Bar.OpenTime.Value;
            if (!bar.IsEligible(cursor) || bar.InstrumentId != bars[0].InstrumentId
                || duration != TimeSpan.FromMinutes(30) && duration != TimeSpan.FromHours(1)
                || end > 0 && (bars[end - 1].CloseTime.Value != bar.Bar.OpenTime.Value
                    || bars[end - 1].CloseTime.Value - bars[end - 1].Bar.OpenTime.Value != duration))
                invalidThrough = end;
            if (end < ChannelBars || invalidThrough >= end - ChannelBars) continue;
            DonchianFlowSignalResult result;
            try { result = Calculate(bars, end, policy.BodyFloor, cursor, trend, trigger); }
            catch (OverflowException) { continue; }
            UtcTimestamp available = bar.ClosedValueAvailableAt;
            trace.Add(new(trend == DonchianTrendModel.PriceWma ? "Price WMA9" : "Flow WMA9", bar.Bar.EventId, bar.CloseTime, available,
                bar.StableSequence, result.FastWma));
            trace.Add(new(trend == DonchianTrendModel.PriceWma ? "Price WMA34" : "Flow WMA34", bar.Bar.EventId, bar.CloseTime, available,
                bar.StableSequence, result.SlowWma));
        }
        return new(trace);
    }

    public static DonchianFlowSignalResult Evaluate(IReadOnlyList<ScreenerBar> bars,
        CausalEventCursor cursor, DonchianFlowSignalPolicy policy) =>
        EvaluateCore(bars, cursor, policy, DonchianTrendModel.LiquidityFlow, DonchianEntryTrigger.WickBreak);

    private static DonchianFlowSignalResult EvaluateCore(IReadOnlyList<ScreenerBar> bars,
        CausalEventCursor cursor, DonchianFlowSignalPolicy policy, DonchianTrendModel trendModel, DonchianEntryTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.BodyFloor <= 0m || policy.StopChannelBars is not (null or 13 or 21)
            || policy.TargetChannelBars is not (null or 89 or 144))
        {
            return Unknown(DonchianFlowSignalState.UnknownConfiguration, "donchian-policy-invalid");
        }

        int end = bars.Count - 1;
        while (end >= 0 && !bars[end].IsEligible(cursor))
        {
            end--;
        }
        TimeSpan duration = end >= 0
            ? bars[end].Bar.CloseTime.Value - bars[end].Bar.OpenTime.Value : TimeSpan.Zero;
        string historyKind = duration == TimeSpan.FromMinutes(30) ? "30m" : "hourly";
        if (end + 1 < RequiredBars)
        {
            return Unknown(DonchianFlowSignalState.UnknownWarmup, $"{historyKind}-history-incomplete");
        }

        if (duration != TimeSpan.FromMinutes(30) && duration != TimeSpan.FromHours(1))
        {
            return Unknown(DonchianFlowSignalState.UnknownQuality, "donchian-timeframe-invalid");
        }

        int first = end - ChannelBars;
        for (int index = first; index <= end; index++)
        {
            ScreenerBar bar = bars[index];
            if (!bar.IsEligible(cursor)
                || bar.Bar.CloseTime.Value - bar.Bar.OpenTime.Value != duration
                || bar.InstrumentId != bars[end].InstrumentId
                || (index > first && bars[index - 1].Bar.CloseTime.Value != bar.Bar.OpenTime.Value))
            {
                return Unknown(DonchianFlowSignalState.UnknownQuality, $"{historyKind}-history-invalid");
            }
        }

        try
        {
            return Calculate(bars, end, policy.BodyFloor, cursor, trendModel, trigger, policy.VolatilityGuard, duration);
        }
        catch (OverflowException)
        {
            (decimal? lower, decimal? upper) = PriorChannel(bars, end, ChannelBars, cursor);
            return new DonchianFlowSignalResult(DonchianFlowSignalState.UnknownOverflow,
                null, bars[end], null, null, upper, lower, null, null, null,
                null, null, null, null, null, null, null, null, "flow-arithmetic-overflow");
        }
    }

    private static DonchianFlowSignalResult Calculate(IReadOnlyList<ScreenerBar> bars,
        int end, decimal bodyFloor, CausalEventCursor cursor,
        DonchianTrendModel trendModel = DonchianTrendModel.LiquidityFlow,
        DonchianEntryTrigger trigger = DonchianEntryTrigger.WickBreak,
        DonchianVolatilityGuard? volatilityGuard = null,
        TimeSpan duration = default)
    {
        ScreenerBar upper = bars[end - ChannelBars];
        ScreenerBar lower = upper;
        for (int index = end - ChannelBars + 1; index < end; index++)
        {
            if (bars[index].Bar.High.Value > upper.Bar.High.Value)
            {
                upper = bars[index];
            }
            if (bars[index].Bar.Low.Value < lower.Bar.Low.Value)
            {
                lower = bars[index];
            }
        }

        decimal fast, slow;
        if (trendModel == DonchianTrendModel.PriceWma)
        {
            decimal fastNumerator = 0m, slowNumerator = 0m;
            for (int weight = 1; weight <= SlowBars; weight++)
            {
                decimal price = bars[end - SlowBars + weight].Close.Value;
                slowNumerator = checked(slowNumerator + checked(price * weight));
                if (weight > SlowBars - FastBars)
                    fastNumerator = checked(fastNumerator + checked(price * (weight - (SlowBars - FastBars))));
            }
            fast = fastNumerator / (FastBars * (FastBars + 1) / 2);
            slow = slowNumerator / (SlowBars * (SlowBars + 1) / 2);
        }
        else
        {
            Span<decimal> flows = stackalloc decimal[SlowBars + NormalizationBars - 1];
            int start = end - flows.Length + 1;
            decimal rolling = 0m;
            decimal slowNumerator = 0m;
            decimal fastNumerator = 0m;
            for (int index = 0; index < flows.Length; index++)
            {
                ScreenerBar bar = bars[start + index];
                decimal body = Math.Abs(checked(bar.Bar.Close.Value - bar.Bar.Open.Value));
                decimal flow = checked(bar.Bar.Volume.Value / Math.Max(body, bodyFloor));
                flows[index] = flow;
                rolling = checked(rolling + flow);
                if (index >= NormalizationBars)
                    rolling = checked(rolling - flows[index - NormalizationBars]);
                if (index < NormalizationBars - 1) continue;
                decimal meanFlow = rolling / NormalizationBars;
                if (meanFlow == 0m)
                {
                    return new DonchianFlowSignalResult(DonchianFlowSignalState.UnknownZeroDenominator,
                        null, bars[end], upper, lower, upper.Bar.High.Value, lower.Bar.Low.Value,
                        null, null, null, null, null, null, null, null, null, null, null,
                        "flow-average-zero");
                }
                int slowWeight = index - NormalizationBars + 2;
                decimal normalized = checked((flow / meanFlow) * bar.Bar.Close.Value);
                slowNumerator = checked(slowNumerator + checked(normalized * slowWeight));
                if (slowWeight > SlowBars - FastBars)
                    fastNumerator = checked(fastNumerator + checked(normalized * (slowWeight - (SlowBars - FastBars))));
            }
            fast = fastNumerator / (FastBars * (FastBars + 1) / 2);
            slow = slowNumerator / (SlowBars * (SlowBars + 1) / 2);
        }
        decimal volumeSum = 0m;
        for (int index = end - VolumeBars + 1; index <= end; index++)
        {
            volumeSum = checked(volumeSum + bars[index].Bar.Volume.Value);
        }
        decimal volumeMean = volumeSum / VolumeBars;
        ScreenerBar signal = bars[end];
        bool confirmedVolume = signal.Bar.Volume.Value > checked(1.5m * volumeMean);
        bool brokeUpper = (trigger == DonchianEntryTrigger.ClosedBreak ? signal.Close.Value : signal.Bar.High.Value) > upper.Bar.High.Value;
        bool brokeLower = (trigger == DonchianEntryTrigger.ClosedBreak ? signal.Close.Value : signal.Bar.Low.Value) < lower.Bar.Low.Value;
        Direction? direction = brokeUpper && brokeLower ? null
            : confirmedVolume && fast > slow && brokeUpper ? Direction.Long
            : confirmedVolume && fast < slow && brokeLower ? Direction.Short : null;
        string? suppressionReason = brokeUpper && brokeLower ? "simultaneous-opposite-breakouts" : null;
        if (direction is { } candidateDirection && volatilityGuard is not null)
        {
            if (!TryCalculatePreBarAtr(bars, end, volatilityGuard.AtrPeriodBars, out decimal priorAtr) || priorAtr <= 0m)
            {
                return Unknown(DonchianFlowSignalState.UnknownWarmup, "donchian-volatility-guard-atr-unavailable");
            }
            decimal prevClose = bars[end - 1].Close.Value;
            decimal barRange = checked(signal.Bar.High.Value - signal.Bar.Low.Value);
            decimal trueRange = Math.Max(barRange,
                Math.Max(Math.Abs(checked(signal.Bar.High.Value - prevClose)),
                    Math.Abs(checked(signal.Bar.Low.Value - prevClose))));
            decimal bodyRatio = barRange > 0m
                ? Math.Abs(checked(signal.Close.Value - signal.Bar.Open.Value)) / barRange
                : 0m;
            if (barRange > 0m
                && trueRange >= checked(volatilityGuard.MaxWhipsawRangeAtr * priorAtr)
                && bodyRatio <= volatilityGuard.MaxWhipsawBodyRatio)
            {
                direction = null;
                suppressionReason = "donchian-whipsaw-candle";
            }
            else
            {
                DateTime utcDay = signal.Bar.OpenTime.Value.UtcDateTime.Date;
                decimal dayOpen = signal.Bar.Open.Value;
                for (int idx = end; idx >= 0 && bars[idx].Bar.OpenTime.Value.UtcDateTime.Date == utcDay; idx--)
                {
                    dayOpen = bars[idx].Bar.Open.Value;
                }
                decimal scale = duration == TimeSpan.FromMinutes(30) ? 6.928203m : 4.898979m;
                decimal dailyRangeProxy = checked(priorAtr * scale);
                decimal excursion = candidateDirection == Direction.Long
                    ? checked(signal.Close.Value - dayOpen)
                    : checked(dayOpen - signal.Close.Value);
                if (excursion > checked(volatilityGuard.MaxDailyRangeMultiple * dailyRangeProxy))
                {
                    direction = null;
                    suppressionReason = "donchian-daily-atr-exhausted";
                }
            }
        }
        (decimal? lower13, decimal? upper13) = PriorChannel(bars, end, 13, cursor);
        (decimal? lower21, decimal? upper21) = PriorChannel(bars, end, 21, cursor);
        (decimal? lower89, decimal? upper89) = PriorChannel(bars, end, 89, cursor);
        (decimal? lower144, decimal? upper144) = PriorChannel(bars, end, 144, cursor);
        return new DonchianFlowSignalResult(DonchianFlowSignalState.Ready, direction,
            signal, upper, lower, upper.Bar.High.Value, lower.Bar.Low.Value,
            fast, slow, volumeMean, lower13, upper13, lower21, upper21,
            lower89, upper89, lower144, upper144, suppressionReason);
    }

    private static bool TryCalculatePreBarAtr(IReadOnlyList<ScreenerBar> bars, int end, int period, out decimal atr)
    {
        atr = 0m;
        if (period <= 0 || end < period)
        {
            return false;
        }
        int start = Math.Max(0, end - ChannelBars);
        if (end - start < period)
        {
            return false;
        }
        decimal sum = 0m;
        int count = 0;
        decimal value = 0m;
        for (int index = start; index < end; index++)
        {
            ScreenerBar bar = bars[index];
            decimal previous = index == start ? bar.Close.Value : bars[index - 1].Close.Value;
            decimal tr = Math.Max(checked(bar.Bar.High.Value - bar.Bar.Low.Value),
                Math.Max(Math.Abs(checked(bar.Bar.High.Value - previous)),
                    Math.Abs(checked(bar.Bar.Low.Value - previous))));
            if (count < period)
            {
                sum = checked(sum + tr);
                count++;
                if (count == period)
                {
                    value = sum / period;
                }
            }
            else
            {
                value = checked(value + ((tr - value) / period));
            }
        }
        if (count < period)
        {
            return false;
        }
        atr = value;
        return true;
    }


    private static DonchianFlowSignalResult Unknown(DonchianFlowSignalState state, string reason) =>
        new(state, null, null, null, null, null, null, null, null, null,
            null, null, null, null, null, null, null, null, reason);
}
