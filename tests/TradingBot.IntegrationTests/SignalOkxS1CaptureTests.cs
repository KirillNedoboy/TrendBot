using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using Xunit;
using static TradingBot.App.SignalOkxOfflineAdmission;
using Session = TradingBot.App.SignalOkxS1CaptureSession;

namespace TradingBot.IntegrationTests;

[Collection(nameof(SignalOkxS1VolumeExclusive))]
public sealed class SignalOkxS1CaptureTests : IDisposable
{
    private const string Instrument = "BTC-USDT-SWAP";
    private const string Channel = "candle1m";
    private const string Hello = """{"event":"subscribe","arg":{"channel":"candle1m","instId":"BTC-USDT-SWAP"}}""";
    private const string First = """["0","50.01","52","48","50","300","3.012345678901","150.5","1"]""";
    private const string Second = """["60000","50","53","49","51",null,"3.1","153","1"]""";
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddMinutes(3);
    private static readonly Preflight Approved = new(true, 0, long.MaxValue, MinimumMarginBytes);
    private static readonly SignalOkxS1InstrumentMetadata Metadata = new(Instrument, "SWAP", "USDT", "USDT",
        0.01m, 0.01m, 0.01m, 0.1m, "BTC", DateTimeOffset.UnixEpoch, "fixture", "fixture-v1", true);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tb-p02-s1-");

    private string PayloadPath => Path.Combine(_directory.FullName, "events.jsonl.gz");
    private string MarkerPath => Path.Combine(_directory.FullName, "capture-summary.json");

    [Theory]
    [InlineData("unknown-ip")]
    [InlineData("shared-ip-budget")]
    [InlineData("low-disk")]
    [InlineData("wrong-metadata")]
    [InlineData("cancelled")]
    public async Task DeniedBeforeFactoryCannotConnectSubscribeOrPublish(string fault)
    {
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        Preflight limit = fault switch
        {
            "unknown-ip" => Approved with { SharedIpBudgetVerified = false },
            "shared-ip-budget" => Approved with { CompetingConnectsPerSlidingSecond = 3 },
            "low-disk" => Approved with { FreeBytes = ReserveBytes },
            _ => Approved
        };
        if (fault == "cancelled")
        {
            cancellation.Cancel();
        }

        var metadata = fault == "wrong-metadata" ? Metadata with { Product = "SPOT" } : Metadata;
        var wire = new ScriptTransport([Hello, Frame(First)]);
        int factories = 0;
        var run = await Session.RunAsync(_directory.FullName, metadata, Channel, limit, () =>
        {
            factories++;
            return wire;
        }, new FixtureClock(), TextWriter.Null, TextWriter.Null, cancellation.Token, _ => long.MaxValue);

        Assert.NotEqual(0, run.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(run.Reason));
        Assert.Equal((0, 0, 0, 0), (factories, wire.Connects, wire.Subscribes, wire.Reads));
        Assert.Equal(0, run.Counters.PublishedRecords);
        Assert.Empty(_directory.GetFileSystemInfos());
    }

