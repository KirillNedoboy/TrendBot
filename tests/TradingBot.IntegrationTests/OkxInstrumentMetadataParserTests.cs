using System.Security.Cryptography;
using System.Text;
using TradingBot.App.MarketData;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class OkxInstrumentMetadataParserTests
{
    // Synthetic wire-shaped fixture, not an assertion about an actual exchange contract.
    private const string Row = """
        {"instId":"BTC-USDT-SWAP","instType":"SWAP","ctType":"linear","settleCcy":"USDT","state":"live","ctValCcy":"BTC","tickSz":"0.01","lotSz":"1","minSz":"1","ctVal":"0.001","listTime":"1600000000000"}
        """;
    private static readonly DateTimeOffset Observed = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000);
    private static byte[] Wrap(string row) => Encoding.UTF8.GetBytes("{\"code\":\"0\",\"data\":[" + row + "]}");

    [Fact]
    public void RetainsOriginalHashAndDoesNotClaimSourceOrHistoricalEffectiveDate()
    {
        byte[] json = Wrap(Row);
        var result = OkxInstrumentMetadataParser.Parse(json, "BTC-USDT-SWAP", Observed);
        Assert.Equal("BTC-USDT-SWAP", result.Instrument);
        Assert.Equal(0.01m, result.TickSize);
        Assert.Equal(0.001m, result.ContractValue);
        Assert.Equal(Observed, result.ObservedUtc);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(json)), result.RawPayloadSha256);
        Assert.Null(result.RevisionEffectiveUtc);
        Assert.Equal("unverified", result.OriginAssessment);
    }

    [Theory]
    [InlineData("\"instType\":\"SWAP\"", "\"instType\":\"SPOT\"")]
    [InlineData("\"ctType\":\"linear\"", "\"ctType\":\"inverse\"")]
    [InlineData("\"settleCcy\":\"USDT\"", "\"settleCcy\":\"USD\"")]
    [InlineData("\"state\":\"live\"", "\"state\":\"suspend\"")]
    [InlineData("\"state\":\"live\"", "\"state\":\"live\",\"quoteCcy\":\"USD\"")]
    [InlineData("\"tickSz\":\"0.01\"", "\"tickSz\":\"0\"")]
    [InlineData("\"tickSz\":\"0.01\"", "\"tickSz\":\"1e-6\"")]
    [InlineData("\"ctValCcy\":\"BTC\"", "\"ctValCcy\":\"ETH\"")]
    [InlineData("\"minSz\":\"1\"", "\"minSz\":\"1.5\"")]
    [InlineData("\"listTime\":\"1600000000000\"", "\"listTime\":\"1900000000000\"")]
    public void RejectsInvalidOrUnfitMetadata(string source, string replacement)
    {
        Assert.Throws<InvalidDataException>(() => OkxInstrumentMetadataParser.Parse(
            Wrap(Row.Replace(source, replacement, StringComparison.Ordinal)), "BTC-USDT-SWAP", Observed));
    }

    [Fact]
    public void RejectsWrongInstrumentDuplicateAndNonUtcObservationClock()
    {
        Assert.Throws<InvalidDataException>(() => OkxInstrumentMetadataParser.Parse(Wrap(Row), "ETH-USDT-SWAP", Observed));
        Assert.Throws<InvalidDataException>(() => OkxInstrumentMetadataParser.Parse(Wrap(Row + "," + Row), "BTC-USDT-SWAP", Observed));
        Assert.Throws<InvalidDataException>(() => OkxInstrumentMetadataParser.Parse(Wrap(Row.Replace(
            "\"tickSz\":\"0.01\"", "\"tickSz\":\"0.01\",\"tickSz\":\"1\"", StringComparison.Ordinal)),
            "BTC-USDT-SWAP", Observed));
        Assert.Throws<InvalidDataException>(() => OkxInstrumentMetadataParser.Parse(Wrap(Row), "BTC-USDT-SWAP", Observed.ToOffset(TimeSpan.FromHours(3))));
    }

    [Fact]
    public void RejectsOversizedInputAndFailureEnvelope()
    {
        Assert.Throws<InvalidDataException>(() => OkxInstrumentMetadataParser.Parse(
            new byte[OkxInstrumentMetadataParser.MaxPayloadBytes + 1], "BTC-USDT-SWAP", Observed));
        Assert.Throws<InvalidDataException>(() => OkxInstrumentMetadataParser.Parse(
            Encoding.UTF8.GetBytes("{\"code\":\"1\",\"data\":[]}"), "BTC-USDT-SWAP", Observed));
    }
}
