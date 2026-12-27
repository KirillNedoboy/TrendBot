using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using Xunit;
using static TradingBot.App.SignalOkxOfflineAdmission;

namespace TradingBot.IntegrationTests;

// Never calls the network entry point. RunCoreAsync's injected emitter starts AFTER
// decoding; the separate Step model is not evidence of actual wire orchestration.
public sealed class SignalOkxProducerFaultTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tb-p01-fault-");
    private string Events => Path.Combine(_root.FullName, "events.jsonl.gz");
    private string Marker => Path.Combine(_root.FullName, "capture-summary.json");
    private const int Cap = 1 << 20;
    private const int MarkerReserve = 16 << 10;
    private const string Instrument = "BTC-USDT-SWAP";

    private Task<int> PublishAsync(Func<Action<object>, CancellationToken, Task> emit,
        Func<string, long>? free = null, TextWriter? output = null, TextWriter? error = null,
        Action<SignalOkxCapturePublicationStage>? onStage = null, CancellationToken? cancellationToken = null) =>
        SignalOkxMicrostructureCaptureCommand.RunCoreAsync(
            ["signal-only", "okx-microstructure-capture", "--symbol", "BTCUSDT",
                "--output", _root.FullName, "--duration-seconds", "30", "--max-megabytes", "1"],
            output ?? TextWriter.Null, error ?? TextWriter.Null, emit,
            free ?? (_ => long.MaxValue), cancellationToken ?? TestContext.Current.CancellationToken, onStage);

    private static Task Pair(Action<object> write, CancellationToken _)
    {
        write(new { sequence = 1, price = 0.125m });
        write(new { sequence = 2, price = 0.25m });
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("late", "MissingAck")]
    [InlineData("partial", "InvalidTrace")]
    [InlineData("duplicate", "InvalidTrace")]
    [InlineData("reconnect", "InvalidTrace")]
    [InlineData("loss", "DataLoss")]
    [InlineData("disconnect", "UnexpectedEof")]
    public void ValidPrefixCannotMaskControlFailure(string fault, string expected)
    {
        Step[] prefix =
        [
            new(2, Kind.Ack, "books", Instrument),
            new(3, Kind.Ack, "trades", Instrument),
            new(4, Kind.Ack, "mark-price", Instrument)
        ];
        var last = ParseFakeControl("""{"event":"subscribe","arg":{"channel":"liquidation-orders","instType":"SWAP"}}""", 5);
        var data = new Step(6, Kind.Data, "trades", Instrument);
        var close = new Step(DeadlineMs, Kind.Close, MeasuredLosses: 0);
        Step[] tail = fault switch
        {
            "late" => [last with { Milliseconds = AckDeadlineMs }, data with { Milliseconds = AckDeadlineMs + 1 }, close],
            "partial" => [ParseFakeControl("""{"event":"subscribe","arg":""", 5), last, data, close],
            "duplicate" => [last, data, last with { Milliseconds = 6 }, close],
            "reconnect" => [last, data, new(7, Kind.Connect), new(8, Kind.Connect), close],
            "loss" => [last, data, new(7, Kind.Lost), close],
            "disconnect" => [last, data],
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var limits = new Preflight(true, 1, ReserveBytes + SessionCapBytes + MinimumMarginBytes, 0);
        FakeReceipt Run(Step[] suffix) => RunFakeWithReceipt(() => true, () => true, [.. prefix, .. suffix],
            limits, TestContext.Current.CancellationToken);
        Assert.Equal(Outcome.SmokeOnly, Run([last, data, close]).Outcome);
        var receipt = Run(tail);
        Assert.Equal(expected, receipt.Outcome.ToString());
        Assert.Equal((1, 1, false), (receipt.ConnectAttempts, receipt.SubscribeAttempts, receipt.CoverageVerified));
    }

    [Theory]
    [InlineData("timeout", "TimeoutException")]
    [InlineData("disconnect", "EndOfStreamException")]
    [InlineData("serialization", "ArgumentException")]
    public async Task ProducerFailureAfterCompletePrefixLeavesOnlyQuarantinedEvents(string fault, string exception)
    {
        using var errors = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, await PublishAsync((write, _) =>
        {
            write(new { sequence = 1 });
            if (fault == "serialization")
            {
                write(new { sequence = 2, price = double.NaN });
                return Task.CompletedTask;
            }

            return Task.FromException(fault == "timeout" ? new TimeoutException() : new EndOfStreamException());
        }, error: errors));
        Assert.Contains(exception, errors.ToString(), StringComparison.Ordinal);
        Assert.Equal(Events, Assert.Single(_root.GetFiles()).FullName);
        Assert.NotEmpty(File.ReadAllBytes(Events));
        await RefuseRestartAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompressibleStreamBoundedBySinkOrFallingReserve(bool loseSpace)
    {
        // The free-space callback is consulted *before* each compressed write.
        // Deny the third write after a real prefix. No physical disk exhaustion.
        int checks = 0;
        int attempted = 0;
        using var errors = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        int result = await PublishAsync((write, _) =>
        {
            var generator = new Random(2417);
            var chunk = new byte[32768];
            for (int i = 0; i < 40; i++)
            {
                generator.NextBytes(chunk);
                attempted++;
                write(new { sequence = i, chunk });
            }

            return Task.CompletedTask;
        }, _ => ++checks >= 4 && loseSpace ? ReserveBytes + MarkerReserve : long.MaxValue, error: errors);

        Assert.Equal(1, result);
        Assert.Contains(nameof(IOException), errors.ToString(), StringComparison.Ordinal);
        Assert.True(checks >= 4);
        Assert.InRange(attempted, 1, 39);
        Assert.Equal(Events, Assert.Single(_root.GetFiles()).FullName);
        Assert.InRange(new FileInfo(Events).Length, 1L, loseSpace ? 65536L : Cap - MarkerReserve);
        if (!loseSpace)
        {
            Assert.True(new FileInfo(Events).Length > Cap / 2);
        }

        await RefuseRestartAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateCompetingMarkerIsNeverOverwrittenAndRestartCannotPromoteOrphans(bool targetPending)
    {
        string pending = Marker + ".pending";
        string occupied = targetPending ? pending : Marker;
        byte[] sentinel = "not-a-valid-receipt"u8.ToArray();
        using var errors = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, await PublishAsync((write, token) =>
        {
            File.WriteAllBytes(occupied, sentinel);
            return Pair(write, token);
        }, error: errors));
        Assert.Contains(nameof(IOException), errors.ToString(), StringComparison.Ordinal);
        Assert.Equal(sentinel, File.ReadAllBytes(occupied));
        Assert.True(File.Exists(Events));
        if (targetPending)
        {
            Assert.False(File.Exists(Marker));
        }
        else
        {
            // The valid pending receipt is not an atomic commit.
            VerifyPair(File.ReadAllBytes(Events), File.ReadAllBytes(pending));
        }

        await RefuseRestartAsync();
    }

    [Fact]
    public async Task SecondSessionCannotAcquireDirectoryWhileFirstEmitterIsActive()
    {
        bool contenderEntered = false;
        int contenderResult = -1;
        int first = await PublishAsync(async (write, token) =>
        {
            contenderResult = await PublishAsync((otherWrite, otherToken) =>
            {
                contenderEntered = true;
                return Pair(otherWrite, otherToken);
            });
            await Pair(write, token);
        });

        Assert.Equal(0, first);
        Assert.Equal(1, contenderResult);
        Assert.False(contenderEntered);
        VerifyPair(File.ReadAllBytes(Events), File.ReadAllBytes(Marker));
        Assert.Equal(2, _root.GetFiles().Length);
    }

    [Fact]
    public async Task OwnedQuotaDoesNotBoundIndependentTemporaryGrowth()
    {
        string temp = Path.Combine(_root.FullName, "other-writer.tmp");
        Assert.Equal(0, await PublishAsync((write, token) =>
        {
            File.WriteAllBytes(temp, new byte[Cap]);
            return Pair(write, token);
        }, _ => ReserveBytes + 4L * Cap - _root.GetFiles().Sum(file => file.Length)));
        VerifyPair(File.ReadAllBytes(Events), File.ReadAllBytes(Marker));
        Assert.InRange(new FileInfo(Events).Length + new FileInfo(Marker).Length, 1L, Cap);
        Assert.True(_root.GetFiles().Sum(file => file.Length) > Cap);
    }

    private sealed class FailedReport : StringWriter
    {
        public bool Attempted { get; private set; }

        public override Task WriteLineAsync(string? value)
        {
            Attempted = true;
            return Task.FromException(new IOException("synthetic report sink"));
        }
    }

    [Fact]
    [Trait("Category", "DefectProbe")]
    public async Task DefectProbeCommittedCaptureMustNotReturnOrdinaryFailureWhenReportingBreaks()
    {
        using var output = new FailedReport();
        int code = await PublishAsync(Pair, output: output);
        Assert.True(output.Attempted);
        VerifyPair(File.ReadAllBytes(Events), File.ReadAllBytes(Marker));
        Assert.False(File.Exists(Marker + ".pending"));
        await RefuseRestartAsync();
        // A committed session is not the same retry state as failure before publication.
        Assert.Equal(0, code);
    }

    [Fact]
    public async Task ExternalOracleRejectsTruncationBitFlipFalseCountAndReorderedContent()
    {
        Assert.Equal(0, await PublishAsync(Pair));
        byte[] payload = File.ReadAllBytes(Events);
        byte[] marker = File.ReadAllBytes(Marker);
        VerifyPair(payload, marker);
        byte[] damaged = (byte[])payload.Clone();
        damaged[^5] ^= 1;
        Assert.Equal("sha", Assert.Throws<InvalidDataException>(() => VerifyPair(damaged, marker)).Message);
        Assert.Equal("length", Assert.Throws<InvalidDataException>(() => VerifyPair(payload[..^8], marker)).Message);

        var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(marker)!;
        fields["marketRecordsWritten"] = JsonSerializer.SerializeToElement(1);
        Assert.Equal("count", Assert.Throws<InvalidDataException>(() =>
            VerifyPair(payload, JsonSerializer.SerializeToUtf8Bytes(fields))).Message);

        // Even consistent replacement hashes cannot certify a different fixture ordering.
        using var target = new MemoryStream();
        using (var gzip = new GZipStream(target, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(Second + Environment.NewLine + First + Environment.NewLine));
        }

        byte[] reordered = target.ToArray();
        fields["marketRecordsWritten"] = JsonSerializer.SerializeToElement(2);
        fields["compressedBytes"] = JsonSerializer.SerializeToElement(reordered.Length);
        fields["eventsSha256"] = JsonSerializer.SerializeToElement(Convert.ToHexString(SHA256.HashData(reordered)));
        Assert.Equal("rows", Assert.Throws<InvalidDataException>(() =>
            VerifyPair(reordered, JsonSerializer.SerializeToUtf8Bytes(fields))).Message);
        VerifyPair(File.ReadAllBytes(Events), File.ReadAllBytes(Marker));
    }

    [Theory]
    [InlineData(nameof(SignalOkxCapturePublicationStage.BeforeMarkerCreate), false, false)]
    [InlineData(nameof(SignalOkxCapturePublicationStage.AfterMarkerFlushBeforeRename), true, false)]
    [InlineData(nameof(SignalOkxCapturePublicationStage.AfterRenameBeforeReporting), false, true)]
    [InlineData(nameof(SignalOkxCapturePublicationStage.AfterRenameBeforeReporting), true, false)]
    public async Task InjectedBoundaryFailureCannotChangeVerifiedCommit(
        string stageName, bool cancel, bool throwWriteFailure)
    {
        var injectionStage = Enum.Parse<SignalOkxCapturePublicationStage>(stageName);
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        using var errors = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        bool reached = false;
        int exit = await PublishAsync(Pair, error: errors, onStage: stage =>
        {
            if (stage != injectionStage)
            {
                return;
            }

            reached = true;
            if (cancel)
            {
                cancellation.Cancel();
                return;
            }

            if (throwWriteFailure || stage == SignalOkxCapturePublicationStage.BeforeMarkerCreate)
            {
                throw new IOException("synthetic boundary failure");
            }
        }, cancellationToken: cancellation.Token);
        Assert.True(reached);
        Assert.True(File.Exists(Events));
        bool committed = injectionStage == SignalOkxCapturePublicationStage.AfterRenameBeforeReporting;
        Assert.Equal(committed ? 0 : 1, exit);
        Assert.Equal(committed, File.Exists(Marker));
        Assert.Equal(injectionStage == SignalOkxCapturePublicationStage.AfterMarkerFlushBeforeRename,
            File.Exists(Marker + ".pending"));
        Assert.Equal(committed ? SignalOkxCaptureReceiptState.Committed : SignalOkxCaptureReceiptState.IncompleteSession,
            InspectPublished());
        if (committed)
        {
            VerifyPair(File.ReadAllBytes(Events), File.ReadAllBytes(Marker));
            if (throwWriteFailure)
            {
                Assert.Contains("reporting failed", errors.ToString(), StringComparison.Ordinal);
            }
        }

        await RefuseRestartAsync();
    }

    [Theory]
    [InlineData("marker")]
    [InlineData("payload")]
    public async Task CorruptedCommittedArtifactCannotInspectAsCommittedOrBeOverwritten(string damaged)
    {
        Assert.Equal(SignalOkxCaptureReceiptState.Empty, InspectPublished());
        Assert.Equal(0, await PublishAsync(Pair));
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, InspectPublished());
        if (damaged == "marker")
        {
            File.WriteAllText(Marker, "{not-json");
        }
        else
        {
            byte[] bytes = File.ReadAllBytes(Events);
            bytes[^1] ^= 1;
            File.WriteAllBytes(Events, bytes);
        }

        Assert.Equal(SignalOkxCaptureReceiptState.CommitUnknown, InspectPublished());
        await RefuseRestartAsync();
    }

    [Fact]
    public async Task LegacyPublicCaptureGateDeniesBeforeDiskProbeWithoutStopFile()
    {
        string child = Path.Combine(_root.FullName, "not-created");
        using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        using var error = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        int freeBytesChecks = 0;
        // Same production path as public RunAsync; a guard regression still fails closed
        // at the first space probe earlier than any concrete transport construction.
        int code = await SignalOkxMicrostructureCaptureCommand.RunCoreAsync(
            ["signal-only", "okx-microstructure-capture", "--symbol", "BTCUSDT",
                "--output", child, "--duration-seconds", "30", "--max-megabytes", "1"],
            output, error, null, _ =>
            {
                freeBytesChecks++;
                throw new IOException("synthetic disk probe trap");
            }, TestContext.Current.CancellationToken);

        Assert.Equal(1, code);
        Assert.Equal(0, freeBytesChecks);
        Assert.False(Directory.Exists(child));
        Assert.Empty(output.ToString());
        Assert.Contains("NETWORK NO-GO", error.ToString(), StringComparison.Ordinal);
    }

    private SignalOkxCaptureReceiptState InspectPublished() => SignalOkxCaptureReceipt.Inspect(
        _root.FullName, "okx-microstructure-capture-summary-v1", "events.jsonl.gz", "capture-summary.json", Cap);

    private const string First = """{"sequence":1,"price":0.125}""";
    private const string Second = """{"sequence":2,"price":0.25}""";

    private static void VerifyPair(byte[] payload, byte[] summary)
    {
        using var receipt = JsonDocument.Parse(summary);
        var root = receipt.RootElement;
        if (root.GetProperty("compressedBytes").GetInt64() != payload.Length)
        {
            throw new InvalidDataException("length");
        }

        if (root.GetProperty("eventsSha256").GetString() != Convert.ToHexString(SHA256.HashData(payload)))
        {
            throw new InvalidDataException("sha");
        }

        if (root.GetProperty("marketRecordsWritten").GetInt32() != 2)
        {
            throw new InvalidDataException("count");
        }

        Assert.True(root.GetProperty("synthetic").GetBoolean());
        Assert.False(root.GetProperty("coverageVerified").GetBoolean());
        Assert.Equal(Instrument, root.GetProperty("instId").GetString());
        Assert.Equal("events.jsonl.gz", root.GetProperty("eventsFile").GetString());
        using var input = new MemoryStream(payload);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        byte[] expected = Encoding.UTF8.GetBytes(First + Environment.NewLine + Second + Environment.NewLine);
        Assert.Equal(expected.Length, root.GetProperty("uncompressedBytes").GetInt64());
        byte[] actual = new byte[expected.Length];
        gzip.ReadExactly(actual);
        if (gzip.ReadByte() != -1 || !actual.AsSpan().SequenceEqual(expected))
        {
            throw new InvalidDataException("rows");
        }
    }

    private async Task RefuseRestartAsync()
    {
        var before = _root.GetFiles().ToDictionary(file => file.FullName, file => File.ReadAllBytes(file.FullName));
        bool entered = false;
        Assert.Equal(1, await PublishAsync((_, _) =>
        {
            entered = true;
            return Task.CompletedTask;
        }));
        Assert.False(entered);
        Assert.Equal(before.Count, _root.GetFiles().Length);
        foreach (var (path, bytes) in before)
        {
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}
