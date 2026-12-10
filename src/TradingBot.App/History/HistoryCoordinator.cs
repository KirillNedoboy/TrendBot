using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Exchange.Binance.History;
using TradingBot.Infrastructure.History;

namespace TradingBot.App.History;

public enum HistoryJobState { Queued, Discovering, Backfilling, Verifying, CatchingUp, Paused, Cancelled, Failed, Completed, CompletedWithGaps }
public enum HistoryConnectionState { Offline, Connecting, Streaming, Recovering, Stale, Failed }
public sealed record HistorySyncJob(MarketSeriesKey Series, HistoryTimeRange Range, DateTimeOffset BackfillEndUtc,
    bool UseWebSocket, bool WebSocketFirst, bool AllowReceiptedSourceGaps = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    HistorySourceResolutionApproval? SourceResolutionApproval = null);
public sealed record HistorySyncLimits(int MaximumRequests, int MaximumConnections, int MaximumMessages,
    long MaximumNetworkBytes, TimeSpan MaximumDuration, int MaximumRestAttempts, TimeSpan RetryDelay, long MaximumRootBytes)
{
    public void Validate()
    {
        if (MaximumRequests is < 1 or > 10000 || MaximumConnections is < 1 or > 100
            || MaximumMessages is < 1 or > 100000 || MaximumNetworkBytes <= 0
            || MaximumDuration <= TimeSpan.Zero || MaximumDuration > TimeSpan.FromHours(1)
            || MaximumRestAttempts is < 1 or > 5 || RetryDelay < TimeSpan.Zero || MaximumRootBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaximumRequests));
    }
}
public sealed record HistorySyncProgress(string Version, string JobId, HistoryJobState State,
    HistoryConnectionState Connection, DateTimeOffset NextOpenUtc, DateTimeOffset StartedAt,
    int Requests, int Connections, int Messages, long ReservedNetworkBytes, DateTimeOffset? RetryAt,
    string? FailureCode, long CheckpointVersion, bool HasSourceGaps = false);

/// <summary>Single serial writer; durable reservations precede network effects. Only REST advances the contiguous cursor.</summary>
public sealed class HistoryCoordinator
{
    private readonly SqliteHistoryStore store;
    private readonly IHistoryPublicSource source;
    private readonly HistorySyncJob job;
    private readonly HistorySyncLimits limits;
    private readonly HistoryTransportOptions transport;
    private readonly TimeProvider clock;
    private readonly string root;
    private readonly Action<HistorySyncProgress>? changed;
    private readonly string scope;
    private HistorySyncProgress current;
    private CancellationTokenSource? active;
    private readonly object lifecycle = new();
    private int stopMode;
    private int running;
    public HistorySyncProgress Current => Volatile.Read(ref current);
    public HistoryMarketUpdate? Preview { get; private set; }
    public string JobId { get; }

