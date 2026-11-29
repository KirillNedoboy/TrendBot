namespace TradingBot.Core;

public sealed record SignalIndicatorPoint(string Name, string SourceEventId,
    UtcTimestamp ClosedAt, UtcTimestamp AvailableAt, long StableSequence, decimal? Value);

public static partial class SignalResearchStrategyEvaluator
{
    public static ImmutableValueList<SignalIndicatorPoint> TraceIndicators(
        PriceContextFeatureResult context, SignalResearchStrategyPolicy policy, SetupType family,
        out SignalResearchStrategyCandidate? candidate)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(policy);
        candidate = null;
        if (family is not (SetupType.FlowAtrRecovery or SetupType.FlowStochasticRecovery or SetupType.FlowRsiRecovery))
            return new([]);
        ScreenerBar[] bars = context.Input.SetupBars.Where(bar => bar.IsEligible(context.Cursor)).ToArray();
        for (int index = 1; index < bars.Length; index++)
            if (bars[index - 1].CloseTime.Value != bars[index].Bar.OpenTime.Value) return new([]);
        List<SignalIndicatorPoint> trace = [];
        List<SignalResearchStrategyCandidate> candidates = [];
        try
        {
            EvaluateWavesAndCompression(bars, context.Configuration, policy,
                family == SetupType.FlowStochasticRecovery, family == SetupType.FlowRsiRecovery,
                family == SetupType.FlowAtrRecovery, false, candidates, [], trace);
        }
        catch (OverflowException)
        {
            return new([]);
        }
        if (candidates.Count == 1) candidate = candidates[0];
        return new(trace);
    }
}
