using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalTwentyTests
{
    private static readonly DateTimeOffset First = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = First.AddMinutes(10);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Feed(Clock clock) : HttpMessageHandler
    {
        public int Calls;
        public string Mode = "";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            var id = uri.Query.Split("instId=", StringSplitOptions.None)[1].Split('&')[0];
            Assert.Contains(id, ResearchUniverse.Catalog);
            Assert.Equal("www.okx.com", uri.Host);
            string json;
            if (uri.AbsolutePath == "/api/v5/public/instruments")
                json = JsonSerializer.Serialize(new
                {
                    code = "0",
                    data = new[] { new {
                    instId = Mode == "identity" && id == "DOGE-USDT-SWAP" ? "INVALID" : id,
                    instType = "SWAP", ctType = "linear", state = "live", settleCcy = "USDT", instFamily = id[..^5] } }
                });
            else
            {
                Assert.Equal("/api/v5/market/candles", uri.AbsolutePath);
                var close = new DateTimeOffset(clock.Now.UtcTicks - clock.Now.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);
                var data = Enumerable.Range(0, 95).Select(i =>
                {
                    var end = close.AddHours(-i);
                    decimal price = end > First ? 104m : 100m;
                    if (i == 4 && Mode == "revision") price = 99m;
                    string F(decimal x) => x.ToString(CultureInfo.InvariantCulture);
                    return new[] { end.AddHours(-1).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                        "100", F(Math.Max(101m, price)), "98", F(price), "1", "1", "100", "1" };
                }).ToList();
                if (Mode == "gap") data.RemoveAt(12);
                json = JsonSerializer.Serialize(new { code = "0", data });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("revision")]
    [InlineData("late")]
    [InlineData("gap")]
    [InlineData("identity")]
    public async Task PublicSignalOnlyCycleChecksActualUniverseAndSuppressesInvalidOrLateSignals(string scenario)
    {
        var clock = new Clock();
        using var handler = new Feed(clock);
        using var http = new HttpClient(handler);
        var feed = new StrategyProposalSignalScanner.TwentyFeed(new OkxPublicRestClient(http, timeProvider: clock), clock);
        var token = TestContext.Current.CancellationToken;
        var first = await feed.PollAsync(token);
        Assert.Equal(15, first.Count);
        Assert.Equal(15, first.Select(x => x.Scan.Symbol).Distinct().Count());
        Assert.All(first, x => { Assert.Equal(First, x.Scan.Evaluated1H); Assert.Empty(x.Scan.Candidates); });
        int received = handler.Calls;
        Assert.Equal(30, received);
        await feed.PollAsync(token);
        Assert.Equal(received, handler.Calls);
        clock.Now = First.AddHours(1).AddSeconds(scenario == "late" ? 350 : 15);
        handler.Mode = scenario;
        var current = await feed.PollAsync(token);
        foreach (var row in current)
        {
            bool blocked = scenario is "gap" or "revision" || scenario == "identity" && row.Scan.Symbol == "DOGEUSDT";
            Assert.Equal(!blocked, row.Readiness.Enrolled);
            if (blocked || scenario == "late") Assert.Empty(row.Scan.Candidates);
            else
            {
                Assert.Equal("evaluated-rest-new-close", row.Scan.Donchian1H);
                var hit = Assert.Single(row.Scan.Candidates, x => x.Strategy == "Donchian");
                Assert.Equal(row.Scan.Symbol, hit.Symbol);
                Assert.Equal(clock.Now, hit.AvailableUtc);
            }
        }
    }
}
