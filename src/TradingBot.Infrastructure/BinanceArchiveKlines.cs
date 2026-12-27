using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using TradingBot.Core;

namespace TradingBot.Infrastructure;

public sealed record ArchiveKline(string Symbol, string Timeframe, long OpenMilliseconds, long ExchangeCloseMilliseconds,
    decimal Open, decimal High, decimal Low, decimal Close, decimal Volume, decimal QuoteVolume);
public sealed record ArchiveCapture(string RelativePath, string State, string? Sha256, DateTimeOffset RetrievedAt,
    string AvailabilityModel, ImmutableValueList<ArchiveKline> Rows);

/// <summary>Public official archives only. Retrieval time is never represented as historical receipt time.</summary>
public static class BinanceArchiveKlines
{
    private const int MaximumZipBytes = 16 * 1024 * 1024;
    private const long MaximumCsvBytes = 32L * 1024 * 1024;

    public static async Task<ArchiveCapture> CaptureAsync(HttpClient http, string cacheDirectory, string symbol,
        string timeframe, DateOnly month, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromSeconds(30) : http.Timeout);
        cancellationToken = deadline.Token;
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        if (symbol.Length is < 2 or > 24 || symbol.Any(c => !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c))
            || timeframe is not ("15m" or "30m" or "1h" or "4h") || month.Day != 1)
            throw new ArgumentException("Bounded native archive identity required.");
        string name = $"{symbol}-{timeframe}-{month:yyyy-MM}.zip";
        string relative = $"data/futures/um/monthly/klines/{symbol}/{timeframe}/{name}";
        string receiptPath = Path.Combine(cacheDirectory, name + ".receipt.json");
        string zipPath = Path.Combine(cacheDirectory, name);
        const string clock = "retrospective-modeled-availability-at-exclusive-close-not-observed-latency";
        if (File.Exists(receiptPath))
        {
            ArchiveCapture receipt = CoreJsonSerializer.Deserialize<ArchiveCapture>(await File.ReadAllTextAsync(receiptPath, cancellationToken).ConfigureAwait(false));
            if (receipt.RelativePath != relative || receipt.AvailabilityModel != clock || receipt.Rows.Count != 0)
                throw new InvalidDataException("Archive cache receipt identity mismatch.");
            if (receipt.State == "Missing404" && receipt.Sha256 is null) return receipt;
            if (receipt.State != "Verified" || receipt.Sha256 is null || !File.Exists(zipPath))
                throw new InvalidDataException("Incomplete archive cache; refuse silent replacement.");
            byte[] cached = await File.ReadAllBytesAsync(zipPath, cancellationToken).ConfigureAwait(false);
            RequireHash(cached, receipt.Sha256);
            return receipt with { Rows = Parse(cached, symbol, timeframe, month) };
        }
        if (File.Exists(zipPath)) throw new InvalidDataException("Unreceipted archive cannot be silently adopted.");
        using HttpResponseMessage checksumResponse = await http.GetAsync(new Uri("https://data.binance.vision/" + relative + ".CHECKSUM"),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        DateTimeOffset retrieved = DateTimeOffset.UtcNow;
        if (checksumResponse.StatusCode == HttpStatusCode.NotFound)
        {
            ArchiveCapture missing = new(relative, "Missing404", null, retrieved, clock, new([]));
            WriteOnce(receiptPath, CoreJsonSerializer.Serialize(missing));
            return missing;
        }
        checksumResponse.EnsureSuccessStatusCode();
        string checksum = await checksumResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        string[] words = checksum.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 2 || words[1] != name || words[0].Length != 64 || words[0].Any(c => !char.IsAsciiHexDigit(c)))
            throw new InvalidDataException("Unexpected official checksum declaration.");
        using HttpResponseMessage response = await http.GetAsync(new Uri("https://data.binance.vision/" + relative),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumZipBytes) throw new InvalidDataException("Archive exceeds declared bound.");
        using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream bytes = new();
        byte[] buffer = new byte[81920];
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > MaximumZipBytes) throw new InvalidDataException("Archive exceeds declared bound.");
            bytes.Write(buffer, 0, count);
        }
        byte[] payload = bytes.ToArray();
        string hash = words[0].ToLowerInvariant();
        RequireHash(payload, hash);
        ImmutableValueList<ArchiveKline> rows = Parse(payload, symbol, timeframe, month);
        Directory.CreateDirectory(cacheDirectory);
        using (FileStream destination = new(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) destination.Write(payload);
        ArchiveCapture capture = new(relative, "Verified", hash, retrieved, clock, new([]));
        WriteOnce(receiptPath, CoreJsonSerializer.Serialize(capture));
        return capture with { Rows = rows };
    }

    public static ImmutableValueList<ArchiveKline> Parse(byte[] zipBytes, string symbol, string timeframe, DateOnly month) =>
        ParseArchive(zipBytes, symbol, timeframe, month, daily: false);

    public static ImmutableValueList<ArchiveKline> ParseDaily(byte[] zipBytes, string symbol, string timeframe, DateOnly day) =>
        ParseArchive(zipBytes, symbol, timeframe, day, daily: true);

    private static ImmutableValueList<ArchiveKline> ParseArchive(byte[] zipBytes, string symbol, string timeframe,
        DateOnly date, bool daily)
    {
        ArgumentNullException.ThrowIfNull(zipBytes);
        using MemoryStream source = new(zipBytes, writable: false);
        using ZipArchive archive = new(source, ZipArchiveMode.Read);
        string key = date.ToString(daily ? "yyyy-MM-dd" : "yyyy-MM", CultureInfo.InvariantCulture);
        string expected = $"{symbol}-{timeframe}-{key}.csv";
        if (archive.Entries.Count != 1 || archive.Entries[0].FullName != expected || archive.Entries[0].Length > MaximumCsvBytes)
            throw new InvalidDataException("Unexpected archive member or size; extraction is forbidden.");
        using StreamReader reader = new(archive.Entries[0].Open());
        List<ArchiveKline> rows = [];
        long duration = timeframe switch { "15m" => 900000, "30m" => 1800000, "1h" => 3600000, "4h" => 14400000, _ => throw new ArgumentException("Unsupported native timeframe.") };
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (rows.Count == 0 && line.StartsWith("open_time,", StringComparison.Ordinal)) continue;
            string[] values = line.Split(',');
            if (values.Length != 12 || rows.Count >= 4000) throw new InvalidDataException("Unexpected kline schema or row bound.");
            long open = long.Parse(values[0], CultureInfo.InvariantCulture), close = long.Parse(values[6], CultureInfo.InvariantCulture);
            DateTimeOffset at = DateTimeOffset.FromUnixTimeMilliseconds(open);
            if (at.Year != date.Year || at.Month != date.Month || (daily && at.Day != date.Day)
                || open % duration != 0 || close != open + duration - 1
                || rows.Count != 0 && rows[^1].OpenMilliseconds >= open)
                throw new InvalidDataException("Archive timestamps are not strictly ordered native UTC milliseconds.");
            decimal o = Number(1), h = Number(2), l = Number(3), c = Number(4), volume = Number(5), quote = Number(7);
            if (o <= 0m || c <= 0m || l <= 0m || h < decimal.Max(o, c) || l > decimal.Min(o, c) || h < l || volume < 0m || quote < 0m)
                throw new InvalidDataException("Invalid archive OHLCV.");
            rows.Add(new(symbol, timeframe, open, close, o, h, l, c, volume, quote));
            decimal Number(int index) => decimal.Parse(values[index], NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        if (rows.Count == 0) throw new InvalidDataException("Empty archive is not complete history.");
        return new(rows);
    }

    private static void RequireHash(byte[] bytes, string expected)
    {
        if (bytes.Length > MaximumZipBytes || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Archive checksum mismatch.");
    }

    private static void WriteOnce(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using StreamWriter writer = new(file);
        writer.Write(text);
    }
}
