using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace TradingBot.App.MarketData;

/// <summary>Offline parser: a digest proves neither provenance nor historical validity.</summary>
internal static class OkxInstrumentMetadataParser
{
    internal const int MaxPayloadBytes = 65_536;

    internal sealed record Observation(
        string Instrument, string Product, string SettlementCurrency, string ContractValueCurrency,
        decimal TickSize, decimal LotSize, decimal MinimumQuantity, decimal ContractValue,
        DateTimeOffset ListingUtc, DateTimeOffset ObservedUtc, string RawPayloadSha256,
        DateTimeOffset? RevisionEffectiveUtc, string OriginAssessment);

    internal static Observation Parse(ReadOnlyMemory<byte> payload, string expectedInstrument, DateTimeOffset observedUtc)
    {
        if (payload.Length is 0 or > MaxPayloadBytes || observedUtc == default || observedUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("Invalid payload or observation clock.");
        if (string.IsNullOrWhiteSpace(expectedInstrument))
            throw new InvalidDataException("Expected instrument is required.");

        byte[] snapshot = payload.ToArray();
        using JsonDocument doc = JsonDocument.Parse(snapshot, new JsonDocumentOptions { MaxDepth = 8 });
        JsonElement root = doc.RootElement;
        EnsureObject(root);
        if (Required(root, "code") != "0" || !root.TryGetProperty("data", out var rows)
            || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is 0 or > 256)
            throw new InvalidDataException("Invalid metadata response.");

        JsonElement? found = null;
        foreach (var item in rows.EnumerateArray())
        {
            EnsureObject(item);
            if (Required(item, "instId") != expectedInstrument) continue;
            if (found is not null) throw new InvalidDataException("Duplicate instrument.");
            found = item;
        }
        if (found is not { } row) throw new InvalidDataException("Expected instrument is absent.");
        string[] parts = expectedInstrument.Split('-');
        if (parts.Length != 3 || parts[0].Length is < 1 or > 16
            || !parts[0].All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c))
            || parts[1] != "USDT" || parts[2] != "SWAP"
            || Required(row, "instType") != "SWAP" || Required(row, "ctType") != "linear"
            || Required(row, "settleCcy") != "USDT" || Required(row, "state") != "live")
            throw new InvalidDataException("Instrument identity or state mismatch.");

        if (row.TryGetProperty("quoteCcy", out var quote) &&
            (quote.ValueKind != JsonValueKind.String || (quote.GetString() is { Length: > 0 } quoted && quoted != "USDT")))
            throw new InvalidDataException("Quote currency conflicts with instrument.");
        string valueCurrency = Required(row, "ctValCcy");
        if (valueCurrency != parts[0] && valueCurrency != "USDT")
            throw new InvalidDataException("Unsupported contract value currency.");
        decimal tick = Positive(row, "tickSz");
        decimal lot = Positive(row, "lotSz");
        decimal minimum = Positive(row, "minSz");
        decimal contract = Positive(row, "ctVal");
        if (minimum % lot != 0) throw new InvalidDataException("Minimum quantity is not lot-aligned.");

        string listTime = Required(row, "listTime");
        if (!long.TryParse(listTime, NumberStyles.None, CultureInfo.InvariantCulture, out long listMs) || listMs <= 0)
            throw new InvalidDataException("Invalid listing time.");
        DateTimeOffset listed;
        try { listed = DateTimeOffset.FromUnixTimeMilliseconds(listMs); }
        catch (ArgumentOutOfRangeException ex) { throw new InvalidDataException("Invalid listing time.", ex); }
        if (listed > observedUtc) throw new InvalidDataException("Listing is after observation.");

        return new(expectedInstrument, "SWAP", "USDT", valueCurrency, tick, lot, minimum, contract,
            listed, observedUtc, Convert.ToHexString(SHA256.HashData(snapshot)), null, "unverified");
    }

    private static void EnsureObject(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected object.");
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
            if (!names.Add(field.Name)) throw new InvalidDataException("Duplicate JSON property.");
    }

    private static string Required(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(value.GetString())) throw new InvalidDataException("Missing metadata field: " + name);
        return value.GetString()!;
    }

    private static decimal Positive(JsonElement item, string name)
    {
        string text = Required(item, name);
        if (text.Length > 29 || text.Count(c => c == '.') > 1 ||
            !text.All(c => char.IsAsciiDigit(c) || c == '.') ||
            !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal number)
            || number <= 0m) throw new InvalidDataException("Invalid decimal: " + name);
        return number;
    }
}
