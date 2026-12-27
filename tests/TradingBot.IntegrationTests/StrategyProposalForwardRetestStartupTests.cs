using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;
using Scanner = TradingBot.App.StrategyProposalSignalScanner;

namespace TradingBot.IntegrationTests;

public sealed partial class StrategyProposalForwardRetestStartupTests
{
    private static readonly JsonSerializerOptions StoreJson = new(JsonSerializerDefaults.Web);
    private const string Symbol = "BTCUSDT", Contract = "BTC-USDT-SWAP";
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch.AddYears(55);
    private static readonly DateTimeOffset SeedCut = Epoch.AddDays(30);

    [Theory]
    [InlineData(false, Direction.Long)]
    [InlineData(true, Direction.Short)]
    public async Task BoundedOneShotPrefetchKeepsNativeSamplingIndependentAndPublishesOnlyPostSeedSignal(bool mirror, Direction side)
    {
        using var f = new Fixture(mirror);
        var feed = f.Feed();
        var token = TestContext.Current.CancellationToken;
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        var requests = f.SeedTransport.Requests.ToArray();
        Assert.Equal(40, requests.Length);
        Assert.Equal(20, requests.Where(x => x.AbsolutePath.EndsWith("/instruments", StringComparison.Ordinal))
            .Select(x => x.Query).Distinct(StringComparer.Ordinal).Count());
        Assert.Empty(f.LiveTransport.Requests);
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        Assert.Equal(requests, f.SeedTransport.Requests.ToArray());

        for (int i = 180; i <= 182; i++)
        {
            f.Observe(i);
            var state = await feed.PollAsync(f.Input, token);
            Assert.Equal("warmup-insufficient-okx-history", state.FourHour!.Retest);
            Assert.Equal("evaluated-fresh-4h-startup-v1", state.FourHour.RetestStartupV1);
            if (i < 182)
                Assert.Empty(state.Candidates);
            else
            {
                var hit = Assert.Single(state.Candidates, h => h.Variant == "Confirm First / Market Confirmation");
                Assert.Equal(("Retest-Startup-v1", side, Close(180), Close(i), f.Clock.Now),
                    (hit.Strategy, hit.Side, hit.AnchorUtc, hit.CloseUtc, hit.AvailableUtc));
                Assert.All(state.Candidates, candidate => Assert.Equal("Retest-Startup-v1", candidate.Strategy));
            }
        }

        f.Clock.Now = Close(182).AddMinutes(5);
        var stale = await feed.PollAsync(f.Input, token);
        Assert.Empty(stale.Candidates);
        Assert.Equal("evaluated-startup-v1-at-last-4h-close", stale.FourHour!.RetestStartupV1);
        var restarted = await f.Feed().PollAsync(f.Input, token);
        Assert.Equal("waiting-for-startup-seed", restarted.FourHour!.RetestStartupV1);
        Assert.Empty(restarted.Candidates);
        Assert.Equal(6, f.LiveTransport.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissedOrCorruptLiveCloseInvalidatesStartupWithoutDisablingNativeCapture(bool fetchFails)
    {
        using var f = new Fixture(false);
        var feed = f.Feed();
        var token = TestContext.Current.CancellationToken;
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        f.Observe(180);
        Assert.Equal("evaluated-fresh-4h-startup-v1", (await feed.PollAsync(f.Input, token)).FourHour!.RetestStartupV1);
        f.Observe(181);
        string cause;
        if (fetchFails)
        {
            f.LiveTransport.WrongInstrument = true;
            cause = "blocked-startup-live-read:InvalidDataException";
        }
        else
        {
            f.Clock.Now = Close(181).AddMinutes(5);
            cause = "blocked-startup-missed-4h-close";
        }
        Assert.Equal(cause, (await feed.PollAsync(f.Input, token)).FourHour!.RetestStartupV1);
        f.LiveTransport.WrongInstrument = false;
        f.Observe(182);
        var recovered = await feed.PollAsync(f.Input, token);
        Assert.Equal(cause, recovered.FourHour!.RetestStartupV1);
        Assert.Equal("see-per-strategy-readiness", recovered.H4);
        Assert.DoesNotContain(recovered.Candidates, h => h.Strategy == "Retest-Startup-v1");
    }

    [Fact]
    public async Task HttpFailureThenSuccessfulSameCutInGracePreservesStartup()
    {
        using var f = new Fixture(false);
        var feed = f.Feed();
        var token = TestContext.Current.CancellationToken;
        await feed.WarmRetestStartupAsync(f.SeedClient, token);

        f.Observe(180);
        await feed.PollAsync(f.Input, token);
        f.Observe(181);
        f.LiveTransport.Fail = true;
        var failed = await feed.PollAsync(f.Input, token);
        Assert.Equal("waiting-startup-live-retry", failed.FourHour!.RetestStartupV1);
        Assert.Empty(failed.Candidates);
        f.LiveTransport.Fail = false;
        f.Clock.Now = Close(181).AddMinutes(1);
        var retried = await feed.PollAsync(f.Input, token);
        Assert.Equal("evaluated-fresh-4h-startup-v1", retried.FourHour!.RetestStartupV1);

        f.Observe(182);
        var result = await feed.PollAsync(f.Input, token);
        Assert.Equal("Retest-Startup-v1", Assert.Single(result.Candidates,
            h => h.Variant == "Confirm First / Market Confirmation").Strategy);
    }

    [Fact]
    public async Task DefaultAndCancellationDuringCloseGraceNeverRequestStartupData()
    {
        using var f = new Fixture(false);
        var token = TestContext.Current.CancellationToken;
        await f.Feed(enableStartup: false).WarmRetestStartupAsync(f.SeedClient, token);
        Assert.Empty(f.SeedTransport.Requests);
        f.Clock.Now = SeedCut.AddSeconds(4);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var feed = f.Feed();
        Task warm = feed.WarmRetestStartupAsync(f.SeedClient, cancelled.Token);
        Assert.False(warm.IsCompleted);
        Assert.Empty(f.SeedTransport.Requests);
        await cancelled.CancelAsync();
        await warm;
        f.Clock.Now = SeedCut.AddMinutes(10);
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        Assert.Empty(f.SeedTransport.Requests);
        Assert.Equal("blocked-startup-seed-not-attempted", (await feed.PollAsync(f.Input, token)).FourHour!.RetestStartupV1);
    }

    [Fact]
    public async Task RejectedStartupSnapshotIsNotRetried()
    {
        using var f = new Fixture(false, failSeed: true);
        var token = TestContext.Current.CancellationToken;
        var feed = f.Feed();
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        Assert.Single(f.SeedTransport.Requests, request => request.Query.EndsWith("instId=" + Contract, StringComparison.Ordinal));
        f.Observe(180);
        var state = await feed.PollAsync(f.Input, token);
        Assert.Equal("blocked-startup-seed:HttpRequestException", state.FourHour!.RetestStartupV1);
        Assert.Equal(2, f.LiveTransport.Requests.Count);
    }

    [Fact]
    public async Task NativeRetestReadinessPermanentlyRetiresStartupRatherThanPublishingBothPolicies()
    {
        using var f = new Fixture(false);
        f.PreloadNativeHistory();
        var token = TestContext.Current.CancellationToken;
        var feed = f.Feed();
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        f.Observe(180);
        var result = await feed.PollAsync(f.Input, token);
        Assert.Equal("evaluated-fresh-4h-rest-close", result.FourHour!.Retest);
        Assert.Equal("superseded-by-native-retest", result.FourHour.RetestStartupV1);
        f.Observe(182);
        var afterGap = await feed.PollAsync(f.Input, token);
        Assert.Equal("warmup-insufficient-okx-history", afterGap.FourHour!.Retest);
        Assert.Equal("superseded-by-native-retest", afterGap.FourHour.RetestStartupV1);
        Assert.DoesNotContain(afterGap.Candidates, h => h.Strategy == "Retest-Startup-v1");
    }

    [Theory]
    [InlineData(false, Direction.Long)]
    [InlineData(true, Direction.Short)]
    public async Task SharedSeedActivatesCausalPrizrakOnlyAfterLiveBreakoutRetestAndConfirmation(bool mirror, Direction side)
    {
        using var f = new Fixture(mirror, prizrakPath: true);
        var feed = f.Feed(enablePrizrak: true);
        var token = TestContext.Current.CancellationToken;
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        Assert.Equal(40, f.SeedTransport.Requests.Count);
        for (int i = 180; i <= 182; i++)
        {
            f.Observe(i);
            var current = await feed.PollAsync(f.Input, token);
            Assert.Equal("evaluated-fresh-4h-startup-v1", current.FourHour!.PrizrakStartupV1);
            Assert.Equal("evaluated-fresh-4h-startup-v1", current.FourHour.RetestStartupV1);
            Assert.Equal("warmup-insufficient-okx-history", current.FourHour.PrizrakDecisionTicksV1);
            if (i < 182) Assert.DoesNotContain(current.Candidates, hit => hit.Strategy == "Prizrak-Startup-v1");
            else Assert.Contains(current.Candidates, hit => hit.Strategy == "Prizrak-Startup-v1"
                && hit.Side == side && hit.AnchorUtc == Close(180) && hit.CloseUtc == Close(i)
                && hit.AvailableUtc == f.Clock.Now && hit.Variant is "confirmed-level-retest" or "confirmed-level-and-ema34");
        }

        Assert.Equal(6, f.LiveTransport.Requests.Count);
        Assert.Equal(40, f.SeedTransport.Requests.Count);
        f.Clock.Now = Close(182).AddMinutes(5);
        Assert.Empty((await feed.PollAsync(f.Input, token)).Candidates);
        var restarted = await f.Feed(enablePrizrak: true).PollAsync(f.Input, token);
        Assert.Empty(restarted.Candidates);
        Assert.Equal("waiting-for-startup-seed", restarted.FourHour!.PrizrakStartupV1);
    }

    [Fact]
    public async Task FailedTickEvidenceWriteStopsPrizrakButNotRetestOrNativeCandleIntake()
    {
        using var f = new Fixture(false, prizrakPath: true);
        var feed = f.Feed(enablePrizrak: true);
        var token = TestContext.Current.CancellationToken;
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        f.BlockTickWrites();
        f.Observe(180);
        var result = await feed.PollAsync(f.Input, token);
        Assert.Equal("blocked-tick-evidence-write", result.FourHour!.PrizrakStartupV1);
        Assert.Equal("evaluated-fresh-4h-startup-v1", result.FourHour.RetestStartupV1);
        Assert.Empty(result.Candidates);
        Assert.True(f.HasNativeObservation());
    }

    [Fact]
    public async Task NativeDecisionTicksV1RetiresPrizrakStartupOnAnEvaluatedFreshCut()
    {
        using var f = new Fixture(false, prizrakPath: true);
        var feed = f.Feed(enablePrizrak: true);
        f.PreloadNativeHistory();
        var token = TestContext.Current.CancellationToken;
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        f.Observe(180);
        var result = await feed.PollAsync(f.Input, token);
        Assert.Equal("evaluated-fresh-4h-rest-close", result.FourHour!.PrizrakDecisionTicksV1);
        Assert.Equal("superseded-by-native-decision-ticks-v1", result.FourHour.PrizrakStartupV1);
        Assert.DoesNotContain(result.Candidates, hit => hit.Strategy == "Prizrak-Startup-v1");
    }

    [Theory]
    [InlineData("intent")]
    [InlineData("stage")]
    [InlineData("candle")]
    [InlineData("journal")]
    public async Task InterruptedFreshForwardDecisionRestoresOriginalJournalEntryButNeverReemitsIt(string stopAt)
    {
        using var f = new Fixture(false);
        var token = TestContext.Current.CancellationToken;
        var original = Scanner.CandidateJournal.Open(f.DirectoryPath);
        var interrupted = new Scanner.ForwardCutCommit(f.DirectoryPath, original, step =>
        {
            if (step == stopAt) throw new IOException("synthetic process interruption");
        });
        var feed = f.Feed(commit: interrupted);
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        for (int i = 180; i < 182; i++)
        {
            f.Observe(i);
            Assert.Empty((await feed.PollAsync(f.Input, token)).Candidates);
        }
        f.Observe(182);
        await Assert.ThrowsAsync<Scanner.ForwardCutFailure>(() => feed.PollAsync(f.Input, token));
        Assert.Equal(6, f.LiveTransport.Requests.Count);

        var reopened = Scanner.CandidateJournal.Open(f.DirectoryPath);
        var recovery = new Scanner.ForwardCutCommit(f.DirectoryPath, reopened);
        recovery.Recover();
        var hit = Assert.Single(reopened.Recent(20), x => x.Variant == "Confirm First / Market Confirmation");
        Assert.Equal(("Retest-Startup-v1", Symbol, Direction.Long, Close(180), Close(182), f.Clock.Now),
            (hit.Strategy, hit.Symbol, hit.Side, hit.AnchorUtc, hit.CloseUtc, hit.AvailableUtc));
        var ledger = File.ReadAllBytes(Path.Combine(f.DirectoryPath, "prospective-4h-" + Symbol + ".json"));
        var candle = Scanner.ForwardFourFeed.DecodeForwardFour(Symbol, ledger)[^1];
        Assert.Equal((hit.CloseUtc, hit.AvailableUtc), (candle.Close, candle.Observed));
        Assert.Empty(Directory.GetFiles(f.DirectoryPath, "*" + Scanner.ForwardCutCommit.Suffix));
        var bytes = File.ReadAllBytes(Path.Combine(f.DirectoryPath, Scanner.CandidateJournal.FileName));
        recovery.Recover();
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(f.DirectoryPath, Scanner.CandidateJournal.FileName)));
        var reopenedScan = await f.Feed(commit: recovery).PollAsync(f.Input, token);
        Assert.Empty(reopenedScan.Candidates);
        Assert.Equal(6, f.LiveTransport.Requests.Count);
    }

