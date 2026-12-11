using System.Globalization;
using System.IO.Compression;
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

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        if (!TryParseOptions(args, out CaptureOptions? options, out string? parseError))
        {
            await error.WriteLineAsync(parseError).ConfigureAwait(false);
            return 2;
        }

        Directory.CreateDirectory(options!.OutputDirectory);
        string eventsPath = Path.Combine(options.OutputDirectory, "events.jsonl.gz");
        string summaryPath = Path.Combine(options.OutputDirectory, "capture-summary.json");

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

        long maxBytes = options.MaxMegabytes * 1024L * 1024L;
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        DateTimeOffset? deadlineUtc = options.DurationSeconds > 0
            ? startedUtc.AddSeconds(options.DurationSeconds) : null;

        long bookEvents = 0;
        long bookSnapshotsWritten = 0;
        long tradeEvents = 0;
        long markEvents = 0;
        long liquidationEvents = 0;
        long laneCSamples = 0;
        long laneCReadySamples = 0;
        long absorptionCandidates = 0;
        long bytesWrittenUncompressed = 0;
        string stopReason = "completed";
        DateTimeOffset lastBookWriteUtc = DateTimeOffset.MinValue;
        object writeSync = new();

        using CancellationTokenSource runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using (FileStream fileStream = new(eventsPath, FileMode.Create, FileAccess.Write, FileShare.Read))
        await using (GZipStream gzipStream = new(fileStream, CompressionLevel.Fastest, leaveOpen: true))
        await using (StreamWriter writer = new(gzipStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
        {
            void WriteRecord(object record)
            {
                string line = JsonSerializer.Serialize(record, JsonOptions);
                lock (writeSync)
                {
                    if (runCts.IsCancellationRequested)
                    {
                        return;
                    }
                    if (fileStream.Length >= maxBytes)
                    {
                        stopReason = "max-bytes-reached";
                        runCts.Cancel();
                        return;
                    }
                    writer.WriteLine(line);
                    bytesWrittenUncompressed += Encoding.UTF8.GetByteCount(line) + 1;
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
                    WriteRecord(new
                    {
                        kind = "book-recovering",
                        symbol = options.Symbol,
                        seqId = state.LastUpdateId,
                        receivedUtc = (state.LastReceiveTime?.Value ?? DateTimeOffset.UtcNow).ToString("O", CultureInfo.InvariantCulture)
                    });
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

            if (options.StopFile is not null && File.Exists(options.StopFile))
            {
                stopReason = "stop-file-requested";
            }
            else
            {
                Task streamTask = ws.ReadPublicMultiLaneAsync(options.Symbol, OnMarket, OnBook, OnLiquidation, runCts.Token);
                Task sampleTask = Task.Run(async () =>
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
                        if (deadlineUtc is { } limit && now >= limit)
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
                        WriteRecord(new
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
                        });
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
                        if (deadlineUtc is { } limit && DateTimeOffset.UtcNow >= limit)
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

                try
                {
                    await Task.WhenAny(streamTask, sampleTask, timerTask).ConfigureAwait(false);
                }
                catch (Exception) when (runCts.IsCancellationRequested)
                {
                }
                finally
                {
                    runCts.Cancel();
                    try
                    {
                        await Task.WhenAll(streamTask, sampleTask, timerTask).ConfigureAwait(false);
                    }
                    catch (Exception) when (runCts.IsCancellationRequested)
                    {
                    }
                }
            }

            lock (writeSync)
            {
                writer.Flush();
            }
        }

        long compressedBytes = new FileInfo(eventsPath).Length;

        DateTimeOffset endedUtc = DateTimeOffset.UtcNow;
        var summary = new
        {
            kind = "okx-microstructure-capture-summary-v1",
            execution = "none",
            marketData = "okx-usdt-swap",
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
            compressedBytes,
            uncompressedBytes = bytesWrittenUncompressed,
            eventsFile = Path.GetFileName(eventsPath)
        };
        string summaryJson = JsonSerializer.Serialize(summary, IndentedJsonOptions);
        await File.WriteAllTextAsync(summaryPath, summaryJson, new UTF8Encoding(false), CancellationToken.None)
            .ConfigureAwait(false);
        await output.WriteLineAsync(summaryJson).ConfigureAwait(false);
        return 0;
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
