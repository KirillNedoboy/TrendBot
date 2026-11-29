namespace TradingBot.Core;

/// <summary>Isolated research profile; no live or Demo admission is inherited from its baseline.</summary>
public static class RevisedSignalRecordFactory
{
    private const string ProfileVersion = "independent-structural-shadow-v1";

    public static SignalScenarioAnchor CreateAnchor(RevisedSetupCandidate candidate, MarketStructureEvidence local)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(local);
        StructuralZone zone = candidate.OpportunityAnchor;
        string id = "structure:" + SignalPublicationOpportunity.FromAnchor(local.Timeline.InstrumentId,
            "BINANCE_USDM", candidate.Direction, zone).OpportunityId;
        return SignalScenarioAnchor.Create(local.Timeline.InstrumentId, "BINANCE_USDM", local.Timeline.Timeframe,
            candidate.Direction, candidate.Family, ProfileVersion, candidate.AlgorithmVersion, id,
            zone.RoleAvailableAt, zone.RoleAvailableSequence);
    }

    public static (SignalRecord Signal, SignalEvidenceRecord Evidence, SignalScenarioAnchor Anchor) Create(
        RevisedSetupCandidate candidate, MarketStructureEvidence local, MarketStructureEvidence higher, string profileHash)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(higher);
        string profile = ProfileVersion;
        StructuralZone zone = candidate.OpportunityAnchor;
        SignalScenarioAnchor anchor = CreateAnchor(candidate, local);
        string anchorId = anchor.Identity.SetupEventId;
        List<SignalInputReference> references = [];
        Add(local, SignalInputRole.Setup);
        Add(higher, SignalInputRole.HigherTimeframe);
        references.Add(new("derived-core-structure", local.FormulaVersion, anchorId, SignalContractHash.Compute(zone),
            SignalInputRole.Setup, local.Timeline.Timeframe, zone.RoleAvailableAt, zone.RoleAvailableAt, zone.RoleAvailableSequence));
        SignalProvenance provenance = candidate.Family == SetupType.DonchianFlowBreakout
            ? SignalProvenance.CreateWithHtfDonchian(profile, profileHash, local.Timeline.Cursor, higher.Timeline.Cursor, references)
            : SignalProvenance.Create(profile, profileHash, local.Timeline.Cursor, higher.Timeline.Cursor, references);
        SignalEvidenceRecord evidence = SignalEvidenceRecord.Create(anchor.Identity, provenance, SignalEvidenceState.Complete, []);
        ScreenerBar bar = candidate.SignalBar;
        SignalRecord signal = SignalRecord.Create(anchor.Identity, evidence, SignalAssessmentState.ConfirmedOnClosedBar,
            new(bar.Bar.OpenTime, bar.CloseTime), local.Timeline.Cursor.AsOf,
            new(bar.SourceId, "retrospective-closed-bar-v1", bar.Bar.EventId, bar.EventTime, bar.Close));
        return (signal, evidence, anchor);

        void Add(MarketStructureEvidence source, SignalInputRole role)
        {
            foreach (PriceContextStructureFrame point in source.Timeline.Frames)
            {
                ScreenerBar item = point.Bar;
                references.Add(new(item.SourceId, "retrospective-closed-bar-v1", item.Bar.EventId, SignalContractHash.Compute(item),
                    role, source.Timeline.Timeframe, item.EventTime, item.ClosedValueAvailableAt, item.StableSequence));
            }
        }
    }
}