    [Fact]
    public async Task ForwardCandidateIsDurableEvenWhenSiblingCancellationPreventsOuterBatchJournal()
    {
        using var f = new Fixture(false);
        var token = TestContext.Current.CancellationToken;
        var journal = Scanner.CandidateJournal.Open(f.DirectoryPath);
        var feed = f.Feed(commit: new Scanner.ForwardCutCommit(f.DirectoryPath, journal));
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        for (int i = 180; i < 182; i++)
        {
            f.Observe(i);
            await feed.PollAsync(f.Input, token);
        }
        f.Observe(182);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var completedSymbol = feed.PollAsync(f.Input, token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(completedSymbol,
            Task.FromCanceled<Scanner.State>(cancelled.Token)));
        var state = await completedSymbol;
        Assert.NotEmpty(state.Candidates);
        var recovered = Scanner.CandidateJournal.Open(f.DirectoryPath);
        Assert.Equal(state.Candidates.Count, recovered.Count);
        Assert.All(state.Candidates, hit => Assert.Contains(hit, recovered.Recent(16)));
    }

    private static DateTimeOffset Close(int index) => Epoch.AddHours(4 * (index + 1));

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("retest-startup-feed-").FullName;
        private readonly HttpClient _liveClient;
        internal TestClock Clock { get; } = new();
        internal FakeSource SeedTransport { get; }
        internal FakeSource LiveTransport { get; }
        internal HttpClient SeedClient { get; }
        internal Scanner.State Input { get; } = new(Symbol, null, 0, 0, "blocked", "blocked", "blocked", []);

