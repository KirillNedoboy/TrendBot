using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Exchange.Binance;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalDogePilotTests
{
    private static readonly DateTimeOffset Close = new(2026, 12, 18, 7, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Received = Close.AddSeconds(90);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublicRestUsesOneExactDogeRequestAndEvaluatesLatestConfirmedClose(bool breakout)
    {
        var rows = Enumerable.Range(0, 95).Select(i =>
        {
            DateTimeOffset close = Close.AddHours(-i);
            return Row(close, breakout && i == 0 ? 104m : 100m);
        }).ToList();
        rows.Insert(0, Row(Close.AddHours(1), 200m, confirmed: "0"));
        using var fake = new SingleResponse(JsonSerializer.Serialize(new { code = "0", data = rows }));
        using var http = new HttpClient(fake);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        Clock clock = new();
        var rest = new OkxPublicRestClient(http, timeProvider: clock);
        Assert.Equal(0, await StrategyProposalSignalScanner.RunDogeOneHourCheckAsync(
            rest, clock, output, error, TestContext.Current.CancellationToken));

        Assert.Equal(1, fake.RequestCount);
        Assert.Empty(error.ToString());
        using var json = JsonDocument.Parse(output.ToString());
        var result = json.RootElement;
        Assert.Equal("DOGE-USDT-SWAP", result.GetProperty("instrument").GetString());
        Assert.Equal("evaluated-rest-snapshot", result.GetProperty("status").GetString());
        Assert.Equal(Close, result.GetProperty("latestCloseUtc").GetDateTimeOffset());
        Assert.Equal(95, result.GetProperty("consecutiveBars").GetInt32());
        Assert.False(result.GetProperty("liveTrigger").GetBoolean());
        Assert.Equal(Received, result.GetProperty("observedUtc").GetDateTimeOffset());
        if (breakout)
        {
            var hit = Assert.Single(result.GetProperty("candidates").EnumerateArray());
            Assert.Equal("Donchian", hit.GetProperty("strategy").GetString());
            Assert.Equal("DOGEUSDT", hit.GetProperty("symbol").GetString());
            Assert.Equal("long", hit.GetProperty("side").GetString());
            Assert.Equal(Received, hit.GetProperty("availableUtc").GetDateTimeOffset());
            Assert.Equal(Close, hit.GetProperty("closeUtc").GetDateTimeOffset());
        }
        else
        {
            Assert.Empty(result.GetProperty("candidates").EnumerateArray());
        }
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("invalid-confirm")]
    [InlineData("oversized-row-count")]
    public async Task WireFaultsFailBeforeEvaluationAndNeverRequestAnotherPage(string fault)
    {
        var rows = fault switch
        {
            "duplicate" => new[] { Row(Close, 100m), Row(Close, 110m) },
            "invalid-confirm" => new[] { Row(Close, 100m, confirmed: "unknown") },
            _ => Enumerable.Range(0, 97).Select(i => Row(Close.AddHours(-i), 100m)).ToArray(),
        };
        using var fake = new SingleResponse(JsonSerializer.Serialize(new { code = "0", data = rows }));
        using var http = new HttpClient(fake);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        Clock clock = new();
        var rest = new OkxPublicRestClient(http, timeProvider: clock);
        Assert.Equal(1, await StrategyProposalSignalScanner.RunDogeOneHourCheckAsync(
            rest, clock, output, error, TestContext.Current.CancellationToken));
        Assert.Equal(1, fake.RequestCount);
        Assert.Empty(output.ToString());
        Assert.Contains("InvalidDataException", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void StaleGapFutureOrDuplicateCloseCannotMasqueradeAsCurrentEvaluation()
    {
        var original = Enumerable.Range(0, 95).Select(i => Candle(Close.AddHours(-i))).ToArray();
        var stale = StrategyProposalSignalScanner.EvaluateDogeOneHour(original[1..], Received);
        Assert.Equal("stale-candle", stale.Status);
        Assert.False(stale.LiveTrigger);
        Assert.Empty(stale.Candidates);

        var gap = StrategyProposalSignalScanner.EvaluateDogeOneHour(original.Where((_, i) => i != 12).ToArray(), Received);
        Assert.Equal("warmup-insufficient", gap.Status);
        Assert.Equal(12, gap.ConsecutiveBars);
        Assert.Empty(gap.Candidates);

        Assert.Throws<InvalidDataException>(() => StrategyProposalSignalScanner.EvaluateDogeOneHour(
            [.. original, Candle(Close.AddHours(1))], Received));
        Assert.Throws<InvalidDataException>(() => StrategyProposalSignalScanner.EvaluateDogeOneHour(
            [.. original, Candle(Close)], Received));
    }

    [Fact]
    public void ExactWebSocketCloseWithPriorWarmupEvaluatesWithoutRequiringSignal()
    {
        var warmup = Enumerable.Range(1, 94).Select(i => Candle(Close.AddHours(-i))).ToArray();
        var result = StrategyProposalSignalScanner.EvaluateDogeLiveClose(
            warmup, Close.AddSeconds(-10), Candle(Close), Close.AddSeconds(1), Close);
        Assert.Equal("evaluated-live-close", result.Status);
        Assert.True(result.LiveTrigger);
        Assert.Equal(95, result.ConsecutiveBars);
        Assert.Equal(Close, result.LatestCloseUtc);
        Assert.Equal(Close.AddSeconds(1), result.ObservedUtc);
        Assert.Empty(result.Candidates);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(300, 0)]
    [InlineData(1, -1)]
    public void WrongTimeOrWrongCandleCannotTriggerWebSocketEvaluation(int receiptOffset, int candleHourOffset)
    {
        var warmup = Enumerable.Range(1, 94).Select(i => Candle(Close.AddHours(-i))).ToArray();
        Assert.Throws<InvalidDataException>(() => StrategyProposalSignalScanner.EvaluateDogeLiveClose(
            warmup, Close.AddSeconds(-10), Candle(Close.AddHours(candleHourOffset)),
            Close.AddSeconds(receiptOffset), Close));
    }

    private static string[] Row(DateTimeOffset close, decimal price, string confirmed = "1") =>
    [
        close.AddHours(-1).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        price.ToString(CultureInfo.InvariantCulture), (price + 1m).ToString(CultureInfo.InvariantCulture),
        (price - 1m).ToString(CultureInfo.InvariantCulture), price.ToString(CultureInfo.InvariantCulture),
        "12", "12", (price * 12m).ToString(CultureInfo.InvariantCulture), confirmed
    ];

    private static BinanceKline Candle(DateTimeOffset close) =>
        new(close.AddHours(-1).ToUnixTimeMilliseconds(), 100m, 101m, 99m, 100m, 12m,
            close.ToUnixTimeMilliseconds() - 1, 1200m, 0, 0m, 0m, "0", "1h", true);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Received;
    }

    private sealed class SingleResponse(string json) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(0, RequestCount++);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(new Uri("https://www.okx.com/api/v5/market/candles?instId=DOGE-USDT-SWAP&bar=1H&limit=96"), request.RequestUri);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
