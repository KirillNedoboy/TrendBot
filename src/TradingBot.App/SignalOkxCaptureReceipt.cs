using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace TradingBot.App;

internal enum SignalOkxCapturePublicationStage
{
    BeforeMarkerCreate,
    AfterMarkerFlushBeforeRename,
    AfterRenameBeforeReporting
}

internal enum SignalOkxCaptureReceiptState
{
    Empty,
    IncompleteSession,
    CommitUnknown,
    Committed,
    Corrupted,
    UnsupportedVersion
}

internal static class SignalOkxCaptureReceipt
{
    internal const int MaxMarkerBytes = 16 * 1024;
    private const long MaxVerificationExpansion = 64L * 1024 * 1024;
    private const long MaxLegacyVerificationPayload = 512L * 1024 * 1024;
    private const int MaxS1RecordBytes = 4096;
    private const int MaxS1VerificationRecords = 4096;
    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = 16 };
    private static readonly JsonSerializerOptions WebOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 16,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    // The final marker is the commit boundary. Neither this method nor retry replaces a previous session.
    internal static void Publish(string summaryPath, byte[] summaryBytes, CancellationToken cancellationToken,
        Action<SignalOkxCapturePublicationStage>? onStage = null)
    {
        if (summaryBytes.Length is 0 or > MaxMarkerBytes)
        {
            throw new IOException("Capture summary quota exceeded.");
        }

        onStage?.Invoke(SignalOkxCapturePublicationStage.BeforeMarkerCreate);
        string pending = summaryPath + ".pending";
        using (FileStream marker = new(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            marker.Write(summaryBytes);
            marker.Flush(flushToDisk: true);
        }

        onStage?.Invoke(SignalOkxCapturePublicationStage.AfterMarkerFlushBeforeRename);
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(pending, summaryPath, overwrite: false);
    }

    // Commit inspection is read-only. A checksum proves byte integrity, not source authenticity,
    // wire completeness, or durability across a machine/power failure.
    internal static SignalOkxCaptureReceiptState Inspect(string outputDirectory, string expectedKind,
        string expectedEventsFile, string expectedSummaryFile, long maxPayloadBytes) =>
        InspectCore(outputDirectory, expectedKind, expectedEventsFile, expectedSummaryFile, maxPayloadBytes,
            CancellationToken.None);

    internal static SignalOkxCaptureReceiptState InspectS1(string outputDirectory, long maxPayloadBytes,
        CancellationToken cancellationToken) =>
        InspectCore(outputDirectory, SignalOkxS1CaptureSession.ReceiptKind, SignalOkxS1CaptureSession.PayloadFile,
            SignalOkxS1CaptureSession.SummaryFile, maxPayloadBytes, cancellationToken);

    private static SignalOkxCaptureReceiptState InspectCore(string outputDirectory, string expectedKind,
        string expectedEventsFile, string expectedSummaryFile, long maxPayloadBytes,
        CancellationToken cancellationToken)
    {
        bool isS1 = expectedKind == SignalOkxS1CaptureSession.ReceiptKind;
        SignalOkxCaptureReceiptState corrupt = isS1
            ? SignalOkxCaptureReceiptState.Corrupted : SignalOkxCaptureReceiptState.CommitUnknown;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsFileName(expectedEventsFile) || !IsFileName(expectedSummaryFile) ||
                expectedEventsFile.Equals(expectedSummaryFile, StringComparison.OrdinalIgnoreCase) ||
                maxPayloadBytes <= 0)
            {
                return SignalOkxCaptureReceiptState.CommitUnknown;
            }

            if (isS1 && !IsSafeS1DirectoryPath(outputDirectory))
            {
                return SignalOkxCaptureReceiptState.CommitUnknown;
            }

            FileAttributes target;
            try
            {
                target = File.GetAttributes(outputDirectory);
            }
            catch (FileNotFoundException)
            {
                return SignalOkxCaptureReceiptState.Empty;
            }
            catch (DirectoryNotFoundException)
            {
                return SignalOkxCaptureReceiptState.Empty;
            }

            if ((target & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                return SignalOkxCaptureReceiptState.CommitUnknown;
            }

            string[] entries = Directory.EnumerateFileSystemEntries(outputDirectory)
                .Take(3).Select(Path.GetFileName).OfType<string>().ToArray();
            if (entries.Length == 0)
            {
                return SignalOkxCaptureReceiptState.Empty;
            }

            if (!entries.Contains(expectedSummaryFile, StringComparer.Ordinal))
            {
                return SignalOkxCaptureReceiptState.IncompleteSession;
            }

            string summaryPath = Path.Combine(outputDirectory, expectedSummaryFile);
            string eventsPath = Path.Combine(outputDirectory, expectedEventsFile);
            if (entries.Length != 2 || !entries.Contains(expectedEventsFile, StringComparer.Ordinal))
            {
                return corrupt;
            }
            if (!IsRegularFile(summaryPath) || !IsRegularFile(eventsPath))
            {
                return SignalOkxCaptureReceiptState.CommitUnknown;
            }

            using FileStream marker = new(summaryPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long markerLength = marker.Length;
            if (markerLength is 0 or > MaxMarkerBytes || markerLength >= maxPayloadBytes)
            {
                return corrupt;
            }

            byte[] markerBytes = new byte[(int)markerLength];
            marker.ReadExactly(markerBytes);
            if (marker.ReadByte() != -1)
            {
                return corrupt;
            }

            using JsonDocument document = JsonDocument.Parse(markerBytes, DocumentOptions);
            JsonElement receipt = document.RootElement;
            if (!HasUniqueProperties(receipt))
            {
                return corrupt;
            }

            string? actualKind = receipt.GetProperty("kind").GetString();
            if (isS1 && actualKind != expectedKind &&
                actualKind?.StartsWith("okx-s1-capture-summary-v", StringComparison.Ordinal) == true)
            {
                return SignalOkxCaptureReceiptState.UnsupportedVersion;
            }

            if (isS1 && receipt.TryGetProperty("receiptVersion", out JsonElement version))
            {
                if (!version.TryGetInt32(out int number) || number < 1)
                {
                    return corrupt;
                }
                if (number != 1)
                {
                    return SignalOkxCaptureReceiptState.UnsupportedVersion;
                }
            }

            if (actualKind != expectedKind || receipt.GetProperty("execution").GetString() != "none" ||
                receipt.GetProperty("eventsFile").GetString() != expectedEventsFile ||
                !receipt.GetProperty("compressedBytes").TryGetInt64(out long length) ||
                length < 18 || length > Math.Min(maxPayloadBytes - markerLength, MaxLegacyVerificationPayload) ||
                !receipt.GetProperty("uncompressedBytes").TryGetInt64(out long expanded) || expanded < 0 ||
                expanded > (isS1 ? Math.Min(MaxVerificationExpansion, maxPayloadBytes) : MaxVerificationExpansion) ||
                receipt.GetProperty("eventsSha256").GetString() is not { } digest || !IsHexDigest(digest))
            {
                return corrupt;
            }

            S1Evidence? evidence = isS1 ? ParseS1Evidence(receipt) : null;
            if (isS1 && evidence is null)
            {
                return corrupt;
            }

            using FileStream payload = new(eventsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (length != payload.Length || !HasDigest(payload, length, digest, cancellationToken) ||
                !HasBoundedGzipBody(payload, expanded, evidence, cancellationToken) || length != payload.Length)
            {
                return corrupt;
            }

            return SignalOkxCaptureReceiptState.Committed;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException
            or KeyNotFoundException or EndOfStreamException)
        {
            return corrupt;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return SignalOkxCaptureReceiptState.CommitUnknown;
        }
    }

    private static bool IsFileName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && Path.GetFileName(name) == name;

    // This rejects existing reparse points on the full trusted local directory chain.
    // It does not make pathname traversal race-free against an uncooperative filesystem writer.
    private static bool IsSafeS1DirectoryPath(string path)
    {
        if (path.Length is 0 or > 1024 || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("..", StringComparer.Ordinal))
        {
            return false;
        }

        var parents = new Stack<DirectoryInfo>();
        for (DirectoryInfo? d = new DirectoryInfo(path); d is not null; d = d.Parent)
        {
            parents.Push(d);
        }

        foreach (DirectoryInfo d in parents)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(d.FullName);
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsRegularFile(string path) =>
        (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;

    private static bool IsHexDigest(string value) => value.Length == 64 && value.All(static c =>
        c is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f');

    private static bool HasUniqueProperties(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static S1Evidence? ParseS1Evidence(JsonElement receipt)
    {
        if (receipt.GetProperty("venue").GetString() != SignalOkxS1CandleIntegrity.Venue ||
            receipt.GetProperty("product").GetString() != SignalOkxS1CandleIntegrity.Product ||
            !receipt.GetProperty("synthetic").GetBoolean() || receipt.GetProperty("coverageVerified").GetBoolean() ||
            receipt.GetProperty("instrument").GetString() is not { } instrument ||
            receipt.GetProperty("channel").GetString() is not { } channel ||
            OkxPublicRestClient.FromOkxChannel(channel) is not { } interval ||
            receipt.GetProperty("sessionId").GetString() is not { Length: > 0 and <= 128 } sessionId ||
            !receipt.GetProperty("marketRecordsWritten").TryGetInt32(out int rowCount) ||
            rowCount is <= 0 or > MaxS1VerificationRecords)
        {
            return null;
        }

        JsonElement metadataJson = receipt.GetProperty("metadata");
        JsonElement counters = receipt.GetProperty("counters");
        if (!HasUniqueProperties(metadataJson) || !HasUniqueProperties(counters) ||
            !counters.GetProperty("publishedRecords").TryGetInt32(out int published) || published != rowCount ||
            !counters.GetProperty("serializedRecords").TryGetInt32(out int serialized) || serialized != rowCount ||
            !counters.GetProperty("serializedBytes").TryGetInt64(out long serializedBytes) ||
            serializedBytes != receipt.GetProperty("uncompressedBytes").GetInt64() ||
            metadataJson.Deserialize<SignalOkxS1InstrumentMetadata>(WebOptions) is not { } metadata ||
            !metadata.Synthetic || !SignalOkxS1CandleIntegrity.IsValidMetadata(metadata) || metadata.InstId != instrument)
        {
            return null;
        }

        // Hash the normalized typed metadata in the same stable contract as the candle writer,
        // rather than depending on whitespace or JSON property order in the receipt.
        string metadataDigest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(metadata)));
        return new S1Evidence(instrument, channel, interval, sessionId, metadata.Version, metadataDigest, metadata.EffectiveUtc, rowCount);
    }

    private static bool HasDigest(FileStream input, long length, string digest, CancellationToken token)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[4096];
        long remaining = length;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int read = input.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
            if (read == 0)
            {
                return false;
            }
            hasher.AppendData(buffer[..read]);
            remaining -= read;
        }

        return input.ReadByte() == -1 && string.Equals(Convert.ToHexString(hasher.GetHashAndReset()), digest,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasBoundedGzipBody(FileStream input, long expectedBytes, S1Evidence? evidence,
        CancellationToken token)
    {
        input.Position = 0;
        Span<byte> header = stackalloc byte[3];
        input.ReadExactly(header);
        if (header[0] != 0x1f || header[1] != 0x8b || header[2] != 8)
        {
            return false;
        }

        input.Position = input.Length - 4;
        Span<byte> footerLength = stackalloc byte[4];
        input.ReadExactly(footerLength);
        if (BinaryPrimitives.ReadUInt32LittleEndian(footerLength) != expectedBytes)
        {
            return false;
        }

        input.Position = 0;
        using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        Span<byte> buffer = stackalloc byte[4096];
        long observed = 0;
        byte[] line = evidence is null ? [] : new byte[MaxS1RecordBytes];
        int lineLength = 0;
        int rows = 0;
        DateTimeOffset? priorExclusiveClose = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = gzip.Read(buffer[..(int)Math.Min(buffer.Length, expectedBytes - observed + 1)]);
            if (count == 0)
            {
                return observed == expectedBytes &&
                    (evidence is null || lineLength == 0 && rows == evidence.RowCount);
            }

            observed += count;
            if (observed > expectedBytes)
            {
                return false;
            }
            if (evidence is null)
            {
                continue;
            }

            foreach (byte value in buffer[..count])
            {
                if (value == (byte)'\n')
                {
                    if (lineLength == 0 || rows == evidence.RowCount ||
                        !VerifyS1Record(line.AsMemory(0, lineLength), evidence, rows, ref priorExclusiveClose))
                    {
                        return false;
                    }
                    rows++;
                    lineLength = 0;
                }
                else if (lineLength == line.Length)
                {
                    return false;
                }
                else
                {
                    line[lineLength++] = value;
                }
            }
        }
    }

    private static bool VerifyS1Record(ReadOnlyMemory<byte> line, S1Evidence expected, int sequence,
        ref DateTimeOffset? priorExclusiveClose)
    {
        using JsonDocument document = JsonDocument.Parse(line, DocumentOptions);
        JsonElement row = document.RootElement;
        bool matchesIdentity = HasUniqueProperties(row) &&
            row.GetProperty("venue").GetString() == SignalOkxS1CandleIntegrity.Venue &&
            row.GetProperty("product").GetString() == SignalOkxS1CandleIntegrity.Product &&
            row.GetProperty("instId").GetString() == expected.Instrument &&
            row.GetProperty("channel").GetString() == expected.Channel &&
            row.GetProperty("timeframe").GetString() == expected.Interval &&
            row.GetProperty("sessionId").GetString() == expected.SessionId &&
            row.GetProperty("synthetic").GetBoolean() &&
            row.GetProperty("metadataVersion").GetString() == expected.MetadataVersion &&
            string.Equals(row.GetProperty("metadataSha256").GetString(), expected.MetadataDigest,
                StringComparison.OrdinalIgnoreCase) &&
            row.GetProperty("stableSequence").TryGetInt64(out long actualSequence) && actualSequence == sequence &&
            row.GetProperty("revisionSha256").GetString() is { } revision && IsHexDigest(revision) &&
            row.GetProperty("rawFrameSha256").GetString() is { } rawDigest && IsHexDigest(rawDigest);
        if (!matchesIdentity || !row.GetProperty("openUtc").TryGetDateTimeOffset(out DateTimeOffset open) ||
            !row.GetProperty("inclusiveCloseUtc").TryGetDateTimeOffset(out DateTimeOffset inclusive) ||
            !row.GetProperty("exclusiveCloseUtc").TryGetDateTimeOffset(out DateTimeOffset exclusive) ||
            !row.GetProperty("receiveUtc").TryGetDateTimeOffset(out DateTimeOffset received) ||
            !row.GetProperty("availabilityUtc").TryGetDateTimeOffset(out DateTimeOffset available) ||
            open.Offset != TimeSpan.Zero || inclusive.Offset != TimeSpan.Zero || exclusive.Offset != TimeSpan.Zero ||
            received.Offset != TimeSpan.Zero || available.Offset != TimeSpan.Zero ||
            received < exclusive || available < received || open < expected.MetadataEffectiveUtc ||
            (priorExclusiveClose is { } prior && open != prior))
        {
            return false;
        }

        long intervalMs = OkxPublicRestClient.IntervalMilliseconds(expected.Interval);
        long openMs = open.ToUnixTimeMilliseconds();
        if (open.Ticks % TimeSpan.TicksPerMillisecond != 0 || openMs % intervalMs != 0 ||
            exclusive - open != TimeSpan.FromMilliseconds(intervalMs) ||
            exclusive - inclusive != TimeSpan.FromMilliseconds(1))
        {
            return false;
        }

        priorExclusiveClose = exclusive;
        return true;
    }

    private sealed record S1Evidence(string Instrument, string Channel, string Interval, string SessionId,
        string MetadataVersion, string MetadataDigest, DateTimeOffset MetadataEffectiveUtc, int RowCount);

    internal static async Task<int> ReportCommittedAsync(TextWriter output, TextWriter error, string summaryJson,
        Action<SignalOkxCapturePublicationStage>? onStage = null)
    {
        await TryReportCommittedAsync(output, error, summaryJson, onStage).ConfigureAwait(false);
        return 0;
    }

    internal static async Task<bool> TryReportCommittedAsync(TextWriter output, TextWriter error, string summaryJson,
        Action<SignalOkxCapturePublicationStage>? onStage = null)
    {
        try
        {
            onStage?.Invoke(SignalOkxCapturePublicationStage.AfterRenameBeforeReporting);
            await output.WriteLineAsync(summaryJson).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            await TryReportErrorAsync(error, $"OKX capture committed; reporting failed: {ex.GetType().Name}")
                .ConfigureAwait(false);
            return false;
        }
    }

    internal static async Task TryReportErrorAsync(TextWriter error, string message)
    {
        try
        {
            await error.WriteLineAsync(message).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Both diagnostic sinks may be down; the exit code and on-disk marker remain authoritative.
        }
    }
}
