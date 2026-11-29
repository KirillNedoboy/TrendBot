using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;

namespace TradingBot.Infrastructure;

public enum BinanceArchiveTradesCacheState
{
    Verified,
    Missing404,
    Incomplete
}

public enum BinanceArchivePeriod
{
    Daily,
    Monthly
}

public sealed record BinanceArchiveTradesOptions
{
    public int MaxCompressedBytes { get; init; } = 64 * 1024 * 1024;
    public long MaxDecompressedBytes { get; init; } = 256L * 1024 * 1024;
    public int MaxRows { get; init; } = 2_000_000;
    public int MaxCsvLineCharacters { get; init; } = 4096;
    public TimeSpan HttpDeadline { get; init; } = TimeSpan.FromSeconds(30);
    public bool RecoverIncompleteCache { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxCompressedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxDecompressedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxCsvLineCharacters);
        if (HttpDeadline <= TimeSpan.Zero || HttpDeadline == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(HttpDeadline),
                "The archive HTTP deadline must be finite and positive.");
        }
    }
}

public sealed record BinanceArchiveTradesManifest(
    int FormatVersion,
    string SourceVersion,
    string RelativeArchivePath,
    string RelativeChecksumPath,
    string CsvMemberName,
    string Symbol,
    DateOnly UtcDate,
    BinanceArchiveTradesCacheState State,
    string? Sha256,
    long? CompressedBytes,
    long? DecompressedBytes,
    int? RawRowCount,
    int? NormalizedRowCount,
    DateTimeOffset? RetrievedAtUtc,
    string TimestampPrecision,
    string HistoricalAvailability,
    string? RecoveryNote);

public sealed record BinanceArchiveTradesCapture(
    BinanceArchiveTradesManifest Manifest,
    ImmutableValueList<BinanceNormalizedAggregateTrade> Trades,
    ImmutableValueList<PublicCaptureDiagnostic> Diagnostics);

/// <summary>
/// Bounded, checksum-verified, read-only-replayable USD-M daily aggregate-trade
/// archive capture. It never reads credentials or changes the existing capture DB.
/// </summary>
public static class BinanceArchiveTrades
{
    public const int CurrentManifestFormatVersion = 1;
    private const string OfficialHost = "data.binance.vision";
    private const string TimestampPrecision = "unix-milliseconds";
    private const string CsvHeader =
        "agg_trade_id,price,quantity,first_trade_id,last_trade_id,transact_time,is_buyer_maker";
    private const int MaximumChecksumBytes = 64 * 1024;

    public static Task<BinanceArchiveTradesCapture> CaptureAsync(
        HttpClient http,
        string cacheDirectory,
        string symbol,
        DateOnly utcDate,
        CancellationToken cancellationToken = default) =>
        CaptureAsync(http, cacheDirectory, symbol, utcDate, null, cancellationToken);

