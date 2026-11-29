namespace TradingBot.Core;

public enum TradePlanState { Ready, Rejected, Unknown }
public enum FundingCostApplicability { Unknown, NotApplicable, Applicable }

/// <summary>All percentages are unleveraged price-equivalent costs normalized to entry.</summary>
public sealed record SignalEconomicsPolicy(string Version, bool ResearchApproved,
    decimal? MinimumNetPotentialPercent, decimal? MinimumNetRiskReward,
    decimal? MaximumRiskDistancePercent, decimal? EntryFeePercent, decimal? ExitFeePercent,
    decimal? RoundTripSpreadPercent, decimal? EntrySlippagePercent,
    decimal? TargetExitSlippagePercent, decimal? StopExitSlippagePercent,
    FundingCostApplicability FundingApplicability, decimal? TargetFundingCostPercent,
    decimal? StopFundingCostPercent);

public sealed record ResearchVenueRules(string Venue, decimal? TickSize);

public sealed record TradePlanEconomics(decimal RiskDistancePercent, decimal GrossPotentialPercent,
    decimal TargetRoundTripCostsPercent, decimal StopRoundTripCostsPercent,
    decimal NetPotentialPercent, decimal NetRiskReward, decimal NearestObstacleDistancePercent,
    string ReturnBasis);

public sealed record StructuralTradePlan(string FormulaVersion, TradePlanState State,
    Direction Direction, decimal Entry, decimal? StopLoss, decimal? TakeProfit,
    StructuralZone? InvalidationLevel, StructuralZone? TargetLevel,
    SignalEconomicsPolicy Policy, ResearchVenueRules VenueRules,
    TradePlanEconomics? Economics, ImmutableValueList<string> Reasons)
{
    // Research evidence never carries an order, account budget or execution approval.
    public bool AutomaticExecutionAllowed { get; }
}

public static partial class StructuralTradePlanEvaluator
{
    public const string FormulaVersion = "structural-trade-plan-v1";
    public const string ReturnBasis = "unleveraged-price-equivalent-percent-of-entry";

