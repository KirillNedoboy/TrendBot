namespace TradingBot.Core;

public enum DonchianTrendModel { LiquidityFlow, PriceWma }
public enum DonchianEntryTrigger { WickBreak, ClosedBreak, Retest }
public sealed record DonchianResearchPolicy(string Version, DonchianTrendModel TrendModel,
    DonchianEntryTrigger Trigger, decimal BodyFloor, int StopChannelBars);

public static partial class DonchianFlowSignalEvaluator
{
    public static DonchianFlowSignalResult EvaluateVariant(IReadOnlyList<ScreenerBar> bars,
        CausalEventCursor cursor, DonchianResearchPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ContractGuard.RequireText(policy.Version, nameof(policy));
        ContractGuard.RequireDefined(policy.TrendModel, nameof(policy));
        ContractGuard.RequireDefined(policy.Trigger, nameof(policy));
        if (policy.StopChannelBars is not (13 or 21 or 34))
            throw new ArgumentException("Research stop channel must be explicit 13, 21 or 34.", nameof(policy));
        return EvaluateCore(bars, cursor, new(policy.BodyFloor), policy.TrendModel, policy.Trigger);
    }

    /// <summary>Only the preceding closed prefix participates; endExclusive may equal Count.</summary>
    public static (decimal? Lower, decimal? Upper) PriorChannel(IReadOnlyList<ScreenerBar> bars,
        int endExclusive, int period, CausalEventCursor cursor)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentOutOfRangeException.ThrowIfNegative(endExclusive);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(endExclusive, bars.Count);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(period);
        if (endExclusive < period) return (null, null);
        decimal low = decimal.MaxValue, high = decimal.MinValue;
        ScreenerBar reference = bars[endExclusive - 1];
        TimeSpan duration = reference.CloseTime.Value - reference.Bar.OpenTime.Value;
        for (int index = endExclusive - period; index < endExclusive; index++)
        {
            ScreenerBar bar = bars[index];
            if (!bar.IsEligible(cursor) || bar.InstrumentId != reference.InstrumentId
                || bar.CloseTime.Value - bar.Bar.OpenTime.Value != duration
                || (index + 1 < bars.Count && bar.CloseTime.Value != bars[index + 1].Bar.OpenTime.Value))
                return (null, null);
            low = Math.Min(low, bar.Bar.Low.Value);
            high = Math.Max(high, bar.Bar.High.Value);
        }
        return (low, high);
    }
}
