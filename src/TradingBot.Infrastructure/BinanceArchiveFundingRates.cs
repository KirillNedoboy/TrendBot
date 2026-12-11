using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using TradingBot.Core;

namespace TradingBot.Infrastructure;

public sealed record ArchiveFundingCapture(string RelativePath, string State, string? Sha256,
    DateTimeOffset RetrievedAt, string AvailabilityModel,
    ImmutableValueList<ResearchFundingRateObservation> Rows);

/// <summary>
/// Public official Binance USD-M monthly funding-rate archive loader.
/// Verifies official SHA-256 checksums, supports variable funding intervals (1h/4h/8h),
/// preserves raw calc_time alongside jitter-normalized settlement times, and fails closed on Missing404.
/// </summary>
public static class BinanceArchiveFundingRates
{
    private const int MaximumZipBytes = 4 * 1024 * 1024;
    private const long MaximumCsvBytes = 16L * 1024 * 1024;
    private const int MaximumRows = 1000;
    private const string AvailabilityClock =
        "retrospective-official-funding-archive-settlement-clock-with-ms-jitter-normalization";

    public static async Task<ArchiveFundingCapture> CaptureAsync(HttpClient http, string cacheDirectory,
        string symbol, DateOnly month, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromSeconds(30) : http.Timeout);
        cancellationToken = deadline.Token;
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ValidateIdentity(symbol, month);

        string name = $"{symbol}-fundingRate-{month:yyyy-MM}.zip";
        string relative = $"data/futures/um/monthly/fundingRate/{symbol}/{name}";
        string receiptPath = Path.Combine(cacheDirectory, name + ".receipt.json");
        string zipPath = Path.Combine(cacheDirectory, name);

        if (File.Exists(receiptPath))
        {
            ArchiveFundingCapture receipt = CoreJsonSerializer.Deserialize<ArchiveFundingCapture>(
                await File.ReadAllTextAsync(receiptPath, cancellationToken).ConfigureAwait(false));
            if (receipt.RelativePath != relative || receipt.AvailabilityModel != AvailabilityClock || receipt.Rows.Count != 0)
            {
                throw new InvalidDataException("Funding archive cache receipt identity mismatch.");
            }

            if (receipt.State == "Missing404" && receipt.Sha256 is null)
            {
                return receipt;
            }

            if (receipt.State != "Verified" || receipt.Sha256 is null || !File.Exists(zipPath))
            {
                throw new InvalidDataException("Incomplete funding archive cache; refuse silent replacement.");
            }

            byte[] cached = await File.ReadAllBytesAsync(zipPath, cancellationToken).ConfigureAwait(false);
            RequireHash(cached, receipt.Sha256);
            return receipt with { Rows = Parse(cached, symbol, month) };
        }

        if (File.Exists(zipPath))
        {
            throw new InvalidDataException("Unreceipted funding archive cannot be silently adopted.");
        }

        using HttpResponseMessage checksumResponse = await http.GetAsync(
            new Uri("https://data.binance.vision/" + relative + ".CHECKSUM"),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        DateTimeOffset retrieved = DateTimeOffset.UtcNow;
        if (checksumResponse.StatusCode == HttpStatusCode.NotFound)
        {
            ArchiveFundingCapture missing = new(relative, "Missing404", null, retrieved, AvailabilityClock, new([]));
            WriteOnce(receiptPath, CoreJsonSerializer.Serialize(missing));
            return missing;
        }

        checksumResponse.EnsureSuccessStatusCode();
        string checksum = await checksumResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        string[] words = checksum.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 2 || words[1] != name || words[0].Length != 64 || words[0].Any(c => !char.IsAsciiHexDigit(c)))
        {
            throw new InvalidDataException("Unexpected official funding checksum declaration.");
        }

        using HttpResponseMessage response = await http.GetAsync(
            new Uri("https://data.binance.vision/" + relative),
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaximumZipBytes)
        {
            throw new InvalidDataException("Funding archive exceeds declared bound.");
        }

