using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Exchange.Binance;

namespace TradingBot.App;

/// <summary>Bounded, public-only OKX microstructure + liquidation capture for isolated single-symbol research.</summary>
public static class SignalOkxMicrostructureCaptureCommand
{
    public const string SubcommandName = "okx-microstructure-capture";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default) =>
        RunCoreAsync(args, output, error, null, null, cancellationToken);

    internal static async Task<int> RunCoreAsync(string[] args, TextWriter output, TextWriter error,
        Func<Action<object>, CancellationToken, Task>? synthetic,
        Func<string, long>? freeBytes, CancellationToken cancellationToken,
        Action<SignalOkxCapturePublicationStage>? onStage = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (!TryParseOptions(args, out CaptureOptions? options, out string? parseError))
        {
            await SignalOkxCaptureReceipt.TryReportErrorAsync(error, parseError!).ConfigureAwait(false);
            return 2;
        }

        try
        {
            CaptureOptions parsed = options!;
            bool stopBeforeStart = parsed.StopFile is not null && File.Exists(parsed.StopFile);
            if (synthetic is null && !stopBeforeStart)
            {
                await SignalOkxCaptureReceipt.TryReportErrorAsync(error, "OKX capture rejected: NETWORK NO-GO")
                    .ConfigureAwait(false);
                return 1;
            }

            return await CaptureAsync(parsed, output, error, synthetic,
                freeBytes ?? (static path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace), stopBeforeStart, onStage, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // No exception messages: transports may include sensitive URLs.
            await SignalOkxCaptureReceipt.TryReportErrorAsync(error, $"OKX capture failed before verified commit: {ex.GetType().Name}")
                .ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> CaptureAsync(CaptureOptions options, TextWriter output, TextWriter error,
        Func<Action<object>, CancellationToken, Task>? synthetic,
        Func<string, long> freeBytes, bool stopBeforeStart, Action<SignalOkxCapturePublicationStage>? onStage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        const int summaryReserve = SignalOkxCaptureReceipt.MaxMarkerBytes;
        const string eventsFile = "events.jsonl.gz";
        const string summaryFile = "capture-summary.json";
        const string summaryKind = "okx-microstructure-capture-summary-v1";
        long maxBytes = options.MaxMegabytes * 1024L * 1024L;
        SignalOkxCaptureReceiptState existing = SignalOkxCaptureReceipt.Inspect(options.OutputDirectory, summaryKind,
            eventsFile, summaryFile, maxBytes);
        if (existing is not SignalOkxCaptureReceiptState.Empty)
        {
            // Preserve existing retry refusal, distinguishing verified, incomplete and unknown sessions.
            await SignalOkxCaptureReceipt.TryReportErrorAsync(error, $"OKX capture retry refused: {existing}")
                .ConfigureAwait(false);
            return 1;
        }
        long reserve = stopBeforeStart ? 0 : 5L * 1024 * 1024 * 1024;
        void RequireSpace(long pending)
        {
            if (freeBytes(options.OutputDirectory) < reserve + pending)
            {
                throw new IOException("Capture disk reserve.");
            }
        }

        RequireSpace(summaryReserve);
        Directory.CreateDirectory(options.OutputDirectory);
        if (Directory.EnumerateFileSystemEntries(options.OutputDirectory).Any())
        {
            throw new IOException("Capture requires an empty directory.");
        }
        string eventsPath = Path.Combine(options.OutputDirectory, eventsFile);
        string summaryPath = Path.Combine(options.OutputDirectory, summaryFile);

        LaneCFeatureConfiguration laneCConfig = new(
            "lane-c-formulas-v1",
            TimeSpan.FromSeconds(options.WindowSeconds),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromSeconds(10),
            options.TopN,
            25_000,
            options.WallQuantityFloor,
            options.MinimumAbsorptionVolume,
            options.MaximumAbsorptionPriceMove);
        SignalMultiLanePolicy multiLanePolicy = new(
            SignalMultiLanePolicy.CurrentAlgorithmVersion,
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(3),
            TimeSpan.FromSeconds(10),
            laneCConfig);

        using HttpClient http = new();
        OkxPublicRestClient rest = new(http);
        using SignalMultiLaneMarketData multiLane = new(options.Symbol, multiLanePolicy, rest);
        OkxPublicWebSocketClient ws = new();

        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        bool DeadlineReached() => options.DurationSeconds > 0 && elapsed.Elapsed.TotalSeconds >= options.DurationSeconds;

        long bookEvents = 0;
        long bookSnapshotsWritten = 0;
        long tradeEvents = 0;
        long markEvents = 0;
        long liquidationEvents = 0;
        long laneCSamples = 0;
        long laneCReadySamples = 0;
        long absorptionCandidates = 0;
        long bytesWrittenUncompressed = 0;
        long marketRecordsWritten = 0;
        string stopReason = "completed";
        DateTimeOffset lastBookWriteUtc = DateTimeOffset.MinValue;
        object writeSync = new();

        using CancellationTokenSource runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // The quota sits below gzip so buffered writes and the footer cannot overshoot it.
        using IncrementalHash digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using FileStream fileStream = new(eventsPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
        using (var bounded = new CaptureSink(fileStream, digest, maxBytes - summaryReserve,
            n => RequireSpace(n + summaryReserve)))
        using (GZipStream gzipStream = new(bounded, CompressionLevel.Fastest, leaveOpen: true))
        using (StreamWriter writer = new(gzipStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
        {
            void WriteRecord(object record) => WriteLine(record, marketRecord: true);

            void WriteLine(object record, bool marketRecord)
            {
                string line = JsonSerializer.Serialize(record, JsonOptions);
                lock (writeSync)
                {
                    if (runCts.IsCancellationRequested)
                    {
                        return;
                    }
                    if (DeadlineReached())
                    {
                        stopReason = "duration-elapsed";
                        runCts.Cancel();
                        return;
                    }
                    writer.WriteLine(line);
                    if (marketRecord)
                    {
                        marketRecordsWritten++;
                    }
                    bytesWrittenUncompressed += Encoding.UTF8.GetByteCount(line) + Encoding.UTF8.GetByteCount(writer.NewLine);
                }
            }

            void OnMarket(BinanceStreamEnvelope envelope)
            {
                multiLane.AcceptMarket(envelope);
                if (envelope.Payload is BinanceAggregateTradeEvent trade)
                {
                    Interlocked.Increment(ref tradeEvents);
                    WriteRecord(new
                    {
                        kind = "trade",
                        symbol = options.Symbol,
                        tradeId = trade.AggregateTradeId,
                        price = trade.Price,
                        qty = trade.Quantity,
                        side = trade.IsBuyerMaker ? "sell" : "buy",
                        eventMs = trade.TradeTimeMilliseconds,
                        receivedUtc = envelope.ReceiveTime.Value.ToString("O", CultureInfo.InvariantCulture)
                    });
                }
                else if (envelope.Payload is BinanceMarkPriceEvent mark)
                {
                    Interlocked.Increment(ref markEvents);
                    WriteRecord(new
                    {
                        kind = "mark",
                        symbol = options.Symbol,
                        markPrice = mark.MarkPrice,
                        eventMs = mark.EventTimeMilliseconds,
                        receivedUtc = envelope.ReceiveTime.Value.ToString("O", CultureInfo.InvariantCulture)
                    });
                }
            }

            void OnBook(BinanceOrderBookState state)
            {
                multiLane.AcceptBookSnapshot(state);
                Interlocked.Increment(ref bookEvents);
                if (state.Kind != BinanceOrderBookStateKind.Ready)
                {
                    WriteLine(new
                    {
                        kind = "book-recovering",
                        symbol = options.Symbol,
                        seqId = state.LastUpdateId,
                        receivedUtc = (state.LastReceiveTime?.Value ?? DateTimeOffset.UtcNow).ToString("O", CultureInfo.InvariantCulture)
                    }, marketRecord: false);
                    return;
                }
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if ((now - lastBookWriteUtc).TotalMilliseconds < options.BookIntervalMs)
                {
                    return;
                }
                lastBookWriteUtc = now;
                Interlocked.Increment(ref bookSnapshotsWritten);
                WriteRecord(new
                {
                    kind = "book",
                    symbol = options.Symbol,
                    seqId = state.LastUpdateId,
                    eventMs = state.LastEventTimeMilliseconds,
                    receivedUtc = (state.LastReceiveTime?.Value ?? now).ToString("O", CultureInfo.InvariantCulture),
                    bids = state.Bids.Take(options.TopN).Select(static l => new[] { l.Price, l.Quantity }).ToArray(),
                    asks = state.Asks.Take(options.TopN).Select(static l => new[] { l.Price, l.Quantity }).ToArray()
                });
            }

            void OnLiquidation(BinanceStreamEnvelope envelope)
            {
                multiLane.AcceptLiquidation(envelope);
                if (envelope.Payload is BinanceLiquidationEvent liq)
                {
                    Interlocked.Increment(ref liquidationEvents);
                    WriteRecord(new
                    {
                        kind = "liquidation",
                        symbol = options.Symbol,
                        side = liq.Side.ToString().ToLowerInvariant(),
                        bankruptcyPrice = liq.Price,
                        contracts = liq.AccumulatedQuantity,
                        eventMs = liq.EventTimeMilliseconds,
                        receivedUtc = envelope.ReceiveTime.Value.ToString("O", CultureInfo.InvariantCulture)
                    });
                }
            }

            if (stopBeforeStart)
            {
                stopReason = "stop-file-requested";
            }
            else
            {
                Task streamTask = synthetic is null
                    ? ws.ReadPublicMultiLaneAsync(options.Symbol, OnMarket, OnBook, OnLiquidation, runCts.Token)
                    : synthetic(WriteRecord, runCts.Token);
                Task sampleTask = synthetic is not null ? Task.Delay(Timeout.Infinite, runCts.Token) : Task.Run(async () =>
                {
                    TimeSpan interval = TimeSpan.FromSeconds(options.SampleIntervalSeconds);
                    while (!runCts.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(interval, runCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        if (options.StopFile is not null && File.Exists(options.StopFile))
                        {
                            stopReason = "stop-file-requested";
                            runCts.Cancel();
                            break;
                        }
                        DateTimeOffset now = DateTimeOffset.UtcNow;
                        if (DeadlineReached())
                        {
                            stopReason = "duration-elapsed";
                            runCts.Cancel();
                            break;
                        }
                        UtcTimestamp cut = new(now);
                        SignalMultiLaneInput input = multiLane.Capture(Direction.Long, cut);
                        SignalObservedLiquidation? latestLiq = multiLane.CaptureLiquidation(cut);
                        LaneCFeatureResult? laneC = null;
                        if (input.MicrostructureInput is { } micro)
                        {
                            try
                            {
                                laneC = LaneCFeatureEvaluator.Evaluate(micro, laneCConfig);
                            }
                            catch (OverflowException)
                            {
                                laneC = null;
                            }
                        }
                        Interlocked.Increment(ref laneCSamples);
                        if (laneC?.State == LaneCFeatureState.Ready)
                        {
                            Interlocked.Increment(ref laneCReadySamples);
                            if (laneC.AbsorptionCandidate == true)
                            {
                                Interlocked.Increment(ref absorptionCandidates);
                            }
                        }
                        WriteLine(new
                        {
                            kind = "lane-c-sample",
                            symbol = options.Symbol,
                            asOfUtc = cut.Value.ToString("O", CultureInfo.InvariantCulture),
                            state = laneC?.State.ToString() ?? "Unavailable",
                            bestBid = laneC?.BestBid,
                            bestAsk = laneC?.BestAsk,
                            spread = laneC?.Spread,
                            topBidDepth = laneC?.TopBidDepth,
                            topAskDepth = laneC?.TopAskDepth,
                            bookImbalance = laneC?.BookImbalance,
                            aggressiveBuyVolume = laneC?.AggressiveBuyVolume,
                            aggressiveSellVolume = laneC?.AggressiveSellVolume,
                            aggressorImbalance = laneC?.AggressorImbalance,
                            addedBidLiquidity = laneC?.AddedBidLiquidity,
                            removedBidLiquidity = laneC?.RemovedBidLiquidity,
                            addedAskLiquidity = laneC?.AddedAskLiquidity,
                            removedAskLiquidity = laneC?.RemovedAskLiquidity,
                            midPriceMove = laneC?.MidPriceMove,
                            priceResponsePerAggressorVolume = laneC?.PriceResponsePerAggressorVolume,
                            absorptionCandidate = laneC?.AbsorptionCandidate,
                            wallMigrationCandidateCount = laneC?.WallMigrationCandidateCount ?? 0,
                            latestLiquidation = latestLiq is null ? null : new
                            {
                                side = latestLiq.Side.ToString().ToLowerInvariant(),
                                contracts = latestLiq.Quantity,
                                price = latestLiq.Price,
                                eventUtc = latestLiq.EventTime.Value.ToString("O", CultureInfo.InvariantCulture)
                            },
                            reasons = laneC?.Reasons.ToArray() ?? ["microstructure-warming-up"]
                        }, marketRecord: false);
                        lock (writeSync)
                        {
                            writer.Flush();
                        }
                    }
                }, CancellationToken.None);

                Task timerTask = Task.Run(async () =>
                {
                    while (!runCts.IsCancellationRequested)
                    {
                        if (options.StopFile is not null && File.Exists(options.StopFile))
                        {
                            stopReason = "stop-file-requested";
                            runCts.Cancel();
                            break;
                        }
                        if (DeadlineReached())
                        {
                            stopReason = "duration-elapsed";
                            runCts.Cancel();
                            break;
                        }
                        try
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(500), runCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }, CancellationToken.None);

                Task first = await Task.WhenAny(streamTask, sampleTask, timerTask).ConfigureAwait(false);
                bool requestedStop = runCts.IsCancellationRequested;
                runCts.Cancel();
                Task workers = Task.WhenAll(streamTask, sampleTask, timerTask);
                try
                {
                    await workers.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (workers.IsCanceled && !first.IsCanceled)
                {
                    // Other workers were cancelled during cleanup, not faulted.
                }
                catch (OperationCanceledException) when (workers.IsCanceled && requestedStop)
                {
                    // A timer or stop file can cancel the stream before the timer task exits.
                }

                cancellationToken.ThrowIfCancellationRequested();
                if ((!requestedStop && synthetic is null) || marketRecordsWritten == 0)
                {
                    throw new InvalidDataException("Unexpected stream termination or empty capture.");
                }
            }

            lock (writeSync)
            {
                writer.Flush();
            }
        }

        fileStream.Flush(flushToDisk: true);
        long compressedBytes = fileStream.Length;
        fileStream.Dispose(); // All payload I/O has succeeded before the commit marker is written.

        DateTimeOffset endedUtc = DateTimeOffset.UtcNow;
        var summary = new
        {
            kind = summaryKind,
            execution = "none",
            synthetic = synthetic is not null,
            hasRecords = bytesWrittenUncompressed > 0,
            coverageVerified = false,
            marketRecordsWritten,
            marketData = synthetic is null ? "okx-usdt-swap" : "synthetic",
            symbol = options.Symbol,
            instId = OkxPublicRestClient.ToOkxInstId(options.Symbol),
            startedUtc = startedUtc.ToString("O", CultureInfo.InvariantCulture),
            endedUtc = endedUtc.ToString("O", CultureInfo.InvariantCulture),
            elapsedSeconds = Math.Round((endedUtc - startedUtc).TotalSeconds, 2),
            stopReason = cancellationToken.IsCancellationRequested ? "cancelled" : stopReason,
            topN = options.TopN,
            windowSeconds = options.WindowSeconds,
            sampleIntervalSeconds = options.SampleIntervalSeconds,
            bookIntervalMs = options.BookIntervalMs,
            maxMegabytes = options.MaxMegabytes,
            counts = new
            {
                bookEvents,
                bookSnapshotsWritten,
                tradeEvents,
                markEvents,
                liquidationEvents,
                laneCSamples,
                laneCReadySamples,
                absorptionCandidates
            },
            eventsSha256 = Convert.ToHexString(digest.GetHashAndReset()),
            compressedBytes,
            uncompressedBytes = bytesWrittenUncompressed,
            eventsFile = Path.GetFileName(eventsPath)
        };
        string summaryJson = JsonSerializer.Serialize(summary, IndentedJsonOptions);
        byte[] summaryBytes = Encoding.UTF8.GetBytes(summaryJson);
        if (summaryBytes.Length > summaryReserve || compressedBytes + summaryBytes.Length > maxBytes)
        {
            throw new IOException("Capture summary quota exceeded.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        RequireSpace(summaryBytes.Length);
        SignalOkxCaptureReceipt.Publish(summaryPath, summaryBytes, cancellationToken, onStage);
        return await SignalOkxCaptureReceipt.ReportCommittedAsync(output, error, summaryJson, onStage).ConfigureAwait(false);
    }

    // Synchronous, single writer under writeSync. Tracks logical bytes, not filesystem allocation.
    internal sealed class CaptureSink(Stream target, IncrementalHash digest, long limit, Action<long> requireSpace) : Stream
    {
        private long written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => written;
        public override long Position { get => written; set => throw new NotSupportedException(); }
        public override void Flush() => target.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > limit - written)
            {
                throw new IOException("Capture quota exceeded.");
            }
            requireSpace(buffer.Length);
            target.Write(buffer);
            digest.AppendData(buffer);
            written += buffer.Length;
        }
    }

    internal static bool TryParseOptions(string[] args, out CaptureOptions? options, out string? error)
    {
        options = null;
        error = null;
        string? symbol = null;
        string? outputDir = null;
        string? stopFile = null;
        int durationSeconds = 300;
        int maxMegabytes = 50;
        int windowSeconds = 60;
        int sampleIntervalSeconds = 5;
        int bookIntervalMs = 500;
        int topN = 10;
        decimal? wallQty = null;
        decimal? minAbsorptionVol = null;
        decimal? maxAbsorptionMove = null;

        for (int index = 2; index < args.Length; index++)
        {
            string flag = args[index];
            if (index + 1 >= args.Length)
            {
                error = $"Missing value for option '{flag}'.";
                return false;
            }
            string value = args[++index];
            switch (flag)
            {
                case "--symbol":
                    symbol = value.Trim().ToUpperInvariant();
                    break;
                case "--output":
                    outputDir = value.Trim();
                    break;
                case "--stop-file":
                    stopFile = value.Trim();
                    break;
                case "--duration-seconds":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out durationSeconds)
                        || durationSeconds < 0 || durationSeconds > 86_400)
                    {
                        error = "--duration-seconds must be between 0 (stop-file only) and 86400.";
                        return false;
                    }
                    break;
                case "--max-megabytes":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxMegabytes)
                        || maxMegabytes < 1 || maxMegabytes > 512)
                    {
                        error = "--max-megabytes must be between 1 and 512.";
                        return false;
                    }
                    break;
                case "--window-seconds":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out windowSeconds)
                        || windowSeconds < 5 || windowSeconds > 300)
                    {
                        error = "--window-seconds must be between 5 and 300.";
                        return false;
                    }
                    break;
                case "--sample-interval-seconds":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out sampleIntervalSeconds)
                        || sampleIntervalSeconds < 1 || sampleIntervalSeconds > 60)
                    {
                        error = "--sample-interval-seconds must be between 1 and 60.";
                        return false;
                    }
                    break;
                case "--book-interval-ms":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out bookIntervalMs)
                        || bookIntervalMs < 100 || bookIntervalMs > 10_000)
                    {
                        error = "--book-interval-ms must be between 100 and 10000.";
                        return false;
                    }
                    break;
                case "--top-n":
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out topN)
                        || topN < 1 || topN > OkxLocalOrderBook.MaxPublishedLevels)
                    {
                        error = $"--top-n must be between 1 and {OkxLocalOrderBook.MaxPublishedLevels}.";
                        return false;
                    }
                    break;
                case "--wall-qty":
                    if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsedWall) || parsedWall <= 0m)
                    {
                        error = "--wall-qty must be positive.";
                        return false;
                    }
                    wallQty = parsedWall;
                    break;
                case "--min-absorption-vol":
                    if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsedVol) || parsedVol < 0m)
                    {
                        error = "--min-absorption-vol must be non-negative.";
                        return false;
                    }
                    minAbsorptionVol = parsedVol;
                    break;
                case "--max-absorption-move":
                    if (!decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsedMove) || parsedMove < 0m)
                    {
                        error = "--max-absorption-move must be non-negative.";
                        return false;
                    }
                    maxAbsorptionMove = parsedMove;
                    break;
                default:
                    error = $"Unsupported option '{flag}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(symbol) || !symbol.EndsWith("USDT", StringComparison.Ordinal))
        {
            error = "A USDT perpetual --symbol (e.g. SOLUSDT) is required.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            error = "An isolated --output directory is required.";
            return false;
        }
        if (durationSeconds == 0 && string.IsNullOrWhiteSpace(stopFile))
        {
            error = "When --duration-seconds is 0, --stop-file is required.";
            return false;
        }

        options = new CaptureOptions(symbol, outputDir, stopFile, durationSeconds, maxMegabytes,
            windowSeconds, sampleIntervalSeconds, bookIntervalMs, topN, wallQty, minAbsorptionVol, maxAbsorptionMove);
        return true;
    }

    internal sealed record CaptureOptions(
        string Symbol,
        string OutputDirectory,
        string? StopFile,
        int DurationSeconds,
        int MaxMegabytes,
        int WindowSeconds,
        int SampleIntervalSeconds,
        int BookIntervalMs,
        int TopN,
        decimal? WallQuantityFloor,
        decimal? MinimumAbsorptionVolume,
        decimal? MaximumAbsorptionPriceMove);
}
