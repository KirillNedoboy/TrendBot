using System.Text.Json;
namespace TradingBot.App.MarketData;

/// <summary>Offline trust boundary for S1; callers must supply independently established provenance, not a manifest from the payload.</summary>
internal static class OkxS1MetadataEvidence
{
    internal const string Instrument = "BTC-USDT-SWAP";
    internal const string Channel = "candle1H";
    internal const string Source = "okx-public-instruments";
    internal sealed record Attestation(string SourceIdentity, string PayloadSha256, DateTimeOffset ReceivedUtc,
        DateTimeOffset AvailableUtc, DateTimeOffset EffectiveUtc, bool Synthetic);
    internal sealed record Verified(SignalOkxS1InstrumentMetadata Metadata, DateTimeOffset ReceivedUtc,
        DateTimeOffset AvailableUtc, string PayloadSha256);

    // A public instruments response by itself neither authenticates the local capture nor supplies the
    // effective time of the current tick/lot revision. Both must come through a separately trusted path.
    internal static Verified? Verify(ReadOnlyMemory<byte> payload, string instrument, string channel,
        DateTimeOffset decisionUtc, TimeSpan maximumAge, Func<string, Attestation?> independentEvidence)
    {
        ArgumentNullException.ThrowIfNull(independentEvidence);
        if (instrument != Instrument || channel != Channel || !ValidUtc(decisionUtc) || maximumAge <= TimeSpan.Zero
            || payload.Length is 0 or > OkxInstrumentMetadataParser.MaxPayloadBytes)
            return null;

        byte[] bytes = payload.ToArray();
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        Attestation? proof = independentEvidence(digest);
        if (proof is null || proof.Synthetic || proof.SourceIdentity != Source || proof.PayloadSha256 != digest
            || !ValidUtc(proof.ReceivedUtc) || !ValidUtc(proof.AvailableUtc) || !ValidUtc(proof.EffectiveUtc)
            || proof.EffectiveUtc > proof.ReceivedUtc || proof.ReceivedUtc > proof.AvailableUtc
            || proof.AvailableUtc > decisionUtc || decisionUtc - proof.ReceivedUtc > maximumAge)
            return null;

        try
        {
            var parsed = OkxInstrumentMetadataParser.Parse(bytes, instrument, proof.ReceivedUtc);
            if (proof.EffectiveUtc < parsed.ListingUtc)
                return null;
            var metadata = new SignalOkxS1InstrumentMetadata(instrument, parsed.Product, "USDT", parsed.SettlementCurrency,
                parsed.TickSize, parsed.LotSize, parsed.MinimumQuantity, parsed.ContractValue,
                parsed.ContractValueCurrency, proof.EffectiveUtc, Source, digest, Synthetic: false);
            return SignalOkxS1CandleIntegrity.IsValidMetadata(metadata)
                ? new(metadata, proof.ReceivedUtc, proof.AvailableUtc, digest)
                : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return null;
        }
    }
    private static bool ValidUtc(DateTimeOffset time) => time != default && time.Offset == TimeSpan.Zero;
}
