using TradingBot.App;
using Xunit;
using static TradingBot.App.SignalOkxSyntheticFrames;

namespace TradingBot.IntegrationTests;

public sealed class SignalOkxSyntheticFramesTests
{
    private static readonly DateTimeOffset Received = DateTimeOffset.FromUnixTimeMilliseconds(1800000000123);
    private const string Trade = """{"arg":{"channel":"trades","instId":"BTC-USDT-SWAP"},"data":[{"tradeId":"7","ts":"1800000000000","px":"50.5","sz":"2","side":"buy"}]}""";
    private const string Mark = """{"arg":{"channel":"mark-price","instId":"BTC-USDT-SWAP"},"data":[{"ts":"1800000000000","markPx":"50"}]}""";
    private const string Liquidation = """{"arg":{"channel":"liquidation-orders","instType":"SWAP"},"data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","details":[{"ts":"1800000000000","side":"sell","bkPx":"49","sz":"3"}]}]}""";

    private static string Book(int prev, int seq, bool empty = false)
    {
        var action = prev == -1 ? "snapshot" : "update";
        var levels = empty ? "[]" : """[["50","3","0","1"]]""";
        var asks = empty ? "[]" : """[["51","3","0","1"]]""";
        return $$$"""{"arg":{"channel":"books","instId":"BTC-USDT-SWAP"},"action":"{{{action}}}","data":[{"ts":"1800000000000","seqId":{{{seq}}},"prevSeqId":{{{prev}}},"bids":{{{levels}}},"asks":{{{asks}}}}]}""";
    }

    [Fact]
    public void PreservesSourceAndUnitsWithoutImplyingCoverage()
    {
        var trace = new SignalOkxSyntheticFrames();
        var trade = Assert.IsType<Observation>(trace.Observe(Trade, Received));
        Assert.Equal(1800000000000L, trade.ExchangeTime.ToUnixTimeMilliseconds());
        Assert.Equal(Received, trade.Received);
        Assert.Equal("synthetic:okx:public:BTC-USDT-SWAP", Observation.Source);
        Assert.Equal(50.5m, trade.PriceUsdtPerBtc);
        Assert.Equal(2m, trade.SizeContracts);
        var mark = Assert.IsType<Observation>(trace.Observe(Mark, Received));
        Assert.Null(mark.SizeContracts);
        Assert.Equal(50m, mark.PriceUsdtPerBtc);
        var liquidation = Assert.IsType<Observation>(trace.Observe(Liquidation, Received));
        Assert.Equal(49m, liquidation.PriceUsdtPerBtc);
        Assert.Equal(3m, liquidation.SizeContracts);
        Assert.False(Counts.CoverageVerified);
        Assert.Equal("Unknown", Counts.Coverage);
    }

    [Fact]
    public void SequenceBreakNeedsFreshSnapshotAndIsNotMeasuredLoss()
    {
        var trace = new SignalOkxSyntheticFrames();
        Assert.NotNull(trace.Observe(Book(-1, 10), Received));
        Assert.Null(trace.Observe(Book(10, 12), Received, sampleOut: true));
        Assert.Null(trace.Observe(Book(12, 12, true), Received));
        Assert.Null(trace.Observe(Book(10, 12), Received));
        Assert.Null(trace.Observe(Book(13, 14), Received));
        Assert.Null(trace.Observe(Book(14, 15), Received));
        Assert.NotNull(trace.Observe(Book(-1, 16), Received));
        var c = trace[Lane.Books];
        Assert.Equal(7, c.Raw);
        Assert.Equal(3, c.Valid);
        Assert.Equal(1, c.SampledOut);
        Assert.Equal(1, c.Heartbeats);
        Assert.Equal(1, c.Duplicates);
        Assert.Equal(2, c.Gaps);
        Assert.Equal(0, c.Lost);
        Assert.False(Counts.CoverageVerified);
    }

    [Fact]
    public void LossIsIndependentOfUnknownAndDedup()
    {
        var trace = new SignalOkxSyntheticFrames();
        trace.Loss(Lane.Trades, 3);
        trace.Loss(Lane.Trades, null);
        Assert.NotNull(trace.Observe(Trade, Received));
        Assert.Null(trace.Observe(Trade, Received));
        Assert.Null(trace.Observe(Trade.Replace("1800000000000", "1800000000", StringComparison.Ordinal), Received));
        Assert.Null(trace.Observe(Trade.Replace("BTC", "ETH", StringComparison.Ordinal), Received));
        Assert.Null(trace.Observe("{", Received));
        var c = trace[Lane.Trades];
        Assert.Equal(4, c.Raw);
        Assert.Equal(1, c.Valid);
        Assert.Equal(1, c.Duplicates);
        Assert.Equal(3, c.Lost);
        Assert.Equal(3, c.Unknown);
        Assert.Equal(1, trace[Lane.Unknown].Unknown);
    }

    [Theory]
    [InlineData("candle1H")]
    [InlineData("open-interest")]
    [InlineData("funding-rate")]
    [InlineData("instruments")]
    public void UnsupportedNeverCountsAsValid(string channel)
    {
        var trace = new SignalOkxSyntheticFrames();
        Assert.Null(trace.Observe(Mark.Replace("mark-price", channel, StringComparison.Ordinal), Received));
        var lane = Assert.Single(Enum.GetValues<Lane>(), l => trace[l].Raw == 1);
        Assert.NotEqual(Lane.Unknown, lane);
        Assert.Equal(1, trace[lane].Unknown);
        Assert.Equal(0, trace[lane].Valid);
        Assert.False(Counts.CoverageVerified);
    }
}
