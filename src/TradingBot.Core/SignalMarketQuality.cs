namespace TradingBot.Core;

public sealed record SignalMarketQualityObservation(string Version, InstrumentId Instrument, string Venue,
    string SourceId, UtcTimestamp ObservedAt, UtcTimestamp AvailableAt, long StableSequence,
    decimal SpreadPercent, decimal AvailableDepthNotional, TimeSpan MaximumAge);
public sealed record SignalMarketQualityResult(TradePlanState State, string Reason);

/// <summary>Publication requires actual fresh spread/depth evidence. This never establishes order-size or account-budget sufficiency.</summary>
public static class SignalMarketQualityEvaluator
{
    public static SignalMarketQualityResult Evaluate(SignalMarketQualityObservation? observation,
        InstrumentId instrument, ResearchVenueRules venue, CausalEventCursor cut, SignalEconomicsPolicy costs)
    {
        ArgumentNullException.ThrowIfNull(instrument);
        ArgumentNullException.ThrowIfNull(venue);
        ArgumentNullException.ThrowIfNull(cut);
        ArgumentNullException.ThrowIfNull(costs);
        if (observation is null) return new(TradePlanState.Unknown, "observed-spread-depth-and-freshness-unavailable");
        if (string.IsNullOrWhiteSpace(observation.Version) || string.IsNullOrWhiteSpace(observation.SourceId)
            || observation.Instrument != instrument || observation.Venue != venue.Venue
            || observation.ObservedAt is null || observation.AvailableAt is null || observation.StableSequence < 0
            || observation.MaximumAge <= TimeSpan.Zero || observation.SpreadPercent < 0m || observation.AvailableDepthNotional <= 0m)
            return new(TradePlanState.Unknown, "invalid-market-quality-observation");
        if (observation.AvailableAt.Value < observation.ObservedAt.Value || observation.AvailableAt.Value > cut.AsOf.Value
            || observation.StableSequence > cut.MaxStableSequence || cut.AsOf.Value - observation.ObservedAt.Value > observation.MaximumAge)
            return new(TradePlanState.Unknown, "market-quality-future-or-stale");
        if (costs.RoundTripSpreadPercent is null) return new(TradePlanState.Unknown, "spread-cost-policy-unknown");
        return observation.SpreadPercent > costs.RoundTripSpreadPercent
            ? new(TradePlanState.Rejected, "observed-spread-exceeds-modeled-round-trip-spread")
            : new(TradePlanState.Ready, "fresh-observed-spread-depth;order-budget-and-size-not-authorized");
    }
}