    public static async Task<BinanceArchiveTradesCapture> CaptureAsync(
        HttpClient http,
        string cacheDirectory,
        string symbol,
        DateOnly utcDate,
        BinanceArchiveTradesOptions? options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ValidateSymbol(symbol);
        BinanceArchiveTradesOptions effectiveOptions = options ?? new();
        effectiveOptions.Validate();
        CachePaths paths = BuildPaths(cacheDirectory, symbol, utcDate);
        Directory.CreateDirectory(paths.Directory);

        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        deadline.CancelAfter(effectiveOptions.HttpDeadline);
        CancellationToken token = deadline.Token;

        if (File.Exists(paths.ManifestPath))
        {
            BinanceArchiveTradesManifest existing = await ReadManifestAsync(
                paths.ManifestPath, token).ConfigureAwait(false);
            ValidateManifest(existing, paths, symbol, utcDate);
            if (existing.State == BinanceArchiveTradesCacheState.Verified)
            {
                return await ReadCachedCoreAsync(paths, existing, effectiveOptions, token)
                    .ConfigureAwait(false);
            }

            if (existing.State == BinanceArchiveTradesCacheState.Missing404)
            {
                return EmptyCapture(existing);
            }

            if (!effectiveOptions.RecoverIncompleteCache)
            {
                throw new InvalidDataException(
                    "An incomplete archive manifest exists; explicit recovery is required.");
            }

            PreserveEvidence(paths.ManifestPath, ".incomplete-manifest");
        }

        if (File.Exists(paths.PartialPath))
        {
            if (!effectiveOptions.RecoverIncompleteCache)
            {
                throw new InvalidDataException(
                    "An incomplete archive download exists; explicit recovery is required.");
            }

            PreserveEvidence(paths.PartialPath, ".incomplete-archive");
        }

        if (File.Exists(paths.ChecksumPath) && !File.Exists(paths.ArchivePath))
        {
            if (!effectiveOptions.RecoverIncompleteCache)
            {
                throw new InvalidDataException(
                    "An orphaned archive checksum exists; explicit recovery is required.");
            }

            PreserveEvidence(paths.ChecksumPath, ".incomplete-checksum");
        }

        ChecksumDocument checksum = await GetChecksumAsync(http, paths.ChecksumUri, paths.ArchiveName,
            effectiveOptions, token).ConfigureAwait(false);
        if (checksum.IsMissing)
        {
            BinanceArchiveTradesManifest missing = CreateManifest(paths, symbol, utcDate,
                BinanceArchiveTradesCacheState.Missing404, null, null, null, null, null, null,
                "official checksum returned HTTP 404");
            WriteImmutable(paths.ManifestPath, CoreJsonSerializer.Serialize(missing));
            return EmptyCapture(missing);
        }

        DateTimeOffset? recoveredRetrieval = null;
        if (File.Exists(paths.ArchivePath))
        {
            if (!effectiveOptions.RecoverIncompleteCache)
            {
                throw new InvalidDataException(
                    "An archive exists without its immutable manifest; explicit recovery is required.");
            }

            byte[] cachedChecksum = await ReadFileBoundedAsync(paths.ArchivePath,
                effectiveOptions.MaxCompressedBytes, token).ConfigureAwait(false);
            RequireHash(cachedChecksum, checksum.Hash);
            ArchiveParseResult recovered = ParseZip(cachedChecksum, symbol, utcDate,
                effectiveOptions);
            WriteImmutableOrVerify(paths.ChecksumPath, checksum.RawText);
            recoveredRetrieval = null;
            BinanceArchiveTradesManifest recoveredManifest = CreateManifest(paths, symbol, utcDate,
                BinanceArchiveTradesCacheState.Verified, checksum.Hash, cachedChecksum.LongLength,
                recovered.DecompressedBytes, recovered.RawRowCount, recovered.Trades.Count,
                recoveredRetrieval, "explicit local-cache recovery; original retrieval time unknown");
            WriteImmutable(paths.ManifestPath, CoreJsonSerializer.Serialize(recoveredManifest));
            return new BinanceArchiveTradesCapture(recoveredManifest, recovered.Trades,
                recovered.Diagnostics);
        }

        DateTimeOffset retrievedAt = DateTimeOffset.UtcNow;
        await DownloadArchiveAsync(http, paths.ArchiveUri, paths.PartialPath, checksum.Hash,
            effectiveOptions, token).ConfigureAwait(false);
        ArchiveParseResult parsed = await ParseZipFileAsync(paths.PartialPath, symbol, utcDate,
            effectiveOptions, token).ConfigureAwait(false);

        File.Move(paths.PartialPath, paths.ArchivePath);
        WriteImmutable(paths.ChecksumPath, checksum.RawText);
        BinanceArchiveTradesManifest manifest = CreateManifest(paths, symbol, utcDate,
            BinanceArchiveTradesCacheState.Verified, checksum.Hash,
            new FileInfo(paths.ArchivePath).Length, parsed.DecompressedBytes, parsed.RawRowCount,
            parsed.Trades.Count, retrievedAt, null);
        WriteImmutable(paths.ManifestPath, CoreJsonSerializer.Serialize(manifest));
        return new BinanceArchiveTradesCapture(manifest, parsed.Trades, parsed.Diagnostics);
    }

    /// <summary>Read-only replay from a previously verified local cache.</summary>
    public static async Task<BinanceArchiveTradesCapture> ReadCachedAsync(
        string cacheDirectory,
        string symbol,
        DateOnly utcDate,
        BinanceArchiveTradesOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);
        ValidateSymbol(symbol);
        BinanceArchiveTradesOptions effectiveOptions = options ?? new();
        effectiveOptions.Validate();
        CachePaths paths = BuildPaths(cacheDirectory, symbol, utcDate);
        if (!File.Exists(paths.ManifestPath))
        {
            throw new FileNotFoundException("The archive manifest is missing.", paths.ManifestPath);
        }

