using System.Text;
using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class OkxDogecoinClosedCandleStreamTests
{
    private static readonly DateTimeOffset CloseUtc = DateTimeOffset.UnixEpoch.AddHours(2);
    private const string Ack = """{"event":"subscribe","arg":{"channel":"candle1H","instId":"DOGE-USDT-SWAP"}}""";
    private const string Frame = """{"arg":{"channel":"candle1H","instId":"DOGE-USDT-SWAP"},"data":[["3600000","2","3","1","2","30","60","120","1"]]}""";

    [Fact]
    public void ExactAckAndFreshClosedFrameAreRequired()
    {
        bool acknowledged = false;
        Assert.False(OkxDogecoinClosedCandleStream.TryProcess(Encoding.UTF8.GetBytes(Frame), CloseUtc, CloseUtc, ref acknowledged, out _));
        Assert.True(OkxDogecoinClosedCandleStream.TryProcess(Encoding.UTF8.GetBytes(Ack), CloseUtc, CloseUtc, ref acknowledged, out var ackBar));
        Assert.Null(ackBar);
        Assert.True(OkxDogecoinClosedCandleStream.TryProcess(Encoding.UTF8.GetBytes(Frame), CloseUtc, CloseUtc, ref acknowledged, out var bar));
        Assert.NotNull(bar);
        Assert.Equal(7199999L, bar.CloseTimeMilliseconds);
        Assert.Equal(60m, bar.Volume);
        Assert.Equal(120m, bar.QuoteAssetVolume);
        Assert.False(OkxDogecoinClosedCandleStream.TryProcess(Encoding.UTF8.GetBytes(Frame), CloseUtc, CloseUtc.AddMilliseconds(-1), ref acknowledged, out _));
        Assert.False(OkxDogecoinClosedCandleStream.TryProcess(Encoding.UTF8.GetBytes(Frame.Replace("DOGE-USDT-SWAP", "BTC-USDT-SWAP", StringComparison.Ordinal)), CloseUtc, CloseUtc, ref acknowledged, out _));
        Assert.True(OkxDogecoinClosedCandleStream.TryProcess(Encoding.UTF8.GetBytes(Frame.Replace("\"120\",\"1\"", "\"120\",\"0\"", StringComparison.Ordinal)), CloseUtc, CloseUtc, ref acknowledged, out var forming));
        Assert.Null(forming);
    }
}
