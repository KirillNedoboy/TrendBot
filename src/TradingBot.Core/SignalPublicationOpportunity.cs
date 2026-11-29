namespace TradingBot.Core;

/// <summary>Publication identity, not a second setup or position lifecycle.</summary>
public sealed record SignalPublicationOpportunity(string Version, string OpportunityId,
    string AnchorLevelId, Direction Direction)
{
    public static SignalPublicationOpportunity Create(SignalQualityDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        SignalQualityDecisionMaterial evidence = decision.Evidence;
        StructuralZone? anchor = evidence.RevisedSetup?.OpportunityAnchor ?? evidence.Plan.InvalidationLevel;
        if (evidence.State != TradePlanState.Ready || evidence.Plan.State != TradePlanState.Ready || anchor is not { Active: true })
            throw new ArgumentException("Only an admitted structural plan has a publication opportunity.", nameof(decision));
        return FromAnchor(evidence.Baseline.Identity.InstrumentId, evidence.Baseline.Identity.Venue,
            evidence.Baseline.Identity.Direction, anchor);
    }

    public static SignalPublicationOpportunity FromAnchor(InstrumentId instrument, string venue,
        Direction direction, StructuralZone anchor)
    {
        ArgumentNullException.ThrowIfNull(instrument);
        ArgumentNullException.ThrowIfNull(anchor);
        ContractGuard.RequireText(venue, nameof(venue));
        ContractGuard.RequireDefined(direction, nameof(direction));
        if (!anchor.Active || anchor.Role != (direction == Direction.Long ? PriceContextLevelRole.Support : PriceContextLevelRole.Resistance))
            throw new ArgumentException("The active invalidation anchor must match direction.", nameof(anchor));
        const string version = "structural-anchor-publication-v1";
        string id = SignalContractHash.Compute(new
        {
            version,
            instrument,
            venue,
            anchor.LevelId,
            anchor.Role,
            anchor.RoleAvailableAt
        });
        return new(version, id, anchor.LevelId, direction);
    }
}