        internal Fixture(bool mirror, bool failSeed = false, bool prizrakPath = false)
        {
            SeedTransport = new(mirror, seedOnly: true, prizrakPath) { Fail = failSeed };
            LiveTransport = new(mirror, seedOnly: false, prizrakPath);
            SeedClient = new(SeedTransport);
            _liveClient = new(LiveTransport);
        }

        internal string DirectoryPath => _directory;

        internal Scanner.ForwardFourFeed Feed(bool enableStartup = true, bool enablePrizrak = false, Scanner.ForwardCutCommit? commit = null) =>
            new(_liveClient, Clock, _directory, SeedCut.AddMinutes(1), enableRetestStartupV1: enableStartup,
                enablePrizrakStartupV1: enablePrizrak, cutCommit: commit);

        internal void BlockTickWrites() => File.WriteAllText(Path.Combine(_directory, "proposal-tick-evidence-" + Contract + ".json.pending"), "");

        internal bool HasNativeObservation() => File.Exists(Path.Combine(_directory, "prospective-4h-" + Symbol + ".json"));

        internal void PreloadNativeHistory()
        {
            var rows = Enumerable.Range(0, 180).Select(i =>
            {
                var close = Close(i);
                return new Scanner.ForwardFourRow(close, close.AddSeconds(2), close.AddSeconds(1),
                    0.1m, 100m, 101m, 99m, 100m, 10m, 1000m);
            }).ToArray();
            File.WriteAllText(Path.Combine(_directory, "prospective-4h-" + Symbol + ".json"),
                JsonSerializer.Serialize(new { version = 1, instrument = Contract, source = "okx-public-rest-4H", rows }, StoreJson));
        }

