using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

/// <summary>Sequential bounded archive acquisition only; not a sync worker, REST/WS adapter or Signal feed.</summary>
public sealed partial class BinanceHistoryArchiveImporter : IDisposable
{
    private readonly SqliteHistoryStore store;
    private readonly HistoryArchiveAuthorization authorization;
    private readonly HistoryArchiveOptions options;
    private readonly TimeProvider clock;
    private readonly HttpClient http;
    private readonly CancellationTokenSource lifetime;
    private bool disposed;

    public BinanceHistoryArchiveImporter(SqliteHistoryStore store, HistoryArchiveAuthorization authorization,
        HistoryArchiveOptions options, TimeProvider? clock = null, HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(store); ArgumentNullException.ThrowIfNull(authorization); ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        this.store = store; this.authorization = authorization; this.options = options; this.clock = clock ?? TimeProvider.System;
        http = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        lifetime = new(options.RunTimeout, this.clock);
    }

    public async Task<HistoryArchiveImportResult> ImportAsync(HistoryArchiveKey key, bool revalidate = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using CancellationTokenSource call = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await store.ArchiveGate.WaitAsync(call.Token).ConfigureAwait(false);
        try { return await ImportCoreAsync(key, revalidate, call.Token).ConfigureAwait(false); }
        finally { store.ArchiveGate.Release(); }
    }

    public async Task<ImmutableValueList<HistoryArchiveImportResult>> ImportRangeAsync(MarketSeriesKey series, HistoryTimeRange range,
        bool revalidate = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ImmutableValueList<HistoryArchiveKey> plan = HistoryArchivePlan.Create(series, range, authorization.AccessPolicy, options.MaximumArtifacts);
        foreach (HistoryArchiveKey key in plan) ValidateAccess(key, cancellationToken);
        using CancellationTokenSource call = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        await store.ArchiveGate.WaitAsync(call.Token).ConfigureAwait(false);
        try
        {
            List<HistoryArchiveImportResult> results = [];
            foreach (HistoryArchiveKey key in plan)
            {
                HistoryArchiveImportResult result = await ImportCoreAsync(key, revalidate, call.Token).ConfigureAwait(false);
                int monthIndex = results.Count;
                results.Add(result);
                if (key.Period != HistoryArchivePeriod.Monthly || result.Coverage.State == HistoryCoverageState.Complete) continue;
                // Only absent days/rows, never a 404 => listing inference. All fallback files remain inside the allowed month.
                for (DateOnly date = key.Date; date < key.Date.AddMonths(1); date = date.AddDays(1))
                {
                    HistoryArchiveKey daily = new(series, HistoryArchivePeriod.Daily, date);
                    if (store.CurrentArchiveCoverage(daily, call.Token).ActualBars == series.Interval.CountBars(daily.Range)) continue;
                    results.Add(await ImportCoreAsync(daily, revalidate, call.Token).ConfigureAwait(false));
                }
                results[monthIndex] = result with { Coverage = store.CurrentArchiveCoverage(key, call.Token) };
            }
            return new(results);
        }
        finally { store.ArchiveGate.Release(); }
    }

    private void ValidateAccess(HistoryArchiveKey key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        authorization.AccessPolicy.RequireAllowed(key.Series, key.Range);
        if (authorization.ApprovedAt > clock.GetUtcNow() || key.Range.EndExclusiveUtc > clock.GetUtcNow())
            throw new InvalidOperationException("Only authorized closed archive periods may be accessed.");
        store.RequireArchiveAccess(key, token);
        if (options.BatchRows > store.ArchivePaths.Options.MaximumBatchBars || key.Series.Interval.CountBars(key.Range) > options.MaximumRows)
            throw new InvalidOperationException("Import/store row budgets must cover the declared archive and batch.");
    }

