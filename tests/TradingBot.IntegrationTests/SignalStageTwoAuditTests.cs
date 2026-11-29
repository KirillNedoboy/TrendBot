using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalStageTwoAuditTests
{
    [Fact]
    public void RejectedAndRepeatedGeometryCannotDistortOrderedGeometryOrReturns()
    {
        SignalResearchObservation valid = Row("structural-FlowAtrRecovery-v1", 0, 1m, 2m);
        SignalStageTwoAuditReport report = SignalStageTwoAudit.Analyze([
            valid, valid with { Repeated = true, HoldingOutcomes = new([Outcome("FixedTarget", 1000m)]) },
            valid with { OpportunityId = "wrong-side", GeometryState = TradePlanState.Rejected, TakeProfit = 99m, HoldingOutcomes = new([]) }
        ]);
        SignalGeometryAudit cohort = Assert.Single(report.Geometry, row => row.Scope == "all");
        Assert.Equal(3, report.Observations);
        Assert.Equal(2, report.Unique);
        Assert.Equal(1, cohort.OrderedGeometry);
        Assert.Equal(2m, cohort.MedianStopPercent);
        Assert.Equal(1m, cohort.MedianTargetPercent);
        Assert.Equal(0.5m, cohort.MedianGrossRewardRisk);
        Assert.Equal(1m, cohort.FixedTarget.GrossExpectancyPercent);
        Assert.Equal(1, cohort.FixedTarget.RejectedGeometry);
        Assert.Null(cohort.FixedTarget.NetPnl);
        Assert.False(report.FreshOutOfSampleClaim);
    }

    [Fact]
    public void ExitEffectsUseIdenticalEntriesAndReportMissingPairs()
    {
        SignalResearchObservation paired = Row("baseline-FlowAtrRecovery-v1", 0, -2m, 4m);
        SignalResearchObservation missing = Row("baseline-FlowAtrRecovery-v1", 1, 10m, null);
        SignalStageTwoAuditReport report = SignalStageTwoAudit.Analyze([paired, missing]);
        SignalExitPairAudit comparison = Assert.Single(report.ExitPairs, row => row.Alternative == "ohlc-reference-Trailing21-v1");
        Assert.Equal(2, comparison.Opportunities);
        Assert.Equal(1, comparison.PairedClosed);
        Assert.Equal(1, comparison.Unpaired);
        Assert.Equal(-2m, comparison.ControlMeanPercent);
        Assert.Equal(4m, comparison.AlternativeMeanPercent);
        Assert.Equal(6m, comparison.PairedDifferencePercent);
    }

    [Fact]
    public void MultipleStructuralConfirmationsCannotBecomeAnArbitrarilySelectedEntryPair()
    {
        SignalResearchObservation baseline = Row("baseline-FlowAtrRecovery-v1", 0, 2m, 3m);
        SignalResearchObservation structural = Row("structural-FlowAtrRecovery-v1", 0, -1m, 3m);
        SignalStageTwoAuditReport report = SignalStageTwoAudit.Analyze([baseline, structural,
            structural with { OpportunityId = "other-anchor", ConfirmedAt = new(structural.ConfirmedAt.Value.AddMinutes(15)) }]);
        SignalEntryMatchAudit match = Assert.Single(report.EntryMatches);
        Assert.Equal(1, match.AmbiguousKeys);
        Assert.Equal(0, match.OneToOne);
        Assert.Null(match.CombinedDifferencePercent);
    }

    [Fact]
    public void DonchianStructuralVariantParticipatesInMatchedEntryDiagnostics()
    {
        SignalResearchObservation baseline = Row("baseline-DonchianFlowBreakout-v1", 0, 2m, 3m)
            with
        { Family = SetupType.DonchianFlowBreakout };
        SignalResearchObservation structural = Row("donchian-structural-space-v1", 0, -1m, 3m)
            with
        { Family = SetupType.DonchianFlowBreakout };
        SignalEntryMatchAudit match = Assert.Single(SignalStageTwoAudit.Analyze([baseline, structural]).EntryMatches);
        Assert.Equal(1, match.OneToOne);
        Assert.Equal(1, match.BothClosed);
        Assert.Equal(-3m, match.CombinedDifferencePercent);
    }

    private static SignalResearchObservation Row(string trial, int hour, decimal fixedReturn, decimal? trailingReturn)
    {
        UtcTimestamp detected = new(new DateTimeOffset(2026, 1, 1, hour, 0, 0, TimeSpan.Zero));
        List<ResearchHoldingOutcome> outcomes = [Outcome("FixedTarget", fixedReturn)];
        if (trailingReturn is { } value) outcomes.Add(Outcome("Trailing21", value));
        return new("development", "viewed-oos", "BTCUSDT", "15m", "1h", trial, SetupType.FlowAtrRecovery,
            Direction.Long, trial + hour, false, detected, new(detected.Value.AddMinutes(15)), MarketRegime.Range,
            StructuralDirection.Up, 100m, 98m, 101m, TradePlanState.Ready, new([]), 0.5m, 1m, null, new(outcomes));
    }

    private static ResearchHoldingOutcome Outcome(string exit, decimal value) => new("ohlc-reference-" + exit + "-v1",
        ResearchHoldingState.Closed, null, null, 100m, 98m, value, null, -2m, 4m, 1m, "synthetic-reference");
}
