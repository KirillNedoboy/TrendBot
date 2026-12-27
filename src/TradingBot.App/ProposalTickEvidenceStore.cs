using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Backtesting;

namespace TradingBot.App;

// An interval is evidence to check, never an attestation by virtue of being stored locally.
// The external verifier must bind ALL fields to independently trusted completeness evidence.
internal sealed class ProposalTickEvidenceStore(string directory,
    Func<string, ProposalTickEvidenceStore.Entry, bool>? verifyCompleteInterval = null)
{
    internal const string Rest = "okx-public-rest-instruments";
    internal const string Ws = "okx-public-ws-instruments";
    private const int Limit = 768, MaxBytes = 384 * 1024;
    private const string Identity = "OKX:linear:USDT-SWAP";
    internal sealed record Entry(string Kind, string Source, DateTimeOffset Start, DateTimeOffset End,
        DateTimeOffset KnownAt, decimal? Tick, string? EvidenceSha256);
    private sealed record Ledger(int Version, string Identity, string Instrument, DateTimeOffset? DiscardedThrough, Entry[] Entries);
    private static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 6,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    internal bool ObserveRest(string id, decimal tick, DateTimeOffset observed) => RecordPoint(id, tick, observed, Rest);
    internal bool RecordPoint(string id, decimal tick, DateTimeOffset observed, string source, string? rawSha256 = null) =>
        Append(id, new("point", source, observed, observed, observed, tick, rawSha256));
    internal bool RecordGap(string id, DateTimeOffset start, DateTimeOffset end, DateTimeOffset knownAt) =>
        Append(id, new("gap", Ws, start, end, knownAt, null, null));
    internal bool RecordInterval(string id, DateTimeOffset start, DateTimeOffset end, DateTimeOffset knownAt,
        decimal tick, string evidenceSha256) => Append(id, new("interval", "complete-interval-evidence",
            start, end, knownAt, tick, evidenceSha256));

    internal decimal? Resolve(string symbolOrExactOkxId, DateTimeOffset start, DateTimeOffset close, DateTimeOffset asOf)
    {
        // Local snapshots alone, even a long sequence of identical values, cannot establish continuity.
        if (verifyCompleteInterval is null || !Utc(start) || !Utc(close) || !Utc(asOf) || start >= close || close > asOf)
            return null;
        string? id = Exact(symbolOrExactOkxId);
        if (id is null) return null;
        try
        {
            var path = PathFor(id);
            if (Pending(path)) return null;
            var book = Load(id, path);
            if (book.DiscardedThrough is { } floor && start <= floor) return null;
            var known = book.Entries.Where(e => e.KnownAt <= asOf && e.Start <= close && e.End >= start).ToArray();
            if (known.Any(e => e.Kind == "gap")) return null;
            var intervals = known.Where(e => e.Kind == "interval").OrderBy(e => e.Start).ToArray();
            if (intervals.Length == 0 || intervals[0].Start > start) return null;
            var tick = intervals[0].Tick;
            DateTimeOffset cursor = start;
            foreach (var e in intervals)
            {
                // Reject even a late conflicting attestation or an unverifiable overlap, never pick a winner.
                if (e.Tick != tick || e.Start > cursor || !verifyCompleteInterval(id, e)) return null;
                if (e.End > cursor) cursor = e.End;
            }
            if (cursor < close || known.Any(e => e.Tick != tick) || Pending(path)) return null;
            // An atomic replacement can begin and end during independent verification.
            // A second bounded read detects even a complete intervening publication, without
            // taking a reader lease that could cause us to drop a concurrent producer update.
            var latest = Load(id, path);
            return latest.DiscardedThrough == book.DiscardedThrough &&
                latest.Entries.SequenceEqual(book.Entries) && !Pending(path) ? tick : null;
        }
        catch (Exception ex) when (StorageFailure(ex) || ex is InvalidOperationException or TimeoutException or OperationCanceledException)
        { return null; }
    }

    // A recent *observation* for a new forward model, not interval proof for historical strategies.
    internal decimal? LastObservedTickAt(string symbol, DateTimeOffset at)
    {
        string? id = Exact(symbol);
        if (id is null || !Utc(at)) return null;
        try
        {
            var path = PathFor(id);
            if (Pending(path)) return null;
            var book = Load(id, path);
            if (book.DiscardedThrough is { } floor && at <= floor) return null;
            var last = book.Entries.Where(e => e.KnownAt <= at && e.Kind is "gap" or "point")
                .OrderByDescending(e => e.KnownAt).ToArray();
            if (last.Length == 0 || at - last[0].KnownAt > TimeSpan.FromHours(4) + TimeSpan.FromMinutes(5))
                return null;
            var latest = last.TakeWhile(e => e.KnownAt == last[0].KnownAt).ToArray();
            if (latest.Any(e => e.Kind != "point" || !IsSha(e.EvidenceSha256)) ||
                latest.Any(e => e.Tick != latest[0].Tick) || Pending(path)) return null;
            return latest[0].Tick;
        }
        catch (Exception ex) when (StorageFailure(ex)) { return null; }
    }

    private bool Append(string id, Entry entry)
    {
        if (!ResearchUniverse.Catalog.Contains(id, StringComparer.Ordinal) || !Valid(entry)) return false;
        try
        {
            string path = PathFor(id), pending = path + ".pending", lease = path + ".lock";
            // A lease is per-contract and only serializes this store's writers, not external processes.
            CheckLink(lease);
            using var fileLock = new FileStream(lease, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (Pending(path)) return false;
            var book = Load(id, path);
            if (book.Entries.Contains(entry)) return true; // No byte change on replay.
            if (book.Entries.Length > 0 && entry.KnownAt < book.Entries[^1].KnownAt) return false;
            var entries = book.Entries.Append(entry).ToArray();
            var floor = book.DiscardedThrough;
            if (entries.Length > Limit)
            {
                // Removed gaps or conflicting points must never turn an old query into a success.
                floor = entries[0].KnownAt;
                entries = entries[1..];
            }
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(book with { DiscardedThrough = floor, Entries = entries }, Json);
            if (bytes.Length > MaxBytes) return false;
            // An interrupted write cannot replace the last committed ledger. Do not reclaim unknown files.
            using (var output = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (StorageFailure(ex)) { return false; }
    }

    private string PathFor(string id)
    {
        var root = new DirectoryInfo(directory);
        if (!root.Exists || (root.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Invalid metadata directory.");
        return Path.Combine(root.FullName, "proposal-tick-evidence-" + id + ".json");
    }

    private static Ledger Load(string id, string path)
    {
        CheckLink(path);
        FileStream input;
        try { input = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return new(1, Identity, id, null, []); }
        using (input)
        {
            long length = input.Length;
            if (length is <= 0 or > MaxBytes) throw new InvalidDataException("Invalid metadata file size.");
            var bytes = new byte[(int)length];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1) throw new InvalidDataException("Unstable metadata file.");
            var book = JsonSerializer.Deserialize<Ledger>(bytes, Json);
            if (book is not { Version: 1, Identity: Identity, Entries.Length: <= Limit } || book.Instrument != id
                || book.DiscardedThrough is { } floor && !Utc(floor)) throw new InvalidDataException("Metadata identity mismatch.");
            DateTimeOffset? previous = book.DiscardedThrough;
            foreach (var e in book.Entries)
            {
                if (e is null || !Valid(e) || previous is { } last && e.KnownAt < last)
                    throw new InvalidDataException("Invalid metadata event.");
                previous = e.KnownAt;
            }
            return book;
        }
    }

    private static bool Pending(string ledgerPath)
    {
        try { _ = File.GetAttributes(ledgerPath + ".pending"); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static void CheckLink(string path)
    {
        try { if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked metadata path."); }
        catch (FileNotFoundException) { }
    }
    private static bool Valid(Entry e) => Utc(e.Start) && Utc(e.End) && Utc(e.KnownAt) && e.Start <= e.End && e.End <= e.KnownAt &&
        (e.Kind switch
        {
            "point" => e.Source is Rest or Ws && e.Start == e.End && e.End == e.KnownAt && e.Tick is > 0 && (e.EvidenceSha256 is null || IsSha(e.EvidenceSha256)),
            "gap" => e.Source == Ws && e.Tick is null && e.EvidenceSha256 is null,
            "interval" => e.Source == "complete-interval-evidence" && e.Start < e.End && e.Tick is > 0 &&
                IsSha(e.EvidenceSha256),
            _ => false
        });
    private static bool IsSha(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);

    private static string? Exact(string symbol) => ResearchUniverse.Catalog.FirstOrDefault(id =>
        id == symbol || id[..^10] + "USDT" == symbol); // e.g. BTC-USDT-SWAP -> BTCUSDT.
    private static bool Utc(DateTimeOffset time) => time.Offset == TimeSpan.Zero && time != default;
    private static bool StorageFailure(Exception ex) => ex is IOException or InvalidDataException or JsonException
        or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
