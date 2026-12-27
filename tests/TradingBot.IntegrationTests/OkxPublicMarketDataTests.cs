using System.Net;
using System.Text;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class OkxPublicMarketDataTests
{
    [Fact]
    public async Task OkxPublicRestClientMapsSymbolsParsesKlinesAscendingAndReadsDerivatives()
    {
        List<Uri> requests = [];
        using HttpClient http = new(new StubHttpHandler(request =>
        {
            requests.Add(request.RequestUri!);
            string path = request.RequestUri!.AbsolutePath;
            string body = path switch
            {
                "/api/v5/market/candles" =>
                    """{"code":"0","msg":"","data":[["1796929200000","47409.3","47620.3","47326.8","47427","242714.02","2427.1402","115211049.99397","0"],["1796925600000","47489.8","47699.9","47312","47409.3","349060.5","3490.605","165766766.83929","1"],["1796922000000","47200.0","47510.0","47150.0","47489.8","210000.0","2100.0","99500000.0","1"]]}""",
                "/api/v5/market/history-candles" =>
                    """{"code":"0","msg":"","data":[]}""",
                "/api/v5/public/open-interest" =>
                    """{"code":"0","msg":"","data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","oi":"3103612.14","oiCcy":"31036.1214","ts":"1796932624216"}]}""",
                "/api/v5/public/mark-price" =>
                    """{"code":"0","msg":"","data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","markPx":"47426.9","ts":"1796932624528"}]}""",
                "/api/v5/market/books" =>
                    """{"code":"0","msg":"","data":[{"asks":[["47422.8","1063.06","0","68"]],"bids":[["47422.7","468.18","0","14"]],"ts":"1796932624854","seqId":364465291283}]}""",
                _ => """{"code":"50000","msg":"unexpected endpoint","data":[]}"""
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }));

        OkxPublicRestClient client = new(http);
        Assert.Equal("BTC-USDT-SWAP", OkxPublicRestClient.ToOkxInstId("BTCUSDT"));
        Assert.Equal("1H", OkxPublicRestClient.ToOkxBar("1h"));
        Assert.Equal("30m", OkxPublicRestClient.ToOkxBar("30m"));
        Assert.Equal("4H", OkxPublicRestClient.ToOkxBar("4h"));

        IReadOnlyList<BinanceKline> klines = await client.GetKlinesAsync(
            "BTCUSDT", "1h", limit: 10,
            startTime: DateTimeOffset.FromUnixTimeMilliseconds(1796922000000),
            endTime: DateTimeOffset.FromUnixTimeMilliseconds(1796932800000),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3, klines.Count);
        Assert.Equal(1796922000000, klines[0].OpenTimeMilliseconds);
        Assert.Equal(1796925599999, klines[0].CloseTimeMilliseconds);
        Assert.True(klines[0].IsClosed);
        Assert.Equal(2100.0m, klines[0].Volume);
        Assert.Equal(99500000.0m, klines[0].QuoteAssetVolume);
        Assert.Equal(1796929200000, klines[2].OpenTimeMilliseconds);
        Assert.False(klines[2].IsClosed);

        BinanceOpenInterest oi = await client.GetOpenInterestAsync("BTCUSDT", TestContext.Current.CancellationToken);
        Assert.Equal("BTCUSDT", oi.Symbol);
        Assert.Equal(31036.1214m, oi.OpenInterest);
        Assert.Equal(1796932624216, oi.EventTimeMilliseconds);

        IReadOnlyList<BinanceMarkPrice> marks = await client.GetMarkPricesAsync("BTCUSDT", TestContext.Current.CancellationToken);
        BinanceMarkPrice mark = Assert.Single(marks);
        Assert.Equal(47426.9m, mark.MarkPrice);

        BinanceDepthSnapshot depth = await client.GetDepthSnapshotAsync("BTCUSDT", 5, TestContext.Current.CancellationToken);
        Assert.Equal(364465291283, depth.LastUpdateId);
        Assert.Equal(47422.7m, Assert.Single(depth.Bids).Price);
        Assert.Equal(47422.8m, Assert.Single(depth.Asks).Price);
    }

    [Fact]
    public void OkxWebSocketParsersConvertCandlesMarksTradesAndBooksIntoCoreEnvelopes()
    {
        UtcTimestamp now = new(DateTimeOffset.FromUnixTimeMilliseconds(1796932700000));
        string candleJson = """{"arg":{"channel":"candle30m","instId":"ETH-USDT-SWAP"},"data":[["1796929200000","2500.1","2510.5","2495.0","2508.2","1000","100.5","251250.0","1"]]}""";
        IReadOnlyList<BinanceStreamEnvelope> klines = OkxPublicWebSocketClient.ParseCandleMessage(
            candleJson, "ETHUSDT", "okx-session-1", 1, now);
        BinanceStreamEnvelope klineEnv = Assert.Single(klines);
        BinanceKlineEvent klineEvt = Assert.IsType<BinanceKlineEvent>(klineEnv.Payload);
        Assert.Equal("ETHUSDT", klineEvt.Symbol);
        Assert.Equal("30m", klineEvt.Kline.Timeframe);
        Assert.Equal(BinanceSubscription.Kline("ETHUSDT", "30m").StreamName, klineEvt.StreamName);
        Assert.True(klineEvt.IsClosed);
        Assert.Equal(100.5m, klineEvt.Kline.Volume);

        string markJson = """{"arg":{"channel":"mark-price","instId":"ETH-USDT-SWAP"},"data":[{"instType":"SWAP","instId":"ETH-USDT-SWAP","markPx":"2509.4","ts":"1796932699500"}]}""";
        List<BinanceStreamEnvelope> marketEvents = [];
        List<BinanceOrderBookState> bookStates = [];
        OkxPublicWebSocketClient.ParsePublicMessage(markJson, "ETHUSDT", "okx-pub-1", 1, ref now, marketEvents, bookStates);
        BinanceMarkPriceEvent markEvt = Assert.IsType<BinanceMarkPriceEvent>(Assert.Single(marketEvents).Payload);
        Assert.Equal(2509.4m, markEvt.MarkPrice);
        Assert.Equal(BinanceSubscription.MarkPrice("ETHUSDT").StreamName, markEvt.StreamName);

        string tradeJson = """{"arg":{"channel":"trades","instId":"ETH-USDT-SWAP"},"data":[{"instId":"ETH-USDT-SWAP","tradeId":"987654321","px":"2509.5","sz":"1.25","side":"sell","ts":"1796932699800"}]}""";
        marketEvents.Clear();
        OkxPublicWebSocketClient.ParsePublicMessage(tradeJson, "ETHUSDT", "okx-pub-1", 2, ref now, marketEvents, bookStates);
        BinanceAggregateTradeEvent tradeEvt = Assert.IsType<BinanceAggregateTradeEvent>(Assert.Single(marketEvents).Payload);
        Assert.Equal(987654321, tradeEvt.AggregateTradeId);
        Assert.Equal(2509.5m, tradeEvt.Price);
        Assert.Equal(1.25m, tradeEvt.Quantity);
        Assert.True(tradeEvt.IsBuyerMaker);
        Assert.Equal(BinanceSubscription.AggregateTrade("ETHUSDT").StreamName, tradeEvt.StreamName);

        string bookJson = """{"arg":{"channel":"books5","instId":"ETH-USDT-SWAP"},"data":[{"asks":[["2510.0","5.5","0","2"]],"bids":[["2509.0","4.2","0","1"]],"ts":"1796932699900","seqId":555001}]}""";
        OkxPublicWebSocketClient.ParsePublicMessage(bookJson, "ETHUSDT", "okx-pub-1", 3, ref now, marketEvents, bookStates);
        BinanceOrderBookState book = Assert.Single(bookStates);
        Assert.Equal(BinanceOrderBookStateKind.Ready, book.Kind);
        Assert.Equal(555001, book.LastUpdateId);
        Assert.Equal(2509.0m, Assert.Single(book.Bids).Price);
        Assert.Equal(2510.0m, Assert.Single(book.Asks).Price);
    }

    [Fact]
    public void OkxBooksSnapshotAndIncrementalUpdatesFeedLaneCTop10AndResyncOnGap()
    {
        OkxLocalOrderBook localBook = new();
        List<BinanceStreamEnvelope> marketEvents = [];
        List<BinanceOrderBookState> bookStates = [];
        long seq = 1;
        UtcTimestamp t0 = new(DateTimeOffset.FromUnixTimeMilliseconds(1796932700000));

        string bidsJson = string.Join(",", Enumerable.Range(0, 25)
            .Select(i => $"[\"{(100m - i * 0.1m).ToString(System.Globalization.CultureInfo.InvariantCulture)}\",\"{(10m + i).ToString(System.Globalization.CultureInfo.InvariantCulture)}\",\"0\",\"1\"]"));
        string asksJson = string.Join(",", Enumerable.Range(0, 25)
            .Select(i => $"[\"{(100.1m + i * 0.1m).ToString(System.Globalization.CultureInfo.InvariantCulture)}\",\"{(5m + i).ToString(System.Globalization.CultureInfo.InvariantCulture)}\",\"0\",\"1\"]"));
        string snapshotJson = $"{{\"arg\":{{\"channel\":\"books\",\"instId\":\"XRP-USDT-SWAP\"}},\"action\":\"snapshot\",\"data\":[{{\"asks\":[{asksJson}],\"bids\":[{bidsJson}],\"ts\":\"1796932700000\",\"seqId\":1000,\"prevSeqId\":-1}}]}}";

        OkxPublicWebSocketClient.ParsePublicMessage(snapshotJson, "XRPUSDT", "okx-pub-1", 1, ref t0, marketEvents, bookStates, ref seq, localBook);
        BinanceOrderBookState snap = Assert.Single(bookStates);
        Assert.Equal(BinanceOrderBookStateKind.Ready, snap.Kind);
        Assert.Equal(OkxLocalOrderBook.MaxPublishedLevels, snap.Bids.Count);
        Assert.Equal(OkxLocalOrderBook.MaxPublishedLevels, snap.Asks.Count);
        Assert.Equal(100m, snap.Bids[0].Price);
        Assert.Equal(100.1m, snap.Asks[0].Price);
        Assert.False(localBook.NeedsResync);

        // Incremental update: delete top bid 100.0 (qty=0), add stronger bid 99.95, modify ask 100.1
        bookStates.Clear();
        UtcTimestamp t1 = new(DateTimeOffset.FromUnixTimeMilliseconds(1796932701000));
        string updateJson = """{"arg":{"channel":"books","instId":"XRP-USDT-SWAP"},"action":"update","data":[{"asks":[["100.1","2","0","1"]],"bids":[["100","0","0","0"],["99.95","50","0","3"]],"ts":"1796932701000","seqId":1001,"prevSeqId":1000}]}""";
        OkxPublicWebSocketClient.ParsePublicMessage(updateJson, "XRPUSDT", "okx-pub-1", 1, ref t1, marketEvents, bookStates, ref seq, localBook);
        BinanceOrderBookState updated = Assert.Single(bookStates);
        Assert.Equal(BinanceOrderBookStateKind.Ready, updated.Kind);
        Assert.Equal(1001, updated.LastUpdateId);
        Assert.Equal(99.95m, updated.Bids[0].Price);
        Assert.Equal(50m, updated.Bids[0].Quantity);
        Assert.Equal(2m, updated.Asks[0].Quantity);
        Assert.Equal(OkxLocalOrderBook.MaxPublishedLevels, updated.Bids.Count);
        Assert.Equal(OkxLocalOrderBook.MaxPublishedLevels, updated.Asks.Count);

        // Verify the resulting snapshot + update pass Lane C with topN=10 (no longer lane-c-input-invalid-or-stale)
        CaptureEnvelope book1 = LaneCHistoryCapturePipeline.CreateRecoveredSnapshot(snap, "binance-usdm-multilane:XRPUSDT", 0, t0);
        CaptureEnvelope book2 = LaneCHistoryCapturePipeline.CreateRecoveredSnapshot(updated, "binance-usdm-multilane:XRPUSDT", 1, t1);
        Trade coreTrade = new("trade-1", new InstrumentId("XRPUSDT"), t1, new Price(100.1m), new Quantity(25m), TradeSide.Buy);
        CaptureProvenance tradeProv = new("binance.usdm", "xrpusdt@aggTrade", "okx-pub-1", "trade-1", "{}", new ImmutableValueList<string>([]), null, 2);
        CaptureEnvelope tradeEnv = CaptureEnvelope.FromMarketEvent("binance-usdm-multilane:XRPUSDT", 2, coreTrade, t1, t1, 2, tradeProv, t1);
        SignalMultiLanePolicy policy = new(SignalMultiLanePolicy.CurrentAlgorithmVersion,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(10),
            new LaneCFeatureConfiguration("lane-c-formulas-v1", TimeSpan.FromMinutes(1),
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), 10, 25000));
        SignalMultiLaneInput laneInput = new(new InstrumentId("XRPUSDT"), Direction.Long, t1, policy,
            null, null, null, new UtcTimestamp(t1.Value.AddMinutes(-2)),
            new LaneCFeatureInput(new InstrumentId("XRPUSDT"), [book1, book2, tradeEnv], new CausalEventCursor(t1, 2), "okx-public-live"));
        SignalMultiLaneAssessment assessment = SignalMultiLaneResearchEvaluator.Evaluate(laneInput);
        Assert.Equal(DecisionEvidenceStatus.Confirm, assessment.LaneC);
        Assert.DoesNotContain("lane-c-input-invalid-or-stale", assessment.Reasons);

        // No-change OKX heartbeat (prevSeqId == seqId == lastSeqId, empty bids/asks) must not trigger resync
        bookStates.Clear();
        string heartbeatJson = """{"arg":{"channel":"books","instId":"XRP-USDT-SWAP"},"action":"update","data":[{"asks":[],"bids":[],"ts":"1796932702000","seqId":1001,"prevSeqId":1001}]}""";
        OkxPublicWebSocketClient.ParsePublicMessage(heartbeatJson, "XRPUSDT", "okx-pub-1", 1, ref t1, marketEvents, bookStates, ref seq, localBook);
        Assert.Empty(bookStates);
        Assert.False(localBook.NeedsResync);

        // Sequence gap must reset to Recovering and mark NeedsResync
        bookStates.Clear();
        UtcTimestamp t2 = new(DateTimeOffset.FromUnixTimeMilliseconds(1796932703000));
        string gapJson = """{"arg":{"channel":"books","instId":"XRP-USDT-SWAP"},"action":"update","data":[{"asks":[["100.1","3","0","1"]],"bids":[],"ts":"1796932703000","seqId":1010,"prevSeqId":1005}]}""";
        OkxPublicWebSocketClient.ParsePublicMessage(gapJson, "XRPUSDT", "okx-pub-1", 1, ref t2, marketEvents, bookStates, ref seq, localBook);
        BinanceOrderBookState recovering = Assert.Single(bookStates);
        Assert.Equal(BinanceOrderBookStateKind.Recovering, recovering.Kind);
        Assert.True(localBook.NeedsResync);
    }

    [Fact]
    public void OkxLiquidationOrdersParserFiltersBySymbolAndFeedsSignalMultiLane()
    {
        List<BinanceStreamEnvelope> marketEvents = [];
        List<BinanceOrderBookState> bookStates = [];
        List<BinanceStreamEnvelope> liquidations = [];
        long seq = 1;
        UtcTimestamp now = new(DateTimeOffset.FromUnixTimeMilliseconds(1796932705000));

        string liqJson = """{"arg":{"channel":"liquidation-orders","instType":"SWAP"},"data":[{"instId":"BTC-USDT-SWAP","details":[{"bkLoss":"0","bkPx":"47000","ccy":"","posSide":"long","side":"sell","sz":"2","ts":"1796932704000"}]},{"instId":"SOL-USDT-SWAP","details":[{"bkLoss":"0","bkPx":"57.25","ccy":"","posSide":"long","side":"sell","sz":"120.5","ts":"1796932704500"},{"bkLoss":"0","bkPx":"57.80","ccy":"","posSide":"short","side":"buy","sz":"45","ts":"1796932704900"}]}]}""";
        OkxPublicWebSocketClient.ParsePublicMessage(liqJson, "SOLUSDT", "okx-pub-1", 1, ref now,
            marketEvents, bookStates, ref seq, localBook: null, liquidationEvents: liquidations);

        Assert.Equal(2, liquidations.Count);
        BinanceLiquidationEvent first = Assert.IsType<BinanceLiquidationEvent>(liquidations[0].Payload);
        Assert.Equal("SOLUSDT", first.Symbol);
        Assert.Equal(TradeSide.Sell, first.Side);
        Assert.Equal(57.25m, first.Price);
        Assert.Equal(120.5m, first.AccumulatedQuantity);
        BinanceLiquidationEvent second = Assert.IsType<BinanceLiquidationEvent>(liquidations[1].Payload);
        Assert.Equal(TradeSide.Buy, second.Side);
        Assert.Equal(57.80m, second.Price);
        Assert.Equal(45m, second.AccumulatedQuantity);

        SignalMultiLanePolicy policy = new(SignalMultiLanePolicy.CurrentAlgorithmVersion,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(10),
            new LaneCFeatureConfiguration("lane-c-formulas-v1", TimeSpan.FromMinutes(1),
                TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), 10, 25000));
        using HttpClient http = new();
        using SignalMultiLaneMarketData multiLane = new("SOLUSDT", policy, new OkxPublicRestClient(http),
            new FixedClock(now.Value));
        foreach (BinanceStreamEnvelope env in liquidations)
        {
            multiLane.AcceptLiquidation(env);
        }
        SignalObservedLiquidation? observed = multiLane.CaptureLiquidation(now);
        Assert.NotNull(observed);
        Assert.Equal(TradeSide.Buy, observed.Side);
        Assert.Equal(57.80m, observed.Price);
        Assert.Equal(45m, observed.Quantity);
    }

    [Fact]
    public async Task OkxMicrostructureCaptureCliValidatesOptionsAndExitsCleanlyOnStopFile()
    {
        string outDir = Path.Combine(Path.GetTempPath(), $"sol-micro-{Guid.NewGuid():N}");
        string stopFile = Path.Combine(Path.GetTempPath(), $"sol-micro-{Guid.NewGuid():N}.stop");
        File.WriteAllText(stopFile, "stop");
        try
        {
            using StringWriter badOut = new();
            using StringWriter badErr = new();
            Assert.Equal(2, await SignalOnlyCommand.RunAsync(
                ["signal-only", "okx-microstructure-capture", "--symbol", "INVALID"],
                badOut, badErr, TestContext.Current.CancellationToken));
            Assert.NotEmpty(badErr.ToString());

            using StringWriter okOut = new();
            using StringWriter okErr = new();
            Assert.Equal(0, await SignalOnlyCommand.RunAsync(
                ["signal-only", "okx-microstructure-capture", "--symbol", "SOLUSDT", "--output", outDir,
                    "--duration-seconds", "30", "--max-megabytes", "5", "--stop-file", stopFile],
                okOut, okErr, TestContext.Current.CancellationToken));
            Assert.Contains("\"execution\": \"none\"", okOut.ToString(), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(outDir, "events.jsonl.gz")));
            Assert.True(File.Exists(Path.Combine(outDir, "capture-summary.json")));
        }
        finally
        {
            if (File.Exists(stopFile)) File.Delete(stopFile);
            if (Directory.Exists(outDir)) Directory.Delete(outDir, recursive: true);
        }
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Fact]
    public async Task SignalOnlyCliAcceptsOkxMarketDataOptionAndRejectsUnknownVenueBeforeNetwork()
    {
        string root = TestRepositoryPaths.FindRoot();
        string config = Path.Combine(root, "signal-only.experimental-local.example.json");
        string stopFile = Path.Combine(Path.GetTempPath(), $"okx-cli-{Guid.NewGuid():N}.stop");
        File.WriteAllText(stopFile, "stop");
        try
        {
            using StringWriter okOut = new();
            using StringWriter okErr = new();
            Assert.Equal(0, await SignalOnlyCommand.RunAsync(
                ["signal-only", "--config", config, "--lifecycle", "continuous", "--market-data", "okx", "--stop-file", stopFile],
                okOut, okErr, TestContext.Current.CancellationToken));
            Assert.Contains("open scenarios retained", okOut.ToString(), StringComparison.Ordinal);

            using StringWriter badOut = new();
            using StringWriter badErr = new();
            Assert.Equal(2, await SignalOnlyCommand.RunAsync(
                ["signal-only", "--config", config, "--lifecycle", "continuous", "--market-data", "invalid-venue", "--stop-file", stopFile],
                badOut, badErr, TestContext.Current.CancellationToken));
            Assert.NotEmpty(badErr.ToString());
        }
        finally
        {
            if (File.Exists(stopFile)) File.Delete(stopFile);
        }
    }

    [Fact]
    public void OkxPublicMessageIgnoresNonObjectJsonAndResetsBookOnMalformedSequence()
    {
        List<BinanceStreamEnvelope> marketEvents = [];
        List<BinanceOrderBookState> bookStates = [];
        long seq = 1;
        UtcTimestamp now = new(DateTimeOffset.FromUnixTimeMilliseconds(1796932700000));

        OkxPublicWebSocketClient.ParsePublicMessage("[]", "BTCUSDT", "okx-pub-1", 1, ref now, marketEvents, bookStates, ref seq);
        OkxPublicWebSocketClient.ParsePublicMessage("null", "BTCUSDT", "okx-pub-1", 1, ref now, marketEvents, bookStates, ref seq);
        Assert.Empty(marketEvents);
        Assert.Empty(bookStates);

        const string snapshotJson = """{"arg":{"channel":"books","instId":"BTC-USDT-SWAP"},"action":"snapshot","data":[{"asks":[["101","2","0","1"]],"bids":[["100","3","0","1"]],"ts":"1796932700000","seqId":50,"prevSeqId":-1}]}""";
        foreach (string malformed in new[]
        {
            """{"arg":{"channel":"books","instId":"BTC-USDT-SWAP"},"action":"update","data":[{"asks":[["101","4","0","1"]],"bids":[],"ts":"1796932701000","seqId":"","prevSeqId":50}]}""",
            """{"arg":{"channel":"books","instId":"BTC-USDT-SWAP"},"action":"update","data":[{"asks":[["101","4","0","1"]],"bids":[],"ts":"1796932701000","seqId":51,"prevSeqId":"bad"}]}"""
        })
        {
            OkxLocalOrderBook book = new();
            bookStates.Clear();
            OkxPublicWebSocketClient.ParsePublicMessage(snapshotJson, "BTCUSDT", "okx-pub-1", 1, ref now, marketEvents, bookStates, ref seq, book);
            Assert.Equal(BinanceOrderBookStateKind.Ready, Assert.Single(bookStates).Kind);
            bookStates.Clear();
            OkxPublicWebSocketClient.ParsePublicMessage(malformed, "BTCUSDT", "okx-pub-1", 1, ref now, marketEvents, bookStates, ref seq, book);
            BinanceOrderBookState recovering = Assert.Single(bookStates);
            Assert.Equal(BinanceOrderBookStateKind.Recovering, recovering.Kind);
            Assert.True(book.NeedsResync);
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