    public HistoryCoordinator(SqliteHistoryStore store, IHistoryPublicSource source, HistorySyncJob job,
        HistoryAccessPolicy policy, HistoryTransportOptions transport, HistorySyncLimits limits,
        string approvalId, TimeProvider? clock = null, Action<HistorySyncProgress>? changed = null)
    {
        ArgumentNullException.ThrowIfNull(store); ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(job); ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(transport); ArgumentNullException.ThrowIfNull(limits);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalId);
        transport.Validate(); limits.Validate(); BinanceHistoryPublicSource.RequireSeries(job.Series);
        if (transport.PageBars > store.MaximumBatchBars)
            throw new ArgumentException("REST page size exceeds the configured atomic store batch bound.", nameof(transport));
        policy.RequireAllowed(job.Series, job.Range);
        long count = job.Series.Interval.CountBars(job.Range);
        job.Series.Interval.RequireBoundary(job.BackfillEndUtc);
        this.clock = clock ?? TimeProvider.System;
        if (count > 4096 || job.BackfillEndUtc <= job.Range.StartUtc || job.BackfillEndUtc > job.Range.EndExclusiveUtc
            || job.BackfillEndUtc > job.Series.Interval.Floor(this.clock.GetUtcNow())
            || (!job.UseWebSocket && job.Range.EndExclusiveUtc > this.clock.GetUtcNow()))
            throw new ArgumentException("Job needs a bounded native range, a closed backfill boundary and an explicit live-tail policy.", nameof(job));
        this.store = store; this.source = source; this.job = job; this.limits = limits; this.transport = transport;
        this.changed = changed; root = Path.GetDirectoryName(store.DatabasePath)!;
        JobId = Hash(CoreJsonSerializer.Serialize(new { Version = "history-sync-job-v1", Job = job, Policy = policy.Identity, Transport = transport, Limits = limits, ApprovalId = approvalId }));
        scope = "mi04:" + JobId;
        HistoryCheckpoint? checkpoint = store.GetCheckpoint(scope);
        current = checkpoint is null
            ? new("history-sync-progress-v1", JobId, HistoryJobState.Queued, HistoryConnectionState.Offline,
                job.Range.StartUtc, this.clock.GetUtcNow(), 0, 0, 0, 0, null, null, 0)
            : CoreJsonSerializer.Deserialize<HistorySyncProgress>(checkpoint.Cursor);
        if (current.Version != "history-sync-progress-v1" || current.JobId != JobId || current.CheckpointVersion != (checkpoint?.Version ?? 0)
            || current.NextOpenUtc < job.Range.StartUtc || current.NextOpenUtc > job.Range.EndExclusiveUtc)
            throw new InvalidDataException("Invalid History worker checkpoint.");
    }

    public void RequestStop(bool cancel)
    {
        Interlocked.Exchange(ref stopMode, cancel ? 2 : 1);
        lock (lifecycle) active?.Cancel();
    }

    public void StopIdle(bool cancel)
    {
        if (Volatile.Read(ref running) != 0) throw new InvalidOperationException("Stop the active run before an idle transition.");
        if (Current.State is HistoryJobState.Completed or HistoryJobState.CompletedWithGaps or HistoryJobState.Cancelled) return;
        Save(Current with { State = cancel ? HistoryJobState.Cancelled : HistoryJobState.Paused, Connection = HistoryConnectionState.Offline }, [], CancellationToken.None);
    }

    public async Task<HistorySyncProgress> RunAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref running, 1) != 0) throw new InvalidOperationException("History job already running.");
        IHistoryKlineSession? session = null;
        try
        {
            if (Current.State is HistoryJobState.Completed or HistoryJobState.CompletedWithGaps or HistoryJobState.Cancelled) return Current;
            if (Current.FailureCode == "source-http-451") return Current;
            if (Current.RetryAt > clock.GetUtcNow()) return Current;
            TimeSpan remaining = Current.StartedAt + limits.MaximumDuration - clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) throw new IOException("history-duration-budget");
            using CancellationTokenSource deadline = new(remaining, clock);
            CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            Interlocked.Exchange(ref stopMode, 0);
            lock (lifecycle) active = stop;
            CancellationToken token = stop.Token;
            Save(Current with { State = HistoryJobState.Discovering, FailureCode = null, RetryAt = null }, [], token);
            if (job.UseWebSocket && job.WebSocketFirst) session = await ConnectAsync(token).ConfigureAwait(false);
            Save(Current with { State = HistoryJobState.Backfilling }, [], token);
            await RepairAsync(job.BackfillEndUtc, overlap: false, token).ConfigureAwait(false);
            Save(Current with { State = HistoryJobState.Verifying }, [], token);
            Save(Current with { State = HistoryJobState.CatchingUp }, [], token);
            if (job.UseWebSocket && session is null) session = await ConnectAsync(token).ConfigureAwait(false);
            await RepairAsync(ClosedCutoff(), overlap: true, token).ConfigureAwait(false);
            while (Current.NextOpenUtc < job.Range.EndExclusiveUtc)
            {
                token.ThrowIfCancellationRequested();
                if (session is null) throw new IOException("history-tail-unavailable");
                Reserve(message: true, token);
                HistoryMarketUpdate? update;
                try { update = await session.ReceiveAsync(token).ConfigureAwait(false); }
                catch (Exception exception) when (exception is WebSocketException || (exception is OperationCanceledException && !token.IsCancellationRequested))
                {
                    update = null;
                    Save(Current with { Connection = HistoryConnectionState.Stale }, [], token);
                }
                if (update is null)
                {
                    session.Dispose(); session = null;
                    Save(Current with { Connection = HistoryConnectionState.Recovering }, [], token);
                    await DelayAsync(Current.Connections, token).ConfigureAwait(false);
                    session = await ConnectAsync(token).ConfigureAwait(false);
                    await RepairAsync(ClosedCutoff(), overlap: true, token).ConfigureAwait(false);
                    continue;
                }
                RequireUpdate(update);
                if (!update.IsClosed)
                {
                    if (Preview is null || update.ExchangeAt >= Preview.ExchangeAt) Preview = update;
                    continue;
                }
                // Closed duplicates/corrections are retained independently; forming payloads never enter SQLite.
                Save(Current, [update.Revision], token);
                DateTimeOffset repairEnd = update.Revision.EndExclusiveUtc;
                if (repairEnd > Current.NextOpenUtc) await RepairAsync(repairEnd, overlap: false, token).ConfigureAwait(false);
            }
            // Reconcile the cutoff overlap once more after any WS commit, then certify actual durable coverage.
            await RepairAsync(job.Range.EndExclusiveUtc, overlap: true, token).ConfigureAwait(false);
            HistoryCoverageState coverage = Save(Current, [], token);
            if (coverage != HistoryCoverageState.Complete && !(coverage is HistoryCoverageState.Partial or HistoryCoverageState.Unknown
                && job.AllowReceiptedSourceGaps && Current.HasSourceGaps))
                throw new InvalidDataException("History cutoff coverage remains incomplete.");
            Save(Current with
            {
                State = coverage == HistoryCoverageState.Complete ? HistoryJobState.Completed
                : HistoryJobState.CompletedWithGaps,
                Connection = HistoryConnectionState.Offline
            }, [], token);
        }
        catch (OperationCanceledException)
        {
            HistoryJobState state = Volatile.Read(ref stopMode) == 1 ? HistoryJobState.Paused
                : cancellationToken.IsCancellationRequested || Volatile.Read(ref stopMode) == 2 ? HistoryJobState.Cancelled : HistoryJobState.Failed;
            Save(Current with
            {
                State = state,
                Connection = HistoryConnectionState.Offline,
                FailureCode = state == HistoryJobState.Failed ? "history-duration-budget" : null
            }, [], CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or WebSocketException)
        {
            HistorySourceException? refusal = exception as HistorySourceException;
            Save(Current with
            {
                State = HistoryJobState.Failed,
                Connection = HistoryConnectionState.Failed,
                RetryAt = refusal?.RetryAt,
                FailureCode = refusal?.HttpStatus is { } status
                    ? "source-http-" + status.ToString(CultureInfo.InvariantCulture) : exception.GetType().Name
            }, [], CancellationToken.None);
        }
        finally
        {
            lock (lifecycle) { active?.Dispose(); active = null; }
            session?.Dispose(); Interlocked.Exchange(ref running, 0);
        }
        return Current;
    }

    private DateTimeOffset ClosedCutoff()
    {
        DateTimeOffset closed = job.Series.Interval.Floor(clock.GetUtcNow());
        return closed < job.Range.EndExclusiveUtc ? closed : job.Range.EndExclusiveUtc;
    }

    private async Task<IHistoryKlineSession> ConnectAsync(CancellationToken token)
    {
        while (true)
        {
            if (Current.Connections >= limits.MaximumConnections) throw new IOException("history-connection-budget");
            Save(Current with { Connections = Current.Connections + 1, Connection = HistoryConnectionState.Connecting }, [], token);
            try
            {
                IHistoryKlineSession session = await source.ConnectAsync(job.Series, token).ConfigureAwait(false);
                Save(Current with { Connection = HistoryConnectionState.Streaming }, [], token);
                return session;
            }
            catch (Exception exception) when (exception is WebSocketException || (exception is OperationCanceledException && !token.IsCancellationRequested))
            {
                Save(Current with { Connection = HistoryConnectionState.Recovering }, [], token);
                await DelayAsync(Current.Connections, token).ConfigureAwait(false);
            }
        }
    }

    private async Task RepairAsync(DateTimeOffset end, bool overlap, CancellationToken token)
    {
        DateTimeOffset start = Current.NextOpenUtc;
        if (overlap && start > job.Range.StartUtc) start = job.Series.Interval.Floor(start.AddTicks(-1));
        while (start < end)
        {
            DateTimeOffset pageEnd = start;
            for (int i = 0; i < transport.PageBars && pageEnd < end; i++) pageEnd = job.Series.Interval.EndExclusive(pageEnd);
            HistoryTimeRange range = new(start, pageEnd);
            for (int attempt = 1; ; attempt++)
            {
                token.ThrowIfCancellationRequested(); Reserve(message: false, token);
                try
                {
                    HistoryRestPage page = await source.GetClosedAsync(job.Series, range, token).ConfigureAwait(false);
                    IReadOnlyList<HistoryBarRevision> bars = page.Bars;
                    if (bars.Count + page.Issues.Count > transport.PageBars)
                        throw new InvalidDataException("History page row budget exceeded.");
                    if (page.PayloadBytes is { } actualBytes && (actualBytes < 0 || actualBytes > transport.MaximumResponseBytes))
                        throw new InvalidDataException("Invalid REST payload byte accounting.");
                    HashSet<DateTimeOffset> present = [];
                    DateTimeOffset? previous = null;
                    foreach (HistoryBarRevision bar in bars)
                    {
                        if (bar.Key.Series != job.Series || !range.Contains(bar.Key.OpenUtc) || bar.EndExclusiveUtc > pageEnd
                            || previous >= bar.Key.OpenUtc || !present.Add(bar.Key.OpenUtc))
                            throw new InvalidDataException("History source escaped its requested ordered page.");
                        previous = bar.Key.OpenUtc;
                    }
                    HashSet<DateTimeOffset> absent = [];
                    foreach (HistoryRestIssue issue in page.Issues)
                    {
                        job.Series.Interval.RequireBoundary(issue.OpenUtc);
                        if (!range.Contains(issue.OpenUtc) || present.Contains(issue.OpenUtc) || !absent.Add(issue.OpenUtc)
                            || issue.Code is not ("source-returned-no-row" or "invalid-native-close-clock"))
                            throw new InvalidDataException("Invalid source-quality evidence.");
                    }
                    bool contiguous = bars.Count == job.Series.Interval.CountBars(range);
                    bool exhaustive = bars.Count + absent.Count == job.Series.Interval.CountBars(range);
                    if (absent.Count != 0)
                    {
                        if (string.IsNullOrWhiteSpace(page.ArtifactId) || page.ArtifactId.Length > 4096)
                            throw new InvalidDataException("Source-quality receipt needs a bounded source identity.");
                        store.SaveEvidence("rest-quality", CoreJsonSerializer.Serialize(new HistoryRestQualityReceipt(
                            "history-rest-quality-v1", job.Series, range, page.ArtifactId, page.RetrievedAt,
                            store.AccessPolicyIdentity, page.Issues.ToArray())), token);
                    }
                    bool mayAdvance = contiguous || job.AllowReceiptedSourceGaps && exhaustive;
                    DateTimeOffset next = mayAdvance && pageEnd > Current.NextOpenUtc ? pageEnd : Current.NextOpenUtc;
                    Save(Current with
                    {
                        NextOpenUtc = next,
                        HasSourceGaps = Current.HasSourceGaps || absent.Count != 0,
                        ReservedNetworkBytes = Current.ReservedNetworkBytes - transport.MaximumResponseBytes
                            + (page.PayloadBytes ?? transport.MaximumResponseBytes)
                    }, bars, token);
                    if (!mayAdvance) throw new HistorySourceException(null, null, true);
                    break;
                }
                catch (HistorySourceException exception) when (exception.Transient && attempt < limits.MaximumRestAttempts)
                {
                    await DelayAsync(attempt, token).ConfigureAwait(false);
                }
            }
            start = pageEnd;
        }
    }

    private void RequireUpdate(HistoryMarketUpdate update)
    {
        HistoryBarRevision bar = update.Revision;
        if (bar.Key.Series != job.Series || !job.Range.Contains(bar.Key.OpenUtc) || bar.EndExclusiveUtc > job.Range.EndExclusiveUtc
            || (update.IsClosed && (bar.EndExclusiveUtc > update.ReceivedAt || bar.EndExclusiveUtc > update.ExchangeAt)))
            throw new InvalidDataException("History WS update escaped the fixed job/close boundary.");
    }

    private void Reserve(bool message, CancellationToken token)
    {
        int bytes = message ? transport.MaximumMessageBytes : transport.MaximumResponseBytes;
        if ((!message && Current.Requests >= limits.MaximumRequests) || (message && Current.Messages >= limits.MaximumMessages)
            || Current.ReservedNetworkBytes > limits.MaximumNetworkBytes - bytes)
            throw new IOException("history-network-budget");
        Save(Current with
        {
            Requests = Current.Requests + (message ? 0 : 1),
            Messages = Current.Messages + (message ? 1 : 0),
            ReservedNetworkBytes = Current.ReservedNetworkBytes + bytes
        }, [], token);
    }

    private Task DelayAsync(int attempt, CancellationToken token)
    {
        double factor = Math.Min(16, Math.Pow(2, Math.Min(attempt - 1, 4)));
        // Bounded deterministic jitter is job-scoped and reproducible across recovery.
        int jitter = Convert.ToInt32(JobId[..2], 16) % 101;
        return Task.Delay(TimeSpan.FromMilliseconds(limits.RetryDelay.TotalMilliseconds * factor + jitter), clock, token);
    }

    private HistoryCoverageState Save(HistorySyncProgress next, IEnumerable<HistoryBarRevision> bars, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long rootBytes = 0;
        int files = 0;
        EnumerationOptions enumeration = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string file in Directory.EnumerateFiles(root, "*", enumeration))
        {
            rootBytes = checked(rootBytes + new FileInfo(file).Length);
            if (++files > 4096) throw new IOException("history-root-file-budget");
            if (rootBytes > limits.MaximumRootBytes) throw new IOException("history-root-disk-budget");
        }
        List<HistoryBarRevision> retained = [];
        foreach (HistoryBarRevision bar in bars)
        {
            // First receipt per transport+value revision; archive/REST/WS provenance remains distinguishable.
            HistoryBarRevision? existing = store.ReadRevisions(bar.Key, token).FirstOrDefault(b => b.RevisionHash == bar.RevisionHash);
            if (existing is null || bar.Sources.Any(s => !existing.Sources.Any(p => p.Kind == s.Kind))) retained.Add(bar);
        }
        next = next with { CheckpointVersion = checked(Current.CheckpointVersion + 1) };
        string cursor = CoreJsonSerializer.Serialize(next);
        string commitId = Hash(scope + ":" + cursor);
        HistoryCommitReceipt receipt = store.Commit(new(commitId, scope, Current.CheckpointVersion, cursor,
            job.Series, job.Range, new(retained), null), token);
        Volatile.Write(ref current, next); changed?.Invoke(next);
        HistoryCoverageState coverage = store.ReadCoverage(receipt.CoverageId, job.Series, job.Range).State;
        if (next.State != HistoryJobState.Failed && coverage == HistoryCoverageState.Conflict && job.SourceResolutionApproval is { } approval)
        {
            store.ResolveRestConflicts(job.Series, job.Range, approval, clock.GetUtcNow(), token);
            coverage = store.ReadCurrentCoverage(job.Series, job.Range, token).State;
        }
        if (next.State != HistoryJobState.Failed && coverage is HistoryCoverageState.Conflict or HistoryCoverageState.Corrupt)
            throw new InvalidDataException("History coverage is not complete and conflict-free.");
        return coverage;
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
