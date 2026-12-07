using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TradingBot.App.History;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Exchange.Binance.History;
using TradingBot.Infrastructure.History;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class HistorySyncTests
{
    private static readonly DateTimeOffset Origin = new(2024, 3, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly HistoryTransportOptions Transport = new(2, 32768, 4096, TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.FromSeconds(5));
    private static readonly HistorySyncLimits Limits = new(40, 4, 20, 4 * 1024 * 1024, TimeSpan.FromHours(1), 2, TimeSpan.Zero, 64 * 1024 * 1024);

    [Theory]
    [InlineData(HistoryMarketProduct.Spot, true)]
    [InlineData(HistoryMarketProduct.Spot, false)]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, true)]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, false)]
    public async Task ArchiveRestWsOverlapAndReconnectHaveExactlyOneAcceptedBarPerNativeIdentity(HistoryMarketProduct product, bool wsFirst)
    {
        using Fixture fixture = new(product);
        Clock clock = new(Origin.AddHours(2));
        Source source = new(fixture.Series, clock);
        source.Sessions.Enqueue(new Session(clock,
            () => Update(fixture.Series, 2, false, 2.5, 110m),
            () => Update(fixture.Series, 1, true, 3),
            () => Update(fixture.Series, 1, true, 3),
            () => Update(fixture.Series, 3, true, 4),
            () => { clock.Now = Origin.AddHours(5); return null; }));
        source.Sessions.Enqueue(new Session(clock, () => Update(fixture.Series, 5, true, 6)));
        using SqliteHistoryStore store = fixture.Writer();
        Seed(store, fixture, [Bar(fixture.Series, 0, HistorySourceKind.Archive), Bar(fixture.Series, 1, HistorySourceKind.Archive)]);
        HistoryCoordinator coordinator = fixture.Coordinator(store, source, clock, live: true, wsFirst: wsFirst);
        HistorySyncProgress progress = await coordinator.RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HistoryJobState.Completed, progress.State); Assert.Equal(fixture.Range.EndExclusiveUtc, progress.NextOpenUtc);
        HistoryBarRevision[] bars = store.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars.ToArray();
        Assert.Equal(Enumerable.Range(0, 6).Select(i => Origin.AddHours(i)), bars.Select(b => b.Key.OpenUtc));
        Assert.All(bars, b => Assert.Equal(105m, b.Values.Close));
        Assert.Equal(2, progress.Connections); Assert.Equal(wsFirst ? "connect" : "rest", source.Events[0]);
        Assert.Equal(3, store.ReadRevisions(new(fixture.Series, Origin.AddHours(1)), TestContext.Current.CancellationToken)[0].Sources.Count);
        Assert.Single(store.ReadRevisions(new(fixture.Series, Origin.AddHours(2)), TestContext.Current.CancellationToken));
        Assert.DoesNotContain(bars.SelectMany(b => b.Sources), s => s.Kind == HistorySourceKind.WebSocket && s.RawInterval.OpenUtc == Origin.AddHours(2));
        Assert.Equal(HistorySourceKind.WebSocket, coordinator.Preview!.Revision.Sources[0].Kind);
        int requests = source.Requests.Count;
        Assert.Equal(HistoryJobState.Completed, (await coordinator.RunAsync(TestContext.Current.CancellationToken)).State);
        Assert.Equal(requests, source.Requests.Count);
    }

    [Fact]
    public async Task PauseCancelsInflightFetchAndReopenResumesFromAtomicCommittedPrefix()
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(6));
        Source source = new(fixture.Series, clock) { BlockAfter = 1 };
        using (SqliteHistoryStore writer = fixture.Writer())
        {
            HistoryCoordinator coordinator = fixture.Coordinator(writer, source, clock);
            Task<HistorySyncProgress> run = coordinator.RunAsync(TestContext.Current.CancellationToken);
            await source.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Throws<IOException>(() => fixture.Writer());
            using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(fixture.Options, fixture.Policy);
            Assert.Equal(2, reader.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars.Count);
            coordinator.RequestStop(cancel: false);
            Assert.Equal(HistoryJobState.Paused, (await run).State);
            Assert.Equal(Origin.AddHours(2), coordinator.Current.NextOpenUtc);
        }
        using (SqliteHistoryStore reopened = fixture.Writer())
        {
            Source resumed = new(fixture.Series, clock);
            HistoryCoordinator coordinator = fixture.Coordinator(reopened, resumed, clock);
            Assert.Equal(HistoryJobState.Paused, coordinator.Current.State);
            Assert.Equal(2, coordinator.Current.Requests);
            Assert.Equal(HistoryJobState.Completed, (await coordinator.RunAsync(TestContext.Current.CancellationToken)).State);
            Assert.Equal(Origin.AddHours(1), resumed.Requests[0].StartUtc);
            Assert.Equal(6, reopened.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars.Count);
            Assert.All(reopened.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars, bar => Assert.Single(bar.Sources));
        }
    }

    [Fact]
    public async Task CancelIsDurableTerminalAndDoesNotResumeOrMakeFurtherRequests()
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(6)); Source source = new(fixture.Series, clock) { BlockAfter = 0 };
        using (SqliteHistoryStore writer = fixture.Writer())
        {
            HistoryCoordinator coordinator = fixture.Coordinator(writer, source, clock);
            Task<HistorySyncProgress> run = coordinator.RunAsync(TestContext.Current.CancellationToken);
            await source.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            coordinator.RequestStop(cancel: true);
            Assert.Equal(HistoryJobState.Cancelled, (await run).State);
        }
        using SqliteHistoryStore reopened = fixture.Writer(); Source after = new(fixture.Series, clock);
        HistoryCoordinator restored = fixture.Coordinator(reopened, after, clock);
        Assert.Equal(HistoryJobState.Cancelled, (await restored.RunAsync(TestContext.Current.CancellationToken)).State);
        Assert.Empty(after.Requests); Assert.Empty(reopened.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(418)]
    [InlineData(451)]
    public async Task SourceRefusalAndCooldownSurviveResumeWithoutRetryOrCursorAdvance(int status)
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(6));
        DateTimeOffset? retry = status is 429 or 418 ? clock.Now.AddMinutes(2) : null;
        Source source = new(fixture.Series, clock) { Failure = new(status, retry, false) };
        using (SqliteHistoryStore store = fixture.Writer())
        {
            HistoryCoordinator coordinator = fixture.Coordinator(store, source, clock);
            Assert.Equal(HistoryJobState.Failed, (await coordinator.RunAsync(TestContext.Current.CancellationToken)).State);
            Assert.Single(source.Requests); Assert.Equal(Origin, coordinator.Current.NextOpenUtc);
            Assert.Equal("source-http-" + status.ToString(CultureInfo.InvariantCulture), coordinator.Current.FailureCode);
        }
        if (retry is null) return;
        using SqliteHistoryStore reopened = fixture.Writer(); Source resumed = new(fixture.Series, clock);
        HistoryCoordinator next = fixture.Coordinator(reopened, resumed, clock);
        Assert.Equal(HistoryJobState.Failed, (await next.RunAsync(TestContext.Current.CancellationToken)).State);
        Assert.Empty(resumed.Requests); Assert.Equal(retry, next.Current.RetryAt);
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("transient")]
    public async Task BoundedRestRepairRetriesWithoutLosingOrDuplicatingThePrefix(string defect)
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(6));
        Source source = new(fixture.Series, clock) { OmitFirstOnce = defect == "gap", FailuresLeft = defect == "transient" ? 1 : 0 };
        using SqliteHistoryStore store = fixture.Writer(); HistoryCoordinator coordinator = fixture.Coordinator(store, source, clock);
        Assert.Equal(HistoryJobState.Completed, (await coordinator.RunAsync(TestContext.Current.CancellationToken)).State);
        Assert.Equal(source.Requests[0], source.Requests[1]);
        Assert.Equal(6, store.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars.Count);
        Assert.All(store.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars, bar => Assert.Single(bar.Sources));
    }

    [Fact]
    public async Task ExhaustedRestGapIsPartialNotCompletedAndCanBeRepairedAfterReopen()
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(6));
        using (SqliteHistoryStore store = fixture.Writer())
        {
            Source source = new(fixture.Series, clock) { AlwaysOmitFirst = true };
            HistoryCoordinator coordinator = fixture.Coordinator(store, source, clock);
            Assert.Equal(HistoryJobState.Failed, (await coordinator.RunAsync(TestContext.Current.CancellationToken)).State);
            Assert.Equal(Origin, coordinator.Current.NextOpenUtc); Assert.Equal(2, source.Requests.Count);
            Assert.Single(store.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars);
        }
        using SqliteHistoryStore reopened = fixture.Writer(); Source complete = new(fixture.Series, clock);
        HistoryCoordinator resumed = fixture.Coordinator(reopened, complete, clock);
        Assert.Equal(HistoryJobState.Completed, (await resumed.RunAsync(TestContext.Current.CancellationToken)).State);
        Assert.Equal(6, reopened.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars.Count);
    }

    [Fact]
    public async Task CorrectionRemainsASeparateRevisionAndNeverCertifiesCompletedOrReplacesAccepted()
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(6));
        using SqliteHistoryStore store = fixture.Writer(); Seed(store, fixture, [Bar(fixture.Series, 0, HistorySourceKind.Archive)]);
        Source source = new(fixture.Series, clock) { RestClose = 110m };
        List<HistoryJobState> published = [];
        HistoryCoordinator coordinator = fixture.Coordinator(store, source, clock, changed: p => published.Add(p.State));
        Assert.Equal(HistoryJobState.Failed, (await coordinator.RunAsync(TestContext.Current.CancellationToken)).State);
        Assert.DoesNotContain(HistoryJobState.Completed, published);
        Assert.Equal(105m, store.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars[0].Values.Close);
        Assert.Equal(2, store.ReadRevisions(new(fixture.Series, Origin), TestContext.Current.CancellationToken).Count);
    }

    [Theory]
    [InlineData("requests")]
    [InlineData("bytes")]
    [InlineData("duration")]
    [InlineData("connections")]
    [InlineData("messages")]
    public async Task ResourceExhaustionSurvivesReopenAndCannotBecomeCompleted(string resource)
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(resource is "connections" or "messages" ? 2 : 6));
        HistorySyncLimits limits = resource switch
        {
            "requests" => Limits with { MaximumRequests = 1 },
            "bytes" => Limits with { MaximumNetworkBytes = Transport.MaximumResponseBytes - 1 },
            "duration" => Limits with { MaximumDuration = TimeSpan.FromMilliseconds(20) },
            "connections" => Limits with { MaximumConnections = 1 },
            _ => Limits with { MaximumMessages = 1 }
        };
        Source source = new(fixture.Series, clock) { BlockAfter = resource == "duration" ? 0 : null };
        if (resource is "connections" or "messages") source.Sessions.Enqueue(new Session(clock,
            () => resource == "messages" ? Update(fixture.Series, 2, false, 2.5) : null));
        int reserved;
        using (SqliteHistoryStore store = fixture.Writer())
        {
            HistoryCoordinator coordinator = fixture.Coordinator(store, source, clock, live: resource is "connections" or "messages", limits: limits);
            Assert.Equal(HistoryJobState.Failed, (await coordinator.RunAsync(TestContext.Current.CancellationToken)).State);
            reserved = coordinator.Current.Requests;
        }
        using SqliteHistoryStore reopened = fixture.Writer(); Source after = new(fixture.Series, clock);
        HistoryCoordinator restored = fixture.Coordinator(reopened, after, clock, live: resource is "connections" or "messages", limits: limits);
        Assert.Equal(reserved, restored.Current.Requests);
        Assert.NotEqual(HistoryJobState.Completed, restored.Current.State);
    }

    [Fact]
    public async Task ValidatedPayloadAccountingReleasesOnlyUnusedReservationAndSurvivesReopen()
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(6));
        Source source = new(fixture.Series, clock) { PayloadBytes = 128 };
        HistorySyncProgress completed;
        using (SqliteHistoryStore writer = fixture.Writer())
        {
            completed = await fixture.Coordinator(writer, source, clock).RunAsync(TestContext.Current.CancellationToken);
            Assert.Equal(HistoryJobState.Completed, completed.State);
            Assert.Equal((long)completed.Requests * 128, completed.ReservedNetworkBytes);
        }
        using SqliteHistoryStore reopened = fixture.Writer();
        Source denied = new(fixture.Series, clock) { Failure = new HistorySourceException(451, null, false) };
        HistorySyncProgress restored = await fixture.Coordinator(reopened, denied, clock).RunAsync(TestContext.Current.CancellationToken);
        Assert.Equal(completed.ReservedNetworkBytes, restored.ReservedNetworkBytes); Assert.Empty(denied.Requests);
    }

    [Fact]
    public void ExcludedRangeCannotCreateAJobOrContactTheSource()
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(6)); Source source = new(fixture.Series, clock);
        using SqliteHistoryStore store = fixture.Writer();
        Assert.Throws<InvalidOperationException>(() => new HistoryCoordinator(store, source, fixture.Job(), new([], []), Transport, Limits, "synthetic", clock));
        Assert.Empty(source.Requests); Assert.Empty(source.Events);
    }

    [Theory]
    [InlineData("eof", 5)]
    [InlineData("cancel", 4)]
    [InlineData("version", 2)]
    [InlineData("truncated", 2)]
    [InlineData("oversize", 2)]
    [InlineData("conflict", 2)]
    public async Task WorkerVersionIdentityEofCancelAndInputBoundsAreExplicit(string mode, int exit)
    {
        using Fixture fixture = new(); Clock clock = new(Origin.AddHours(6)); Source source = new(fixture.Series, clock) { BlockAfter = 0 };
        using SqliteHistoryStore store = fixture.Writer(); HistoryCoordinator coordinator = fixture.Coordinator(store, source, clock);
        string Command(string id, string command, string version = HistoryWorkerProtocol.Version) =>
            CoreJsonSerializer.Serialize(new HistoryWorkerCommand(version, id, coordinator.JobId, command)) + "\n";
        string input = mode switch
        {
            "version" => Command("a", "start", "unsupported"),
            "truncated" => "{",
            "oversize" => new string('x', 5000) + "\n",
            "conflict" => Command("a", "status") + Command("a", "cancel"),
            "cancel" => Command("a", "start") + Command("b", "cancel"),
            _ => Command("a", "start") + Command("a", "start")
        };
        using StringReader reader = new(input); using StringWriter output = new(CultureInfo.InvariantCulture);
        Assert.Equal(exit, await HistoryWorkerProtocol.RunAsync(coordinator, reader, output, TestContext.Current.CancellationToken));
        HistoryWorkerReply[] replies = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(CoreJsonSerializer.Deserialize<HistoryWorkerReply>).ToArray();
        Assert.Equal("hello", replies[0].Kind); Assert.All(replies, reply => Assert.Equal(coordinator.JobId, reply.JobId));
        Assert.Empty(store.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars);
        if (mode == "eof") { Assert.Equal(HistoryJobState.Paused, coordinator.Current.State); Assert.Contains(replies, reply => reply.Kind == "duplicate"); }
        if (mode == "cancel") Assert.Equal(HistoryJobState.Cancelled, coordinator.Current.State);
    }

    private static HistoryMarketUpdate Update(MarketSeriesKey series, int hour, bool closed, double receivedHour, decimal close = 105m)
    {
        DateTimeOffset at = Origin.AddHours(receivedHour);
        return new(Bar(series, hour, HistorySourceKind.WebSocket, close, at), closed, at, at);
    }
    private static HistoryBarRevision Bar(MarketSeriesKey series, int hour, HistorySourceKind kind = HistorySourceKind.Rest,
        decimal close = 105m, DateTimeOffset? received = null)
    {
        DateTimeOffset open = Origin.AddHours(hour), end = open.AddHours(1), at = received ?? end.AddHours(10);
        HistorySourceReceipt receipt = new(kind, "synthetic-" + kind + "-" + hour.ToString(CultureInfo.InvariantCulture),
            new(open.ToUnixTimeMilliseconds(), end.ToUnixTimeMilliseconds() - 1, HistoryTimestampUnit.Milliseconds), at, at, end, "synthetic-close-v1");
        return new(new(series, open), new(100m, 120m, 90m, close, 2m, 210m, 7, 1m, 105m), new([receipt]), null);
    }
    private static void Seed(SqliteHistoryStore store, Fixture fixture, HistoryBarRevision[] bars)
    {
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-seed")));
        store.Commit(new(id, "synthetic-archive", 0, "seed", fixture.Series, fixture.Range, new(bars), null));
    }
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Source(MarketSeriesKey series, Clock clock) : IHistoryPublicSource
    {
        internal List<HistoryTimeRange> Requests { get; } = [];
        internal List<string> Events { get; } = [];
        internal Queue<IHistoryKlineSession> Sessions { get; } = [];
        internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int? BlockAfter { get; init; }
        internal HistorySourceException? Failure { get; init; }
        internal int FailuresLeft { get; set; }
        internal bool OmitFirstOnce { get; set; }
        internal bool AlwaysOmitFirst { get; init; }
        internal decimal RestClose { get; init; } = 105m;
        internal int? PayloadBytes { get; init; }
        public async Task<HistoryRestPage> GetClosedAsync(MarketSeriesKey requested, HistoryTimeRange range, CancellationToken cancellationToken)
        {
            Assert.Equal(series, requested); Events.Add("rest"); Requests.Add(range);
            Assert.True(range.EndExclusiveUtc <= clock.GetUtcNow());
            if (BlockAfter is { } count && Requests.Count > count)
            {
                Blocked.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            if (Failure is not null) throw Failure;
            if (FailuresLeft-- > 0) throw new HistorySourceException(503, null, true);
            List<HistoryBarRevision> bars = [];
            for (DateTimeOffset open = range.StartUtc; open < range.EndExclusiveUtc; open = open.AddHours(1))
                bars.Add(Bar(series, (int)(open - Origin).TotalHours, close: RestClose));
            if (OmitFirstOnce || AlwaysOmitFirst) { bars.RemoveAt(0); OmitFirstOnce = false; }
            return new(bars, "synthetic-rest", clock.GetUtcNow(), [], PayloadBytes);
        }
        public Task<IHistoryKlineSession> ConnectAsync(MarketSeriesKey requested, CancellationToken cancellationToken)
        {
            Assert.Equal(series, requested); Events.Add("connect");
            return Task.FromResult(Sessions.Dequeue());
        }
    }
    private sealed class Session(Clock clock, params Func<HistoryMarketUpdate?>[] updates) : IHistoryKlineSession
    {
        private readonly Queue<Func<HistoryMarketUpdate?>> queue = new(updates);
        public Task<HistoryMarketUpdate?> ReceiveAsync(CancellationToken cancellationToken)
        {
            HistoryMarketUpdate? update = queue.Dequeue()();
            if (update is not null) clock.Now = update.ReceivedAt;
            return Task.FromResult(update);
        }
        public void Dispose() { }
    }
    private sealed class Fixture : IDisposable
    {
        internal string Workspace { get; }
        internal MarketSeriesKey Series { get; }
        internal HistoryTimeRange Range { get; } = new(Origin, Origin.AddHours(6));
        internal HistoryAccessPolicy Policy { get; }
        internal HistoryStorageOptions Options { get; }
        internal Fixture(HistoryMarketProduct product = HistoryMarketProduct.Spot, string? workspace = null)
        {
            Workspace = workspace ?? Path.Combine(Path.GetTempPath(), "trendbot-mi04-" + Guid.NewGuid().ToString("N"));
            string repository = Path.Combine(Workspace, "repository"); Directory.CreateDirectory(repository);
            Series = new("BINANCE", product, "BTCUSDT", new("1h"), HistorySeriesKind.Native, BarInterval.CalendarVersion);
            Policy = new([new(Series, Range)], []);
            Options = new(Path.Combine(Workspace, "history"), repository, 8 * 1024 * 1024, 0, 8, 8, 128, 16, 65536, 1024 * 1024);
        }
        internal SqliteHistoryStore Writer() => SqliteHistoryStore.OpenWriter(Options, Policy);
        internal HistorySyncJob Job(bool live = false, bool wsFirst = true) => new(Series, Range, Origin.AddHours(2), live, wsFirst);
        internal HistoryCoordinator Coordinator(SqliteHistoryStore store, Source source, Clock clock, bool live = false,
            bool wsFirst = true, HistorySyncLimits? limits = null, Action<HistorySyncProgress>? changed = null) =>
            new(store, source, Job(live, wsFirst), Policy, Transport, limits ?? Limits, "synthetic-owner-approval", clock, changed);
        public void Dispose() => Directory.Delete(Workspace, recursive: true);
    }
}
