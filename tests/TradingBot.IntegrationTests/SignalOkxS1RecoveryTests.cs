using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalOkxS1RecoveryTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddHours(3);
    private static readonly SignalOkxS1InstrumentMetadata Metadata = new("BTC-USDT-SWAP", "SWAP", "USDT", "USDT",
        0.01m, 1m, 1m, 0.01m, "BTC", DateTimeOffset.UnixEpoch, "synthetic-tests", "version-a", true);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("trendbot-s1-recovery-");

    private string Payload => Path.Combine(_directory.FullName, SignalOkxS1CaptureSession.PayloadFile);
    private string Marker => Path.Combine(_directory.FullName, SignalOkxS1CaptureSession.SummaryFile);

    private SignalOkxCaptureReceiptState Inspect(long cap = 1_048_576) =>
        SignalOkxCaptureReceipt.InspectS1(_directory.FullName, cap, TestContext.Current.CancellationToken);

    [Fact]
    public void EmptyAndPendingPublicationAreNeverCommitted()
    {
        Assert.Equal(SignalOkxCaptureReceiptState.Empty, Inspect());
        WritePayload(BuildCanonicalLine());
        Assert.Equal(SignalOkxCaptureReceiptState.IncompleteSession, Inspect());
        File.WriteAllText(Marker + ".pending", """{"synthetic":true}""");
        Assert.Equal(SignalOkxCaptureReceiptState.IncompleteSession, Inspect());
        Assert.True(File.Exists(Marker + ".pending"));
        Assert.True(File.Exists(Payload));
    }

    [Fact]
    public void FinalMarkerWithoutPayloadIsCorrupted()
    {
        File.WriteAllText(Marker, "{}");
        Assert.Equal(SignalOkxCaptureReceiptState.Corrupted, Inspect());
    }

    [Fact]
    public void BothReceiptVersionSpellingsRetainReadOnlyDeterministicVerification()
    {
        var line = BuildCanonicalLine();
        WriteMarker(WritePayload(line), line.Length, rowCount: 1, version: null);
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, Inspect());

        WriteMarker(File.ReadAllBytes(Payload), line.Length, rowCount: 1);
        byte[] originalMarker = File.ReadAllBytes(Marker);
        byte[] originalPayload = File.ReadAllBytes(Payload);
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, Inspect(cap: originalMarker.Length + originalPayload.Length));
        Assert.Equal(SignalOkxCaptureReceiptState.Corrupted, Inspect(cap: originalMarker.Length + originalPayload.Length - 1));
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, Inspect());
        Assert.Equal(originalMarker, File.ReadAllBytes(Marker));
        Assert.Equal(originalPayload, File.ReadAllBytes(Payload));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnknownVersionFailsClosed(bool useDiscriminator)
    {
        var canonicalLine = BuildCanonicalLine();
        WriteMarker(WritePayload(canonicalLine), canonicalLine.Length, rowCount: 1, version: useDiscriminator ? 1 : 99,
            change: marker =>
            {
                if (useDiscriminator)
                {
                    marker["kind"] = "okx-s1-capture-summary-v99";
                }
            });
        Assert.Equal(SignalOkxCaptureReceiptState.UnsupportedVersion, Inspect());
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("length")]
    [InlineData("count")]
    [InlineData("marker-metadata-instrument")]
    [InlineData("marker-metadata-version")]
    [InlineData("claimed-expansion-oversize")]
    [InlineData("counters-disagree")]
    [InlineData("claimed-coverage")]
    public void SealedMarkerCorruptionCannotBeTreatedAsCommit(string field)
    {
        byte[] line = BuildCanonicalLine();
        var payload = WritePayload(line);
        WriteMarker(payload, line.Length, 1, change: marker =>
        {
            switch (field)
            {
                case "checksum":
                    marker["eventsSha256"] = new string('0', 64);
                    break;
                case "length":
                    marker["compressedBytes"] = payload.Length - 1;
                    break;
                case "count":
                    marker["marketRecordsWritten"] = 2;
                    marker["counters"]!["publishedRecords"] = 2;
                    marker["counters"]!["serializedRecords"] = 2;
                    break;
                case "marker-metadata-instrument":
                    marker["metadata"]!["instId"] = "ETH-USDT-SWAP";
                    break;
                case "marker-metadata-version":
                    marker["metadata"]!["version"] = "version-b";
                    break;
                case "claimed-expansion-oversize":
                    marker["uncompressedBytes"] = 1_048_577;
                    marker["counters"]!["serializedBytes"] = 1_048_577;
                    break;
                case "counters-disagree":
                    marker["counters"]!["publishedRecords"] = 2;
                    break;
                case "claimed-coverage":
                    marker["coverageVerified"] = true;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(field));
            }
        });
        Assert.Equal(SignalOkxCaptureReceiptState.Corrupted, Inspect());
    }

    [Theory]
    [InlineData("instId", "ETH-USDT-SWAP")]
    [InlineData("channel", "candle1m")]
    [InlineData("timeframe", "1m")]
    [InlineData("sessionId", "different-session")]
    [InlineData("metadataVersion", "version-b")]
    [InlineData("metadataSha256", "not-the-metadata-hash")]
    [InlineData("product", "FUTURES")]
    [InlineData("venue", "OTHER")]
    public void IndependentlySealedForeignRowIsRejected(string field, string value)
    {
        var line = BuildCanonicalLine(row => row[field] = value);
        WriteMarker(WritePayload(line), line.Length, rowCount: 1);
        Assert.Equal(SignalOkxCaptureReceiptState.Corrupted, Inspect());
    }

    [Fact]
    public void RowSequenceStartsAtZeroAndCannotRepeat()
    {
        byte[] row = BuildCanonicalLine();
        byte[] valid = [.. row, .. BuildCanonicalLine(static node => node["stableSequence"] = 1, openMilliseconds: 3_600_000)];
        WriteMarker(WritePayload(valid), valid.Length, rowCount: 2);
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, Inspect());
        byte[] replay = [.. row, .. row];
        WriteMarker(WritePayload(replay), replay.Length, rowCount: 2);
        Assert.Equal(SignalOkxCaptureReceiptState.Corrupted, Inspect());
        byte[] replayRenumbered = [.. row, .. BuildCanonicalLine(static node => node["stableSequence"] = 1)];
        WriteMarker(WritePayload(replayRenumbered), replayRenumbered.Length, rowCount: 2);
        Assert.Equal(SignalOkxCaptureReceiptState.Corrupted, Inspect());
    }

    [Theory]
    [InlineData("truncate")]
    [InlineData("invalid-magic")]
    [InlineData("broken-crc")]
    [InlineData("claimed-expansion-smaller")]
    [InlineData("corrupt-jsonl")]
    [InlineData("json-depth")]
    [InlineData("row-oversize")]
    [InlineData("missing-lf")]
    public void ResealedInvalidBodyDoesNotBecomeCommitted(string failure)
    {
        byte[] row = failure switch
        {
            "corrupt-jsonl" => "{bad}\n"u8.ToArray(),
            "json-depth" => BuildCanonicalLine(r =>
            {
                JsonNode? nested = JsonValue.Create(0);
                for (int d = 0; d < 32; d++)
                {
                    nested = new JsonArray(nested);
                }
                r["deep"] = nested;
            }),
            "row-oversize" => BuildCanonicalLine(r => r["overflow"] = new string('x', 5000)),
            "missing-lf" => BuildCanonicalLine()[..^1],
            _ => BuildCanonicalLine()
        };
        byte[] payload = WritePayload(row);
        int expanded = row.Length;
        switch (failure)
        {
            case "truncate":
                payload = payload[..^4];
                break;
            case "invalid-magic":
                payload[0] = 0;
                break;
            case "broken-crc":
                payload[^8] ^= 1;
                break;
            case "claimed-expansion-smaller":
                expanded--;
                BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(payload.Length - 4), expanded);
                break;
        }
        File.WriteAllBytes(Payload, payload);
        WriteMarker(payload, expanded, rowCount: 1);
        Assert.Equal(SignalOkxCaptureReceiptState.Corrupted, Inspect());
    }

    [Fact]
    public void CancelledInspectionAndInvalidBasenameNeverAnswerCommitted()
    {
        byte[] line = BuildCanonicalLine();
        WriteMarker(WritePayload(line), line.Length, rowCount: 1);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Equal(SignalOkxCaptureReceiptState.CommitUnknown, SignalOkxCaptureReceipt.InspectS1(_directory.FullName, 1_048_576, cancelled.Token));
        Assert.Equal(SignalOkxCaptureReceiptState.CommitUnknown, SignalOkxCaptureReceipt.Inspect(
            _directory.FullName, SignalOkxS1CaptureSession.ReceiptKind, "../events.jsonl.gz",
            SignalOkxS1CaptureSession.SummaryFile, 1_048_576));
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, Inspect());
    }

    [Fact]
    public void AncestorReparsePathCanNeverVerifyOtherwiseValidSession()
    {
        byte[] line = BuildCanonicalLine();
        WriteMarker(WritePayload(line), line.Length, rowCount: 1);
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, Inspect());

        DirectoryInfo backing = _directory.CreateSubdirectory("backing");
        DirectoryInfo nested = backing.CreateSubdirectory("result");
        File.Copy(Payload, Path.Combine(nested.FullName, SignalOkxS1CaptureSession.PayloadFile));
        File.Copy(Marker, Path.Combine(nested.FullName, SignalOkxS1CaptureSession.SummaryFile));
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(SignalOkxCaptureReceiptState.Committed,
            SignalOkxCaptureReceipt.InspectS1(nested.FullName, 1_048_576, token));

        string link = Path.Combine(_directory.FullName, "link");
        Directory.CreateSymbolicLink(link, backing.FullName);
        Assert.Equal(SignalOkxCaptureReceiptState.CommitUnknown,
            SignalOkxCaptureReceipt.InspectS1(Path.Combine(link, nested.Name), 1_048_576, token));

        Assert.Equal(SignalOkxCaptureReceiptState.CommitUnknown,
            SignalOkxCaptureReceipt.InspectS1(Path.Combine(backing.FullName, "..", "backing", nested.Name),
                1_048_576, token));
    }

    private static byte[] BuildCanonicalLine(Action<JsonObject>? change = null, long openMilliseconds = 0)
    {
        var parser = new SignalOkxS1CandleIntegrity(Metadata, "candle1H", "recovery");
        SignalOkxS1CandleBatch batch = parser.Process(
            $$$"""{"arg":{"channel":"candle1H","instId":"BTC-USDT-SWAP"},"data":[["{{{openMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}","50","52","48","50","300","3","150","1"]]}""",
            Now, Now);
        Assert.Null(batch.Reason);
        JsonObject row = Assert.IsType<JsonObject>(JsonSerializer.SerializeToNode(Assert.Single(batch.Rows), WebJson));
        change?.Invoke(row);
        return Encoding.UTF8.GetBytes(row.ToJsonString() + "\n");
    }

    private byte[] WritePayload(byte[] raw)
    {
        var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(raw);
        }
        byte[] bytes = buffer.ToArray();
        File.WriteAllBytes(Payload, bytes);
        return bytes;
    }

    private void WriteMarker(byte[] payload, int expanded, int rowCount, int? version = 1,
        Action<JsonObject>? change = null)
    {
        var receipt = new JsonObject
        {
            ["kind"] = SignalOkxS1CaptureSession.ReceiptKind,
            ["execution"] = "none",
            ["synthetic"] = true,
            ["coverageVerified"] = false,
            ["eventsFile"] = SignalOkxS1CaptureSession.PayloadFile,
            ["eventsSha256"] = Convert.ToHexString(SHA256.HashData(payload)),
            ["compressedBytes"] = payload.Length,
            ["uncompressedBytes"] = expanded,
            ["marketRecordsWritten"] = rowCount,
            ["venue"] = "OKX",
            ["product"] = "SWAP",
            ["instrument"] = "BTC-USDT-SWAP",
            ["channel"] = "candle1H",
            ["sessionId"] = "recovery",
            ["metadata"] = JsonSerializer.SerializeToNode(Metadata, WebJson),
            ["counters"] = new JsonObject
            {
                ["serializedBytes"] = expanded,
                ["serializedRecords"] = rowCount,
                ["publishedRecords"] = rowCount
            }
        };
        if (version.HasValue)
        {
            receipt["receiptVersion"] = version.Value;
        }
        change?.Invoke(receipt);
        File.WriteAllText(Marker, receipt.ToJsonString());
    }

    public void Dispose() => _directory.Delete(recursive: true);
}

