using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using Xunit;
using Gate = TradingBot.App.SignalOkxOfflineAdmission;

namespace TradingBot.IntegrationTests;

/// <summary>
/// Synthetic component composition, NOT live producer parity. Step control and raw data are
/// separate APIs. The test bridges production parser outputs to the real gzip sink. It does
/// not exercise socket framing, OnMarket/OnBook/OnLiquidation, sampling or network budgets.
/// </summary>
public sealed class SignalOkxProducerBoundaryTests
{
    private const string Symbol = "BTCUSDT";
    private const string Instrument = "BTC-USDT-SWAP";
    private const string Session = "fixture-one";
    private const long Epoch = 1800000000000;
    private const string Trades = """{"arg":{"channel":"trades","instId":"BTC-USDT-SWAP"},"data":[{"tradeId":"71","ts":"1800000000000","px":"50.123456789012","sz":"2.75","side":"sell","extra":"α"},{"tradeId":"72","ts":"1800000000000","px":"50.2","sz":"1.125","side":"buy"}]}""";
    private const string Mark = """{"arg":{"channel":"mark-price","instId":"BTC-USDT-SWAP"},"data":[{"ts":"1799999999998","markPx":"50.06"}]}""";
    private const string Snapshot = """{"arg":{"channel":"books","instId":"BTC-USDT-SWAP"},"action":"snapshot","data":[{"ts":"1800000000001","seqId":91,"prevSeqId":-1,"bids":[["50","7","0","1"]],"asks":[["51","9","0","1"]]}]}""";
    private const string Delta = """{"arg":{"channel":"books","instId":"BTC-USDT-SWAP"},"action":"update","data":[{"ts":"1800000000002","seqId":92,"prevSeqId":91,"bids":[["50","0","0","0"],["49","3","0","1"]],"asks":[]}]}""";
    private const string Liquidations = """{"arg":{"channel":"liquidation-orders","instType":"SWAP"},"data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","details":[{"ts":"1800000000003","side":"sell","bkPx":"49.2","sz":"5"},{"ts":"1800000000003","side":"buy","bkPx":"49.6","sz":"6"}]}]}""";
    private const string Candle = """{"arg":{"channel":"candle1H","instId":"BTC-USDT-SWAP"},"data":[["1799996400000","49","52","48","50","300","3.01","150.5","1"]]}""";

    private static UtcTimestamp At(long offset) => new(DateTimeOffset.FromUnixTimeMilliseconds(Epoch + offset));
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private sealed class Parser
    {
        private long _next;
        internal OkxLocalOrderBook Book { get; } = new();
        internal List<BinanceStreamEnvelope> Market { get; } = [];
        internal List<BinanceStreamEnvelope> Liquidated { get; } = [];
        internal List<BinanceOrderBookState> States { get; } = [];

        internal void Feed(string raw, long offset = 10)
        {
            var received = At(offset);
            OkxPublicWebSocketClient.ParsePublicMessage(raw, Symbol, Session, 1, ref received,
                Market, States, ref _next, Book, Liquidated);
        }
    }

    // Explicit test-only schema. Source identifiers, original wire bytes and processing
    // order are not interchangeable. Do not infer contract multipliers or missing funding.
    private sealed record Row(long Sequence, string Kind, long? SourceId, long EventMs,
        long ReceivedMs, long AvailableMs, decimal Price, decimal? Contracts, decimal? Ask,
        string RawSha256);

    private static Row Project(BinanceStreamEnvelope envelope)
    {
        Assert.Equal(Session, envelope.SessionId);
        Assert.Equal(Symbol, envelope.Payload.Symbol);
        Assert.Equal(envelope.Payload.EventTimeMilliseconds, envelope.ExchangeTime!.Value.ToUnixTimeMilliseconds());
        Row Create(string kind, long? id, decimal px, decimal? contracts) =>
            new(envelope.StableSequence, kind, id, envelope.Payload.EventTimeMilliseconds,
                envelope.ReceiveTime.Value.ToUnixTimeMilliseconds(), envelope.AvailabilityTime.Value.ToUnixTimeMilliseconds(),
                px, contracts, null, Hash(Encoding.UTF8.GetBytes(envelope.RawJson)));
        return envelope.Payload switch
        {
            BinanceAggregateTradeEvent t => Create(t.IsBuyerMaker ? "sell" : "buy", t.AggregateTradeId, t.Price, t.Quantity),
            BinanceLiquidationEvent l => Create(l.Side == TradeSide.Buy ? "liq-buy" : "liq-sell", null, l.Price, l.AccumulatedQuantity),
            BinanceMarkPriceEvent m => Create("mark", null, m.MarkPrice, null),
            _ => throw new InvalidDataException("Unexpected channel")
        };
    }

