using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.Core;

namespace TradingBot.Infrastructure;

public sealed record BybitBookArchiveManifest(string Version, string Venue, string Symbol, DateOnly UtcDate,
    string ArchiveSha256, long CompressedBytes, long DecompressedBytes, int RawRows, int SelectedRows,
    long FirstTimestampMilliseconds, long LastTimestampMilliseconds, UtcTimestamp SelectionEndExclusive,
    int NativeUpdateJumps, int DuplicateOrStaleUpdates, int OutsideDeclaredUtcDayRows, string ChecksumAuthority, string OriginalAvailability,
    string SequenceSemantics);
public sealed record BybitBookArchiveCapture(BybitBookArchiveManifest Manifest, ImmutableValueList<CaptureEnvelope> Records);

/// <summary>Read-only bounded projection of the official website's native ob500 daily archive.</summary>
public static class BybitArchiveOrderBooks
{
    private static readonly ImmutableValueList<string> Flags = new(["historical-availability-modeled", "original-receive-time-unknown", "bybit-native-size-unit-unbound"]);

    public static BybitBookArchiveCapture Read(string path, string symbol, DateOnly utcDate, string expectedSha256,
        TimeSpan selectedDuration, TimeSpan modeledLatency, int maximumSelectedRecords, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSha256);
        if (symbol.Length > 32 || symbol.Any(character => !char.IsAsciiLetterUpper(character) && !char.IsAsciiDigit(character))
            || expectedSha256.Length != 64 || !expectedSha256.All(char.IsAsciiHexDigit)
            || selectedDuration <= TimeSpan.Zero || selectedDuration > TimeSpan.FromSeconds(30)
            || modeledLatency < TimeSpan.Zero || modeledLatency > TimeSpan.FromSeconds(5) || maximumSelectedRecords is < 1 or > 100)
            throw new ArgumentException("Explicit bounded symbol/day/hash/window/latency required.");
        cancellationToken.ThrowIfCancellationRequested();
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > 8 * 1024 * 1024) throw new InvalidDataException("Book archive exceeds 8 MiB compressed.");
        string hash = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        if (!StringComparer.OrdinalIgnoreCase.Equals(hash, expectedSha256)) throw new InvalidDataException("Book archive hash changed.");
        file.Position = 0;
        using ZipArchive zip = new(file, ZipArchiveMode.Read, true);
        string member = utcDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "_" + symbol + "_ob500.data";
        if (zip.Entries.Count != 1 || zip.Entries[0].FullName != member || zip.Entries[0].Length > 64 * 1024 * 1024)
            throw new InvalidDataException("Exact native archive member and 64 MiB decompressed bound required.");
        ZipArchiveEntry entry = zip.Entries[0];
        using StreamReader reader = new(entry.Open(), new UTF8Encoding(false, true), false, 4096);
        DateTimeOffset start = new(utcDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        long dayStart = start.ToUnixTimeMilliseconds(), dayEnd = start.AddDays(1).ToUnixTimeMilliseconds();
        DateTimeOffset selectedEnd = start + selectedDuration;
        long first = -1, last = -1, priorUpdate = -1;
        int rows = 0, jumps = 0, stale = 0, outsideDay = 0, generation = 0;
        List<CaptureEnvelope> records = [];
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++rows > 1_000_000 || line.Length > 128 * 1024) throw new InvalidDataException("Book archive row/line cap exceeded.");
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement, data = root.GetProperty("data");
            string? kind = root.GetProperty("type").GetString();
            if (root.GetProperty("topic").GetString() != "orderbook.500." + symbol || data.GetProperty("s").GetString() != symbol
                || kind is not ("snapshot" or "delta")) throw new InvalidDataException("Native Bybit symbol/topic/type mismatch.");
            long time = root.GetProperty("ts").GetInt64(), update = data.GetProperty("u").GetInt64(), sequence = data.GetProperty("seq").GetInt64();
            if (time < 0 || time < last || update <= 0 || sequence < 0
                || kind == "delta" && update == 1) throw new InvalidDataException("Native Bybit clock/update sequence is invalid.");
            if (time < dayStart || time >= dayEnd) outsideDay++;
            bool snapshot = kind == "snapshot";
            if (rows == 1 && !snapshot) throw new InvalidDataException("Archive must start with a real snapshot.");
            if (snapshot) generation++;
            else if (update <= priorUpdate) stale++;
            else if (update > priorUpdate + 1) jumps++;
            if (first < 0) first = time;
            last = time; priorUpdate = update;
            UtcTimestamp eventTime = new(DateTimeOffset.FromUnixTimeMilliseconds(time));
            bool selected = eventTime.Value < selectedEnd;
            List<BookLevel>? bids = Levels(data.GetProperty("b"), selected, snapshot);
            List<BookLevel>? asks = Levels(data.GetProperty("a"), selected, snapshot);
            if (!selected) continue;
            if (records.Count == maximumSelectedRecords) throw new InvalidDataException("Selected book-window sample cap exceeded; no downsampled replay substituted.");
            string id = "bybit-archive:" + symbol + ":" + rows.ToString(CultureInfo.InvariantCulture);
            BookDelta depth = new(id, new(symbol), eventTime, bids!, asks!);
            UtcTimestamp available = new(eventTime.Value + modeledLatency);
            CaptureDepthMetadata metadata = new(update, update, null, generation, snapshot, CaptureDepthSequenceModel.BybitMonotonicUpdate);
            CaptureProvenance provenance = new("official-bybit-website-orderbook-archive-v1", "orderbook.500." + symbol,
                hash, id, line, Flags, metadata, sequence);
            records.Add(CaptureEnvelope.FromMarketEvent("bybit-archive:" + symbol, rows, depth, available, available, rows, provenance));
        }
        if (rows == 0 || records.Count == 0) throw new InvalidDataException("No native book data in the declared window.");
        BybitBookArchiveManifest manifest = new("bybit-ob500-archive-v1", "Bybit-linear;not-Binance", symbol, utcDate, hash,
            file.Length, entry.Length, rows, records.Count, first, last, new(selectedEnd), jumps, stale, outsideDay,
            "local-SHA256;provider-digest-not-supplied", "UNKNOWN;modeled-generation-time-plus-declared-latency",
            "native-u-monotonic-not-contiguous;seq-cross-sequence-order-not-drop-proof;absolute-sizes;snapshot-replaces-book");
        return new(manifest, new(records));
    }

    private static List<BookLevel>? Levels(JsonElement array, bool selected, bool snapshot)
    {
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 500 || snapshot && array.GetArrayLength() == 0)
            throw new InvalidDataException("Native book side/depth is invalid.");
        List<BookLevel>? levels = selected ? new(array.GetArrayLength()) : null;
        foreach (JsonElement row in array.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 2
                || !decimal.TryParse(row[0].GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal price)
                || !decimal.TryParse(row[1].GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal size)
                || price <= 0m || size < 0m || snapshot && size == 0m)
                throw new InvalidDataException("Native book price/absolute size is invalid.");
            levels?.Add(new(new(price), new(size)));
        }
        return levels;
    }
}