        BinanceArchiveTradesManifest manifest = await ReadManifestAsync(
            paths.ManifestPath, cancellationToken).ConfigureAwait(false);
        ValidateManifest(manifest, paths, symbol, utcDate);
        if (manifest.State != BinanceArchiveTradesCacheState.Verified)
        {
            throw new InvalidDataException("Only a verified archive can be replayed.");
        }

        return await ReadCachedCoreAsync(paths, manifest, effectiveOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Deterministic fixture/parser entry point for an official ZIP payload.</summary>
    public static BinanceArchiveTradesCapture Parse(
        byte[] zipBytes,
        string symbol,
        DateOnly utcDate,
        BinanceArchiveTradesOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(zipBytes);
        ValidateSymbol(symbol);
        BinanceArchiveTradesOptions effectiveOptions = options ?? new();
        effectiveOptions.Validate();
        if (zipBytes.LongLength > effectiveOptions.MaxCompressedBytes)
        {
            throw new InvalidDataException("The compressed archive exceeds its configured bound.");
        }

        ArchiveParseResult parsed = ParseZip(zipBytes, symbol, utcDate, effectiveOptions);
        BinanceArchiveTradesManifest manifest = new(CurrentManifestFormatVersion,
            PublicResearchCapture.BinanceArchiveAggregateTradesSourceVersion,
            BuildRelativePath(symbol, utcDate), BuildRelativeChecksumPath(symbol, utcDate),
            BuildCsvMemberName(symbol, utcDate), symbol, utcDate,
            BinanceArchiveTradesCacheState.Verified,
            Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant(), zipBytes.LongLength,
            parsed.DecompressedBytes, parsed.RawRowCount, parsed.Trades.Count, null,
            TimestampPrecision, PublicResearchCapture.HistoricalAvailabilityUnknown, null);
        return new BinanceArchiveTradesCapture(manifest, parsed.Trades, parsed.Diagnostics);
    }

    private static async Task<BinanceArchiveTradesCapture> ReadCachedCoreAsync(
        CachePaths paths,
        BinanceArchiveTradesManifest manifest,
        BinanceArchiveTradesOptions options,
        CancellationToken cancellationToken)
    {
        if (manifest.Sha256 is null || !File.Exists(paths.ArchivePath)
            || !File.Exists(paths.ChecksumPath))
        {
            throw new InvalidDataException("The verified archive cache is incomplete.");
        }

        string checksumText = await File.ReadAllTextAsync(paths.ChecksumPath, cancellationToken)
            .ConfigureAwait(false);
        ChecksumDocument checksum = ParseChecksum(checksumText, paths.ArchiveName);
        if (!StringComparer.OrdinalIgnoreCase.Equals(checksum.Hash, manifest.Sha256))
        {
            throw new InvalidDataException("The cache manifest and checksum disagree.");
        }

        byte[] bytes = await ReadFileBoundedAsync(paths.ArchivePath,
            options.MaxCompressedBytes, cancellationToken).ConfigureAwait(false);
        RequireHash(bytes, checksum.Hash);
        ArchiveParseResult parsed = ParseZip(bytes, paths.Symbol, paths.UtcDate, options);
        if (manifest.CompressedBytes != bytes.LongLength
            || manifest.RawRowCount != parsed.RawRowCount
            || manifest.NormalizedRowCount != parsed.Trades.Count)
        {
            throw new InvalidDataException("The archive manifest does not match its raw cache.");
        }

        return new BinanceArchiveTradesCapture(manifest, parsed.Trades, parsed.Diagnostics);
    }

    private static async Task<ChecksumDocument> GetChecksumAsync(
        HttpClient http,
        Uri checksumUri,
        string archiveName,
        BinanceArchiveTradesOptions options,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await GetOfficialAsync(http, checksumUri,
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return ChecksumDocument.Missing;
        }

        response.EnsureSuccessStatusCode();
        byte[] bytes = await ReadResponseBoundedAsync(response, MaximumChecksumBytes,
            cancellationToken).ConfigureAwait(false);
        return ParseChecksum(Encoding.UTF8.GetString(bytes), archiveName);
    }

    private static async Task DownloadArchiveAsync(
        HttpClient http,
        Uri archiveUri,
        string partialPath,
        string expectedHash,
        BinanceArchiveTradesOptions options,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await GetOfficialAsync(http, archiveUri,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        long? declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength is > 0 && declaredLength > options.MaxCompressedBytes)
        {
            throw new InvalidDataException("The compressed archive exceeds its configured bound.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(partialPath)!);
        long byteCount = 0;
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        await using FileStream destination = new(partialPath, FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough);
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            byteCount = checked(byteCount + read);
            if (byteCount > options.MaxCompressedBytes)
            {
                throw new InvalidDataException("The compressed archive exceeds its configured bound.");
            }

            hash.AppendData(buffer, 0, read);
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        destination.Flush(flushToDisk: true);
        string actualHash = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        if (!StringComparer.Ordinal.Equals(actualHash, expectedHash))
        {
            throw new InvalidDataException("Archive checksum mismatch.");
        }
    }

    private static async Task<ArchiveParseResult> ParseZipFileAsync(
        string path,
        string symbol,
        DateOnly utcDate,
        BinanceArchiveTradesOptions options,
        CancellationToken cancellationToken)
    {
        await using FileStream source = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.SequentialScan);
        using ZipArchive archive = new(source, ZipArchiveMode.Read);
        ZipArchiveEntry entry = ValidateArchiveEntry(archive, symbol, utcDate, options);
        await using Stream entryStream = entry.Open();
        return await ParseCsvAsync(entryStream, symbol, utcDate, options, cancellationToken)
            .ConfigureAwait(false);
    }

    private static ArchiveParseResult ParseZip(
        byte[] zipBytes,
        string symbol,
        DateOnly utcDate,
        BinanceArchiveTradesOptions options)
    {
        using MemoryStream source = new(zipBytes, writable: false);
        using ZipArchive archive = new(source, ZipArchiveMode.Read);
        ZipArchiveEntry entry = ValidateArchiveEntry(archive, symbol, utcDate, options);
        using Stream entryStream = entry.Open();
        return ParseCsv(entryStream, symbol, utcDate, options);
    }

    private static ZipArchiveEntry ValidateArchiveEntry(
        ZipArchive archive,
        string symbol,
        DateOnly utcDate,
        BinanceArchiveTradesOptions options)
    {
        string expected = BuildCsvMemberName(symbol, utcDate);
        if (archive.Entries.Count != 1)
        {
            throw new InvalidDataException("The archive must contain exactly one CSV member.");
        }

        ZipArchiveEntry entry = archive.Entries[0];
        if (!StringComparer.Ordinal.Equals(entry.FullName, expected)
            || Path.IsPathRooted(entry.FullName)
            || entry.FullName.Contains('\\')
            || entry.FullName.Split('/').Any(static part => part is "" or "." or "..")
            || entry.Length < 0 || entry.Length > options.MaxDecompressedBytes)
        {
            throw new InvalidDataException("The archive member name or decompressed bound is invalid.");
        }

        return entry;
    }

    private static async Task<ArchiveParseResult> ParseCsvAsync(
        Stream stream,
        string symbol,
        DateOnly utcDate,
        BinanceArchiveTradesOptions options,
        CancellationToken cancellationToken)
    {
        using StreamReader reader = new(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096, leaveOpen: false);
        string? header = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (!StringComparer.Ordinal.Equals(header, CsvHeader))
        {
            throw new InvalidDataException("The aggregate-trade CSV header or schema is invalid.");
        }

        List<BinanceAggregateTradeObservation> rows = [];
        long decompressedBytes = Encoding.UTF8.GetByteCount(header) + 1;
        string? line;
        while ((line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
        {
            decompressedBytes = checked(decompressedBytes + Encoding.UTF8.GetByteCount(line) + 1);
            if (decompressedBytes > options.MaxDecompressedBytes
                || line.Length > options.MaxCsvLineCharacters)
            {
                throw new InvalidDataException("The decompressed CSV exceeds its configured bound.");
            }

            rows.Add(ParseRow(line, symbol, utcDate, rows.Count + 2));
            if (rows.Count > options.MaxRows)
            {
                throw new InvalidDataException("The archive row count exceeds its configured bound.");
            }
        }

        return CompleteParse(rows, decompressedBytes, symbol, utcDate);
    }

    private static ArchiveParseResult ParseCsv(
        Stream stream,
        string symbol,
        DateOnly utcDate,
        BinanceArchiveTradesOptions options)
    {
        using StreamReader reader = new(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096, leaveOpen: false);
        string? header = reader.ReadLine();
        if (!StringComparer.Ordinal.Equals(header, CsvHeader))
        {
            throw new InvalidDataException("The aggregate-trade CSV header or schema is invalid.");
        }

        List<BinanceAggregateTradeObservation> rows = [];
        long decompressedBytes = Encoding.UTF8.GetByteCount(header) + 1;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            decompressedBytes = checked(decompressedBytes + Encoding.UTF8.GetByteCount(line) + 1);
            if (decompressedBytes > options.MaxDecompressedBytes
                || line.Length > options.MaxCsvLineCharacters)
            {
                throw new InvalidDataException("The decompressed CSV exceeds its configured bound.");
            }

            rows.Add(ParseRow(line, symbol, utcDate, rows.Count + 2));
            if (rows.Count > options.MaxRows)
            {
                throw new InvalidDataException("The archive row count exceeds its configured bound.");
            }
        }

        return CompleteParse(rows, decompressedBytes, symbol, utcDate);
    }

    private static ArchiveParseResult CompleteParse(
        List<BinanceAggregateTradeObservation> rows,
        long decompressedBytes,
        string symbol,
        DateOnly utcDate)
    {
        if (rows.Count == 0)
        {
            throw new InvalidDataException("The aggregate-trade archive contains no data rows.");
        }

        BinanceAggregateTradeNormalizationResult normalized =
            PublicResearchCapture.NormalizeBinanceAggregateTrades(rows);
        return new ArchiveParseResult(normalized.Trades, normalized.Diagnostics,
            rows.Count, decompressedBytes);
    }

    private static BinanceAggregateTradeObservation ParseRow(
        string line, string symbol, DateOnly utcDate, int rowNumber)
    {
        string[] values = line.Split(',', StringSplitOptions.None);
        if (values.Length != 7)
        {
            throw new InvalidDataException($"Aggregate-trade row {rowNumber} has an invalid schema.");
        }

        long aggregateId = ParseNonNegativeInt64(values[0], rowNumber, "aggregate trade ID");
        decimal price = ParsePositiveDecimal(values[1], rowNumber, "price");
        decimal quantity = ParsePositiveDecimal(values[2], rowNumber, "quantity");
        long firstId = ParseNonNegativeInt64(values[3], rowNumber, "first trade ID");
        long lastId = ParseNonNegativeInt64(values[4], rowNumber, "last trade ID");
        long timestamp = ParseNonNegativeInt64(values[5], rowNumber, "timestamp");
        if (lastId < firstId)
        {
            throw new InvalidDataException($"Aggregate-trade row {rowNumber} has reversed trade IDs.");
        }

        DateOnly actualDate = DateOnly.FromDateTime(
            DateTimeOffset.FromUnixTimeMilliseconds(timestamp).UtcDateTime.Date);
        if (actualDate != utcDate)
        {
            throw new InvalidDataException(
                $"Aggregate-trade row {rowNumber} is outside the requested UTC date.");
        }

        bool buyerMaker = values[6] switch
        {
            "true" => true,
            "false" => false,
            _ => throw new InvalidDataException(
                $"Aggregate-trade row {rowNumber} has an invalid buyer-maker field.")
        };
        return new BinanceAggregateTradeObservation(symbol, aggregateId, price, quantity,
            firstId, lastId, timestamp, buyerMaker, null, null, null, null,
            PublicResearchCapture.BinanceArchiveAggregateTradesSourceVersion);
    }

    private static long ParseNonNegativeInt64(string value, int rowNumber, string field)
    {
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out long result) || result < 0)
        {
            throw new InvalidDataException($"Aggregate-trade row {rowNumber} has an invalid {field}.");
        }

        return result;
    }

    private static decimal ParsePositiveDecimal(string value, int rowNumber, string field)
    {
        if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
                out decimal result) || result <= 0m)
        {
            throw new InvalidDataException($"Aggregate-trade row {rowNumber} has an invalid {field}.");
        }

