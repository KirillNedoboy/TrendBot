using System.Security.Cryptography;
using System.Text;
using TradingBot.App.MarketData;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class OkxS1MetadataEvidenceTests
{
    // Wire-shaped synthetic fixtures exercising a fake independently trusted resolver.
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1700000000);
    private const string Json = """
        {"code":"0","data":[{"instId":"BTC-USDT-SWAP","instType":"SWAP","ctType":"linear","settleCcy":"USDT","state":"live","ctValCcy":"BTC","tickSz":"0.01","lotSz":"1","minSz":"1","ctVal":"0.01","listTime":"1600000000000"}]}
        """;
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes(Json);
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Payload));
    private static readonly OkxS1MetadataEvidence.Attestation Proof =
        new(OkxS1MetadataEvidence.Source, Digest, Now.AddSeconds(-2), Now.AddSeconds(-1), Now.AddDays(-1), false);

    [Fact]
    public void BindsVersionToRawBytesWithoutBackdatingObservation()
    {
        var result = Assert.IsType<OkxS1MetadataEvidence.Verified>(Verify(Payload, Proof));
        Assert.Equal(Digest, result.Metadata.Version);
        Assert.Equal(Proof.EffectiveUtc, result.Metadata.EffectiveUtc);
        Assert.Equal(Proof.AvailableUtc, result.AvailableUtc);
        Assert.Equal(Proof.ReceivedUtc, result.ReceivedUtc);
    }

    [Fact]
    public void RejectsMissingSyntheticStaleFutureOrTamperedEvidence()
    {
        Assert.Null(Verify(Payload, null));
        Assert.Null(Verify(Payload, Proof with { Synthetic = true }));
        Assert.Null(Verify(Payload, Proof with { ReceivedUtc = Now.AddMinutes(-2) }));
        Assert.Null(Verify(Payload, Proof with { AvailableUtc = Now.AddTicks(1) }));
        Assert.Null(Verify(Payload, Proof with { EffectiveUtc = Now }));
        Assert.Null(Verify(Payload, Proof with { SourceIdentity = "self-asserted" }));
        Assert.Null(Verify(Encoding.UTF8.GetBytes(Json + " "), Proof));
    }

    [Fact]
    public void RejectsWrongProductEvenWhenDigestMatchesAndNeverAcceptsWrongChannel()
    {
        byte[] spot = Encoding.UTF8.GetBytes(Json.Replace("SWAP\",\"ctType", "SPOT\",\"ctType", StringComparison.Ordinal));
        Assert.Null(Verify(spot, Proof with { PayloadSha256 = Convert.ToHexString(SHA256.HashData(spot)) }));
        Assert.Null(OkxS1MetadataEvidence.Verify(Payload, OkxS1MetadataEvidence.Instrument, "candle4H", Now,
            TimeSpan.FromMinutes(1), _ => Proof));
    }

    private static OkxS1MetadataEvidence.Verified? Verify(byte[] bytes, OkxS1MetadataEvidence.Attestation? proof) =>
        OkxS1MetadataEvidence.Verify(bytes, OkxS1MetadataEvidence.Instrument, OkxS1MetadataEvidence.Channel,
            Now, TimeSpan.FromMinutes(1), _ => proof);
}
