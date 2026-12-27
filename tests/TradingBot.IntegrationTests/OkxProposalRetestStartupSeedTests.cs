using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App.MarketData;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class OkxProposalRetestStartupSeedTests
{
    private const string Contract = "BTC-USDT-SWAP";
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch.AddYears(55);
    private static readonly DateTimeOffset Cutoff = Epoch.AddDays(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwoExactGetsAndActualBatchReceiptAllowOnlyPostCutoverRetest(bool shortSide)
    {
        var clock = new ReceiptClock(Cutoff.AddSeconds(7));
        string metadata = Metadata(Contract);
        string history = History(shortSide);
        using var http = new HttpClient(new Source(clock, metadata, history));
        var seed = await OkxProposalRetestStartupSeed.FetchAsync(http, clock, Contract, TestContext.Current.CancellationToken);
        Assert.Equal(180, seed.Bars.Count);
        Assert.Equal(2, clock.Requests.Count);
        Assert.Equal("/api/v5/public/instruments?instType=SWAP&instId=BTC-USDT-SWAP", clock.Requests[0].PathAndQuery);
        Assert.Equal($"/api/v5/market/history-candles?bar=4H&limit=180&after={Cutoff.ToUnixTimeMilliseconds()}&instId=BTC-USDT-SWAP",
            clock.Requests[1].PathAndQuery);
        Assert.Equal(clock.Requests[0], seed.Listing.Request);
        Assert.Equal(clock.Requests[1], seed.History.Request);
        Assert.Equal(Digest(metadata), seed.Listing.Sha256);
        Assert.Equal(Digest(history), seed.History.Sha256);
        Assert.Equal(Cutoff.AddSeconds(8), seed.Listing.ReceivedAt);
        Assert.Equal(Cutoff.AddSeconds(9), seed.History.ReceivedAt);
        Assert.Equal(Cutoff.AddSeconds(9), seed.KnownAt);
        Assert.Equal(Cutoff, seed.Bars[^1].CloseTime.Value);
        Assert.All(seed.Bars, bar =>
        {
            Assert.Equal(seed.History.ReceivedAt, bar.ReceiveTime.Value);
            Assert.Equal(seed.KnownAt, bar.ClosedValueAvailableAt.Value);
        });
        Assert.False(seed.Verify("ETH-USDT-SWAP", seed.KnownAt, seed.Bars));
        Assert.False(seed.Verify(Contract, Cutoff, seed.Bars));
        Assert.False(seed.Verify(Contract, seed.KnownAt, seed.Bars.Reverse().ToArray()));

        var live = Enumerable.Range(180, 3).Select(i => Live(i, shortSide)).ToArray();
        var latest = ResearchRetest.LatestStartupV1(Contract, seed.Bars, seed.KnownAt, seed.Verify, live,
            live[^1].ClosedValueAvailableAt.Value, RetestEntry.MarketConfirmation);
        Assert.Equal("confirmed", latest.State);
        var signal = Assert.IsType<RetestStudyOrder>(latest.Order);
        Assert.Equal(shortSide ? Direction.Short : Direction.Long, signal.Side);
        Assert.Equal(live[^1].ClosedValueAvailableAt.Value, signal.DecisionAt);
        Assert.Equal(signal.DecisionAt.AddHours(1), signal.ExpiresAt);
    }

    [Theory]
    [InlineData("wrong-id")]
    [InlineData("inverse")]
    [InlineData("nonlive")]
    [InlineData("wrong-request")]
    [InlineData("api-error")]
    [InlineData("duplicate-json")]
    [InlineData("gap")]
    [InlineData("forming")]
    [InlineData("stale-last")]
    [InlineData("too-big")]
    [InlineData("cutover-crossed")]
    public async Task MalformedOrMisboundBatchNeverAuthenticates(string fault)
    {
        var clock = new ReceiptClock(fault == "cutover-crossed" ? Cutoff.AddHours(4).AddSeconds(-1) : Cutoff.AddSeconds(7));
        using var http = new HttpClient(new Source(clock,
            fault switch
            {
                "wrong-id" => Metadata("ETH-USDT-SWAP"),
                "inverse" => Metadata(Contract).Replace("linear", "inverse", StringComparison.Ordinal),
                "nonlive" => Metadata(Contract).Replace("live", "suspend", StringComparison.Ordinal),
                _ => Metadata(Contract)
            },
            fault switch
            {
                "api-error" => """{"code":"50011","data":[]}""",
                "duplicate-json" => History(false).Replace("\"code\":\"0\"", "\"code\":\"1\",\"code\":\"0\"", StringComparison.Ordinal),
                "too-big" => new string('a', 128 * 1024 + 1),
                _ => History(false, fault)
            }, fault == "wrong-request"));
        Exception? error = await Record.ExceptionAsync(() => OkxProposalRetestStartupSeed.FetchAsync(http, clock, Contract,
            TestContext.Current.CancellationToken));
        Assert.True(error is InvalidDataException or JsonException, error?.ToString());
        Assert.InRange(clock.Requests.Count, 1, 2);
    }

    [Fact]
    public async Task UnsupportedIdAndPreemptiveCancellationSendNoRequests()
    {
        var clock = new ReceiptClock(Cutoff.AddSeconds(7));
        using var http = new HttpClient(new Source(clock, Metadata(Contract), History(false)));
        await Assert.ThrowsAsync<ArgumentException>(() => OkxProposalRetestStartupSeed.FetchAsync(http, clock, "BTC-USDT",
            TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => OkxProposalRetestStartupSeed.FetchAsync(http, clock, Contract,
            new CancellationToken(canceled: true)));
        Assert.Empty(clock.Requests);
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Metadata(string contract) =>
        JsonSerializer.Serialize(new
        {
            code = "0",
            data = new[] { new
        {
            instId = contract, instType = "SWAP", ctType = "linear", settleCcy = "USDT",
            instFamily = contract[..^5], quoteCcy = "", state = "live", tickSz = "0.1"
        }}
        });

    private static string History(bool shortSide, string? fault = null)
    {
        var rows = Enumerable.Range(0, 180).Reverse().Select(i =>
        {
            var (price, low, high, vol) = Prices(i, shortSide);
            long time = Epoch.AddHours(4 * (fault == "gap" && i == 10 ? 9 :
                fault == "stale-last" && i == 179 ? 178 : i)).ToUnixTimeMilliseconds();
            return new[] { N(time), N(price), N(high), N(low), N(price), N(vol), N(vol), N(price * vol),
                fault == "forming" && i == 179 ? "0" : "1" };
        }).ToArray();
        return JsonSerializer.Serialize(new { code = "0", data = rows });
    }

    private static string N(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static (decimal Price, decimal Low, decimal High, decimal Volume) Prices(int i, bool shortSide)
    {
        decimal close = 100m + i / 10m, wick = i < 130 ? 2m : 1m;
        var (price, low, high, volume) = i switch
        {
            180 => (120m, 119m, 122m, 10m),
            181 => (119.5m, 118.9m, 120m, 10m),
            182 => (123m, 122.5m, 125m, 12m),
            _ => (close, close - wick, close + wick, 10m)
        };
        return shortSide ? (300m - price, 300m - high, 300m - low, volume) : (price, low, high, volume);
    }

    private static ScreenerBar Live(int i, bool shortSide)
    {
        var (price, low, high, volume) = Prices(i, shortSide);
        var open = new UtcTimestamp(Epoch.AddHours(4 * i));
        var close = new UtcTimestamp(open.Value.AddHours(4));
        var observed = new UtcTimestamp(close.Value.AddSeconds(2));
        var bar = new Bar($"synthetic-live-{i}", new("BTCUSDT"), close, open, close,
            new(price), new(high), new(low), new(price), new(volume));
        return new("okx-usdt-swap:BTCUSDT", bar, price * volume, observed, observed, i + 1);
    }

    private sealed class ReceiptClock(DateTimeOffset current) : TimeProvider
    {
        public List<Uri> Requests { get; } = [];
        public override DateTimeOffset GetUtcNow() => current;
        public void Record(Uri request)
        {
            Requests.Add(request);
            current = current.AddSeconds(1);
        }
    }

    private sealed class Source(ReceiptClock clock, string metadata, string history, bool wrongEffectiveRequest = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.NotNull(request.RequestUri);
            Assert.Equal("www.okx.com", request.RequestUri.Host);
            clock.Record(request.RequestUri);
            var reply = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = wrongEffectiveRequest && clock.Requests.Count == 2
                    ? new(HttpMethod.Get, new Uri("https://www.okx.com/api/v5/market/history-candles?instId=ETH-USDT-SWAP"))
                    : request,
                Content = new StringContent(clock.Requests.Count == 1 ? metadata : history, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(reply);
        }
    }
}