        using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream bytes = new();
        byte[] buffer = new byte[81920];
        int count;
        while ((count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (bytes.Length + count > MaximumZipBytes)
            {
                throw new InvalidDataException("Funding archive exceeds declared bound.");
            }

            bytes.Write(buffer, 0, count);
        }

        byte[] payload = bytes.ToArray();
        string hash = words[0].ToLowerInvariant();
        RequireHash(payload, hash);
        ImmutableValueList<ResearchFundingRateObservation> rows = Parse(payload, symbol, month);
        Directory.CreateDirectory(cacheDirectory);
        using (FileStream destination = new(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            destination.Write(payload);
        }

        ArchiveFundingCapture capture = new(relative, "Verified", hash, retrieved, AvailabilityClock, new([]));
        WriteOnce(receiptPath, CoreJsonSerializer.Serialize(capture));
        return capture with { Rows = rows };
    }

    public static ImmutableValueList<ResearchFundingRateObservation> Parse(byte[] zipBytes, string symbol, DateOnly month)
    {
        ArgumentNullException.ThrowIfNull(zipBytes);
        ValidateIdentity(symbol, month);

        using MemoryStream source = new(zipBytes, writable: false);
        using ZipArchive archive = new(source, ZipArchiveMode.Read);
        string expected = $"{symbol}-fundingRate-{month:yyyy-MM}.csv";
        if (archive.Entries.Count != 1 || archive.Entries[0].FullName != expected || archive.Entries[0].Length > MaximumCsvBytes)
        {
            throw new InvalidDataException("Unexpected funding archive member or size; extraction is forbidden.");
        }

        using StreamReader reader = new(archive.Entries[0].Open());
        List<ResearchFundingRateObservation> rows = [];
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (rows.Count == 0 && line.StartsWith("calc_time,", StringComparison.Ordinal))
            {
                continue;
            }

            string[] values = line.Split(',');
            if (values.Length != 3 || rows.Count >= MaximumRows)
            {
                throw new InvalidDataException("Unexpected funding-rate CSV schema or row bound.");
            }

            long rawCalcTime = long.Parse(values[0], CultureInfo.InvariantCulture);
            int intervalHours = int.Parse(values[1], CultureInfo.InvariantCulture);
            decimal rate = decimal.Parse(values[2], NumberStyles.Float, CultureInfo.InvariantCulture);

            if (rawCalcTime < 0 || intervalHours is <= 0 or > 24)
            {
                throw new InvalidDataException("Invalid funding-rate timestamp or interval.");
            }

            ResearchFundingRateObservation observation = ResearchFundingRateObservation.Create(
                symbol, rawCalcTime, intervalHours, rate);

            DateTimeOffset rawUtc = DateTimeOffset.FromUnixTimeMilliseconds(rawCalcTime);
            DateTimeOffset settlementUtc = observation.SettlementTime.Value;
            bool rawInMonth = rawUtc.Year == month.Year && rawUtc.Month == month.Month;
            bool settlementInMonth = settlementUtc.Year == month.Year && settlementUtc.Month == month.Month;
            if (!rawInMonth && !settlementInMonth)
            {
                throw new InvalidDataException("Funding archive row timestamp falls outside the declared UTC month.");
            }

            if (rows.Count > 0 && rows[^1].RawCalcTimeMilliseconds >= rawCalcTime)
            {
                throw new InvalidDataException("Funding archive timestamps are not strictly increasing.");
            }

            rows.Add(observation);
        }

        if (rows.Count == 0)
        {
            throw new InvalidDataException("Empty funding archive is not complete history.");
        }

        return new(rows);
    }

    public static ResearchFundingSeries BuildSeries(string symbol,
        IEnumerable<(DateOnly Month, ArchiveFundingCapture Capture)> captures)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(captures);

        List<string> verifiedMonths = [];
        List<ResearchFundingRateObservation> rows = [];
        foreach ((DateOnly month, ArchiveFundingCapture capture) in captures)
        {
            ArgumentNullException.ThrowIfNull(capture);
            if (month.Day != 1)
            {
                throw new ArgumentException("Month keys must be the first day of the month.", nameof(captures));
            }

            if (capture.State == "Verified")
            {
                verifiedMonths.Add($"{month:yyyy-MM}");
                rows.AddRange(capture.Rows);
            }
        }

        return new ResearchFundingSeries(symbol, new(verifiedMonths), new(rows));
    }

    private static void ValidateIdentity(string symbol, DateOnly month)
    {
        if (symbol.Length is < 2 or > 24 || symbol.Any(c => !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c))
            || month.Day != 1)
        {
            throw new ArgumentException("Bounded native funding archive identity required.");
        }
    }

    private static void RequireHash(byte[] bytes, string expected)
    {
        if (bytes.Length > MaximumZipBytes
            || !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Funding archive checksum mismatch.");
        }
    }

    private static void WriteOnce(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using StreamWriter writer = new(file);
        writer.Write(text);
    }
}
