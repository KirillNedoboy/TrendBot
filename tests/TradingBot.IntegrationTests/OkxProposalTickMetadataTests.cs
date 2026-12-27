using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.App.MarketData;
using TradingBot.Backtesting;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class OkxProposalTickMetadataTests
{
    private const string Btc = "BTC-USDT-SWAP";
    private const string Eth = "ETH-USDT-SWAP";
    private static readonly DateTimeOffset Receive = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);

    [Fact]
    public void RestPreservesPointAndDistinctCurrentFutureAndLateClaims()
    {
        var data = Rest(Row(Btc, changes: """
            [{"param":"tickSz","newValue":"0.001","effTime":"1700000001000"},
             {"param":"lotSz","newValue":"1","effTime":"1700000001000"},
             {"param":"tickSz","newValue":"0.0001","effTime":"1699999999000"}]
            """));
        var result = OkxProposalTickMetadata.ParseRest(data, Btc, Receive);
        Assert.Equal(Btc, result.ExactId);
        Assert.Equal(0.01m, result.Tick);
        Assert.Equal(Receive, result.ReceivedUtc);
        Assert.Equal(OkxProposalTickMetadata.RestSource, result.Source);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(data)), result.RawPayloadSha256);
        Assert.Collection(result.TickNotices,
            notice =>
            {
                Assert.Equal(0.0001m, notice.NewTick);
                Assert.Equal(Receive.AddSeconds(-1), notice.ClaimedEffectiveUtc);
            },
            notice =>
            {
                Assert.Equal(0.001m, notice.NewTick);
                Assert.Equal(Receive.AddSeconds(1), notice.ClaimedEffectiveUtc);
            });
    }

    [Fact]
    public void WebsocketBatchUsesCatalogWithExactIdsAndDoesNotRelabelOtherProducts()
    {
        var data = WebSocket(string.Join(',', ResearchUniverse.Catalog.Select(id => Row(id)))
            + "," + Row("ZZZ-USDT-SWAP") + "," + Row("BTC-USD-SWAP") + "," + Row("btc-usdt-swap") + "," + Row("BTC-USDT"));
        var points = OkxProposalTickMetadata.ParseWebSocketData(data, Receive);
        Assert.Equal(20, points.Count);
        Assert.Equal(ResearchUniverse.Catalog, points.Select(point => point.ExactId));
        var originalHash = Convert.ToHexString(SHA256.HashData(data));
        Assert.All(points, point =>
        {
            Assert.Equal(0.01m, point.Tick);
            Assert.Equal(Receive, point.ReceivedUtc);
            Assert.Equal(OkxProposalTickMetadata.WebSocketSource, point.Source);
            Assert.Equal(originalHash, point.RawPayloadSha256);
            Assert.Empty(point.TickNotices);
        });
    }

    [Fact]
    public void ForwardRestRequiresExactlyOneRowWithMatchingInstrumentFamily()
    {
        static string Family(string row, string value) => row.Insert(1, $"\"instFamily\":\"{value}\",");
        string matching = Family(Row(Btc), "BTC-USDT");
        Assert.Equal(0.01m, OkxProposalTickMetadata.ParseSingleContractRest(Rest(matching), Btc, Receive).Tick);
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseSingleContractRest(Rest(Row(Btc)), Btc, Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseSingleContractRest(
            Rest(Family(Row(Btc), "ETH-USDT")), Btc, Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseSingleContractRest(
            Rest(Row(Eth) + "," + matching), Btc, Receive));
    }

    [Fact]
    public void NonliveObservationReportsStateButNoUsableTick()
    {
        var eventBytes = WebSocket(Row(Btc, tick: "", state: "suspend") + "," + Row(Eth));
        Assert.Collection(OkxProposalTickMetadata.ParseWebSocketData(eventBytes, Receive),
            suspended =>
            {
                Assert.Equal("suspend", suspended.State);
                Assert.Null(suspended.Tick);
            },
            live => Assert.Equal(0.01m, live.Tick));
    }

    [Fact]
    public void RecordingObservationsDoesNotMakeAnAnnouncementCurrentOrCertifyAnInterval()
    {
        var directory = Directory.CreateTempSubdirectory("okx-proposal-tick-");
        try
        {
            var store = new ProposalTickEvidenceStore(directory.FullName);
            var start = OkxProposalTickMetadata.ParseRest(Rest(Row(Btc, changes: """
                [{"param":"tickSz","newValue":"0.001","effTime":"1700000001000"}]
                """)), Btc, Receive);
            var end = Assert.Single(OkxProposalTickMetadata.ParseWebSocketData(WebSocket(Row(Btc)), Receive.AddSeconds(2)));
            var suspended = Assert.Single(OkxProposalTickMetadata.ParseWebSocketData(
                WebSocket(Row(Btc, state: "suspend")), Receive.AddSeconds(3)));
            Assert.True(OkxProposalTickMetadata.RecordCurrentPoint(store, start));
            Assert.True(OkxProposalTickMetadata.RecordCurrentPoint(store, end));
            Assert.False(OkxProposalTickMetadata.RecordCurrentPoint(store, suspended));
            Assert.Null(store.Resolve(Btc, Receive, end.ReceivedUtc, end.ReceivedUtc));

            var artifact = Assert.Single(directory.GetFiles("*.json"));
            using var doc = JsonDocument.Parse(File.ReadAllBytes(artifact.FullName));
            Assert.Collection(doc.RootElement.GetProperty("Entries").EnumerateArray(),
                entry => AssertStoredPoint(start, entry),
                entry => AssertStoredPoint(end, entry));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void AssertStoredPoint(OkxProposalTickMetadata.Point expected, JsonElement stored)
    {
        Assert.Equal(0.01m, stored.GetProperty("Tick").GetDecimal());
        Assert.Equal(expected.ReceivedUtc, stored.GetProperty("KnownAt").GetDateTimeOffset());
        Assert.Equal(expected.Source, stored.GetProperty("Source").GetString());
        Assert.Equal(expected.RawPayloadSha256, stored.GetProperty("EvidenceSha256").GetString());
    }

    [Theory]
    [InlineData("", "tickSz")]
    [InlineData("0", "tickSz")]
    [InlineData("-1", "tickSz")]
    [InlineData("1e-8", "tickSz")]
    [InlineData("0.00000000000000000000000000001", "tickSz")]
    [InlineData("1.234", "ctType")]
    [InlineData("USDC", "settleCcy")]
    [InlineData("SPOT", "instType")]
    public void InvalidWatchedRowFailsWholeFrame(string replacement, string field)
    {
        var invalidBtc = Row(Btc).Replace(field switch
        {
            "tickSz" => "\"tickSz\":\"0.01\"",
            "ctType" => "\"ctType\":\"linear\"",
            "settleCcy" => "\"settleCcy\":\"USDT\"",
            _ => "\"instType\":\"SWAP\"",
        }, $"\"{field}\":\"{replacement}\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(
            WebSocket(Row(Eth) + "," + invalidBtc), Receive));
    }

    [Fact]
    public void RejectsWrongEnvelopeWrongRestTargetDuplicateAndMissingIdentity()
    {
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseRest(Rest(Row(Eth)), Btc, Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseRest(Rest(Row("BTCUSDT")), "BTCUSDT", Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(WebSocket(Row(Eth), "tickers"), Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(WebSocket(Row(Eth), type: "SPOT"), Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(WebSocket(Row(Eth) + "," + Row(Eth)), Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(WebSocket("{}"), Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(Utf8(
            """{"event":"subscribe","arg":{"channel":"instruments","instType":"SWAP"}}"""), Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(WebSocket(Row(Btc).Replace(
            "\"tickSz\":\"0.01\"", "\"tickSz\":\"0.01\",\"tickSz\":\"1\"", StringComparison.Ordinal)), Receive));
    }

    [Fact]
    public void RejectsMissingInvalidOrConflictingNoticeTime()
    {
        foreach (string changes in new[]
        {
            """[{"param":"tickSz","newValue":"0.1"}]""",
            """[{"param":"tickSz","newValue":"0.1","effTime":"253402300800000"}]""",
            """[{"param":"tickSz","newValue":"0.1","effTime":"1700000001000"},{"param":"tickSz","newValue":"1","effTime":"1700000001000"}]""",
            """[{"param":"tickSz","newValue":"1e-7","effTime":"1700000001000"}]""",
            "null",
        })
        {
            Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseRest(Rest(Row(Btc, changes: changes)), Btc, Receive));
        }
    }

    [Fact]
    public void EnforcesInputBoundsAndReceiveClock()
    {
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseRest(
            new byte[OkxInstrumentMetadataParser.MaxPayloadBytes + 1], Btc, Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(
            new byte[OkxProposalTickMetadata.MaxWebSocketBytes + 1], Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(
            WebSocket(string.Join(',', Enumerable.Repeat(Row("AAA-USDT-SWAP"), OkxProposalTickMetadata.MaxWebSocketRows + 1))), Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseRest(Rest(Row(Btc,
            changes: "[" + string.Join(',', Enumerable.Repeat("{}", OkxProposalTickMetadata.MaxChanges + 1)) + "]")), Btc, Receive));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(WebSocket(Row(Btc)), Receive.ToOffset(TimeSpan.FromHours(3))));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseRest(Rest(Row(Btc)), Btc, default));
        Assert.Throws<InvalidDataException>(() => OkxProposalTickMetadata.ParseWebSocketData(Utf8("{"), Receive));
    }

    // Wire-shaped synthetic fixtures. No current exchange parameters or real socket use.
    private static string Row(string id, string tick = "0.01", string state = "live", string changes = "[]") =>
        $$"""{"instId":"{{id}}","instType":"SWAP","ctType":"linear","settleCcy":"USDT","state":"{{state}}","tickSz":"{{tick}}","upcChg":{{changes}}}""";

    private static byte[] Rest(string rows) => Utf8($$"""{"code":"0","data":[{{rows}}]}""");

    private static byte[] WebSocket(string rows, string channel = "instruments", string type = "SWAP") =>
        Utf8($$"""{"arg":{"channel":"{{channel}}","instType":"{{type}}"},"data":[{{rows}}]}""");

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
}