    public static StructuralTradePlan Evaluate(Direction direction, decimal entry,
        MarketStructureEvidence local, MarketStructureEvidence higher,
        SignalEconomicsPolicy policy, ResearchVenueRules venue, StructuralZone? requiredInvalidation = null,
        ImmutableValueList<StructuralZone>? additionalObstacles = null)
    {
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(higher);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(venue);
        ContractGuard.RequireDefined(direction, nameof(direction));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entry);
        decimal? stop = null, target = null;
        StructuralZone? invalidation = null, obstacle = null;
        TradePlanEconomics? economics = null;
        if (local.Timeline.InstrumentId != higher.Timeline.InstrumentId
            || PublicSignalTimeframes.ContextForSetup(local.Timeline.Timeframe) != higher.Timeline.Timeframe
            || local.Timeline.Cursor != higher.Timeline.Cursor)
            return Result(TradePlanState.Unknown, "structure-partition-or-cut-mismatch");
        if (local.Timeline.State != PriceContextFeatureState.Ready
            || higher.Timeline.State != PriceContextFeatureState.Ready)
            return Result(TradePlanState.Unknown, "structure-quality-unavailable");
        if (venue.TickSize is not > 0m || string.IsNullOrWhiteSpace(venue.Venue))
            return Result(TradePlanState.Unknown, "venue-rules-unavailable");
        invalidation = SelectInvalidation(direction, local, requiredInvalidation);
        if (invalidation is null) return Result(TradePlanState.Unknown, "local-invalidation-unavailable");
        try
        {
            decimal tick = venue.TickSize.Value;
            if (entry % tick != 0m)
                return Result(TradePlanState.Rejected, "entry-reference-not-aligned-to-venue-tick");
            stop = direction == Direction.Long
                ? decimal.Floor(invalidation.Lower / tick) * tick
                : decimal.Ceiling(invalidation.Upper / tick) * tick;
            if (stop <= 0m || Signed(entry - stop.Value) <= 0m)
                return Result(TradePlanState.Rejected, "structural-stop-wrong-side");
            obstacle = SelectObstacle(direction, entry, local, higher, additionalObstacles, out bool wrongSideTargetObserved);
            if (obstacle is null) return wrongSideTargetObserved
                ? Result(TradePlanState.Rejected, "structural-target-wrong-side")
                : Result(TradePlanState.Unknown, "structural-target-unavailable");
            decimal boundary = direction == Direction.Long ? obstacle.Lower : obstacle.Upper;
            target = direction == Direction.Long
                ? decimal.Floor(boundary / tick) * tick : decimal.Ceiling(boundary / tick) * tick;
            if (target <= 0m || Signed(target.Value - entry) <= 0m)
                return Result(TradePlanState.Rejected, "structural-target-wrong-side-or-touching");
            if (!CostsKnown(policy)) return Result(TradePlanState.Unknown, "cost-or-funding-policy-unknown");
            decimal risk = Signed(entry - stop.Value) / entry * 100m;
            decimal gross = Signed(target.Value - entry) / entry * 100m;
            decimal targetFunding = policy.FundingApplicability == FundingCostApplicability.NotApplicable
                ? 0m : policy.TargetFundingCostPercent!.Value;
            decimal stopFunding = policy.FundingApplicability == FundingCostApplicability.NotApplicable
                ? 0m : policy.StopFundingCostPercent!.Value;
            decimal common = policy.EntryFeePercent!.Value + policy.RoundTripSpreadPercent!.Value
                + policy.EntrySlippagePercent!.Value;
            decimal targetCosts = common + policy.ExitFeePercent!.Value * target.Value / entry
                + policy.TargetExitSlippagePercent!.Value + targetFunding;
            decimal stopCosts = common + policy.ExitFeePercent!.Value * stop.Value / entry
                + policy.StopExitSlippagePercent!.Value + stopFunding;
            decimal net = gross - targetCosts;
            economics = new(risk, gross, targetCosts, stopCosts, net, net / (risk + stopCosts),
                Signed(boundary - entry) / entry * 100m, ReturnBasis);
            if (net <= 0m) return Result(TradePlanState.Rejected, "target-does-not-cover-costs");
            if (string.IsNullOrWhiteSpace(policy.Version) || !policy.ResearchApproved
                || policy.MinimumNetPotentialPercent is not > 0m
                || policy.MinimumNetRiskReward is not > 0m
                || policy.MaximumRiskDistancePercent is not > 0m)
                return Result(TradePlanState.Unknown, "economic-admission-policy-unapproved");
            if (risk > policy.MaximumRiskDistancePercent)
                return Result(TradePlanState.Rejected, "structural-stop-exceeds-risk-policy");
            if (net < policy.MinimumNetPotentialPercent || economics.NetRiskReward < policy.MinimumNetRiskReward)
                return Result(TradePlanState.Rejected, "nearest-structural-target-too-close");
            return Result(TradePlanState.Ready);
        }
        catch (OverflowException)
        {
            return Result(TradePlanState.Unknown, "trade-plan-decimal-overflow");
        }

        decimal Signed(decimal value) => direction == Direction.Long ? value : -value;
        StructuralTradePlan Result(TradePlanState state, params string[] reasons) =>
            new(FormulaVersion, state, direction, entry, stop, target, invalidation, obstacle,
                policy, venue, economics, new(reasons));
    }

    internal static bool IsZoneEligible(StructuralZone zone, CausalEventCursor cursor) =>
        zone.AvailableAt.Value <= cursor.AsOf.Value && zone.AvailableSequence <= cursor.MaxStableSequence
        && zone.RoleAvailableAt.Value <= cursor.AsOf.Value && zone.RoleAvailableSequence <= cursor.MaxStableSequence;

    private static bool CostsKnown(SignalEconomicsPolicy policy) =>
        policy.EntryFeePercent is >= 0m && policy.ExitFeePercent is >= 0m
        && policy.RoundTripSpreadPercent is >= 0m && policy.EntrySlippagePercent is >= 0m
        && policy.TargetExitSlippagePercent is >= 0m && policy.StopExitSlippagePercent is >= 0m
        && (policy.FundingApplicability == FundingCostApplicability.NotApplicable
            && policy.TargetFundingCostPercent is null or 0m && policy.StopFundingCostPercent is null or 0m
            || policy.FundingApplicability == FundingCostApplicability.Applicable
            && policy.TargetFundingCostPercent is >= 0m && policy.StopFundingCostPercent is >= 0m);
}
