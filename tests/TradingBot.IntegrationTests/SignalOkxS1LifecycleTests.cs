using System.Globalization;
using System.Text;
using TradingBot.App;
using Xunit;
using static TradingBot.App.SignalOkxOfflineAdmission;
using Session = TradingBot.App.SignalOkxS1CaptureSession;

namespace TradingBot.IntegrationTests;

[Collection(nameof(SignalOkxS1VolumeExclusive))]
public sealed class SignalOkxS1LifecycleTests : IDisposable
{
    private const string Instrument = "BTC-USDT-SWAP";
    private const string Channel = "candle1H";
    private const string Ack = """{"event":"subscribe","arg":{"channel":"candle1H","instId":"BTC-USDT-SWAP"}}""";
    private const string Forming = """["3600000","50","53","49","51","3","3","153","0"]""";
    private const string Closed = """["0","50","53","49","51","3","3","153","1"]""";
    private const string Second = """["3600000","50","53","49","51","3","3","153","1"]""";
    private static readonly Preflight Approved = new(true, 0, long.MaxValue, MinimumMarginBytes);
    private static readonly SignalOkxS1InstrumentMetadata Metadata = new(Instrument, "SWAP", "USDT", "USDT",
        0.01m, 0.01m, 0.01m, 0.1m, "BTC", DateTimeOffset.UnixEpoch, "fixture", "fixture-v1", true);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tb-p03-life-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Marker => Path.Combine(_root.FullName, Session.SummaryFile);

    [Fact]
    public async Task SameFormingFrameProvesTransportButNeverCreatesCanonicalObservation()
    {
        var wire = new Wire([B(Ack), B(Frame(Forming))]);
        Session.Result result = await Run(wire, new Clock(), Session.Mode.Transport);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("transport-verified", result.Reason);
        Assert.Equal((1, 1, 1, 1, 0), (result.Counters.ConnectAttempts, result.Counters.SubscriptionAttempts,
            result.Counters.Acknowledgements, result.Counters.ValidMarketMessages, result.Counters.PublishedRecords));
        Assert.Equal(1, result.Counters.NonClosed);
        Assert.Empty(_root.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("bad-geometry", "invalid-ohlc")]
    [InlineData("negative", "negative-volume")]
    [InlineData("foreign", "invalid-instrument")]
    [InlineData("early", "missing-ack")]
    [InlineData("ack-only", "unexpected-eof")]
    [InlineData("repeat-ack", "duplicate-ack")]
    [InlineData("malformed", "parse-failure")]
    [InlineData("invalid-utf8-ignored-field", "parse-failure")]
    public async Task TransportProofRejectsMalformedOrUnscopedTraffic(string variant, string expected)
    {
        byte[][] incoming = variant switch
        {
            "bad-geometry" => [B(Ack), B(Frame(Forming.Replace("\"53\"", "\"47\"", StringComparison.Ordinal)))],
            "negative" => [B(Ack), B(Frame(Forming.Replace("\"153\"", "\"-153\"", StringComparison.Ordinal)))],
            "foreign" => [B(Ack), B(Frame(Forming).Replace(Instrument, "ETH-USDT-SWAP", StringComparison.Ordinal))],
            "early" => [B(Frame(Forming)), B(Ack)],
            "ack-only" => [B(Ack)],
            "repeat-ack" => [B(Ack), B(Ack), B(Frame(Forming))],
            "malformed" => [B(Ack), B("{")],
            "invalid-utf8-ignored-field" => [
                B(Ack), [.. B(Frame(Forming)[..^1] + ",\"ignored\":\""), 0xFF, .. B("\"}")]],
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };
        var result = await Run(new Wire(incoming), new Clock(), Session.Mode.Transport);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(expected, result.Reason);
        Assert.Equal(0, result.Counters.ValidMarketMessages);
        Assert.Empty(_root.GetFileSystemInfos());
    }

    [Fact]
    public async Task MultipleFormingFramesNeverPersistAndClosedAtExactUtcCutDoes()
    {
        var clock = new Clock();
        var wire = new Wire([B(Ack), B(Frame(Forming)), B(Frame(Forming)), B(Frame(Second))],
            onRead: n =>
            {
                if (n == 4)
                    clock.Now = DateTimeOffset.UnixEpoch.AddHours(2);
            });
        var result = await Run(wire, clock);
        Assert.Equal("committed", result.Reason);
        Assert.Equal((4, 2, 1), (result.Counters.RawMessagesReceived, result.Counters.NonClosed,
            result.Counters.PublishedRecords));
        Assert.True(File.Exists(Marker));
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, Inspect());
    }