    private async Task<HistoryArchiveImportResult> ImportCoreAsync(HistoryArchiveKey key, bool revalidate, CancellationToken token)
    {
        ValidateAccess(key, token);
        if (artifacts == options.MaximumArtifacts) throw new InvalidOperationException("Archive artifact budget exhausted; narrow the range or explicitly resume.");
        artifacts++;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(options.RequestTimeout);
        token = deadline.Token;
        HistoryArchiveReceipt? latest = store.GetArchiveReceipt(key);
        if (latest?.State == HistoryArchiveState.Missing404 && clock.GetUtcNow() < latest.RetryAt)
            return new(latest, 0, store.CurrentArchiveCoverage(key, token));
        if (latest?.State == HistoryArchiveState.Verified && !revalidate)
            return await ImportCachedAsync(latest, token).ConfigureAwait(false);
        PrepareCache(key);
        string? checksum = await FetchChecksumAsync(key, token).ConfigureAwait(false);
        if (checksum is null) return Missing(key, null, null, "checksum", token);
        string hash = ChecksumHash(checksum, key);
        HistoryArchiveReceipt? original = store.FindArchiveContent(key, hash);
        if (original is not null)
        {
            HistoryArchiveReceipt checkedAgain = original with
            {
                CheckedAt = clock.GetUtcNow(),
                Checksum = checksum,
                ApprovalId = authorization.ApprovalId,
                TermsVersion = authorization.TermsVersion,
                AccessPolicyId = authorization.AccessPolicy.Identity
            };
            // Validate cached bytes before claiming a successful recheck; do not silently heal missing/corrupt evidence.
            HistoryArchiveParsed cached = await ReadCachedAsync(checkedAgain, token).ConfigureAwait(false);
            store.SaveArchiveReceipt(checkedAgain, token);
            return ImportParsed(checkedAgain, cached, token);
        }
        string temporary = Path.Combine(CacheFolder(), key.Identity + "." + Guid.NewGuid().ToString("N") + ".part");
        DateTimeOffset retrieved = default;
        try
        {
            if (!await DownloadAsync(key, temporary, hash, token).ConfigureAwait(false)) return Missing(key, hash, checksum, "archive", token);
            retrieved = clock.GetUtcNow();
            HistoryArchiveParsed parsed;
            await using (FileStream zip = new(temporary, FileMode.Open, FileAccess.Read, FileShare.Read))
                parsed = await BinanceHistoryArchiveParser.ParseAsync(zip, key, hash, retrieved, options, token).ConfigureAwait(false);
            string target = store.ArchivePaths.Artifact("archive-cache", hash, ".zip", true);
            if (File.Exists(target)) await RequireCacheHashAsync(target, hash, token).ConfigureAwait(false);
            else File.Move(temporary, target, overwrite: false);
            HistoryArchiveReceipt receipt = new(BinanceHistoryArchiveParser.Version, key, HistoryArchiveState.Verified, clock.GetUtcNow(), null,
                hash, checksum, SqliteHistoryStore.ArchiveContentId(key, hash, retrieved), retrieved, new FileInfo(target).Length, parsed.CsvBytes, parsed.Bars.Count,
                authorization.ApprovalId, authorization.TermsVersion, authorization.AccessPolicy.Identity, "archive");
            token.ThrowIfCancellationRequested(); store.SaveArchiveReceipt(receipt, token);
            return ImportParsed(receipt, parsed, token);
        }
        catch (InvalidDataException failure) when (failure.Data[HistoryArchiveRejectionData.RowFault] is HistoryArchiveRowFault)
        {
            HistoryArchiveRowFault fault = (HistoryArchiveRowFault)failure.Data[HistoryArchiveRejectionData.RowFault]!;
            string target = store.ArchivePaths.Artifact("archive-cache", hash, ".zip", true);
            if (File.Exists(target)) await RequireCacheHashAsync(target, hash, token).ConfigureAwait(false);
            else File.Move(temporary, target, overwrite: false);
            HistoryArchiveRejection rejection = new("history-archive-rejection-v1", key, hash, checksum, retrieved,
                fault, authorization.ApprovalId, authorization.TermsVersion, authorization.AccessPolicy.Identity);
            string body = HistoryCodec.Encode(rejection, store.ArchivePaths.Options.MaximumRecordBytes);
            string receipt = store.ArchivePaths.Artifact("archive-rejections", HistoryCodec.Hash(body), ".json", true);
            string staging = receipt + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (FileStream output = new(staging, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(body);
                    await output.WriteAsync(bytes, token).ConfigureAwait(false);
                    output.Flush(true);
                }
                File.Move(staging, receipt, overwrite: false);
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
            failure.Data[HistoryArchiveRejectionData.Rejection] = rejection;
            throw;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private HistoryArchiveImportResult Missing(HistoryArchiveKey key, string? hash, string? checksum, string stage, CancellationToken token)
    {
        DateTimeOffset now = clock.GetUtcNow();
        HistoryArchiveReceipt receipt = new(BinanceHistoryArchiveParser.Version, key, HistoryArchiveState.Missing404, now, now + options.MissingTtl,
            hash, checksum, null, null, 0, 0, 0, authorization.ApprovalId, authorization.TermsVersion, authorization.AccessPolicy.Identity, stage);
        store.SaveArchiveReceipt(receipt, token);
        return new(receipt, 0, store.CurrentArchiveCoverage(key, token));
    }

    private async Task<HistoryArchiveParsed> ReadCachedAsync(HistoryArchiveReceipt receipt, CancellationToken token)
    {
        string path = store.ArchivePaths.Artifact("archive-cache", receipt.Sha256!, ".zip", false);
        await RequireCacheHashAsync(path, receipt.Sha256!, token).ConfigureAwait(false);
        await using FileStream zip = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        HistoryArchiveParsed parsed = await BinanceHistoryArchiveParser.ParseAsync(zip, receipt.Key, receipt.Sha256!, receipt.RetrievedAt!.Value, options, token).ConfigureAwait(false);
        if (zip.Length != receipt.CompressedBytes || parsed.CsvBytes != receipt.CsvBytes || parsed.Bars.Count != receipt.RowCount)
            throw new InvalidDataException("Archive receipt and cached payload disagree.");
        return parsed;
    }

    private async Task<HistoryArchiveImportResult> ImportCachedAsync(HistoryArchiveReceipt receipt, CancellationToken token) =>
        ImportParsed(receipt, await ReadCachedAsync(receipt, token).ConfigureAwait(false), token);

    private HistoryArchiveImportResult ImportParsed(HistoryArchiveReceipt receipt, HistoryArchiveParsed parsed, CancellationToken token)
    {
        string scope = "archive:" + receipt.ContentId;
        HistoryCheckpoint? checkpoint = store.GetCheckpoint(scope);
        int next = 0;
        if (checkpoint is not null)
        {
            HistoryArchiveProgress progress = CoreJsonSerializer.Deserialize<HistoryArchiveProgress>(checkpoint.Cursor);
            if (progress.Version != BinanceHistoryArchiveParser.Version || progress.ContentId != receipt.ContentId || progress.TotalRows != parsed.Bars.Count
                || progress.NextRow <= 0 || progress.NextRow > parsed.Bars.Count) throw new InvalidDataException("Archive checkpoint does not match immutable parsed content.");
            next = progress.NextRow;
        }
        int initial = next;
        while (next < parsed.Bars.Count)
        {
            token.ThrowIfCancellationRequested();
            int end = Math.Min(checked(next + options.BatchRows), parsed.Bars.Count);
            HistoryArchiveProgress progress = new(BinanceHistoryArchiveParser.Version, receipt.ContentId!, end, parsed.Bars.Count);
            string id = HistoryCodec.Hash(CoreJsonSerializer.Serialize(new { receipt.ContentId, Start = next, End = end }));
            HistoryWriteBatch batch = new(id, scope, checkpoint?.Version ?? 0, CoreJsonSerializer.Serialize(progress), receipt.Key.Series,
                receipt.Key.Range, new(parsed.Bars.Skip(next).Take(end - next)), null);
            HistoryCommitReceipt committed = store.Commit(batch, token);
            checkpoint = new(committed.CheckpointVersion, batch.NextCheckpoint, id);
            next = end;
        }
        return new(receipt, next - initial, store.CurrentArchiveCoverage(receipt.Key, token));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true; lifetime.Cancel(); http.Dispose(); lifetime.Dispose();
    }
}