    [Fact]
    public async Task RealSessionPublishesTwoRowsFromOneFragmentedMarketMessage()
    {
        string frame = Frame(First, Second);
        var wire = new ScriptTransport([Hello, frame], fragmentBytes: 19);
        var run = await Session.RunAsync(_directory.FullName, Metadata, Channel, Approved, () => wire,
            new FixtureClock(), TextWriter.Null, TextWriter.Null, TestContext.Current.CancellationToken,
            _ => long.MaxValue);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("committed", run.Reason);
        Assert.Equal((1, 1, Instrument, Channel, true),
            (wire.Connects, wire.Subscribes, wire.Instrument, wire.Channel, wire.Disposed));
        Assert.True(wire.Reads > 2);
        Assert.Equal(2, run.Counters.RawMessagesReceived);
        Assert.Equal(1, run.Counters.Acknowledgements);
        Assert.Equal(1, run.Counters.MessagesAccepted);
        Assert.Equal(0, run.Counters.MessagesRejected);
        Assert.Equal(2, run.Counters.SerializedRecords);
        Assert.Equal(2, run.Counters.PublishedRecords);
        Assert.Equal(2, _directory.GetFiles().Length);
        byte[] compressed = File.ReadAllBytes(PayloadPath);

        using JsonDocument marker = JsonDocument.Parse(File.ReadAllBytes(MarkerPath));
        Assert.Equal(compressed.Length, marker.RootElement.GetProperty("compressedBytes").GetInt32());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(compressed)),
            marker.RootElement.GetProperty("eventsSha256").GetString()!.ToUpperInvariant());

        using var stream = new MemoryStream(compressed);
        using var gzip = new GZipStream(stream, CompressionMode.Decompress);
        using var lines = new StreamReader(gzip, Encoding.UTF8);
        using JsonDocument a = JsonDocument.Parse(Assert.IsType<string>(lines.ReadLine()));
        using JsonDocument b = JsonDocument.Parse(Assert.IsType<string>(lines.ReadLine()));
        Assert.Null(lines.ReadLine());
        JsonElement row = a.RootElement;
        Assert.Equal("OKX", Field(row, "venue").GetString(), ignoreCase: true);
        Assert.Equal("SWAP", Field(row, "product").GetString());
        Assert.Equal(Instrument, Field(row, "instId").GetString());
        Assert.Equal(Channel, Field(row, "channel").GetString());
        Assert.Equal(DateTimeOffset.UnixEpoch, Field(row, "openUtc").GetDateTimeOffset());
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMilliseconds(59_999), Field(row, "inclusiveCloseUtc").GetDateTimeOffset());
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(1), Field(row, "exclusiveCloseUtc").GetDateTimeOffset());
        Assert.Equal(Now, Field(row, "receiveUtc").GetDateTimeOffset());
        Assert.Equal(Now, Field(row, "availabilityUtc").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, Field(row, "exchangePublicationUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, Field(row, "sourceSequence").ValueKind);
        Assert.Equal(300m, Field(row, "contractVolume").GetDecimal());
        Assert.Equal(3.012345678901m, Field(row, "baseVolume").GetDecimal());
        Assert.Equal(150.5m, Field(row, "quoteVolume").GetDecimal());
        Assert.Equal("fixture-v1", Field(row, "metadataVersion").GetString());
        Assert.Equal(64, Field(row, "metadataSha256").GetString()!.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(frame))),
            Field(row, "rawFrameSha256").GetString()!.ToUpperInvariant());
        Assert.True(Field(row, "synthetic").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Field(b.RootElement, "contractVolume").ValueKind);
        Assert.NotEqual(Field(row, "revisionSha256").GetString(), Field(b.RootElement, "revisionSha256").GetString());
        Assert.Equal(Field(row, "stableSequence").GetInt64() + 1, Field(b.RootElement, "stableSequence").GetInt64());
    }

    [Theory]
    [InlineData("no-ack", "missing-ack")]
    [InlineData("wrong-ack", "invalid-ack")]
    [InlineData("duplicate-ack", "duplicate-ack")]
    [InlineData("invalid-json", "parse-failure")]
    [InlineData("oversize", "frame-too-large")]
    public async Task BadControlOrFrameCannotPublishAnArtifact(string fault, string expected)
    {
        string[] input = fault switch
        {
            "no-ack" => [],
            "wrong-ack" => [Hello.Replace(Instrument, "ETH-USDT-SWAP", StringComparison.Ordinal), Frame(First)],
            "duplicate-ack" => [Hello, Hello, Frame(First)],
            "invalid-json" => [Hello, "{partial"],
            "oversize" => [Hello, new string('x', 1_048_577)],
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var wire = new ScriptTransport(input);
        var run = await Session.RunAsync(_directory.FullName, Metadata, Channel, Approved, () => wire,
            new FixtureClock(), TextWriter.Null, TextWriter.Null, TestContext.Current.CancellationToken,
            _ => long.MaxValue);
        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal(expected, run.Reason);
        Assert.Equal((1, 1, true), (wire.Connects, wire.Subscribes, wire.Disposed));
        Assert.Equal(0, run.Counters.PublishedRecords);
        Assert.False(File.Exists(MarkerPath));
    }

    [Theory]
    [InlineData("wrong-inst")]
    [InlineData("missing-inst")]
    [InlineData("wrong-product")]
    [InlineData("wrong-channel")]
    [InlineData("forming")]
    [InlineData("negative-volume")]
    [InlineData("geometry")]
    [InlineData("decimal")]
    [InlineData("conflicting-revision")]
    [InlineData("out-of-order")]
    [InlineData("gap")]
    public async Task InvalidMarketObservationCannotBecomeAValidReceipt(string fault)
    {
        string frame = fault switch
        {
            "wrong-inst" => Frame(First).Replace(Instrument, "ETH-USDT-SWAP", StringComparison.Ordinal),
            "missing-inst" => Frame(First).Replace(""","instId":"BTC-USDT-SWAP" """.TrimEnd(), "", StringComparison.Ordinal),
            "wrong-product" => Frame(First).Replace("""{"arg":{""", """{"arg":{"instType":"SPOT",""", StringComparison.Ordinal),
            "wrong-channel" => Frame(First).Replace(Channel, "candle5m", StringComparison.Ordinal),
            "forming" => Frame(First.Replace(""" "1"] """.Trim(), """ "0"] """.Trim(), StringComparison.Ordinal)),
            "negative-volume" => Frame(First.Replace("3.012345678901", "-3.012345678901", StringComparison.Ordinal)),
            "geometry" => Frame(First.Replace("\"52\"", "\"47\"", StringComparison.Ordinal)),
            "decimal" => Frame(First.Replace("\"52\"", "\"NaN\"", StringComparison.Ordinal)),
            "conflicting-revision" => Frame(First, First.Replace("\"50\"", "\"50.1\"", StringComparison.Ordinal)),
            "out-of-order" => Frame(Second, First),
            "gap" => Frame(First, Second.Replace("60000", "120000", StringComparison.Ordinal)),
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        Assert.NotEqual(Frame(First), frame);
        var wire = new ScriptTransport([Hello, frame]);
        var run = await Session.RunAsync(_directory.FullName, Metadata, Channel, Approved, () => wire,
            new FixtureClock(), TextWriter.Null, TextWriter.Null, TestContext.Current.CancellationToken,
            _ => long.MaxValue);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal(0, run.Counters.PublishedRecords);
        Assert.False(File.Exists(MarkerPath));
        Assert.True(run.Counters.MessagesRejected > 0 || run.Counters.Dropped > 0);
        if (fault is "wrong-inst" or "missing-inst" or "wrong-product")
        {
            Assert.Equal(1, run.Counters.InvalidInstrument);
        }

        if (fault == "wrong-channel")
        {
            Assert.Equal(1, run.Counters.UnsupportedChannel);
        }
    }

    [Fact]
    public async Task ClaimedDirectoryRejectsRetryWithoutSecondTransport()
    {
        var first = new ScriptTransport([Hello, Frame(First)]);
        var published = await Session.RunAsync(_directory.FullName, Metadata, Channel, Approved, () => first,
            new FixtureClock(), TextWriter.Null, TextWriter.Null, TestContext.Current.CancellationToken,
            _ => long.MaxValue);
        Assert.Equal(0, published.ExitCode);
        byte[] oldPayload = File.ReadAllBytes(PayloadPath);
        byte[] oldReceipt = File.ReadAllBytes(MarkerPath);
        int secondFactories = 0;
        var retry = await Session.RunAsync(_directory.FullName, Metadata, Channel, Approved, () =>
        {
            secondFactories++;
            return new ScriptTransport([Hello, Frame(Second)]);
        }, new FixtureClock(), TextWriter.Null, TextWriter.Null, TestContext.Current.CancellationToken, _ => long.MaxValue);
        Assert.NotEqual(0, retry.ExitCode);
        Assert.Equal(0, secondFactories);
        Assert.Equal(0, retry.Counters.PublishedRecords);
        Assert.Equal(oldPayload, File.ReadAllBytes(PayloadPath));
        Assert.Equal(oldReceipt, File.ReadAllBytes(MarkerPath));
    }

    [Theory]
    [InlineData(false, "cancelled")]
    [InlineData(true, "missing-ack")]
    public async Task CancelOrAckDeadlineBeforeAcceptedBatchCannotCommit(bool hitAckDeadline, string expected)
    {
        using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        var clock = new FixtureClock();
        var wire = new ScriptTransport([Hello, Frame(First)], beforeRead: read =>
        {
            if (hitAckDeadline && read == 1)
            {
                clock.SetElapsed(AckDeadlineMs);
            }
            else if (!hitAckDeadline && read == 2)
            {
                cancellation.Cancel();
            }
        });

        var run = await Session.RunAsync(_directory.FullName, Metadata, Channel, Approved, () => wire, clock,
            TextWriter.Null, TextWriter.Null, cancellation.Token, _ => long.MaxValue);
        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal(expected, run.Reason);
        Assert.Equal(hitAckDeadline ? 0 : 1, run.Counters.Acknowledgements);
        Assert.Equal(0, run.Counters.PublishedRecords);
        Assert.True(wire.Disposed);
        Assert.False(File.Exists(MarkerPath));
    }

    [Fact]
    public async Task CaptureReceiptStillVerifiesWhenResultReportingThrows()
    {
        using var output = new FailingOutput();
        using var error = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
        var run = await Session.RunAsync(_directory.FullName, Metadata, Channel, Approved,
            () => new ScriptTransport([Hello, Frame(First)]), new FixtureClock(), output, error,
            TestContext.Current.CancellationToken, _ => long.MaxValue);

        Assert.Equal(0, run.ExitCode);
        Assert.True(run.ReportingFailed);
        Assert.Equal(1, run.Counters.PublishedRecords);
        Assert.Contains("reporting", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SignalOkxCaptureReceiptState.Committed,
            SignalOkxCaptureReceipt.Inspect(_directory.FullName, Session.ReceiptKind, "events.jsonl.gz",
                "capture-summary.json", SessionCapBytes));
    }

    private sealed class FailingOutput : StringWriter
    {
        public override Task WriteLineAsync(string? value) =>
            Task.FromException(new IOException("synthetic report failure"));
    }

    [Fact]
    public async Task FormingFrameIsCountedButCannotContaminateLaterClosedCommit()
    {
        const string forming = """["0","50.01","52","48","50","300","3","150","0"]""";
        var wire = new ScriptTransport([Hello, Frame(forming), Frame(First)]);
        var run = await Session.RunAsync(_directory.FullName, Metadata, Channel, Approved, () => wire,
            new FixtureClock(), TextWriter.Null, TextWriter.Null, TestContext.Current.CancellationToken,
            _ => long.MaxValue);
        Assert.Equal(0, run.ExitCode);
        Assert.Equal((3, 1, 1, 1, 0, 1), (run.Counters.RawMessagesReceived, run.Counters.MessagesAccepted,
            run.Counters.MessagesRejected, run.Counters.NonClosed, run.Counters.Unknown, run.Counters.PublishedRecords));
        using JsonDocument marker = JsonDocument.Parse(File.ReadAllBytes(MarkerPath));
        Assert.Equal(1, marker.RootElement.GetProperty("counters").GetProperty("nonClosed").GetInt32());
        Assert.Equal(1, marker.RootElement.GetProperty("marketRecordsWritten").GetInt32());
    }

    private static string Frame(params string[] rows) =>
        """{"arg":{"channel":"candle1m","instId":"BTC-USDT-SWAP"},"data":[""" + string.Join(',', rows) + "]}";

    private static JsonElement Field(JsonElement element, string name) =>
        Assert.Single(element.EnumerateObject(), p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    private sealed class FixtureClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => _timestamp;
        public override DateTimeOffset GetUtcNow() => Now;
        public void SetElapsed(long milliseconds) => _timestamp = milliseconds;
    }

    private sealed class ScriptTransport(string[] messages, int fragmentBytes = 8192,
        Action<int>? beforeRead = null) : Session.Transport
    {
        private readonly Queue<byte[]> _messages = new(messages.Select(Encoding.UTF8.GetBytes));
        private byte[]? _current;
        private int _offset;
        public int Connects { get; private set; }
        public int Subscribes { get; private set; }
        public int Reads { get; private set; }
        public string? Instrument { get; private set; }
        public string? Channel { get; private set; }
        public bool Disposed { get; private set; }

        internal override ValueTask ConnectAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Connects++;
            return ValueTask.CompletedTask;
        }

        internal override ValueTask SubscribeAsync(string instrument, string channel, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Subscribes++;
            Instrument = instrument;
            Channel = channel;
            return ValueTask.CompletedTask;
        }

        internal override ValueTask<Session.ReadResult> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reads++;
            beforeRead?.Invoke(Reads);
            if (_current is null && !_messages.TryDequeue(out _current))
            {
                return ValueTask.FromResult(new Session.ReadResult(0, true, true));
            }

            int count = Math.Min(Math.Min(buffer.Length, fragmentBytes), _current!.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            bool end = _offset == _current.Length;
            if (end)
            {
                _current = null;
                _offset = 0;
            }

            return ValueTask.FromResult(new Session.ReadResult(count, end, false));
        }

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    public void Dispose() => _directory.Delete(recursive: true);
}
