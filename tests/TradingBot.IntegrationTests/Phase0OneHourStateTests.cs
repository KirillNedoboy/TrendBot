using TradingBot.Core;
using Xunit;
using Status = TradingBot.Core.DecisionEvidenceStatus;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    // Cross independently perturbed inputs, not copies of detector/trading rules.
    // The OI pair rises 100 -> 110. The previous mark is always 100.
    [Theory]
    [InlineData(101, false, 4, TradeSide.Buy, 2, Status.Confirm, Status.Confirm, true)]
    [InlineData(101, false, 4, TradeSide.Sell, 2, Status.Confirm, Status.Neutral, true)]
    [InlineData(101, false, 1, TradeSide.Sell, 2, Status.Confirm, Status.Veto, false)]
    [InlineData(101, false, 4, TradeSide.Buy, 1, Status.Confirm, Status.Unknown, false)]
    [InlineData(100, false, 4, TradeSide.Buy, 2, Status.Neutral, Status.Confirm, true)]
    [InlineData(100, false, 4, TradeSide.Sell, 2, Status.Neutral, Status.Neutral, true)]
    [InlineData(100, false, 1, TradeSide.Sell, 2, Status.Neutral, Status.Veto, false)]
    [InlineData(100, false, 4, TradeSide.Buy, 1, Status.Neutral, Status.Unknown, false)]
    [InlineData(99, false, 4, TradeSide.Buy, 2, Status.Veto, Status.Confirm, false)]
    [InlineData(99, false, 4, TradeSide.Sell, 2, Status.Veto, Status.Neutral, false)]
    [InlineData(99, false, 1, TradeSide.Sell, 2, Status.Veto, Status.Veto, false)]
    [InlineData(99, false, 4, TradeSide.Buy, 1, Status.Veto, Status.Unknown, false)]
    [InlineData(101, true, 4, TradeSide.Buy, 2, Status.Unknown, Status.Confirm, false)]
    [InlineData(101, true, 4, TradeSide.Sell, 2, Status.Unknown, Status.Neutral, false)]
    [InlineData(101, true, 1, TradeSide.Sell, 2, Status.Unknown, Status.Veto, false)]
    [InlineData(101, true, 4, TradeSide.Buy, 1, Status.Unknown, Status.Unknown, false)]
    public void Phase0OneHourCrossedLaneAdmissionRetainsBothReasons(int price, bool changeUnit,
        int bidSize, TradeSide side, int sequenceCut, Status expectedB, Status expectedC, bool allowed)
    {
        var input = new FixtureMultiLaneSource("confirmed").Capture(Direction.Long, new(HistoryStart));
        var current = input.CurrentOpenInterest!;
        var oi = current.OpenInterest;
        var time = current.MarkPrice.EventTime;
        var instrument = input.InstrumentId;
        SignalMarkPriceObservation mark = new("fixture-mark", "session", "mark-current", instrument,
            new Price(price), 0.001m, time, time, time, 0);
        LaneBOpenInterestObservation observed = new(oi.SourceId, oi.Update,
            changeUnit ? "contracts" : oi.Unit, "fixture", time, time, 1);
        var records = input.MicrostructureInput!.Records.ToArray();
        // Book and trade share the very same timestamp. Sequence 1 cannot see sequence 2.
        records[1] = CaptureEnvelope.FromMarketEvent("fixture", 1,
            new BookDelta("book-101", instrument, time,
                [new BookLevel(new Price(99m), new Quantity(bidSize))],
                [new BookLevel(new Price(101m), new Quantity(2m))]), time, time, 1, records[1].Provenance);
        records[2] = CaptureEnvelope.FromMarketEvent("fixture", 2,
            new Trade("trade", instrument, time, new Price(100m), new Quantity(1m), side),
            time, time, 2, records[2].Provenance);
        LaneCFeatureInput history = new(instrument, records, new(input.DecisionAt, sequenceCut), "synthetic-fixture");
        SignalMultiLaneInput crossed = new(instrument, Direction.Long, input.DecisionAt, input.Policy,
            input.PreviousOpenInterest, new(observed, mark), mark, input.TradeCoverageStart, history);
        var result = SignalMultiLaneResearchEvaluator.Evaluate(crossed);
        Assert.Equal(expectedB, result.LaneB);
        Assert.Equal(expectedC, result.LaneC);
        Assert.Equal(allowed, result.IsAllowed);
        string b = expectedB switch
        {
            Status.Confirm => "lane-b-oi-price-aligned",
            Status.Neutral => "lane-b-mark-price-unchanged",
            Status.Veto => "lane-b-oi-price-opposed",
            _ => "lane-b-oi-sequence-incompatible"
        };
        string c = expectedC switch
        {
            Status.Confirm => "lane-c-book-flow-aligned",
            Status.Neutral => "lane-c-book-flow-mixed",
            Status.Veto => "lane-c-book-flow-opposed",
            _ => "lane-c-input-invalid-or-stale"
        };
        Assert.Equal(new[] { b, c }, result.Reasons.ToArray());
    }

    [Theory]
    [InlineData(0, Status.Confirm)]
    [InlineData(1, Status.Unknown)]
    public void Phase0OneHourMarkFreshnessAtLastTickUsesVisibleObservation(int extraTicks, Status expected)
    {
        var source = new FixtureMultiLaneSource("confirmed").Capture(Direction.Long, new(HistoryStart));
        var time = new UtcTimestamp(source.DecisionAt.Value.AddSeconds(-10).AddTicks(-extraTicks));
        SignalMarkPriceObservation latest = new("fixture-mark", "session", "freshness", source.InstrumentId,
            new Price(98m), 0.001m, time, time, time, 3);
        var input = new SignalMultiLaneInput(source.InstrumentId, Direction.Long, source.DecisionAt,
            source.Policy, source.PreviousOpenInterest, source.CurrentOpenInterest, latest,
            source.TradeCoverageStart, source.MicrostructureInput);
        var result = SignalMultiLaneResearchEvaluator.Evaluate(input);
        Assert.Equal(expected, result.LaneB);
        Assert.Equal(Status.Confirm, result.LaneC);
        Assert.Equal(expected == Status.Confirm, result.IsAllowed);
        Assert.Contains(extraTicks == 0 ? "lane-b-oi-price-aligned" : "lane-b-input-stale-or-future", result.Reasons);
    }

    [Fact]
    public void Phase0OneHourIdenticalStableSequenceAtSameCutIsRejectedBeforeAssessment()
    {
        var input = new FixtureMultiLaneSource("confirmed").Capture(Direction.Short, new(HistoryStart));
        var history = input.MicrostructureInput!;
        var duplicate = history.Records.Append(history.Records[2]);
        var error = Assert.Throws<ArgumentException>(() =>
            new LaneCFeatureInput(input.InstrumentId, duplicate, history.Cursor, history.Provenance));
        Assert.Equal("records", error.ParamName);
    }
}