        return result;
    }

    private static async Task<HttpResponseMessage> GetOfficialAsync(
        HttpClient http, Uri uri, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        HttpResponseMessage response = await http.SendAsync(request,
            HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        Uri? actual = response.RequestMessage?.RequestUri;
        if (actual is null || !IsOfficialUri(actual) || !StringComparer.Ordinal.Equals(
                actual.AbsolutePath, uri.AbsolutePath))
        {
            response.Dispose();
            throw new InvalidDataException(
                "The archive request followed or received a non-official host/path.");
        }

        if ((int)response.StatusCode is >= 300 and < 400)
        {
            response.Dispose();
            throw new InvalidDataException("Archive redirects are not accepted.");
        }

        return response;
    }

    private static bool IsOfficialUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps
        && StringComparer.OrdinalIgnoreCase.Equals(uri.Host, OfficialHost)
        && (uri.Port is -1 or 443);

    private static async Task<byte[]> ReadResponseBoundedAsync(
        HttpResponseMessage response, long maxBytes, CancellationToken cancellationToken)
    {
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        return await ReadBoundedAsync(source, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadFileBoundedAsync(
        string path, long maxBytes, CancellationToken cancellationToken)
    {
        await using FileStream source = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.SequentialScan);
        return await ReadBoundedAsync(source, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadBoundedAsync(
        Stream source, long maxBytes, CancellationToken cancellationToken)
    {
        using MemoryStream destination = new();
        byte[] buffer = new byte[64 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (destination.Length + read > maxBytes)
            {
                throw new InvalidDataException("The response exceeds its configured bound.");
            }

            destination.Write(buffer, 0, read);
        }

        return destination.ToArray();
    }

    private static ChecksumDocument ParseChecksum(string text, string archiveName)
    {
        string[] words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 2 || !StringComparer.Ordinal.Equals(words[1], archiveName)
            || words[0].Length != 64 || words[0].Any(static c => !char.IsAsciiHexDigit(c)))
        {
            throw new InvalidDataException("The official checksum declaration is invalid.");
        }

        return new ChecksumDocument(words[0].ToLowerInvariant(), text, false);
    }

    private static void RequireHash(byte[] bytes, string expected)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(
                Convert.ToHexString(SHA256.HashData(bytes)), expected))
        {
            throw new InvalidDataException("Archive checksum mismatch.");
        }
    }

    private static async Task<BinanceArchiveTradesManifest> ReadManifestAsync(
        string path, CancellationToken cancellationToken)
    {
        string json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        BinanceArchiveTradesManifest manifest = CoreJsonSerializer.Deserialize<BinanceArchiveTradesManifest>(json);
        if (!StringComparer.Ordinal.Equals(CoreJsonSerializer.Serialize(manifest), json))
        {
            throw new InvalidDataException("The archive manifest is not canonical.");
        }

        return manifest;
    }

    private static void WriteImmutable(string path, string content)
    {
        using FileStream file = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            4096, FileOptions.WriteThrough);
        using StreamWriter writer = new(file, new UTF8Encoding(false));
        writer.Write(content);
        writer.Flush();
        file.Flush(flushToDisk: true);
    }
    private static void WriteImmutableOrVerify(string path, string content)
    {
        if (!File.Exists(path))
        {
            WriteImmutable(path, content);
            return;
        }

        string existing = File.ReadAllText(path);
        if (!StringComparer.Ordinal.Equals(existing, content))
        {
            throw new InvalidDataException("The cached checksum declaration conflicts.");
        }
    }


    private static void PreserveEvidence(string path, string suffix)
    {
        string hash;
        using (FileStream source = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.SequentialScan))
        {
            hash = Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant()[..16];
        }

        string target = path + suffix + "-" + hash;
        if (File.Exists(target))
        {
            throw new InvalidDataException("An identical incomplete cache evidence file already exists.");
        }

        File.Move(path, target);
    }

    private static BinanceArchiveTradesManifest CreateManifest(
        CachePaths paths,
        string symbol,
        DateOnly utcDate,
        BinanceArchiveTradesCacheState state,
        string? sha256,
        long? compressedBytes,
        long? decompressedBytes,
        int? rawRows,
        int? normalizedRows,
        DateTimeOffset? retrievedAtUtc,
        string? recoveryNote) =>
        new(CurrentManifestFormatVersion,
            PublicResearchCapture.BinanceArchiveAggregateTradesSourceVersion,
            paths.RelativeArchivePath, paths.RelativeChecksumPath, paths.CsvMemberName,
            symbol, utcDate, state, sha256, compressedBytes, decompressedBytes, rawRows,
            normalizedRows, retrievedAtUtc?.ToUniversalTime(), TimestampPrecision,
            PublicResearchCapture.HistoricalAvailabilityUnknown, recoveryNote);

    private static BinanceArchiveTradesCapture EmptyCapture(
        BinanceArchiveTradesManifest manifest) =>
        new(manifest, new([]), new([]));

    private static void ValidateManifest(
        BinanceArchiveTradesManifest manifest,
        CachePaths paths,
        string symbol,
        DateOnly utcDate)
    {
        if (manifest.FormatVersion != CurrentManifestFormatVersion
            || !StringComparer.Ordinal.Equals(manifest.SourceVersion,
                PublicResearchCapture.BinanceArchiveAggregateTradesSourceVersion)
            || !StringComparer.Ordinal.Equals(manifest.RelativeArchivePath,
                paths.RelativeArchivePath)
            || !StringComparer.Ordinal.Equals(manifest.RelativeChecksumPath,
                paths.RelativeChecksumPath)
            || !StringComparer.Ordinal.Equals(manifest.CsvMemberName, paths.CsvMemberName)
            || !StringComparer.Ordinal.Equals(manifest.Symbol, symbol)
            || manifest.UtcDate != utcDate
            || !StringComparer.Ordinal.Equals(manifest.TimestampPrecision, TimestampPrecision)
            || !StringComparer.Ordinal.Equals(manifest.HistoricalAvailability,
                PublicResearchCapture.HistoricalAvailabilityUnknown))
        {
            throw new InvalidDataException("The archive manifest identity or provenance is invalid.");
        }

        if (!Enum.IsDefined(manifest.State))
        {
            throw new InvalidDataException("The archive manifest state is invalid.");
        }
    }

    private static CachePaths BuildPaths(string cacheDirectory, string symbol, DateOnly utcDate)
    {
        string directory = Path.GetFullPath(cacheDirectory);
        string archiveName = $"{symbol}-aggTrades-{utcDate:yyyy-MM-dd}.zip";
        string relative = BuildRelativePath(symbol, utcDate);
        return new CachePaths(directory, symbol, utcDate, archiveName,
            Path.Combine(directory, archiveName), Path.Combine(directory, archiveName + ".part"),
            Path.Combine(directory, archiveName + ".CHECKSUM"),
            Path.Combine(directory, archiveName + ".manifest.json"),
            new Uri("https://" + OfficialHost + "/" + relative),
            new Uri("https://" + OfficialHost + "/" + relative + ".CHECKSUM"), relative,
            relative + ".CHECKSUM", BuildCsvMemberName(symbol, utcDate));
    }

    private static string BuildRelativePath(string symbol, DateOnly utcDate) =>
        $"data/futures/um/daily/aggTrades/{symbol}/{symbol}-aggTrades-{utcDate:yyyy-MM-dd}.zip";

    private static string BuildRelativeChecksumPath(string symbol, DateOnly utcDate) =>
        BuildRelativePath(symbol, utcDate) + ".CHECKSUM";

    private static string BuildCsvMemberName(string symbol, DateOnly utcDate) =>
        $"{symbol}-aggTrades-{utcDate:yyyy-MM-dd}.csv";

    private static void ValidateSymbol(string symbol)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        if (symbol.Length is < 2 or > 24
            || symbol.Any(static c => !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c)))
        {
            throw new ArgumentException("The archive symbol must be an uppercase safe identifier.",
                nameof(symbol));
        }
    }

    private sealed record CachePaths(
        string Directory,
        string Symbol,
        DateOnly UtcDate,
        string ArchiveName,
        string ArchivePath,
        string PartialPath,
        string ChecksumPath,
        string ManifestPath,
        Uri ArchiveUri,
        Uri ChecksumUri,
        string RelativeArchivePath,
        string RelativeChecksumPath,
        string CsvMemberName);

    private sealed record ChecksumDocument(string Hash, string RawText, bool IsMissing)
    {
        public static ChecksumDocument Missing { get; } = new(string.Empty, string.Empty, true);
    }

    private sealed record ArchiveParseResult(
        ImmutableValueList<BinanceNormalizedAggregateTrade> Trades,
        ImmutableValueList<PublicCaptureDiagnostic> Diagnostics,
        int RawRowCount,
        long DecompressedBytes);
}
