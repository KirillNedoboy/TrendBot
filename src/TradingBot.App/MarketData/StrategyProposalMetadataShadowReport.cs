using System.Text.Json;
using TradingBot.Backtesting;

namespace TradingBot.App.MarketData;

/// <summary>
/// Offline diagnostics only. The input clock and payload are caller assertions, not provenance.
/// This report never approves enrollment or maps an observation onto a historical revision.
/// A future trusted adapter must separately verify source, transport and observation time.
/// </summary>
internal static class StrategyProposalMetadataShadowReport
{
    internal sealed record Input(string Instrument, ReadOnlyMemory<byte> Payload, DateTimeOffset ObservedUtc);
    internal sealed record Row(string Instrument, string Status, string? PayloadSha256, bool CanAdmit);

    internal static IReadOnlyList<Row> Inspect(DateTimeOffset decisionUtc, IReadOnlyList<Input> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (decisionUtc == default || decisionUtc.Offset != TimeSpan.Zero || inputs.Count > ResearchUniverse.Catalog.Count)
            throw new ArgumentException("Invalid diagnostic request.");
        var byInstrument = new Dictionary<string, Input>(StringComparer.Ordinal);
        foreach (Input input in inputs)
        {
            if (input is null || !ResearchUniverse.Catalog.Contains(input.Instrument, StringComparer.Ordinal)
                || !byInstrument.TryAdd(input.Instrument, input))
                throw new InvalidDataException("Unknown or duplicate instrument.");
        }

        return ResearchUniverse.Catalog.Select(instrument => InspectOne(instrument, decisionUtc, byInstrument)).ToArray();
    }

    private static Row InspectOne(string instrument, DateTimeOffset decisionUtc, Dictionary<string, Input> inputs)
    {
        if (!inputs.TryGetValue(instrument, out Input? input))
            return new(instrument, "metadata-missing", null, false);
        if (input.ObservedUtc.Offset != TimeSpan.Zero || input.ObservedUtc == default)
            return new(instrument, "invalid-observation-clock", null, false);
        if (input.ObservedUtc > decisionUtc)
            return new(instrument, "observed-after-decision", null, false);
        try
        {
            var parsed = OkxInstrumentMetadataParser.Parse(input.Payload, instrument, input.ObservedUtc);
            return new(instrument, "parsed-origin-unverified", parsed.RawPayloadSha256, false);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return new(instrument, "invalid-metadata", null, false);
        }
    }
}
