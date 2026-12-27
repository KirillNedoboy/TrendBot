using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TradingBot.App;

// S1 candidate only. There is deliberately no network transport factory in this package.
// A transport receives at most the slice passed by the session and must honor cancellation.
internal static class SignalOkxS1CaptureSession
{
    internal const string PayloadFile = "events.jsonl.gz";
    internal const string SummaryFile = "capture-summary.json";
    internal const string ReceiptKind = "okx-s1-capture-summary-v1";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal abstract class Transport : IAsyncDisposable
    {
        internal abstract ValueTask ConnectAsync(CancellationToken cancellationToken);
        internal abstract ValueTask SubscribeAsync(string instrument, string channel, CancellationToken cancellationToken);
        internal abstract ValueTask<ReadResult> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken);
        public abstract ValueTask DisposeAsync();
    }

    internal readonly record struct ReadResult(int Count, bool EndOfMessage, bool Closed);

    private static int _transportFenceActive;
    internal static bool TransportFenceActive => Volatile.Read(ref _transportFenceActive) != 0;

    internal enum Mode { ClosedCandle, Transport }

    internal sealed record Counters(int RawMessagesReceived = 0, int Acknowledgements = 0,
        int MessagesAccepted = 0, int MessagesRejected = 0, int ParseFailures = 0, int InvalidInstrument = 0,
        int UnsupportedChannel = 0, int NonClosed = 0, int Duplicates = 0, int Dropped = 0, int Unknown = 0,
        int SerializedRecords = 0, int PublishedRecords = 0, long InputBytes = 0, long SerializedBytes = 0,
        int ConnectAttempts = 0, int SubscriptionAttempts = 0, int FragmentsReceived = 0, int ValidMarketMessages = 0,
        long? CompressedBytes = null, int? MarkerBytes = null);

    internal sealed record Result(int ExitCode, string Reason, Counters Counters,
        bool ReportingFailed = false, bool ShutdownFailed = false);

    internal static async Task<Result> RunAsync(string directory, SignalOkxS1InstrumentMetadata metadata,
        string channel, SignalOkxOfflineAdmission.Preflight preflight, Func<Transport> createTransport,
        TimeProvider clock, TextWriter output, TextWriter error, CancellationToken cancellationToken,
        Func<string, long>? freeBytes = null, Mode mode = Mode.ClosedCandle, int targetClosedBatches = 1,
        SignalOkxS1ResourceBounds? resourceBounds = null, string? storageRoot = null,
        long? aggregateStorageBytes = null,
        Action<SignalOkxCapturePublicationStage>? publicationStage = null)
    {
        Counters counters = new();
        if (SignalOkxOfflineAdmission.EvaluatePreflight(preflight, cancellationToken) is { } declined)
        {
            return new(1, declined.ToString(), counters);
        }

        var limits = resourceBounds ?? SignalOkxS1ResourceBounds.Smoke;
        if (!Enum.IsDefined(mode) || targetClosedBatches < 1 || targetClosedBatches >= limits.Messages ||
            targetClosedBatches > limits.TotalRows || (mode == Mode.Transport && targetClosedBatches != 1))
        {
            return new(1, "invalid-session-bounds", counters);
        }

        if (!SignalOkxS1CandleIntegrity.IsValidMetadata(metadata) || !metadata.Synthetic)
        {
            return new(1, "metadata-not-admitted", counters);
        }

        if (!SignalOkxS1CandleIntegrity.IsSupportedChannel(channel))
        {
            return new(1, "unsupported-channel", counters);
        }

        bool acked = false;
        string? publishingMarker = null;
        try
        {
            long margin = Math.Max(SignalOkxOfflineAdmission.MinimumMarginBytes,
                preflight.ConcurrentGrowthAndOverheadBytes!.Value);
            cancellationToken.ThrowIfCancellationRequested();
            string root = SignalOkxS1Storage.ValidateDestination(directory, storageRoot);
            Result? InspectExisting()
            {
                SignalOkxCaptureReceiptState existing = SignalOkxCaptureReceipt.InspectS1(root,
                    SignalOkxOfflineAdmission.SessionCapBytes, cancellationToken);
                return existing == SignalOkxCaptureReceiptState.Empty ? null : new(1, existing switch
                {
                    SignalOkxCaptureReceiptState.Committed => "existing-committed-session",
                    SignalOkxCaptureReceiptState.IncompleteSession => "incomplete-session",
                    SignalOkxCaptureReceiptState.Corrupted => "corrupted-session",
                    SignalOkxCaptureReceiptState.UnsupportedVersion => "unsupported-receipt-version",
                    _ => "commit-unknown"
                }, counters);
            }

            if (InspectExisting() is { } rejected)
            {
                return rejected;
            }

            using var lease = SignalOkxS1Storage.Acquire(root, limits.OutputBytes,
                aggregateStorageBytes ?? limits.OutputBytes, SignalOkxOfflineAdmission.ReserveBytes, margin,
                freeBytes, storageRoot);
            if (InspectExisting() is { } existingAfterAdmission)
            {
                return existingAfterAdmission;
            }

            string payloadPath = Path.Combine(root, PayloadFile);
            string summaryPath = Path.Combine(root, SummaryFile);
            using TransportFence? fence = TransportFence.TryEnter();
            if (fence is null)
            {
                return new(1, "previous-io-still-pending", counters);
            }

            long started = clock.GetTimestamp();
            DateTimeOffset startedUtc = clock.GetUtcNow();
            using var overallTimer = new CancellationTokenSource(
                TimeSpan.FromMilliseconds(limits.SessionMilliseconds), clock);
            using var ackTimer = new CancellationTokenSource(
                TimeSpan.FromMilliseconds(limits.AckMilliseconds), clock);
            using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, overallTimer.Token);
            using var awaitingAck = CancellationTokenSource.CreateLinkedTokenSource(overall.Token, ackTimer.Token);

            void CheckCut(bool confirmed)
            {
                (confirmed ? overall.Token : awaitingAck.Token).ThrowIfCancellationRequested();
                TimeSpan elapsed = clock.GetElapsedTime(started);
                int max = confirmed ? limits.SessionMilliseconds : limits.AckMilliseconds;
                if (elapsed < TimeSpan.Zero || elapsed >= TimeSpan.FromMilliseconds(max))
                {
                    throw new OperationCanceledException();
                }
            }

            CheckCut(false);
            using IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[limits.FrameBytes];
            string sessionId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            var integrity = new SignalOkxS1CandleIntegrity(metadata, channel, sessionId);

            // Closed-candle mode exclusively claims a payload before starting. Transport-only evidence never
            // creates a canonical payload or marker. Partial files remain uncommitted after any error.
            if (mode == Mode.ClosedCandle)
            {
                Directory.CreateDirectory(root);
                lease.RequireSpace(0);
            }
            using FileStream? payload = mode == Mode.ClosedCandle
                ? new(payloadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 1)
                : null;
            using (var bounded = payload is null ? null : new SignalOkxMicrostructureCaptureCommand.CaptureSink(
                payload, digest, limits.GzipBytes, bytes => lease.RequireSpace(bytes + limits.MarkerBytes)))
            using (var gzip = bounded is null ? null : new GZipStream(bounded, CompressionLevel.Fastest, leaveOpen: true))
            using (var staging = limits.CreateRowBuffer())
            {
                CheckCut(false);
                Transport transport = createTransport();
                bool shutdownFailed = false;
                string? terminal;
                try
                {
                    terminal = await ReceiveAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    terminal = CancellationReason();
                }
                finally
                {
                    // Waiting is bounded even if a synthetic transport ignores cancellation.
                    // This does not prove that a real adapter has stopped the abandoned I/O.
                    try
                    {
                        await AwaitWithBudget(fence, transport.DisposeAsync(), clock, limits.ShutdownMilliseconds)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        shutdownFailed = true;
                    }
                }

                if (shutdownFailed)
                {
                    return new(1, terminal is null or "transport-verified" ? "transport-shutdown-failed" : terminal,
                        counters, ShutdownFailed: true);
                }

                if (terminal is not null)
                {
                    if (terminal == "transport-verified")
                    {
                        CheckCut(true);
                        return new(0, terminal, counters);
                    }
                    return new(1, terminal, counters);
                }

                async Task<string?> ReceiveAsync()
                {
                    CheckCut(false);
                    counters = counters with { ConnectAttempts = 1 };
                    await AwaitCancelable(fence, transport.ConnectAsync(awaitingAck.Token), awaitingAck.Token)
                        .ConfigureAwait(false);
                    CheckCut(false);
                    counters = counters with { SubscriptionAttempts = 1 };
                    await AwaitCancelable(fence, transport.SubscribeAsync(metadata.InstId, channel, awaitingAck.Token),
                        awaitingAck.Token).ConfigureAwait(false);
                    CheckCut(false);

                    for (int messageIndex = 0; messageIndex < limits.Messages; messageIndex++)
                    {
                        int assembled = 0;
                        for (int fragmentIndex = 0; ; fragmentIndex++)
                        {
                            if (fragmentIndex == limits.FragmentsPerMessage || assembled == buffer.Length)
                            {
                                counters = counters with { Dropped = counters.Dropped + 1 };
                                return "frame-too-large";
                            }

                            CheckCut(acked);
                            int capacity = limits.ReadCapacity(assembled, counters.InputBytes);
                            if (capacity == 0)
                            {
                                counters = counters with { Dropped = counters.Dropped + 1 };
                                return "input-quota";
                            }

                            CancellationToken active = acked ? overall.Token : awaitingAck.Token;
                            ReadResult fragment = await AwaitCancelable(fence,
                                transport.ReadAsync(buffer.AsMemory(assembled, capacity), active), active)
                                .ConfigureAwait(false);
                            if (fragment.Count < 0 || fragment.Count > capacity ||
                                (fragment.Closed && fragment.Count != 0))
                            {
                                counters = counters with { Dropped = counters.Dropped + 1 };
                                return "invalid-transport-count";
                            }

                            if (fragment.Closed)
                            {
                                CheckCut(acked);
                                if (assembled != 0)
                                {
                                    counters = counters with { Dropped = counters.Dropped + 1 };
                                }

                                return assembled != 0 ? "truncated-frame" : acked ? "unexpected-eof" : "missing-ack";
                            }

                            // Count bytes returned by the application seam even at the cancellation cut.
                            counters = counters with
                            {
                                InputBytes = checked(counters.InputBytes + fragment.Count),
                                FragmentsReceived = counters.FragmentsReceived + 1
                            };
                            CheckCut(acked);
                            assembled += fragment.Count;
                            if (fragment.EndOfMessage)
                            {
                                break;
                            }
                        }

                        counters = counters with { RawMessagesReceived = counters.RawMessagesReceived + 1 };
                        DateTimeOffset received = clock.GetUtcNow();
                        string? controlEvent;
                        bool validAck;
                        int? rowCount;
                        try
                        {
                            // JsonDocument may defer decoding ignored strings; validate the whole frame first.
                            _ = StrictUtf8.GetCharCount(buffer.AsSpan(0, assembled));
                            using JsonDocument document = JsonDocument.Parse(buffer.AsMemory(0, assembled),
                                new JsonDocumentOptions { MaxDepth = limits.JsonDepth });
                            (controlEvent, validAck) = InspectControl(document.RootElement, metadata.InstId, channel);
                            rowCount = document.RootElement.TryGetProperty("data", out JsonElement data)
                                && data.ValueKind == JsonValueKind.Array ? data.GetArrayLength() : null;
                        }
                        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
                        {
                            counters = counters with
                            {
                                MessagesRejected = counters.MessagesRejected + 1,
                                ParseFailures = counters.ParseFailures + 1
                            };
                            return "parse-failure";
                        }

                        if (controlEvent is not null || !acked)
                        {
                            if (controlEvent == "subscribe" && validAck && !acked)
                            {
                                acked = true;
                                counters = counters with { Acknowledgements = 1 };
                                continue;
                            }

                            counters = counters with { MessagesRejected = counters.MessagesRejected + 1 };
                            return acked && validAck ? "duplicate-ack"
                                : !acked && controlEvent is null ? "missing-ack" : "invalid-ack";
                        }

                        CheckCut(true);
                        if (rowCount > limits.RowsPerBatch ||
                            (rowCount is int proposed && !SignalOkxS1ResourceBounds.CanConsume(
                                counters.SerializedRecords, proposed, limits.TotalRows)))
                        {
                            counters = counters with { MessagesRejected = counters.MessagesRejected + 1 };
                            return "row-quota";
                        }

                        string json = StrictUtf8.GetString(buffer.AsSpan(0, assembled));
                        var batch = integrity.Process(json, received, clock.GetUtcNow(), limits.RowsPerBatch,
                            Math.Min(limits.JsonDepth, 12), overall.Token);
                        if (batch.Reason is string reason)
                        {
                            counters = CountRejection(counters, reason);
                            if (reason is "non-closed-candle" or "duplicate-candle")
                            {
                                counters = counters with { ValidMarketMessages = counters.ValidMarketMessages + 1 };
                                if (mode == Mode.Transport)
                                {
                                    CheckCut(true);
                                    return "transport-verified";
                                }
                                continue;
                            }

                            return reason;
                        }

                        if (batch.Rows.Count == 0)
                        {
                            counters = counters with
                            {
                                Unknown = counters.Unknown + 1,
                                MessagesRejected = counters.MessagesRejected + 1
                            };
                            return "unexplained-empty-batch";
                        }

                        counters = counters with
                        {
                            MessagesAccepted = counters.MessagesAccepted + 1,
                            ValidMarketMessages = counters.ValidMarketMessages + 1
                        };
                        CheckCut(true);
                        if (mode == Mode.Transport)
                        {
                            return "transport-verified";
                        }

                        foreach (var row in batch.Rows)
                        {
                            CheckCut(true);
                            int serialized = staging.WriteRow(row, JsonOptions, gzip!, counters.SerializedBytes);
                            if (serialized < 0)
                            {
                                counters = counters with { Dropped = counters.Dropped + 1 };
                                return "serialization-quota";
                            }

                            counters = counters with
                            {
                                SerializedRecords = counters.SerializedRecords + 1,
                                SerializedBytes = checked(counters.SerializedBytes + serialized)
                            };
                        }

                        if (counters.MessagesAccepted == targetClosedBatches)
                        {
                            return null;
                        }
                    }
                    return "message-quota";
                }
            }

            CheckCut(true);
            payload!.Flush(flushToDisk: true);
            long compressedBytes = payload.Length;
            lease.RequireSpace(0);
            await payload.DisposeAsync().ConfigureAwait(false);
            counters = counters with { CompressedBytes = compressedBytes };
            var published = counters with { PublishedRecords = counters.SerializedRecords };
            string summary = JsonSerializer.Serialize(new
            {
                kind = ReceiptKind,
                receiptVersion = 1,
                execution = "none",
                synthetic = true,
                coverageVerified = false,
                venue = "OKX",
                product = "SWAP",
                instrument = metadata.InstId,
                channel,
                sessionId,
                metadata,
                startedUtc,
                endedUtc = clock.GetUtcNow(),
                stopReason = "closed-batch-complete",
                eventsFile = PayloadFile,
                eventsSha256 = Convert.ToHexString(digest.GetHashAndReset()),
                uncompressedBytes = counters.SerializedBytes,
                compressedBytes,
                marketRecordsWritten = published.PublishedRecords,
                counters = published
            }, JsonOptions);
            if (!limits.TryEncodeMarker(summary, compressedBytes, out byte[] summaryBytes))
            {
                return new(1, "summary-quota", counters);
            }

            lease.RequireSpace(summaryBytes.Length);
            CheckCut(true);
            publishingMarker = summaryPath;
            SignalOkxCaptureReceipt.Publish(summaryPath, summaryBytes, overall.Token, publicationStage);

            // No cancellation check after commit: reporting state cannot erase a committed payload.
            bool reportingFailed;
            try
            {
                reportingFailed = !await AwaitWithBudget(fence,
                    new ValueTask<bool>(SignalOkxCaptureReceipt.TryReportCommittedAsync(output, error, summary, publicationStage)),
                    clock, limits.ShutdownMilliseconds).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                reportingFailed = true;
            }
            published = published with { MarkerBytes = summaryBytes.Length };
            return new(0, reportingFailed ? "committed-with-reporting-failure" : "committed",
                published, reportingFailed);
        }
        catch (OperationCanceledException)
        {
            return new(1, CancellationReason(), counters);
        }
        catch (SignalOkxS1Storage.StorageException exception)
        {
            return new(1, exception.Reason, counters);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException)
        {
            string reason = publishingMarker is not null && File.Exists(publishingMarker)
                ? "commit-unknown:" : "failed-before-commit:";
            return new(1, reason + exception.GetType().Name, counters);
        }
        string CancellationReason() =>
            cancellationToken.IsCancellationRequested ? "cancelled" : !acked ? "missing-ack"
            : mode == Mode.ClosedCandle && counters.SerializedRecords == 0 ? "no-closed-candle"
            : mode == Mode.Transport && counters.ValidMarketMessages == 0 ? "no-market-frame" : "deadline";
    }

    private static async Task AwaitCancelable(TransportFence fence, ValueTask operation, CancellationToken token)
    {
        Task task = operation.AsTask();
        try
        {
            await task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            fence.Track(task);
            throw;
        }
    }

    private static async Task<T> AwaitCancelable<T>(TransportFence fence, ValueTask<T> operation, CancellationToken token)
    {
        Task<T> task = operation.AsTask();
        try
        {
            return await task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            fence.Track(task);
            throw;
        }
    }

    private static async Task AwaitWithBudget(TransportFence fence, ValueTask operation, TimeProvider clock, int budgetMs)
    {
        Task task = operation.AsTask();
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(budgetMs), clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            fence.Track(task);
            throw;
        }
    }

    private static async Task<T> AwaitWithBudget<T>(TransportFence fence, ValueTask<T> operation, TimeProvider clock, int budgetMs)
    {
        Task<T> task = operation.AsTask();
        try
        {
            return await task.WaitAsync(TimeSpan.FromMilliseconds(budgetMs), clock).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            fence.Track(task);
            throw;
        }
    }

    private sealed class TransportFence : IDisposable
    {
        // At most one abandoned command, one disposal, or one report; no retries run behind detached I/O.
        private readonly List<Task> _outstanding = new(2);

        internal static TransportFence? TryEnter() =>
            Interlocked.CompareExchange(ref _transportFenceActive, 1, 0) == 0 ? new() : null;

        internal void Track(Task task)
        {
            if (task.IsCompleted)
            {
                _ = task.Exception;
                return;
            }

            _outstanding.Add(task);
        }

        public void Dispose()
        {
            if (_outstanding.Count == 0)
            {
                Volatile.Write(ref _transportFenceActive, 0);
                return;
            }

            // This finalizer observes late exceptions and never publishes or reuses the abandoned buffer.
            _ = Task.WhenAll(_outstanding).ContinueWith(static antecedent =>
            {
                _ = antecedent.Exception;
                Volatile.Write(ref _transportFenceActive, 0);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static (string?, bool) InspectControl(JsonElement value, string instrument, string channel)
    {
        if (!IsUniqueObject(value))
        {
            throw new JsonException();
        }

        if (!value.TryGetProperty("event", out JsonElement eventValue))
        {
            return (null, false);
        }

        if (eventValue.ValueKind != JsonValueKind.String)
        {
            return ("", false);
        }

        string? name = eventValue.GetString();
        bool valid = name == "subscribe" && !value.TryGetProperty("code", out _) && !value.TryGetProperty("data", out _)
            && value.TryGetProperty("arg", out JsonElement arg) && IsUniqueObject(arg)
            && GetString(arg, "instId") == instrument && GetString(arg, "channel") == channel
            && (!arg.TryGetProperty("instType", out _) || GetString(arg, "instType") == "SWAP");
        return (name, valid);
    }

    private static bool IsUniqueObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        HashSet<string> names = new(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static string? GetString(JsonElement value, string property) =>
        value.TryGetProperty(property, out JsonElement child) && child.ValueKind == JsonValueKind.String
            ? child.GetString() : null;

    private static Counters CountRejection(Counters counters, string reason)
    {
        counters = counters with { MessagesRejected = counters.MessagesRejected + 1 };
        if (reason is "malformed-json" or "invalid-frame" or "malformed-candle" or "invalid-timestamp" or "numeric-overflow")
        {
            return counters with { ParseFailures = counters.ParseFailures + 1 };
        }

        if (reason.Contains("instrument", StringComparison.Ordinal) || reason.Contains("product", StringComparison.Ordinal)
            || reason.Contains("identity", StringComparison.Ordinal))
        {
            return counters with { InvalidInstrument = counters.InvalidInstrument + 1 };
        }

        if (reason.Contains("channel", StringComparison.Ordinal) || reason.Contains("timeframe", StringComparison.Ordinal))
        {
            return counters with { UnsupportedChannel = counters.UnsupportedChannel + 1 };
        }

        return reason switch
        {
            "duplicate-candle" => counters with { Duplicates = counters.Duplicates + 1 },
            "non-closed-candle" => counters with { NonClosed = counters.NonClosed + 1 },
            _ => counters with { Unknown = counters.Unknown + 1 }
        };
    }
}