    [Theory]
    [InlineData(false, "no-closed-candle")]
    [InlineData(true, "no-market-frame")]
    public async Task DeadlineOutcomeDependsOnEvidenceRequired(bool transportMode, string expected)
    {
        var clock = new Clock();
        byte[][] messages = transportMode ? [B(Ack)] : [B(Ack), B(Frame(Forming))];
        var wire = new Wire(messages, onRead: n =>
        {
            if (n == messages.Length + 1)
                clock.ElapsedMs = DeadlineMs;
        });
        var result = await Run(wire, clock, transportMode ? Session.Mode.Transport : Session.Mode.ClosedCandle);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(expected, result.Reason);
        Assert.Equal(1, result.Counters.Acknowledgements);
        Assert.Equal(transportMode ? 0 : 1, result.Counters.NonClosed);
        Assert.Equal(0, result.Counters.PublishedRecords);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task ClosedFrameAtExactSessionDeadlineCannotPublish()
    {
        var clock = new Clock();
        var wire = new Wire([B(Ack), B(Frame(Closed))], onRead: n =>
        {
            if (n == 2)
                clock.ElapsedMs = DeadlineMs;
        });
        var result = await Run(wire, clock);
        Assert.Equal("no-closed-candle", result.Reason);
        Assert.Equal(B(Ack).Length + B(Frame(Closed)).Length, result.Counters.InputBytes);
        Assert.Equal(0, result.Counters.PublishedRecords);
        Assert.False(File.Exists(Marker));
    }

    [Theory]
    [InlineData(false, "committed", 2)]
    [InlineData(true, "conflicting-revision", 0)]
    public async Task DuplicatesAcrossFramesDoNotCountAndConflictingRevisionCannotSealPrefix(bool conflict,
        string expected, int published)
    {
        var wire = new Wire([B(Ack), B(Frame(Closed)), B(Frame(conflict
            ? Closed.Replace("\"51\"", "\"51.01\"", StringComparison.Ordinal) : Closed)), B(Frame(Second))],
            fragmentBytes: 15);
        var result = await Run(wire, new Clock { Now = DateTimeOffset.UnixEpoch.AddHours(2) }, batches: 2);
        Assert.Equal(expected, result.Reason);
        Assert.Equal(published, result.Counters.PublishedRecords);
        Assert.Equal(conflict ? 0 : 1, result.Counters.Duplicates);
        Assert.True(result.Counters.FragmentsReceived > result.Counters.RawMessagesReceived);
        Assert.Equal(conflict ? SignalOkxCaptureReceiptState.IncompleteSession : SignalOkxCaptureReceiptState.Committed,
            Inspect());
    }

    [Theory]
    [InlineData("input", "input-quota")]
    [InlineData("messages", "message-quota")]
    [InlineData("rows", "row-quota")]
    [InlineData("storage", "storage-free-space-insufficient")]
    public async Task CumulativeLimitsFailWithoutSuccessMarker(string budget, string expected)
    {
        var bounds = budget switch
        {
            "input" => new SignalOkxS1ResourceBounds(inputBytes: B(Ack).Length + B(Frame(Forming)).Length),
            "messages" => new SignalOkxS1ResourceBounds(messages: 2),
            "rows" => new SignalOkxS1ResourceBounds(rowsPerBatch: 1, totalRows: 1),
            _ => new SignalOkxS1ResourceBounds()
        };
        byte[][] incoming = budget == "rows" ? [B(Ack), B(Frame(Closed, Second))] : [B(Ack), B(Frame(Forming)), B(Frame(Closed))];
        var wire = new Wire(incoming);
        long Free(string _) => budget == "storage" && wire.Reads > 1 ? ReserveBytes : long.MaxValue;
        var result = await Run(wire, new Clock(), resourceBounds: bounds, free: Free);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(expected, result.Reason);
        Assert.False(File.Exists(Marker));
        Assert.Equal(0, result.Counters.PublishedRecords);
        Assert.True(result.Counters.InputBytes <= bounds.InputBytes);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("subscribe")]
    [InlineData("ack")]
    [InlineData("receive")]
    public async Task CallerCancellationReturnsEvenWhenOneOperationIgnoresIt(string point)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new Wire([B(Ack), B(Frame(Closed))], blockedOperation: point, wait: hang.Task, entered: entered);
        Task<Session.Result> pending = Run(wire, TimeProvider.System, cancellation: caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2), Token);
        caller.Cancel();
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.Equal("cancelled", result.Reason);
        Assert.False(result.ShutdownFailed);
        Assert.True(wire.Disposed);
        Assert.False(File.Exists(Marker));
        Assert.Equal(1, result.Counters.ConnectAttempts);
        Assert.Equal(point == "connect" ? 0 : 1, result.Counters.SubscriptionAttempts);
        Assert.Equal(point == "receive" ? 1 : 0, result.Counters.Acknowledgements);
        Assert.True(Session.TransportFenceActive);
        using var retryDir = new TempDirectory();
        int retryFactories = 0;
        var retry = await Session.RunAsync(retryDir.Directory.FullName, Metadata, Channel, Approved,
            () =>
            {
                retryFactories++;
                return new Wire([B(Ack), B(Frame(Closed))]);
            }, TimeProvider.System, TextWriter.Null, TextWriter.Null, Token, _ => long.MaxValue);
        Assert.Equal("previous-io-still-pending", retry.Reason);
        Assert.Equal(0, retryFactories);
        Assert.Empty(retryDir.Directory.GetFileSystemInfos());
        hang.SetResult();
        await WaitForFenceRelease();
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task UncooperativeShutdownCannotSealPendingPayload()
    {
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new Wire([B(Ack), B(Frame(Closed))], blockedOperation: "dispose", wait: hang.Task);
        var bounds = new SignalOkxS1ResourceBounds(shutdownMilliseconds: 30);
        var result = await Run(wire, TimeProvider.System, resourceBounds: bounds).WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.Equal("transport-shutdown-failed", result.Reason);
        Assert.True(result.ShutdownFailed);
        Assert.Equal(0, result.Counters.PublishedRecords);
        Assert.False(File.Exists(Marker));
        hang.SetResult();
        await WaitForFenceRelease();
    }

