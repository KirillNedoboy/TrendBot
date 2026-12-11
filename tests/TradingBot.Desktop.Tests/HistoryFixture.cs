using System.Globalization;
using System.Net;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Tests;

internal sealed class HistoryFixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "trendbot-history-" + Guid.NewGuid().ToString("N"));
    public TestClock Clock { get; } = new(DesktopFixtures.Origin.AddDays(60).AddSeconds(3));
    public HistoryHandler Handler { get; } = new();
    public SqliteDesktopHistoryCache Cache { get; }
    public HttpClient Http { get; }
    public DesktopHistoryService Service(DesktopHistoryLimits? limits = null) => new(Root, Cache,
        new BinancePublicRestClient(Http, new BinanceRestOptions(new Uri("https://fixture.test")), Clock), Clock,
        limits ?? new(RequestSpacing: TimeSpan.Zero));
    public HistoryFixture()
    {
        Directory.CreateDirectory(Root);
        Cache = new(Path.Combine(Root, "history.sqlite"));
        Http = new(Handler);
        File.WriteAllText(Path.Combine(Root, "signal-only.experimental-local.example.json"), JsonSerializer.Serialize(new
        {
            profile = JsonSerializer.Deserialize<JsonElement>(CoreJsonSerializer.Serialize(DesktopFixtures.Profile("30m"))),
            additionalProfiles = new[] { new { profile = JsonSerializer.Deserialize<JsonElement>(CoreJsonSerializer.Serialize(DesktopFixtures.Profile("1h"))) } }
        }));
    }
    public void Dispose() { Http.Dispose(); Directory.Delete(Root, recursive: true); }
}

internal sealed class HistoryHandler : HttpMessageHandler
{
    public int Requests { get; private set; }
    public HttpStatusCode? Failure { get; set; }
    public bool Overlap { get; set; }
    public int LargestLimit { get; private set; }
    public long? EarliestRequest { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests++;
        if (Failure is { } failure)
        {
            HttpResponseMessage response = new(failure) { Content = new StringContent("{\"code\":-1,\"msg\":\"fixture failure\"}") };
            response.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
            return Task.FromResult(response);
        }
        Dictionary<string, string> query = request.RequestUri!.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        long start = long.Parse(query["startTime"], CultureInfo.InvariantCulture), end = long.Parse(query["endTime"], CultureInfo.InvariantCulture);
        int limit = int.Parse(query["limit"], CultureInfo.InvariantCulture);
        LargestLimit = Math.Max(LargestLimit, limit);
        EarliestRequest = EarliestRequest is { } earliest ? Math.Min(earliest, start) : start;
        long interval = query["interval"] switch
        {
            "30m" => 1_800_000L,
            "1h" => 3_600_000L,
            "4h" => 14_400_000L,
            "1d" => 86_400_000L,
            _ => 3_600_000L
        };
        List<object[]> rows = [];
        for (long at = start; at <= end && rows.Count < limit; at += interval)
        {
            decimal price = 100m + at / interval % 37 / 10m;
            object[] row = [at, Text(price), Text(price + 2m), Text(price - 2m), Text(price + .5m), "10.25",
                at + interval - 1, Text(price * 10.25m), 10L, "3.25", Text(price * 3.25m), "0"];
            rows.Add(row);
            if (Overlap && rows.Count == 1 && rows.Count < limit) rows.Add(row);
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(rows)) });
    }
    private static string Text(decimal value) => value.ToString(CultureInfo.InvariantCulture);
}
