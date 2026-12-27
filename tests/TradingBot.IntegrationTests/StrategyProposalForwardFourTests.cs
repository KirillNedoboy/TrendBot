using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalForwardFourTests
{
    private static readonly DateTimeOffset First = new(2026, 12, 18, 8, 0, 0, TimeSpan.Zero);

    private static StrategyProposalSignalScanner.ForwardFourRow Row(DateTimeOffset close, int delay = 22) =>
        new(close, close.AddSeconds(delay), close, 0.01m, 100m, 102m, 97m, 101m, 123m, 12_300m);

    [Fact]
    public void ValidForwardAppendsAreBoundedAndGapStartsNewWarmup()
    {
        List<StrategyProposalSignalScanner.ForwardFourRow> rows = [];
        for (int i = 0; i < 194; i++)
            Assert.True(StrategyProposalSignalScanner.AppendForwardFour(rows, Row(First.AddHours(i * 4))));
        Assert.Equal(192, rows.Count);
        Assert.False(StrategyProposalSignalScanner.AppendForwardFour(rows, rows[^1]));
        DateTimeOffset gap = rows[^1].Close.AddHours(8);
        Assert.True(StrategyProposalSignalScanner.AppendForwardFour(rows, Row(gap)));
        Assert.Equal(gap, Assert.Single(rows).Close);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(300)]
    [InlineData(14401)]
    public void RefusesPrematureLateAndBackfilledObservation(int delay)
    {
        List<StrategyProposalSignalScanner.ForwardFourRow> rows = [];
        Assert.Throws<InvalidDataException>(() => StrategyProposalSignalScanner.AppendForwardFour(rows, Row(First, delay)));
        Assert.Empty(rows);
    }
    [Theory]
    [InlineData("{\"version\":1,\"source\":\"okx-public-rest-4H\",\"instrument\":\"ETH-USDT-SWAP\",\"rows\":[]}")]
    [InlineData("{\"version\":2,\"source\":\"okx-public-rest-4H\",\"instrument\":\"BTC-USDT-SWAP\",\"rows\":[]}")]
    [InlineData("{\"version\":1,\"source\":\"foreign-venue\",\"instrument\":\"BTC-USDT-SWAP\",\"rows\":[]}")]
    public void RefusesSwappedVersionOrVenueStore(string input)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(input);
        Assert.Throws<InvalidDataException>(() =>
            StrategyProposalSignalScanner.ForwardFourFeed.DecodeForwardFour("BTCUSDT", bytes));
    }

    [Fact]
    public void RefusesNonUtcGridAndMetadataFromFuture()
    {
        List<StrategyProposalSignalScanner.ForwardFourRow> rows = [];
        Assert.Throws<InvalidDataException>(() =>
            StrategyProposalSignalScanner.AppendForwardFour(rows, Row(First.AddHours(1))));
        Assert.Throws<InvalidDataException>(() =>
            StrategyProposalSignalScanner.AppendForwardFour(rows, Row(First) with { TickObserved = First.AddMinutes(2) }));
        Assert.Empty(rows);
    }
}