    private static Row ProjectBook(BinanceOrderBookState state, string wire)
    {
        Assert.Equal(Symbol, state.Symbol);
        Assert.Equal(BinanceOrderBookStateKind.Ready, state.Kind);
        Assert.Equal(91, state.SnapshotLastUpdateId);
        Assert.Equal(9m, Assert.Single(state.Asks).Quantity);
        var bid = Assert.Single(state.Bids);
        return new Row(state.LastAppliedStableSequence, "book", state.LastUpdateId,
            state.LastEventTimeMilliseconds!.Value, state.LastReceiveTime!.Value.ToUnixTimeMilliseconds(),
            state.LastAvailabilityTime!.Value.ToUnixTimeMilliseconds(), bid.Price, bid.Quantity,
            state.Asks[0].Price, Hash(Encoding.UTF8.GetBytes(wire)));
    }

    [Fact]
    public async Task FourAcknowledgementsFiveFramesSevenRowsRoundTripThroughRealSink()
    {
        string[] frames = [Trades, Mark, Snapshot, Delta, Liquidations];
        string[] routes = ["trades", "mark-price", "books", "books", "liquidation-orders"];
        var parser = new Parser();
        IEnumerable<Gate.Step> Inbound()
        {
            yield return Gate.ParseFakeControl("""{"event":"subscribe","arg":{"channel":"trades","instId":"BTC-USDT-SWAP"}}""", 2);
            yield return Gate.ParseFakeControl("""{"event":"subscribe","arg":{"channel":"books","instId":"BTC-USDT-SWAP"}}""", 3);
            yield return Gate.ParseFakeControl("""{"event":"subscribe","arg":{"channel":"mark-price","instId":"BTC-USDT-SWAP"}}""", 4);
            yield return Gate.ParseFakeControl("""{"event":"subscribe","arg":{"channel":"liquidation-orders","instType":"SWAP"}}""", 5);
            for (int i = 0; i < frames.Length; i++)
            {
                yield return new Gate.Step(10 + i, Gate.Kind.Data, routes[i], Instrument);
                parser.Feed(frames[i], 10 + i);
            }
            yield return new Gate.Step(Gate.DeadlineMs, Gate.Kind.Close, MeasuredLosses: 0);
        }

        var token = TestContext.Current.CancellationToken;
        var receipt = Gate.RunFakeWithReceipt(() => true, () => true, Inbound(),
            new Gate.Preflight(true, 1, Gate.ReserveBytes + Gate.MinimumMarginBytes + Gate.SessionCapBytes, 0), token);
        Assert.Equal(Gate.Outcome.SmokeOnly, receipt.Outcome);
        Assert.Equal((1, 1), (receipt.ConnectAttempts, receipt.SubscribeAttempts));
        Assert.False(receipt.CoverageVerified);
        Assert.Equal((3, 2, 2), (parser.Market.Count, parser.States.Count, parser.Liquidated.Count));

        // No timestamp sort: the mark arrives later with an earlier exchange timestamp.
        Row[] rows = [.. parser.Market.Select(Project), ProjectBook(parser.States[0], Snapshot),
            ProjectBook(parser.States[1], Delta), .. parser.Liquidated.Select(Project)];
        string[] hashes = frames.Select(x => Hash(Encoding.UTF8.GetBytes(x))).ToArray();
        Row[] expected =
        [
            new(0, "sell", 71, Epoch, Epoch + 10, Epoch + 10, 50.123456789012m, 2.75m, null, hashes[0]),
            new(1, "buy", 72, Epoch, Epoch + 10, Epoch + 10, 50.2m, 1.125m, null, hashes[0]),
            new(2, "mark", null, Epoch - 2, Epoch + 11, Epoch + 11, 50.06m, null, null, hashes[1]),
            new(3, "book", 91, Epoch + 1, Epoch + 12, Epoch + 12, 50m, 7m, 51m, hashes[2]),
            new(4, "book", 92, Epoch + 2, Epoch + 13, Epoch + 13, 49m, 3m, 51m, hashes[3]),
            new(5, "liq-sell", null, Epoch + 3, Epoch + 14, Epoch + 14, 49.2m, 5m, null, hashes[4]),
            new(6, "liq-buy", null, Epoch + 3, Epoch + 14, Epoch + 14, 49.6m, 6m, null, hashes[4])
        ];
        Assert.Equal(expected, rows);
        var directory = Directory.CreateTempSubdirectory("tb01-bridge-");
        try
        {
            using var output = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            int exit = await SignalOkxMicrostructureCaptureCommand.RunCoreAsync(
                ["signal-only", "okx-microstructure-capture", "--symbol", Symbol, "--output", directory.FullName,
                    "--max-megabytes", "1", "--duration-seconds", "30"],
                output, TextWriter.Null, (emit, _) =>
                {
                    foreach (var row in rows)
                        emit(row);
                    return Task.CompletedTask;
                }, _ => long.MaxValue, token);
            Assert.Equal(0, exit);
            Verify(directory, output.ToString(), expected);
            Verify(directory, output.ToString(), expected);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void Verify(DirectoryInfo directory, string stdout, Row[] expected)
    {
        Assert.Equal(["capture-summary.json", "events.jsonl.gz"],
            directory.GetFileSystemInfos().Select(x => x.Name).Order(StringComparer.Ordinal).ToArray());
        string summary = File.ReadAllText(Path.Combine(directory.FullName, "capture-summary.json"));
        Assert.Equal(summary + Environment.NewLine, stdout);
        using var doc = JsonDocument.Parse(summary);
        var receipt = doc.RootElement;
        Assert.True(receipt.GetProperty("synthetic").GetBoolean());
        Assert.True(receipt.GetProperty("hasRecords").GetBoolean());
        Assert.False(receipt.GetProperty("coverageVerified").GetBoolean());
        Assert.Equal("synthetic", receipt.GetProperty("marketData").GetString());
        Assert.Equal("none", receipt.GetProperty("execution").GetString());
        Assert.Equal("completed", receipt.GetProperty("stopReason").GetString());
        Assert.Equal(Symbol, receipt.GetProperty("symbol").GetString());
        Assert.Equal(Instrument, receipt.GetProperty("instId").GetString());
        Assert.Equal(expected.Length, receipt.GetProperty("marketRecordsWritten").GetInt32());
        var counts = receipt.GetProperty("counts");
        string[] keys = ["absorptionCandidates", "bookEvents", "bookSnapshotsWritten", "laneCReadySamples",
            "laneCSamples", "liquidationEvents", "markEvents", "tradeEvents"];
        Assert.Equal(keys, counts.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.All(counts.EnumerateObject(), p => Assert.Equal(0, p.Value.GetInt64()));
        Assert.Equal("events.jsonl.gz", receipt.GetProperty("eventsFile").GetString());
        byte[] bytes = File.ReadAllBytes(Path.Combine(directory.FullName, "events.jsonl.gz"));
        Assert.Equal(Hash(bytes), receipt.GetProperty("eventsSha256").GetString());
        Assert.Equal(bytes.LongLength, receipt.GetProperty("compressedBytes").GetInt64());
        using var input = new MemoryStream(bytes);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        byte[] plain = new byte[16 * 1024];
        int length = gzip.ReadAtLeast(plain, plain.Length, throwOnEndOfStream: false);
        Assert.Equal(-1, gzip.ReadByte());
        Assert.Equal(length, receipt.GetProperty("uncompressedBytes").GetInt64());
        string[] lines = new UTF8Encoding(false, true).GetString(plain, 0, length).Split(Environment.NewLine, StringSplitOptions.None);
        Assert.Equal(expected.Length + 1, lines.Length);
        Assert.Empty(lines[^1]);
        for (int i = 0; i < expected.Length; i++)
        {
            using var line = JsonDocument.Parse(lines[i]);
            var r = line.RootElement;
            decimal? Optional(string key) => r.GetProperty(key).ValueKind == JsonValueKind.Null ? null : r.GetProperty(key).GetDecimal();
            Assert.Equal(10, r.EnumerateObject().Count());
            Assert.Equal(expected[i], new Row(r.GetProperty("sequence").GetInt64(), r.GetProperty("kind").GetString()!,
                r.GetProperty("sourceId").ValueKind == JsonValueKind.Null ? null : r.GetProperty("sourceId").GetInt64(),
                r.GetProperty("eventMs").GetInt64(), r.GetProperty("receivedMs").GetInt64(),
                r.GetProperty("availableMs").GetInt64(), r.GetProperty("price").GetDecimal(),
                Optional("contracts"), Optional("ask"), r.GetProperty("rawSha256").GetString()!));
        }
    }

    [Fact]
    public void BarIdentityDistinguishesBaseQuoteAndRevisionFromOpenBar()
    {
        static BinanceStreamEnvelope Read(string wire, long sequence) =>
            Assert.Single(OkxPublicWebSocketClient.ParseCandleMessage(wire, Symbol, Session, sequence, At(sequence)));
        var closed = Read(Candle, 1);
        var payload = Assert.IsType<BinanceKlineEvent>(closed.Payload);
        Assert.Equal((3.01m, 150.5m), (payload.Kline.Volume, payload.Kline.QuoteAssetVolume));
        Assert.Equal(Epoch - 1, payload.EventTimeMilliseconds);
        var admission = Assert.IsType<BinanceKlineIngestionResult>(closed.ToKlineIngestionResult());
        Assert.Equal(BinanceKlineIngestionStatus.Accepted, admission.Status);
        Assert.Equal(At(0), admission.EndExclusiveTime);
        Assert.NotNull(admission.AcceptedRevision);
        var duplicate = Read(Candle, 2).ToKlineIngestionResult(admission.AcceptedRevision)!;
        Assert.Equal(BinanceKlineIngestionStatus.Duplicate, duplicate.Status);
        Assert.Null(duplicate.CoreBar);
        var conflict = Read(Candle.Replace("3.01", "3.02", StringComparison.Ordinal), 3)
            .ToKlineIngestionResult(admission.AcceptedRevision)!;
        Assert.Equal(BinanceKlineIngestionStatus.RevisionConflict, conflict.Status);
        Assert.Equal(admission.RevisionHash, conflict.AcceptedRevision!.RevisionHash);
        Assert.Null(conflict.CoreBar);
        var open = Read(Candle.Replace("\"1\"]", "\"0\"]", StringComparison.Ordinal), 4).ToKlineIngestionResult()!;
        Assert.Equal("bar-not-closed", open.Diagnostic!.Code);
        Assert.Null(open.CoreBar);
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("backward")]
    [InlineData("incomplete")]
    public void UnusableBookCannotRecoverFromDeltaAlone(string reason)
    {
        var parser = new Parser();
        parser.Feed(Snapshot);
        parser.Feed(reason switch
        {
            "gap" => Delta.Replace(":91,", ":90,", StringComparison.Ordinal),
            "backward" => Delta.Replace(":92,", ":89,", StringComparison.Ordinal),
            "incomplete" => Snapshot.Replace("""["51","9","0","1"]""", "", StringComparison.Ordinal),
            _ => throw new ArgumentException(reason, nameof(reason))
        }, 11);
        Assert.True(parser.Book.NeedsResync);
        Assert.Equal(BinanceOrderBookStateKind.Recovering, parser.States[1].Kind);
        Assert.Empty(parser.States[1].Bids);
        Assert.Empty(parser.States[1].Asks);
        parser.Feed(Delta, 12);
        Assert.Equal(2, parser.States.Count);
        Assert.True(parser.Book.NeedsResync);
        parser.Feed(Snapshot, 13);
        parser.Feed(Delta, 14);
        Assert.False(parser.Book.NeedsResync);
        Assert.Equal(92, parser.States[3].LastUpdateId);
        Assert.Equal(49m, Assert.Single(parser.States[3].Bids).Price);
    }

    [Fact]
    public void WireBatchesAreNotEquivalentToSingleRowSyntheticValidator()
    {
        var single = new SignalOkxSyntheticFrames();
        Assert.Null(single.Observe(Trades, At(10).Value));
        Assert.Null(single.Observe(Liquidations, At(11).Value));
        Assert.Equal(1, single[SignalOkxSyntheticFrames.Lane.Trades].Unknown);
        Assert.Equal(1, single[SignalOkxSyntheticFrames.Lane.Liquidations].Unknown);
        var parser = new Parser();
        parser.Feed(Trades);
        parser.Feed(Liquidations, 11);
        Assert.Equal((2, 2), (parser.Market.Count, parser.Liquidated.Count));
    }

    [Fact]
    public void RepeatedTradeAndConflictingRevisionAreNotDeduplicatedByParser()
    {
        var parser = new Parser();
        parser.Feed(Trades);
        parser.Feed(Trades, 11);
        parser.Feed(Trades.Replace("2.75", "8.5", StringComparison.Ordinal), 12);
        Assert.Equal(6, parser.Market.Count);
        var revisions = parser.Market.Select(e => Assert.IsType<BinanceAggregateTradeEvent>(e.Payload))
            .Where(t => t.AggregateTradeId == 71).Select(t => t.Quantity);
        Assert.Equal([2.75m, 2.75m, 8.5m], revisions.ToArray());
        Assert.Equal(Enumerable.Range(0, 6).Select(n => (long)n), parser.Market.Select(e => e.StableSequence));
    }

    [Fact]
    public void FutureExchangeTimestampDoesNotReplaceReceiptOrAvailability()
    {
        var parser = new Parser();
        parser.Feed(Trades, -5000);
        Assert.Equal(2, parser.Market.Count);
        Assert.All(parser.Market, e =>
        {
            Assert.Equal(At(0), e.ExchangeTime);
            Assert.Equal(At(-5000), e.ReceiveTime);
            Assert.Equal(At(-5000), e.AvailabilityTime);
        });
    }

    [Fact]
    public void UnsupportedChannelsCannotBeCreditedAsCaptureRecords()
    {
        var parser = new Parser();
        parser.Feed(Candle);
        parser.Feed("""{"arg":{"channel":"open-interest","instId":"BTC-USDT-SWAP"},"data":[{"oi":"100","oiCcy":"1","ts":"1800000000000"}]}""");
        parser.Feed("""{"arg":{"channel":"funding-rate","instId":"BTC-USDT-SWAP"},"data":[{"fundingRate":"0.0001","fundingTime":"1800000000000"}]}""");
        parser.Feed("""{"arg":{"channel":"instruments","instType":"SWAP"},"data":[{"instId":"BTC-USDT-SWAP","ctVal":"0.01","ctValCcy":"BTC"}]}""");
        parser.Feed(Snapshot.Replace("books", "bbo-tbt", StringComparison.Ordinal));
        Assert.Empty(parser.Market);
        Assert.Empty(parser.States);
        Assert.Empty(parser.Liquidated);
    }

    [Fact]
    public void BooksFiveCanProvideTopQuoteButIsNotStandaloneBboAdmission()
    {
        var parser = new Parser();
        parser.Feed(Snapshot.Replace("books", "books5", StringComparison.Ordinal));
        var state = Assert.Single(parser.States);
        Assert.Equal(BinanceOrderBookStateKind.Ready, state.Kind);
        Assert.Equal((50m, 51m), (state.Bids[0].Price, state.Asks[0].Price));
        Assert.Equal(91, state.LastUpdateId);
        Assert.Equal(At(10), state.LastAvailabilityTime);
    }

    // Intended safety contracts. Include all of them in unfiltered reports.
    [Theory]
    [Trait("Category", "SafetyContract")]
    [InlineData("trades")]
    [InlineData("mark")]
    [InlineData("books")]
    [InlineData("candle")]
    public void ForeignInstrumentMustNotBeRelabelledAsRequestedMarket(string channel)
    {
        var parser = new Parser();
        string wire = channel switch
        {
            "trades" => Trades,
            "mark" => Mark,
            "books" => Snapshot,
            "candle" => Candle,
            _ => throw new ArgumentException(channel, nameof(channel))
        };
        wire = wire.Replace(Instrument, "ETH-USDT-SWAP", StringComparison.Ordinal);
        if (channel == "candle")
            Assert.Empty(OkxPublicWebSocketClient.ParseCandleMessage(wire, Symbol, Session, 0, At(10)));
        else
        {
            parser.Feed(wire);
            Assert.Empty(parser.Market);
            Assert.Empty(parser.States);
        }
    }

    [Fact]
    [Trait("Category", "SafetyContract")]
    public void InvalidSideMustNotBeReportedAsAggressiveBuy()
    {
        var parser = new Parser();
        parser.Feed(Trades.Replace("sell", "indeterminate", StringComparison.Ordinal));
        Assert.DoesNotContain(parser.Market, e => e.Payload is BinanceAggregateTradeEvent { AggregateTradeId: 71 });
    }

    [Theory]
    [Trait("Category", "SafetyContract")]
    [InlineData("missing-link")]
    [InlineData("changed-same-sequence")]
    [InlineData("missing-sequence")]
    public void AmbiguousBookUpdateMustNotBecomeReady(string mutation)
    {
        var parser = new Parser();
        parser.Feed(Snapshot);
        parser.Feed(mutation switch
        {
            "missing-link" => Delta.Replace("\"prevSeqId\":91,", "", StringComparison.Ordinal),
            "changed-same-sequence" => Delta.Replace(":92,", ":91,", StringComparison.Ordinal),
            "missing-sequence" => Delta.Replace("\"seqId\":92,", "", StringComparison.Ordinal),
            _ => throw new ArgumentException(mutation, nameof(mutation))
        }, 11);
        Assert.DoesNotContain(parser.States.Skip(1), s => s.Kind == BinanceOrderBookStateKind.Ready);
        Assert.True(parser.Book.NeedsResync);
    }

    private sealed class InMemoryResponse(string path, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(path, request.RequestUri!.AbsolutePath);
            Assert.Contains(Instrument, request.RequestUri.Query, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    [Trait("Category", "SafetyContract")]
    public async Task MissingBaseOiMustNotPassContractCountAsSameSeries()
    {
        const string wire = """{"code":"0","data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","oi":"300","oiCcy":"3","ts":"1800000000000"}]}""";
        using var both = new HttpClient(new InMemoryResponse("/api/v5/public/open-interest", wire));
        var known = await new OkxPublicRestClient(both).GetOpenInterestEventAsync(Symbol, TestContext.Current.CancellationToken);
        Assert.Equal(3m, known.OpenInterest);
        using var contracts = new HttpClient(new InMemoryResponse("/api/v5/public/open-interest",
            wire.Replace("\"oiCcy\":\"3\",", "", StringComparison.Ordinal)));
        OIUpdate? unqualified = null;
        var failure = await Record.ExceptionAsync(async () =>
        {
            unqualified = await new OkxPublicRestClient(contracts).GetOpenInterestEventAsync(Symbol, TestContext.Current.CancellationToken);
        });
        Assert.Null(unqualified);
        Assert.IsType<InvalidDataException>(failure);
    }

    [Fact]
    [Trait("Category", "SafetyContract")]
    public async Task UnobservedFundingCannotProduceMeasuredUpdate()
    {
        const string wire = """{"code":"0","data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","markPx":"50.06","ts":"1800000000000"}]}""";
        using var http = new HttpClient(new InMemoryResponse("/api/v5/public/mark-price", wire));
        FundingUpdate? unqualified = null;
        var failure = await Record.ExceptionAsync(async () =>
        {
            unqualified = await new OkxPublicRestClient(http).GetMarkFundingEventAsync(Symbol, TestContext.Current.CancellationToken);
        });
        Assert.Null(unqualified);
        Assert.IsType<InvalidDataException>(failure);
    }
}
