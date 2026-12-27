using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using Xunit;
using Scanner = TradingBot.App.StrategyProposalSignalScanner;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalForwardPrizrakTickTests
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private const int DecisionIndex = 164;
    private const decimal Tick = 0.01m;
    private const string Symbol = "BTCUSDT", Id = "BTC-USDT-SWAP";
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cut = Origin.AddHours(4 * (DecisionIndex + 1));
    private static readonly DateTimeOffset Seen = Cut.AddSeconds(2);

    [Theory]
    [InlineData(false, Direction.Long)]
    [InlineData(true, Direction.Short)]
    public async Task ExactWholeWindowEvidenceAllowsFullPolicyOnNewContractCloseOnly(bool mirror, Direction side)
    {
        using var fixture = new Fixture(mirror);
        var requests = new List<(string, DateTimeOffset, DateTimeOffset, DateTimeOffset)>();
        decimal? Resolve(string id, DateTimeOffset start, DateTimeOffset close, DateTimeOffset asOf)
        {
            requests.Add((id, start, close, asOf));
            return Tick;
        }
        var state = await fixture.Feed(Resolve).PollAsync(fixture.Input, TestContext.Current.CancellationToken);
        Assert.Equal((Id, Origin, Cut, Seen), Assert.Single(requests));
        Assert.Contains(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(FakeOkx.Listing))),
            fixture.TickLedgerContents, StringComparison.Ordinal);
        Assert.Equal("evaluated-fresh-4h-rest-close", state.FourHour!.Prizrak);
        var hit = Assert.Single(state.Candidates);
        Assert.Equal(("Prizrak", "confirmed-level-retest", Symbol, "4H", side, Cut, Seen),
            (hit.Strategy, hit.Variant, hit.Symbol, hit.Timeframe, hit.Side, hit.CloseUtc, hit.AvailableUtc));
        Assert.Equal("warmup-insufficient-okx-history", state.FourHour.Retest);

        // A fresh process must not issue the stored close anew, even with valid proof.
        var restored = await fixture.Feed(Resolve).PollAsync(fixture.Input, TestContext.Current.CancellationToken);
        Assert.Empty(restored.Candidates);
        Assert.Equal("waiting-for-fresh-4h-close", restored.FourHour!.Prizrak);
        Assert.Equal(2, fixture.Handler.Count);
    }

    [Theory]
    [InlineData("snapshots-only")]
    [InlineData("wrong-tick")]
    [InlineData("one-disagreeing-observation")]
    [InlineData("reader-error")]
    public async Task DoesNotPromoteMatchingSnapshotsContradictionOrUnreadableEvidence(string mode)
    {
        using var fixture = new Fixture(false, contradict: mode == "one-disagreeing-observation");
        Scanner.ForwardFourFeed feed = mode switch
        {
            "snapshots-only" => fixture.Feed(null),
            "wrong-tick" => fixture.Feed((_, _, _, _) => Tick * 2),
            "reader-error" => fixture.Feed((_, _, _, _) => throw new IOException()),
            _ => fixture.Feed((_, _, _, _) => Tick),
        };
        var result = await feed.PollAsync(fixture.Input, TestContext.Current.CancellationToken);
        Assert.Empty(result.Candidates);
        Assert.Equal(mode == "reader-error" ? "blocked-tick-evidence:IOException" : "blocked-instrument-metadata",
            result.FourHour!.Prizrak);
        Assert.Equal("warmup-insufficient-okx-history", result.FourHour.Retest);
        Assert.Null(result.FourHour.PrizrakDecisionTicksV1);
        Assert.Equal(2, fixture.Handler.Count);
    }

    [Fact]
    public async Task UnavailablePrizrakEvidenceDoesNotDisableReadyRetest()
    {
        using var fixture = new Fixture(false, size: 191);
        var result = await fixture.Feed((_, _, _, _) => throw new IOException())
            .PollAsync(fixture.Input, TestContext.Current.CancellationToken);
        Assert.Equal("blocked-tick-evidence:IOException", result.FourHour!.Prizrak);
        Assert.Equal("evaluated-fresh-4h-rest-close", result.FourHour.Retest);
        Assert.DoesNotContain(result.Candidates, h => h.Strategy == "Prizrak");
    }

    [Theory]
    [InlineData(false, Direction.Long)]
    [InlineData(true, Direction.Short)]
    public async Task OptInDecisionSamplesAreDistinctFromBlockedFixedTickAndNeverReplay(bool mirror, Direction side)
    {
        using var fixture = new Fixture(mirror, contradict: true);
        var feed = fixture.Feed(null, sampled: true);
        var result = await feed.PollAsync(fixture.Input, TestContext.Current.CancellationToken);
        Assert.Equal("blocked-instrument-metadata", result.FourHour!.Prizrak);
        Assert.Equal("evaluated-fresh-4h-rest-close", result.FourHour.PrizrakDecisionTicksV1);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(("Prizrak-DecisionTicks-v1", "confirmed-level-retest", Seen, side),
            (candidate.Strategy, candidate.Variant, candidate.AvailableUtc, candidate.Side));

        fixture.Clock.Now = Cut.AddMinutes(6);
        var later = await feed.PollAsync(fixture.Input, TestContext.Current.CancellationToken);
        Assert.Empty(later.Candidates);
        Assert.Equal("evaluated-at-last-4h-close", later.FourHour!.PrizrakDecisionTicksV1);
        Assert.Equal(2, fixture.Handler.Count);
        var restored = await fixture.Feed(null, sampled: true).PollAsync(fixture.Input, TestContext.Current.CancellationToken);
        Assert.Empty(restored.Candidates);
        Assert.Equal("waiting-for-fresh-4h-close", restored.FourHour!.PrizrakDecisionTicksV1);
    }

    [Fact]
    public async Task FailedPointPersistenceDoesNotSuppressEligibleRetestOrClaimVerifiedPrizrak()
    {
        using var fixture = new Fixture(false, size: 191);
        fixture.CreateIncompleteTickPublication();
        var state = await fixture.Feed((_, _, _, _) => Tick, sampled: true)
            .PollAsync(fixture.Input, TestContext.Current.CancellationToken);
        Assert.Equal("blocked-tick-evidence-write", state.FourHour!.Prizrak);
        Assert.Equal("blocked-tick-evidence-write", state.FourHour.PrizrakDecisionTicksV1);
        Assert.Equal("evaluated-fresh-4h-rest-close", state.FourHour.Retest);
        Assert.DoesNotContain(state.Candidates, hit => hit.Strategy.StartsWith("Prizrak", StringComparison.Ordinal));
    }

    [Fact]
    public async Task IndependentClosedFourHourSignalSurvivesUnavailableOneHourScan()
    {
        using var fixture = new Fixture(false);
        var blocked = fixture.Input with { Latest1H = null, Evaluated1H = null, Donchian1H = "blocked", Compression1H = "blocked" };
        var result = await fixture.Feed((_, _, _, _) => Tick).PollAsync(blocked, TestContext.Current.CancellationToken);
        Assert.Equal("evaluated-fresh-4h-rest-close", result.FourHour!.Prizrak);
        Assert.Equal("Prizrak", Assert.Single(result.Candidates).Strategy);
        Assert.Null(result.Evaluated1H);
        Assert.Equal(("blocked", "blocked"), (result.Donchian1H, result.Compression1H));
    }

    [Theory]
    [InlineData("DOGE-USD-SWAP")]
    [InlineData("btcusdt")]
    [InlineData("BTC-USDT-SWAP")]
    public async Task UnrecognizedOrNoncanonicalLocalSymbolNeverPollsEvenWithoutOneHour(string symbol)
    {
        using var fixture = new Fixture(false);
        var blocked = fixture.Input with { Symbol = symbol, Evaluated1H = null };
        var result = await fixture.Feed(null).PollAsync(blocked, TestContext.Current.CancellationToken);
        Assert.Same(blocked, result);
        Assert.Equal(0, fixture.Handler.Count);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("forward-tick-fixture-").FullName;
        private readonly HttpClient _client;
        internal readonly FixedClock Clock;
        internal FakeOkx Handler { get; }
        internal Scanner.State Input { get; }

        internal Fixture(bool mirror, bool contradict = false, int size = DecisionIndex)
        {
            var history = Enumerable.Range(0, size).Select(i => Row(i, mirror)).ToArray();
            if (contradict) history[12] = history[12] with { Tick = Tick * 10 };
            var next = Row(size, mirror);
            Clock = new FixedClock(next.Observed);
            Input = new(Symbol, next.Close, 100, 0, "ready", "ready", "", [], Evaluated1H: next.Close);
            var doc = JsonSerializer.Serialize(new { version = 1, instrument = Id, source = "okx-public-rest-4H", rows = history },
                WireJson);
            File.WriteAllText(Path.Combine(_directory, "prospective-4h-BTCUSDT.json"), doc);
            Handler = new FakeOkx(next);
            _client = new HttpClient(Handler);
        }

        internal string TickLedgerContents => File.ReadAllText(Path.Combine(_directory, "proposal-tick-evidence-" + Id + ".json"));

        internal void CreateIncompleteTickPublication() =>
            File.WriteAllText(Path.Combine(_directory, "proposal-tick-evidence-" + Id + ".json.pending"), "synthetic pending marker");

        internal Scanner.ForwardFourFeed Feed(Func<string, DateTimeOffset, DateTimeOffset, DateTimeOffset, decimal?>? resolver, bool sampled = false) =>
            new(_client, Clock, _directory, Origin, resolver, sampled);

        public void Dispose()
        {
            _client.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static Scanner.ForwardFourRow Row(int i, bool mirror)
    {
        decimal c = Math.Min(100m, 50m + 3m * (i / 6));
        (decimal o, decimal h, decimal l, decimal last, decimal volume) = i switch
        {
            162 => (100m, 112m, 100m, 110m, 10m),
            163 => (101m, 105m, 100.8m, 104m, 10m),
            164 => (104m, 108m, 103m, 107m, 20m),
            84 => (c, c + 1m, 72m, c, 10m),
            _ => (c, c + 1m, c - 1m, c, 10m),
        };
        if (mirror) (o, h, l, last) = (220m - o, 220m - l, 220m - h, 220m - last);
        var close = Origin.AddHours(4 * (i + 1));
        return new(close, close.AddSeconds(2), close.AddSeconds(1), Tick, o, h, l, last, volume, volume * last);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeOkx(Scanner.ForwardFourRow next) : HttpMessageHandler
    {
        internal const string Listing = """{"code":"0","data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","state":"live","ctType":"linear","settleCcy":"USDT","instFamily":"BTC-USDT","tickSz":"0.01"}]}""";
        internal int Count { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            string json = request.RequestUri!.PathAndQuery switch
            {
                "/api/v5/public/instruments?instType=SWAP&instId=BTC-USDT-SWAP" =>
                    Listing,
                "/api/v5/market/candles?bar=4H&limit=3&instId=BTC-USDT-SWAP" =>
                    JsonSerializer.Serialize(new
                    {
                        code = "0",
                        data = new[] { new[] {
                        next.Close.AddHours(-4).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
                        F(next.Open), F(next.High), F(next.Low), F(next.Last), "10", F(next.BaseVolume), F(next.QuoteVolume), "1" } }
                    }),
                _ => throw new InvalidOperationException("Unrecognized fake route."),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }

        private static string F(decimal d) => d.ToString(CultureInfo.InvariantCulture);
    }
}
