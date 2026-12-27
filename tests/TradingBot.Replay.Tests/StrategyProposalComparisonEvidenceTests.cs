using System.Globalization;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class StrategyProposalComparisonEvidenceTests
{
    private static readonly InstrumentId Instrument = new("BTC-USDT-SWAP");
    private static readonly EconomicExecutionPolicy Market = new(EconomicOrderType.Market, EconomicLiquidity.Taker, null, 1m, TimeSpan.FromTicks(1));
    private static readonly EconomicExecutionPolicy Exit = new(EconomicOrderType.Market, EconomicLiquidity.Taker, null, 1m, TimeSpan.Zero);
    private const string Cash = StrategyProposalComparison.CashArmId;

    [Fact]
    public void UsesCommonDenominatorNotFillCountAndRetainsAnExactCashBenchmark()
    {
        var receipt = Compare([new("late", [new("b", null, "no-setup"), new("a", Request("a", 1), null)]),
            new("early", [new("a", Request("a", 0), null), new("b", null, "no-setup")])],
            [Tick("first", 1, 100m), Tick("next", 2, 101m), Tick("target", 3, 110m)], "early");

        Assert.Equal(2, receipt.CommonOpportunityCount);
        Assert.Equal(7.58m, Arm(receipt, "early").ClosedKnownModeledNetSubtotal);
        Assert.Equal(3.79m, Arm(receipt, "early").ModeledNetPerCommonOpportunity);
        Assert.Equal(-0.501m, Arm(receipt, "late").DeltaPerOpportunityVsBaseline);
        Assert.Equal(-3.79m, Arm(receipt, Cash).DeltaPerOpportunityVsBaseline);
        Assert.Equal(0m, Arm(receipt, Cash).ModeledNetPerCommonOpportunity);
        Assert.All(Arm(receipt, Cash).Decisions, row => Assert.Equal(ProposalEvidenceDisposition.KnownAbstention, row.Disposition));
    }

    [Fact]
    public void UnavailableDecisionIsNotAbstentionAndSuppressesPairedDelta()
    {
        var receipt = Compare([new("missing", [new("a", null, "insufficient-evidence"), new("b", null, "no-setup")])], [], "missing");
        var arm = Arm(receipt, "missing");
        Assert.Null(arm.ModeledNetPerCommonOpportunity);
        Assert.Null(Arm(receipt, Cash).DeltaPerOpportunityVsBaseline);
        Assert.Collection(arm.Decisions,
            row => { Assert.Equal(ProposalEvidenceDisposition.Unavailable, row.Disposition); Assert.Null(row.ModeledNet); },
            row => { Assert.Equal(ProposalEvidenceDisposition.KnownAbstention, row.Disposition); Assert.Equal(0m, row.ModeledNet); });
    }

    [Fact]
    public void KeepsOpenAndUnobservedRequestsOutOfExactMetrics()
    {
        var receipt = Compare([new("submitted", [new("a", Request("a", 0), null), new("b", null, "no-setup")])],
            [Tick("entry", 1, 100m)], Cash);
        var arm = Arm(receipt, "submitted");
        Assert.Null(arm.DeltaPerOpportunityVsBaseline);
        Assert.Equal(ProposalEvidenceDisposition.Open, arm.Decisions[0].Disposition);

        receipt = Compare([new("submitted", [new("a", Request("a", 0), null), new("b", null, "no-setup")])], [], Cash);
        Assert.Equal(ProposalEvidenceDisposition.Unknown, Arm(receipt, "submitted").Decisions[0].Disposition);
        Assert.Null(Arm(receipt, "submitted").ModeledNetPerCommonOpportunity);
    }

    [Fact]
    public void ClosedPositionWithUnknownFundingDoesNotBecomeZeroOrContributeToKnownSubtotal()
    {
        var receipt = Compare([new("submitted", [new("a", Request("a", 0), null), new("b", null, "no-setup")])],
            [Tick("entry", 1, 100m), Tick("target", 2, 110m)], Cash, requireFunding: true);
        var arm = Arm(receipt, "submitted");
        Assert.Equal(ProposalEvidenceDisposition.Closed, arm.Decisions[0].Disposition);
        Assert.Equal("funding-coverage-unknown", arm.Decisions[0].Reason);
        Assert.Null(arm.Decisions[0].ModeledNet);
        Assert.Equal(0m, arm.ClosedKnownModeledNetSubtotal);
        Assert.Null(arm.ModeledNetPerCommonOpportunity);
        Assert.Null(arm.DeltaPerOpportunityVsBaseline);
    }

    [Fact]
    public void RejectsIncompleteCohortAndUndefinedBaseline()
    {
        Assert.Throws<ArgumentException>(() => Compare([new("partial", [new("a", null, "no-setup")])], [], Cash));
        Assert.Throws<ArgumentException>(() => Compare([new("complete", [new("a", null, "no-setup"), new("b", null, "no-setup")])],
            [], "absent"));
    }

    [Fact]
    public void CanonicalDecisionHashIgnoresInputOrderingAndCultureButDetectsAChangedDisposition()
    {
        var first = new ProposalArm("arm", [new("a", Request("a", 0), null), new("b", null, "no-setup")]);
        EconomicReplayObservation[] ticks = [Tick("fill", 1, 100m), Tick("target", 2, 110m)];
        var ordered = Compare([first], ticks, Cash);
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var reversed = Compare([first with { Decisions = first.Decisions.Reverse().ToArray() }], ticks, Cash, reverseCohort: true);
            Assert.Equal(ordered.DecisionSummarySha256, reversed.DecisionSummarySha256);
            Assert.Equal(64, ordered.DecisionSummarySha256.Length);
            var changed = Compare([first with { Decisions = [first.Decisions[0], new("b", null, "missing")] }], ticks, Cash);
            Assert.NotEqual(ordered.DecisionSummarySha256, changed.DecisionSummarySha256);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    private static ProposalComparisonReceipt Compare(IReadOnlyList<ProposalArm> arms, IReadOnlyList<EconomicReplayObservation> observations,
        string baseline, bool reverseCohort = false, bool requireFunding = false)
    {
        ProposalOpportunity[] cohort = [new("a", Instrument, Time(0)), new("b", Instrument, Time(0))];
        if (reverseCohort) Array.Reverse(cohort);
        return StrategyProposalComparisonEvidence.Compare(Policy(requireFunding), cohort, arms, observations, baseline, ["no-setup"],
            TestContext.Current.CancellationToken);
    }

    private static ProposalArmEvidence Arm(ProposalComparisonReceipt receipt, string id) => Assert.Single(receipt.Arms, a => a.Id == id);

    private static UtcTimestamp Time(int minute) => new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minute));

    private static EconomicPositionRequest Request(string id, int minute) => new(id, Instrument, Direction.Long, Time(minute),
        1, new(1m), new(100m), new(95m), new(110m), Market, Exit, Exit, new("fixed", EconomicExitManagement.Fixed));

    private static EconomicTradeObservation Tick(string id, int minute, decimal price) =>
        new(id, Instrument, Time(minute), Time(minute), minute, new(price), new(1m));

    private static EconomicReplayPolicy Policy(bool requireFunding) => new("synthetic", "matched", "1", new(1000m, "USDT"), new(1000m, "USDT"),
        2, new(1000m, "USDT"), new(1000m, "USDT"), new(new(0.1m), new(0.01m), new(0.01m), new(1m, "USDT")),
        new("costs", EconomicSpreadSource.ScenarioAssumption, 1m, 0.5m, 0m, 0.002m),
        new(requireFunding ? EconomicFundingMode.RequireObserved : EconomicFundingMode.AssumeNoPayment), EconomicSameTimestampOrdering.ExitsBeforeEntries);
}