    [Theory]
    [InlineData(false, "cancelled")]
    [InlineData(true, "committed")]
    public async Task CancellationEitherSideOfRenameDoesNotLieAboutCommit(bool committed, string reason)
    {
        var cut = committed ? SignalOkxCapturePublicationStage.AfterRenameBeforeReporting
            : SignalOkxCapturePublicationStage.AfterMarkerFlushBeforeRename;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var result = await Run(new Wire([B(Ack), B(Frame(Closed))]), new Clock(), cancellation: caller.Token,
            publication: stage =>
            {
                if (stage == cut)
                    caller.Cancel();
            });
        Assert.Equal(reason, result.Reason);
        Assert.Equal(committed, File.Exists(Marker));
        Assert.Equal(committed ? 1 : 0, result.Counters.PublishedRecords);
        Assert.Equal(committed ? SignalOkxCaptureReceiptState.Committed : SignalOkxCaptureReceiptState.IncompleteSession,
            Inspect());
    }

    [Fact]
    public async Task UncooperativeOutputTimesOutButCommitRemainsIndependentlyVerifiable()
    {
        using var writer = new HangingWriter();
        var bounds = new SignalOkxS1ResourceBounds(shutdownMilliseconds: 30);
        var result = await Run(new Wire([B(Ack), B(Frame(Closed))]), TimeProvider.System, output: writer, resourceBounds: bounds)
            .WaitAsync(TimeSpan.FromSeconds(3), Token);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.ReportingFailed);
        Assert.Equal("committed-with-reporting-failure", result.Reason);
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, Inspect());
        writer.Wait.SetResult();
        await WaitForFenceRelease();
    }

    [Fact]
    public async Task ReportingCancellationAfterRenameIsNotCaptureCancellation()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var result = await Run(new Wire([B(Ack), B(Frame(Closed))]), new Clock(), cancellation: cancellation.Token,
            publication: stage =>
            {
                if (stage == SignalOkxCapturePublicationStage.AfterRenameBeforeReporting)
                {
                    cancellation.Cancel();
                    cancellation.Token.ThrowIfCancellationRequested();
                }
            });
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.ReportingFailed);
        Assert.Equal("committed-with-reporting-failure", result.Reason);
        Assert.Equal(SignalOkxCaptureReceiptState.Committed, Inspect());
    }

    private static async Task WaitForFenceRelease()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        while (Session.TransportFenceActive)
        {
            await Task.Delay(5, timeout.Token);
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        internal DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("tb-p03-retry-");
        public void Dispose() => Directory.Delete(recursive: true);
    }

    private Task<Session.Result> Run(Wire wire, TimeProvider clock, Session.Mode mode = Session.Mode.ClosedCandle,
        int batches = 1, SignalOkxS1ResourceBounds? resourceBounds = null, Func<string, long>? free = null,
        CancellationToken? cancellation = null, Action<SignalOkxCapturePublicationStage>? publication = null,
        TextWriter? output = null) =>
        Session.RunAsync(_root.FullName, Metadata, Channel, Approved, () => wire, clock, output ?? TextWriter.Null,
            TextWriter.Null, cancellation ?? Token, free ?? (_ => long.MaxValue), mode, batches, resourceBounds,
            publicationStage: publication);

    private SignalOkxCaptureReceiptState Inspect() =>
        SignalOkxCaptureReceipt.InspectS1(_root.FullName, SessionCapBytes, Token);

    private static string Frame(params string[] rows) =>
        """{"arg":{"channel":"candle1H","instId":"BTC-USDT-SWAP"},"data":[""" + string.Join(',', rows) + "]}";

    private static byte[] B(string text) => Encoding.UTF8.GetBytes(text);

    private sealed class Clock : TimeProvider
    {
        internal long ElapsedMs { get; set; }
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddMinutes(90);
        public override long TimestampFrequency => 1_000;
        public override long GetTimestamp() => ElapsedMs;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class HangingWriter() : StringWriter(CultureInfo.InvariantCulture)
    {
        internal TaskCompletionSource Wait { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task WriteLineAsync(string? value) => Wait.Task;
    }

    private sealed class Wire(byte[][] frames, int fragmentBytes = int.MaxValue, Action<int>? onRead = null,
        string? blockedOperation = null, Task? wait = null, TaskCompletionSource? entered = null) : Session.Transport
    {
        private readonly Queue<byte[]> _frames = new(frames);
        private byte[]? _current;
        private int _offset;
        public int Reads { get; private set; }
        public bool Disposed { get; private set; }

        internal override ValueTask ConnectAsync(CancellationToken cancellationToken) =>
            new(BlockOrFinish("connect"));

        internal override ValueTask SubscribeAsync(string instrument, string channel, CancellationToken cancellationToken)
        {
            Assert.Equal((Instrument, Channel), (instrument, channel));
            return new(BlockOrFinish("subscribe"));
        }

        internal override async ValueTask<Session.ReadResult> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            ++Reads;
            onRead?.Invoke(Reads);
            await BlockOrFinish(Reads == 1 ? "ack" : "receive");
            cancellationToken.ThrowIfCancellationRequested();
            if (_current is null && !_frames.TryDequeue(out _current))
                return new(0, true, true);
            int length = Math.Min(Math.Min(buffer.Length, fragmentBytes), _current!.Length - _offset);
            _current.AsMemory(_offset, length).CopyTo(buffer);
            _offset += length;
            bool ended = _offset == _current.Length;
            if (ended)
            {
                _current = null;
                _offset = 0;
            }

            return new(length, ended, false);
        }

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return new(BlockOrFinish("dispose"));
        }

        private Task BlockOrFinish(string operation)
        {
            if (operation != blockedOperation)
                return Task.CompletedTask;
            entered?.SetResult();
            return wait!;
        }
    }

    public void Dispose() => _root.Delete(recursive: true);
}

