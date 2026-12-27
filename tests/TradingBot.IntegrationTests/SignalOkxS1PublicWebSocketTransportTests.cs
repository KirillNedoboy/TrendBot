using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalOkxS1PublicWebSocketTransportTests
{
    [Fact]
    public void TransportFailuresMapToSanitizedIoErrorsWithoutConvertingCancellation()
    {
        Assert.True(SignalOkxS1PublicWebSocketTransport.IsTransportFailure(new System.Net.WebSockets.WebSocketException()));
        Assert.True(SignalOkxS1PublicWebSocketTransport.IsTransportFailure(new HttpRequestException("private response")));
        Assert.True(SignalOkxS1PublicWebSocketTransport.IsTransportFailure(new System.Security.Authentication.AuthenticationException()));
        Assert.False(SignalOkxS1PublicWebSocketTransport.IsTransportFailure(new OperationCanceledException()));
        var token = TestContext.Current.CancellationToken;
        var error = SignalOkxS1PublicWebSocketTransport.MapTransportFailure("connect", token);
        Assert.Equal("S1 WebSocket connect failed.", error.Message);
        Assert.Null(error.InnerException);
        Assert.Throws<OperationCanceledException>(() =>
            SignalOkxS1PublicWebSocketTransport.MapTransportFailure("receive", new CancellationToken(true)));
    }

    [Fact]
    public void EndpointIsExactAndSecure()
    {
        Assert.Equal("wss://ws.okx.com:8443/ws/v5/business", SignalOkxS1PublicWebSocketTransport.Endpoint.AbsoluteUri);
        Assert.Empty(SignalOkxS1PublicWebSocketTransport.Endpoint.Query);
    }

    [Fact]
    public async Task CancelledConnectionReturnsWithoutOpeningNetworkAndDisposeIsIdempotent()
    {
        var adapter = new SignalOkxS1PublicWebSocketTransport();
        await Assert.ThrowsAsync<OperationCanceledException>(() => adapter.ConnectAsync(new CancellationToken(true)).AsTask());
        await adapter.DisposeAsync();
        await adapter.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => adapter.ConnectAsync(
            TestContext.Current.CancellationToken).AsTask());
    }

    [Theory]
    [InlineData("ETH-USDT-SWAP", "candle1H")]
    [InlineData("BTC-USDT-SWAP", "candle4H")]
    [InlineData("BTC-USDT-SWAP", "trades")]
    public async Task RejectsForeignSubscriptionBeforeConnection(string instrument, string channel)
    {
        await using var adapter = new SignalOkxS1PublicWebSocketTransport();
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.SubscribeAsync(instrument, channel, token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.SubscribeAsync(
            SignalOkxS1PublicWebSocketTransport.Instrument, SignalOkxS1PublicWebSocketTransport.Channel, token).AsTask());
    }

    [Fact]
    public async Task ValidatesReceiveSliceBeforeSocketOrSessionOperations()
    {
        await using var adapter = new SignalOkxS1PublicWebSocketTransport();
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => adapter.ReadAsync(Memory<byte>.Empty, token).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => adapter.ReadAsync(
            new byte[SignalOkxS1ResourceBounds.MaximumFrameBytes + 1], token).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ReadAsync(new byte[1], token).AsTask());
    }
}
