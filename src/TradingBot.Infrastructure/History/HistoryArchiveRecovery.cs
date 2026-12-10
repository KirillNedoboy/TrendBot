using System.Security.Cryptography;
using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

public sealed record HistoryArchiveRecoveryProgress(string Version, DateTimeOffset SourceRetrievedAt, int NextRow, int TotalRows);
public sealed record HistoryArchiveRecoveryReceipt(string Version, HistoryArchiveKey Key, string Sha256,
    DateTimeOffset SourceRetrievedAt, string AccessPolicyId, int ValidRows, HistoryArchiveRowFault[] RejectedRows);

public sealed partial class SqliteHistoryStore
{
    /// <summary>Explicit partial recovery of checksum-verified evidence; strict archive import remains unchanged.</summary>
    public async Task<int> RecoverArchiveAsync(HistoryArchiveRejection rejection, HistoryTimeRange range,
        HistorySourceResolutionApproval? resolutionApproval, DateTimeOffset resolvedAtUtc, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rejection); ArgumentNullException.ThrowIfNull(range);
        RequireWriter(cancellationToken);
        policy.RequireAllowed(rejection.Key.Series, rejection.Key.Range); policy.RequireAllowed(rejection.Key.Series, range);
        if (rejection.Version != "history-archive-rejection-v1" || !rejection.Key.Range.Contains(range))
            throw new InvalidDataException("Rejected archive recovery scope mismatch.");
        string scope = "archive-recovery:" + HistoryCodec.Hash(CoreJsonSerializer.Serialize(new { rejection.Key, rejection.Sha256, Range = range }));
        HistoryCheckpoint? saved = GetCheckpoint(scope);
        HistoryArchiveRecoveryProgress? progress = saved is null ? null : CoreJsonSerializer.Deserialize<HistoryArchiveRecoveryProgress>(saved.Cursor);
        DateTimeOffset retrieved = progress?.SourceRetrievedAt ?? rejection.RetrievedAt;
        string path = paths.Artifact("archive-cache", rejection.Sha256, ".zip", createDirectory: false);
        HistoryArchiveOptions options = new();
        await using FileStream zip = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (zip.Length > options.MaximumZipBytes || Convert.ToHexStringLower(await SHA256.HashDataAsync(zip, cancellationToken).ConfigureAwait(false)) != rejection.Sha256)
            throw new InvalidDataException("Rejected archive evidence hash/byte mismatch.");
        zip.Position = 0;
        HistoryArchiveAvailable available = await BinanceHistoryArchiveParser.ParseAvailableAsync(zip, rejection.Key, rejection.Sha256,
            retrieved, options, cancellationToken).ConfigureAwait(false);
        HistoryBarRevision[] bars = available.Parsed.Bars.Where(b => range.Contains(b.Key.OpenUtc) && b.EndExclusiveUtc <= range.EndExclusiveUtc).ToArray();
        if (progress is not null && (progress.Version != "history-archive-recovery-v1" || progress.TotalRows != bars.Length
            || progress.NextRow < 0 || progress.NextRow > bars.Length)) throw new InvalidDataException("Archive recovery checkpoint mismatch.");
        SaveEvidence("archive-quality", CoreJsonSerializer.Serialize(new HistoryArchiveRecoveryReceipt("history-archive-recovery-v1",
            rejection.Key, rejection.Sha256, retrieved, policy.Identity, bars.Length, available.RejectedRows.ToArray())), cancellationToken);
        int next = progress?.NextRow ?? 0; long version = saved?.Version ?? 0;
        if (resolutionApproval is not null) ResolveRestConflicts(rejection.Key.Series, range, resolutionApproval, resolvedAtUtc, cancellationToken);
        while (next < bars.Length)
        {
            int end = Math.Min(next + paths.Options.MaximumBatchBars, bars.Length);
            HistoryArchiveRecoveryProgress cursor = new("history-archive-recovery-v1", retrieved, end, bars.Length);
            string body = CoreJsonSerializer.Serialize(cursor);
            HistoryCommitReceipt commit = Commit(new(HistoryCodec.Hash(scope + body), scope, version, body,
                rejection.Key.Series, range, new(bars[next..end]), null), cancellationToken);
            HistoryCoverageState coverage = ReadCoverage(commit.CoverageId, rejection.Key.Series, range).State;
            if (coverage == HistoryCoverageState.Conflict && resolutionApproval is not null)
            {
                ResolveRestConflicts(rejection.Key.Series, range, resolutionApproval, resolvedAtUtc, cancellationToken);
                if (ReadUnresolvedConflicts(rejection.Key.Series, range, cancellationToken).Count != 0)
                    throw new InvalidDataException("Recovered archive retains an unresolved source conflict.");
            }
            else if (coverage is HistoryCoverageState.Conflict or HistoryCoverageState.Corrupt)
                throw new InvalidDataException("Recovered archive retains an unresolved source conflict.");
            version++; next = end;
        }
        return bars.Length;
    }
}
