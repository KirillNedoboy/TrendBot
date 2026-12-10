using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Exchange.Binance.History;
using TradingBot.Infrastructure.History;

namespace TradingBot.App.History;

public sealed record HistoryCampaignSource(HistoryMarketProduct Product, DateTimeOffset FirstAvailableHourlyUtc, string EvidenceHash);
public sealed record HistoryCampaignConfiguration(string Version, string Instrument, string DataRoot, string RepositoryRoot,
    string ApprovalId, DateTimeOffset ApprovedAt, string TermsVersion, bool TermsAndEligibilityConfirmed,
    DateTimeOffset CutoffUtc, HistoryCampaignSource[] Sources, long MaximumDatabaseBytes, long MaximumRootBytes,
    long MinimumFreeBytes, int MaximumRequests, long MaximumNetworkBytes, TimeSpan MaximumDuration);
public sealed record HistoryCampaignProgress(string Version, string CampaignId, string State, DateTimeOffset StartedAt,
    int NextArtifact, int ReservedRequests, long ReservedNetworkBytes, long CheckpointVersion, string? FailureCode,
    DateTimeOffset? TargetCutoffUtc = null);

/// <summary>Fixed-cutoff monthly/daily campaign; bounded artifacts and nested REST jobs share a durable campaign budget.</summary>
public sealed class HistoryCampaign
{
    private static readonly string[] NativeIntervals = ["1h", "1d"];
    private static readonly string[] GrantedIntervals = ["1h", "1d", "4h", "1w", "1M"];
    private readonly HistoryCampaignConfiguration config;
    private readonly HistoryCampaignAmendment? amendment;
    private readonly TimeProvider clock;
    private readonly Func<HttpMessageHandler>? archiveHandlers;
    private readonly IHistoryPublicSource? suppliedRest;
    private readonly HistoryAccessPolicy policy;
    private readonly MarketSeriesKey[] series;
    private readonly HistoryArchiveKey[] artifacts;
    private readonly HistoryTransportOptions transport = new(128, 131072, 4096, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
    public string Identity { get; }
    public HistoryAccessPolicy Policy => policy;

    public HistoryCampaign(HistoryCampaignConfiguration config, TimeProvider? clock = null,
        Func<HttpMessageHandler>? archiveHandlers = null, IHistoryPublicSource? rest = null, HistoryCampaignAmendment? amendment = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        this.clock = clock ?? TimeProvider.System;
        if (config.Version != "history-campaign-v1" || !config.TermsAndEligibilityConfirmed
            || config.Instrument is not ("BTCUSDT" or "ETHUSDT" or "SOLUSDT" or "BNBUSDT" or "XRPUSDT")
            || config.Sources.Length != 2 || config.Sources.Select(s => s.Product).Distinct().Count() != 2
            || config.MaximumRequests is < 1 or > 1024 || config.MaximumNetworkBytes is <= 0 or > 32 * 1024 * 1024
            || config.MaximumDuration <= TimeSpan.Zero || config.MaximumDuration > TimeSpan.FromHours(1)
            || config.CutoffUtc > this.clock.GetUtcNow() || config.ApprovedAt > this.clock.GetUtcNow()
            || config.MaximumDatabaseBytes > 1536L * 1024 * 1024 || config.MaximumRootBytes > 2L * 1024 * 1024 * 1024)
            throw new ArgumentException("Campaign requires explicit approved sources, cutoff and bounded resources.", nameof(config));
        ArgumentException.ThrowIfNullOrWhiteSpace(config.ApprovalId); ArgumentException.ThrowIfNullOrWhiteSpace(config.TermsVersion);
        foreach (HistoryCampaignSource source in config.Sources)
        {
            new BarInterval("1h").RequireBoundary(source.FirstAvailableHourlyUtc);
            if (source.FirstAvailableHourlyUtc >= config.CutoffUtc || source.EvidenceHash.Length != 64
                || !source.EvidenceHash.All(Uri.IsHexDigit)) throw new ArgumentException("Missing earliest-available source evidence.", nameof(config));
        }
        this.config = config; this.archiveHandlers = archiveHandlers; suppliedRest = rest;
        this.amendment = amendment;
        series = (from source in config.Sources
                  from interval in NativeIntervals
                  select new MarketSeriesKey("BINANCE", source.Product, config.Instrument, new(interval), HistorySeriesKind.Native, BarInterval.CalendarVersion)).ToArray();
        DateTimeOffset accessEnd = new(config.CutoffUtc.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        if (amendment?.AccessEndUtc is { } extendedEnd)
        {
            DateTimeOffset approvedDayEnd = new(amendment.ApprovedAt.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
            if (extendedEnd < accessEnd || extendedEnd > approvedDayEnd || extendedEnd.Offset != TimeSpan.Zero || extendedEnd.TimeOfDay != TimeSpan.Zero)
                throw new ArgumentException("Amended market access must end at an approved UTC day boundary.", nameof(amendment));
            accessEnd = extendedEnd;
        }
        List<HistoryAccessGrant> grants = [];
        foreach (HistoryCampaignSource source in config.Sources)
        {
            DateTimeOffset floor = new(source.FirstAvailableHourlyUtc.Year, source.FirstAvailableHourlyUtc.Month, 1, 0, 0, 0, TimeSpan.Zero);
            foreach (string interval in GrantedIntervals)
                grants.Add(new(new("BINANCE", source.Product, config.Instrument, new(interval), interval is "1h" or "1d" ? HistorySeriesKind.Native : HistorySeriesKind.Derived, BarInterval.CalendarVersion), new(floor.AddDays(-7), accessEnd)));
        }
        policy = new(grants, []);
        List<HistoryArchiveKey> plan = [];
        foreach (MarketSeriesKey item in series)
        {
            DateTimeOffset first = First(item);
            DateOnly month = new(first.Year, first.Month, 1), lastMonth = new(config.CutoffUtc.Year, config.CutoffUtc.Month, 1);
            while (month < lastMonth) { plan.Add(new(item, HistoryArchivePeriod.Monthly, month)); month = month.AddMonths(1); }
            for (DateOnly day = month; day < DateOnly.FromDateTime(config.CutoffUtc.UtcDateTime); day = day.AddDays(1))
                if (day >= DateOnly.FromDateTime(first.UtcDateTime)) plan.Add(new(item, HistoryArchivePeriod.Daily, day));
        }
        artifacts = plan.ToArray();
        if (artifacts.Length > 1024) throw new ArgumentException("Campaign artifact plan exceeds its bound.", nameof(config));
        Identity = Hash(CoreJsonSerializer.Serialize(config));
    }

    public Task<HistoryLibraryCatalog> RunAsync(CancellationToken cancellationToken = default) => RunAsync(false, cancellationToken);
    public Task<HistoryLibraryCatalog> RefreshAsync(CancellationToken cancellationToken = default) => RunAsync(true, cancellationToken);

    private async Task<HistoryLibraryCatalog> RunAsync(bool refreshTail, CancellationToken cancellationToken)
    {
        HistoryStorageOptions storage = new(config.DataRoot, config.RepositoryRoot, config.MaximumDatabaseBytes,
            config.MinimumFreeBytes, 128, 1024, 4096, 32, 65536, 8 * 1024 * 1024);
        using SqliteHistoryStore store = SqliteHistoryStore.OpenWriter(storage, policy);
        string scope = "campaign:" + Identity;
        HistoryCheckpoint? saved = store.GetCheckpoint(scope);
        HistoryCampaignProgress progress = saved is null ? new("history-campaign-progress-v1", Identity, "Running", clock.GetUtcNow(), 0, 0, 0, 0, null)
            : CoreJsonSerializer.Deserialize<HistoryCampaignProgress>(saved.Cursor);
        if (progress.CampaignId != Identity || progress.CheckpointVersion != (saved?.Version ?? 0)) throw new InvalidDataException("Invalid campaign checkpoint.");
        string catalogPath = Path.Combine(config.DataRoot, "catalog.json");
        HistoryLibraryCatalog? previousCatalog = File.Exists(catalogPath) ? HistoryLibraryCatalog.Read(catalogPath) : null;
        if (previousCatalog is not null && previousCatalog.LibraryId != Identity) throw new InvalidDataException("Campaign catalog identity mismatch.");
        if (progress.State == "Completed" && !refreshTail) return previousCatalog ?? throw new InvalidDataException("Completed campaign has no catalog.");
        DateTimeOffset targetCutoff = progress.TargetCutoffUtc ?? config.CutoffUtc;
        if (refreshTail && progress.State == "Completed") targetCutoff = clock.GetUtcNow();
        else if (refreshTail && progress.TargetCutoffUtc is null) throw new InvalidOperationException("Accept the initial campaign before refreshing its tail.");
        if (targetCutoff > clock.GetUtcNow()) throw new InvalidDataException("Campaign cutoff is in the future.");
        foreach (MarketSeriesKey item in series) policy.RequireAllowed(item, new(First(item), item.Interval.Floor(targetCutoff)));
        if (refreshTail && previousCatalog is not null
            && previousCatalog.Series.All(s => s.ClosedThroughUtc >= s.Series.Interval.Floor(targetCutoff))) return previousCatalog;
        if (progress.State == "Cancelled") throw new InvalidOperationException("Campaign was durably cancelled.");
        DateTimeOffset expires = progress.StartedAt + config.MaximumDuration;
        bool allowGaps = false;
        long maximumNetworkBytes = config.MaximumNetworkBytes;
        int maximumRequests = config.MaximumRequests;
        if (amendment is not null)
        {
            DateTimeOffset maximumDeadline = expires.AddHours(1) > amendment.ApprovedAt.AddHours(1)
                ? expires.AddHours(1) : amendment.ApprovedAt.AddHours(1);
            if (amendment.Version != "history-campaign-amendment-v1" || amendment.CampaignId != Identity
                || string.IsNullOrWhiteSpace(amendment.ApprovalId) || amendment.ApprovedAt > clock.GetUtcNow()
                || amendment.AbsoluteDeadlineUtc < expires || amendment.AbsoluteDeadlineUtc > maximumDeadline
                || (amendment.MaximumNetworkBytes is { } amendedBytes && (amendedBytes < config.MaximumNetworkBytes || amendedBytes > 64L * 1024 * 1024))
                || (amendment.MaximumRequests is { } amendedRequests && (amendedRequests < config.MaximumRequests || amendedRequests > 1088))
                || amendment.SourceResolutionPolicy is not (null or "official-rest-priority-v1"))
                throw new InvalidDataException("Campaign amendment does not match the retained identity/deadline/network envelope.");
            store.SaveEvidence("campaign-approvals", CoreJsonSerializer.Serialize(amendment), cancellationToken);
            expires = amendment.AbsoluteDeadlineUtc; allowGaps = amendment.AllowReceiptedSourceGaps;
            maximumNetworkBytes = amendment.MaximumNetworkBytes ?? maximumNetworkBytes;
            maximumRequests = amendment.MaximumRequests ?? maximumRequests;
        }
        TimeSpan remaining = expires - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) throw new IOException("Campaign absolute duration budget exhausted.");
        using CancellationTokenSource deadline = new(remaining, clock);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        CancellationToken token = linked.Token;
        using BinanceHistoryPublicSource? ownedRest = suppliedRest is null ? new(policy, transport, clock: clock) : null;
        IHistoryPublicSource rest = suppliedRest ?? ownedRest!;
        HistoryArchiveAuthorization authorization = new(config.ApprovalId, config.ApprovedAt, config.TermsVersion, true, true, policy);
        HashSet<(string SeriesId, DateTimeOffset OpenUtc)> knownGaps = [];
        LoadGaps();
        HistorySourceResolutionApproval? resolutionApproval = amendment?.SourceResolutionPolicy is { } resolutionPolicy
            ? new(resolutionPolicy, amendment.ApprovalId, amendment.ApprovedAt) : null;
        try
        {
            Save(progress with { State = "Running", FailureCode = null, TargetCutoffUtc = targetCutoff });
            if (resolutionApproval is not null)
                foreach (MarketSeriesKey item in series)
                    store.ResolveRestConflicts(item, new(First(item), item.Interval.Floor(targetCutoff)), resolutionApproval, clock.GetUtcNow(), token);
            foreach (HistoryArchiveRejection rejected in store.ListEvidence("archive-rejections")
                .Select(file => CoreJsonSerializer.Deserialize<HistoryArchiveRejection>(store.ReadEvidence(file)))
                .GroupBy(r => (r.Key.Identity, r.Sha256)).Select(g => g.MinBy(r => r.RetrievedAt)!))
                await store.RecoverArchiveAsync(rejected, Clip(rejected.Key), resolutionApproval, clock.GetUtcNow(), token).ConfigureAwait(false);
            for (int index = progress.NextArtifact; index < artifacts.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                HistoryArchiveKey key = artifacts[index];
                HistoryArchiveImportResult? result = await AcquireAsync(key).ConfigureAwait(false);
                // Missing/rejected artifacts are not normalized into accepted candles; repair uses independent REST receipts.
                if (result?.Receipt.State == HistoryArchiveState.Missing404)
                    await RepairAsync(key.Series, Clip(key)).ConfigureAwait(false);
                if (result?.Coverage.State == HistoryCoverageState.Corrupt || result?.Coverage.State == HistoryCoverageState.Conflict
                    && (resolutionApproval is null || store.ReadUnresolvedConflicts(key.Series, Clip(key), token).Count != 0))
                    throw new InvalidDataException("Campaign retains an unresolved source conflict/corruption.");
                // Repair only actual holes, not an unavailable pre-listing prefix or every successful month.
                await RepairHolesAsync(key.Series, Clip(key)).ConfigureAwait(false);
                Save(progress with { NextArtifact = index + 1 });
            }
            foreach (MarketSeriesKey item in series)
            {
                DateTimeOffset end = item.Interval.Floor(targetCutoff);
                DateTimeOffset today = new(config.CutoffUtc.UtcDateTime.Date, TimeSpan.Zero);
                DateTimeOffset start = First(item) > today ? First(item) : today;
                if (previousCatalog?.Series.SingleOrDefault(s => s.Series == item) is { } previousSeries)
                {
                    if (previousSeries.ClosedThroughUtc >= end) continue;
                    start = previousSeries.ClosedThroughUtc > First(item)
                        ? item.Interval.Floor(previousSeries.ClosedThroughUtc.AddTicks(-1)) : First(item);
                }
                if (start < end) await RepairAsync(item, new(start, end)).ConfigureAwait(false);
            }
            List<HistoryLibrarySeries> coverage = [];
            foreach (MarketSeriesKey item in series)
            {
                HistoryTimeRange range = new(First(item), item.Interval.Floor(targetCutoff));
                HistoryLibrarySeries? prior = previousCatalog?.Series.SingleOrDefault(s => s.Series == item);
                using IncrementalHash? prefix = prior is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                HistoryPageCursor? cursor = null; long actual = 0; DateTimeOffset expected = range.StartUtc;
                using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                do
                {
                    HistoryPage page = store.ReadPage(item, range, 1024, cursor, token);
                    foreach (HistoryBarRevision bar in page.Bars)
                    {
                        RequireKnownGap(item, expected, bar.Key.OpenUtc);
                        expected = bar.EndExclusiveUtc; actual++;
                        byte[] revision = Encoding.ASCII.GetBytes(bar.RevisionHash);
                        hash.AppendData(revision);
                        if (prior is not null && bar.EndExclusiveUtc <= prior.ClosedThroughUtc) prefix!.AppendData(revision);
                    }
                    cursor = page.Next;
                } while (cursor is not null);
                RequireKnownGap(item, expected, range.EndExclusiveUtc);
                bool complete = actual == item.Interval.CountBars(range);
                bool reusePrefix = prior is not null && Convert.ToHexStringLower(prefix!.GetHashAndReset()) == prior.RevisionSetHash;
                // Pin monthly native datasets once. Replay/derived viewports reuse these, not mutable accepted rows.
                List<HistoryLibraryChunk> chunks = [];
                DateTimeOffset chunkStart = range.StartUtc;
                while (chunkStart < range.EndExclusiveUtc)
                {
                    DateTimeOffset nextMonth = new DateTimeOffset(chunkStart.Year, chunkStart.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
                    DateTimeOffset chunkEnd = nextMonth < range.EndExclusiveUtc ? nextMonth : range.EndExclusiveUtc;
                    HistoryTimeRange chunkRange = new(chunkStart, chunkEnd);
                    HistoryLibraryChunk? pinned = prior?.Chunks.FirstOrDefault(c => c.Range == chunkRange);
                    if (pinned is not null && MatchesPinned(item, pinned, reusePrefix))
                    { chunks.Add(pinned); chunkStart = chunkEnd; continue; }
                    HistorySlice frozen = store.Freeze(item, chunkRange, new(new(targetCutoff), long.MaxValue),
                        HistoryAvailabilityMode.Modeled, cancellationToken: token);
                    if (frozen.Coverage.State != HistoryCoverageState.Complete && !(allowGaps
                        && frozen.Coverage.State is HistoryCoverageState.Partial or HistoryCoverageState.Unknown))
                        throw new InvalidDataException("Pinned native month has unexplained incomplete coverage.");
                    chunks.Add(new(frozen.DatasetId, chunkRange));
                    chunkStart = chunkEnd;
                }
                coverage.Add(new(item, range.StartUtc, config.Sources.Single(s => s.Product == item.Product).EvidenceHash,
                    range.EndExclusiveUtc, item.Interval.CountBars(range), actual, Convert.ToHexStringLower(hash.GetHashAndReset()),
                    complete ? HistoryCoverageState.Complete : HistoryCoverageState.Partial, chunks.ToArray()));
            }
            string[] qualityEvidence = store.ListEvidence("archive-rejections").Concat(store.ListEvidence("archive-quality"))
                .Concat(store.ListEvidence("rest-quality")).Concat(store.ListEvidence("source-resolutions")).ToArray();
            HistoryLibraryCatalog catalog = new("history-library-v1", Identity, storage.DataRoot, storage.RepositoryRoot,
                storage.MaximumDatabaseBytes, storage.MinimumFreeBytes, clock.GetUtcNow(), policy.Grants.ToArray(), [], coverage.ToArray(),
                coverage.All(s => s.Coverage == HistoryCoverageState.Complete) ? "CompleteAtFixedCutoff" : "AcquisitionCompleteWithSourceGaps", qualityEvidence);
            store.CheckpointWal(token); CheckRoot(); catalog.Publish();
            Save(progress with { State = "Completed" });
            return catalog;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or OperationCanceledException or System.Text.Json.JsonException or HttpRequestException)
        {
            Save(progress with { State = exception is OperationCanceledException ? "Paused" : "Failed", FailureCode = exception.GetType().Name });
            throw;
        }

        async Task<HistoryArchiveImportResult?> AcquireAsync(HistoryArchiveKey key)
        {
            const int maximumBytes = 2 * 1024 * 1024 + 4096;
            int requests = progress.ReservedRequests; long bytes = progress.ReservedNetworkBytes;
            Reserve(2, maximumBytes);
            await Task.Delay(TimeSpan.FromSeconds(1), clock, token).ConfigureAwait(false);
            // One artifact is a resumable <=2 GET sub-batch, within the approved <=20 GET / five-minute bound.
            HistoryArchiveOptions options = new() { MaximumRequests = 2, MaximumArtifacts = 1, MaximumCacheBytes = 32 * 1024 * 1024 };
            using BinanceHistoryArchiveImporter importer = new(store, authorization, options, clock, archiveHandlers?.Invoke());
            HistoryArchiveImportResult? result;
            try { result = await importer.ImportAsync(key, cancellationToken: token).ConfigureAwait(false); }
            catch (InvalidDataException failure) when (failure.Data[HistoryArchiveRejectionData.Rejection] is HistoryArchiveRejection rejected
                && rejected.Key == key && rejected.AccessPolicyId == policy.Identity)
            {
                await store.RecoverArchiveAsync(rejected, Clip(key), resolutionApproval, clock.GetUtcNow(), token).ConfigureAwait(false);
                result = null; // Only valid original rows survive; rejected raw clocks and ZIP remain evidence.
            }
            Save(progress with { ReservedRequests = requests + importer.Metrics.Requests, ReservedNetworkBytes = bytes + importer.Metrics.NetworkBytes });
            if (result?.Coverage.State == HistoryCoverageState.Conflict && resolutionApproval is not null)
                store.ResolveRestConflicts(key.Series, Clip(key), resolutionApproval, clock.GetUtcNow(), token);
            if (result?.Coverage.State == HistoryCoverageState.Corrupt || result?.Coverage.State == HistoryCoverageState.Conflict
                && store.ReadUnresolvedConflicts(key.Series, Clip(key), token).Count != 0)
                throw new InvalidDataException("Archive conflict/corruption retained; campaign cannot certify coverage.");
            return result;
        }
        async Task RepairAsync(MarketSeriesKey item, HistoryTimeRange range)
        {
            if (allowGaps && AllKnownGaps(item, range)) return;
            long bars = item.Interval.CountBars(range);
            int maximumRequests = checked((int)((bars + transport.PageBars - 1) / transport.PageBars) + 2);
            int beforeRequests = progress.ReservedRequests; long beforeBytes = progress.ReservedNetworkBytes;
            Reserve(maximumRequests, (long)maximumRequests * transport.MaximumResponseBytes);
            HistorySyncLimits bounds = new(maximumRequests, 1, 1, (long)maximumRequests * transport.MaximumResponseBytes,
                config.MaximumDuration, 1, TimeSpan.FromSeconds(1), config.MaximumRootBytes);
            HistoryCoordinator coordinator = new(store, rest, new(item, range, range.EndExclusiveUtc, false, false, allowGaps, resolutionApproval),
                policy, transport, bounds, config.ApprovalId, clock);
            int already = coordinator.Current.Requests;
            long alreadyBytes = coordinator.Current.ReservedNetworkBytes;
            HistorySyncProgress repaired = await coordinator.RunAsync(token).ConfigureAwait(false);
            if (repaired.State is not (HistoryJobState.Completed or HistoryJobState.CompletedWithGaps))
                throw new InvalidDataException("Campaign REST repair failed: " + repaired.FailureCode);
            LoadGaps();
            int used = repaired.Requests - already;
            Save(progress with
            {
                ReservedRequests = beforeRequests + used,
                ReservedNetworkBytes = beforeBytes + repaired.ReservedNetworkBytes - alreadyBytes
            });
        }
        async Task RepairHolesAsync(MarketSeriesKey item, HistoryTimeRange range)
        {
            HistoryBarRevision[] bars = store.ReadPage(item, range, 1024, cancellationToken: token).Bars.ToArray();
            DateTimeOffset expected = range.StartUtc;
            foreach (HistoryBarRevision bar in bars)
            {
                if (bar.Key.OpenUtc > expected) await RepairAsync(item, new(expected, bar.Key.OpenUtc)).ConfigureAwait(false);
                expected = bar.EndExclusiveUtc;
            }
            if (expected < range.EndExclusiveUtc) await RepairAsync(item, new(expected, range.EndExclusiveUtc)).ConfigureAwait(false);
        }
        bool MatchesPinned(MarketSeriesKey item, HistoryLibraryChunk chunk, bool sameValues)
        {
            HistorySnapshotInput previous = store.ReadSnapshotInput(chunk.DatasetId, item, chunk.Range);
            if (!previous.Resolutions.Select(r => r.Id).SequenceEqual(store.ReadResolutionEvidence(item, chunk.Range, token).Select(r => r.Id), StringComparer.Ordinal))
                return false;
            if (sameValues) return true;
            HistoryPage current = store.ReadPage(item, chunk.Range, 1024, cancellationToken: token);
            return previous.Slice.Bars.Select(b => b.Revision.RevisionHash).SequenceEqual(current.Bars.Select(b => b.RevisionHash), StringComparer.Ordinal);
        }
        void LoadGaps()
        {
            foreach (string file in store.ListEvidence("rest-quality"))
            {
                HistoryRestQualityReceipt receipt = CoreJsonSerializer.Deserialize<HistoryRestQualityReceipt>(store.ReadEvidence(file));
                if (receipt.Version != "history-rest-quality-v1") throw new InvalidDataException("Source-quality receipt version mismatch.");
                policy.RequireAllowed(receipt.Series, receipt.Range);
                foreach (HistoryRestIssue issue in receipt.Issues) knownGaps.Add((receipt.Series.Identity, issue.OpenUtc));
            }
        }
        bool AllKnownGaps(MarketSeriesKey item, HistoryTimeRange range)
        {
            for (DateTimeOffset open = range.StartUtc; open < range.EndExclusiveUtc; open = item.Interval.EndExclusive(open))
                if (!knownGaps.Contains((item.Identity, open))) return false;
            return true;
        }
        void RequireKnownGap(MarketSeriesKey item, DateTimeOffset start, DateTimeOffset end)
        {
            if (start > end) throw new InvalidDataException("Campaign contains unordered bars.");
            for (DateTimeOffset open = start; open < end; open = item.Interval.EndExclusive(open))
                if (!allowGaps || !knownGaps.Contains((item.Identity, open)))
                    throw new InvalidDataException("Campaign contains a gap without approved source evidence.");
        }
        void Reserve(int requests, long bytes)
        {
            if (progress.ReservedRequests > maximumRequests - requests || progress.ReservedNetworkBytes > maximumNetworkBytes - bytes)
                throw new IOException("Campaign global network budget exhausted.");
            Save(progress with { ReservedRequests = progress.ReservedRequests + requests, ReservedNetworkBytes = progress.ReservedNetworkBytes + bytes });
        }
        void Save(HistoryCampaignProgress next)
        {
            CheckRoot();
            next = next with { CheckpointVersion = checked(progress.CheckpointVersion + 1) };
            string json = CoreJsonSerializer.Serialize(next);
            MarketSeriesKey checkpointSeries = series[0]; DateTimeOffset open = First(checkpointSeries);
            store.Commit(new(Hash(scope + json), scope, progress.CheckpointVersion, json, checkpointSeries,
                new(open, checkpointSeries.Interval.EndExclusive(open)), new([]), null), CancellationToken.None);
            progress = next;
        }
        void CheckRoot()
        {
            long bytes = 0; int files = 0;
            foreach (string file in Directory.EnumerateFiles(config.DataRoot, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                bytes = checked(bytes + new FileInfo(file).Length);
                if (++files > 4096 || bytes > config.MaximumRootBytes) throw new IOException("Campaign disk/file envelope exhausted.");
            }
        }
    }

    private DateTimeOffset First(MarketSeriesKey item)
    {
        DateTimeOffset first = config.Sources.Single(s => s.Product == item.Product).FirstAvailableHourlyUtc;
        return item.Interval.Floor(first);
    }
    private HistoryTimeRange Clip(HistoryArchiveKey key) => new(First(key.Series) > key.Range.StartUtc ? First(key.Series) : key.Range.StartUtc,
        key.Range.EndExclusiveUtc < key.Series.Interval.Floor(config.CutoffUtc) ? key.Range.EndExclusiveUtc : key.Series.Interval.Floor(config.CutoffUtc));
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