        internal void Observe(int index)
        {
            Clock.Now = Close(index).AddSeconds(2);
            LiveTransport.Next = index;
        }

        public void Dispose()
        {
            SeedClient.Dispose();
            _liveClient.Dispose();
            Directory.Delete(_directory, recursive: true);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = SeedCut.AddMinutes(10);
        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime == TimeSpan.FromSeconds(1) && period == Timeout.InfiniteTimeSpan)
                return base.CreateTimer(callback, state, TimeSpan.Zero, period);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    private sealed class FakeSource(bool mirror, bool seedOnly, bool prizrakPath) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];
        internal int Next { get; set; }
        internal bool Fail { get; set; }
        internal bool WrongInstrument { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Uri uri = request.RequestUri!;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https", uri.Scheme);
            Assert.Equal("www.okx.com", uri.Host);
            Requests.Add(uri);
            string id = uri.Query.Split("instId=", StringSplitOptions.None)[^1];
            Assert.Contains(id, ResearchUniverse.Catalog);
            if (Fail && (!seedOnly || id == Contract))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { RequestMessage = request });

            string response = uri.AbsolutePath switch
            {
                "/api/v5/public/instruments" => JsonSerializer.Serialize(new
                {
                    code = "0",
                    data = new[] { new {
                    instId = WrongInstrument ? "ETH-USDT-SWAP" : id, instType = "SWAP", instFamily = id[..^5], ctType = "linear", settleCcy = "USDT", state = "live",
                    tickSz = prizrakPath ? (seedOnly ? "5.0" : Next % 2 == 0 ? "0.01" : "0.02") : "0.1" } }
                }),
                "/api/v5/market/history-candles" when seedOnly => JsonSerializer.Serialize(new
                {
                    code = "0",
                    data = Enumerable.Range(0, 180).Reverse().Select(Row).ToArray()
                }),
                "/api/v5/market/candles" when !seedOnly => JsonSerializer.Serialize(new { code = "0", data = new[] { Row(Next) } }),
                _ => throw new InvalidOperationException("Unexpected test transport route."),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            });
        }

        private string[] Row(int i)
        {
            if (prizrakPath) return PrizrakRow(i);
            decimal close = 100m + i / 10m, wick = i < 130 ? 2m : 1m;
            var (price, low, high, vol) = i switch
            {
                180 => (120m, 119m, 122m, 10m),
                181 => (119.5m, 118.9m, 120m, 10m),
                182 => (123m, 122.5m, 125m, 12m),
                _ => (close, close - wick, close + wick, 10m)
            };
            if (mirror) (price, low, high) = (300m - price, 300m - high, 300m - low);
            return [N(Close(i).AddHours(-4).ToUnixTimeMilliseconds()), N(price), N(high), N(low), N(price), N(vol), N(vol), N(price * vol), "1"];
        }

        private string[] PrizrakRow(int i)
        {
            decimal close = Math.Min(100m, 50m + 3m * (i / 6));
            var (o, h, l, c, v) = i switch
            {
                180 => (100m, 112m, 100m, 110m, 10m),
                181 => (101m, 105m, 100.8m, 104m, 10m),
                182 => (104m, 108m, 103m, 107m, 20m),
                14 * 6 => (close, close + 1m, 72m, close, 10m),
                _ => (close, close + 1m, close - 1m, close, 10m),
            };
            if (mirror) (o, h, l, c) = (220m - o, 220m - l, 220m - h, 220m - c);
            return [N(Close(i).AddHours(-4).ToUnixTimeMilliseconds()), N(o), N(h), N(l), N(c), N(v), N(v), N(c * v), "1"];
        }

        private static string N(decimal d) => d.ToString(CultureInfo.InvariantCulture);
    }
}
