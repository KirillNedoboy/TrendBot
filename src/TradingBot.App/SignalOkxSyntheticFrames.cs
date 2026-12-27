using System.Globalization;
using System.Text.Json;

namespace TradingBot.App;

// Single-instrument synthetic trace only. No I/O or live admission.
// One data row (one detail for liquidations) per frame; batches fail closed.
// Valid = unique, structurally accepted frames including sampled-out frames.
// Lost counts externally measured drops only; gaps never imply a drop count.
internal sealed class SignalOkxSyntheticFrames
{
    private const string Instrument = "BTC-USDT-SWAP";
    internal enum Lane { Trades, Books, Mark, Liquidations, Ohlcv, OpenInterest, Funding, Metadata, Unknown }
    internal readonly record struct Observation(Lane Channel, DateTimeOffset ExchangeTime,
        DateTimeOffset Received, decimal? PriceUsdtPerBtc, decimal? SizeContracts, long? BookSequence)
    {
        public const string Source = "synthetic:okx:public:BTC-USDT-SWAP";
    }

    internal sealed class Counts
    {
        public int Raw { get; set; }
        public int Valid { get; set; }
        public int Lost { get; set; }
        public int Unknown { get; set; }
        public int Heartbeats { get; set; }
        public int Gaps { get; set; }
        public int SampledOut { get; set; }
        public int Duplicates { get; set; }
        public const bool CoverageVerified = false;
        public const string Coverage = "Unknown";
        internal HashSet<string> Seen { get; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<Lane, Counts> _lanes = Enum.GetValues<Lane>().ToDictionary(x => x, _ => new Counts());
    private readonly Dictionary<long, string> _trades = new();
    private long? _sequence;
    internal Counts this[Lane lane] => _lanes[lane];

    internal void Loss(Lane lane, int? count)
    {
        if (count is null or < 0)
            this[lane].Unknown++;
        else
            this[lane].Lost = checked(this[lane].Lost + count.Value);
        if (lane == Lane.Books && count != 0)
            _sequence = null;
    }

    private static bool Unique(JsonElement obj)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        return obj.ValueKind == JsonValueKind.Object && obj.EnumerateObject().All(p => keys.Add(p.Name));
    }

    private static string? Field(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Number(string? s, out decimal value) =>
        decimal.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);

    private static bool Levels(JsonElement row, string key, bool snapshot)
    {
        if (!row.TryGetProperty(key, out var levels) || levels.ValueKind != JsonValueKind.Array
            || (snapshot && levels.GetArrayLength() == 0))
            return false;
        foreach (var level in levels.EnumerateArray())
        {
            if (level.ValueKind != JsonValueKind.Array || level.GetArrayLength() != 4
                || level[0].ValueKind != JsonValueKind.String || level[1].ValueKind != JsonValueKind.String
                || !Number(level[0].GetString(), out var price) || price <= 0
                || !Number(level[1].GetString(), out var size) || size < 0 || (snapshot && size == 0))
                return false;
        }
        return true;
    }

    internal Observation? Observe(string json, DateTimeOffset received, bool sampleOut = false)
    {
        var lane = Lane.Unknown;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (Unique(root) && root.TryGetProperty("arg", out var arg) && Unique(arg))
            {
                lane = Field(arg, "channel") switch
                {
                    "trades" => Lane.Trades,
                    "books" => Lane.Books,
                    "mark-price" => Lane.Mark,
                    "liquidation-orders" => Lane.Liquidations,
                    "open-interest" => Lane.OpenInterest,
                    "funding-rate" => Lane.Funding,
                    "instruments" => Lane.Metadata,
                    string channel when channel.StartsWith("candle", StringComparison.Ordinal) => Lane.Ohlcv,
                    _ => Lane.Unknown
                };
                this[lane].Raw++;
                return Decode(root, arg, lane, received, sampleOut);
            }
        }
        catch (JsonException)
        {
            // No raw content echoed.
        }
        _sequence = null;
        this[Lane.Unknown].Raw++;
        this[Lane.Unknown].Unknown++;
        return null;
    }

    private Observation? Decode(JsonElement root, JsonElement arg, Lane lane, DateTimeOffset received, bool sampleOut)
    {
        var counts = this[lane];
        Observation? Reject()
        {
            counts.Unknown++;
            if (lane == Lane.Books)
                _sequence = null;
            return null;
        }

        if (lane is not (Lane.Trades or Lane.Mark or Lane.Books or Lane.Liquidations)
            || root.TryGetProperty("event", out _) || root.TryGetProperty("code", out _)
            || !root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array
            || rows.GetArrayLength() != 1 || !Unique(rows[0]))
            return Reject();
        var row = rows[0];
        if (lane == Lane.Liquidations)
        {
            if (Field(arg, "instType") != "SWAP" || arg.TryGetProperty("instId", out _)
                || Field(row, "instId") != Instrument || Field(row, "instType") != "SWAP"
                || !row.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Array
                || details.GetArrayLength() != 1 || !Unique(details[0]))
                return Reject();
            row = details[0];
        }
        else if (Field(arg, "instId") != Instrument || arg.TryGetProperty("instType", out _)
            || (row.TryGetProperty("instType", out _) && Field(row, "instType") != "SWAP")
            || (row.TryGetProperty("instId", out _) && Field(row, "instId") != Instrument))
            return Reject();

        var ts = Field(row, "ts");
        if (ts?.Length != 13 || !long.TryParse(ts, NumberStyles.None, CultureInfo.InvariantCulture, out var millis)
            || millis < 1_000_000_000_000)
            return Reject();

        decimal? price = null;
        decimal? size = null;
        long? sequence = null;
        // Only trade IDs are stable business identifiers here. Other duplicates
        // mean identical wire payloads, not proven exchange-event identity.
        var key = root.GetRawText();
        if (lane == Lane.Books)
        {
            var action = Field(root, "action");
            var snapshot = action == "snapshot";
            if (action is not ("snapshot" or "update")
                || !row.TryGetProperty("seqId", out var seq) || seq.ValueKind != JsonValueKind.Number
                || !seq.TryGetInt64(out var current) || current < 0
                || !row.TryGetProperty("prevSeqId", out var prev) || prev.ValueKind != JsonValueKind.Number
                || !prev.TryGetInt64(out var previous) || (snapshot && previous != -1)
                || !Levels(row, "bids", snapshot) || !Levels(row, "asks", snapshot))
                return Reject();
            if (counts.Seen.Contains(key))
            {
                counts.Duplicates++;
                return null;
            }
            if (!snapshot && previous == _sequence && current == previous
                && row.GetProperty("asks").GetArrayLength() == 0 && row.GetProperty("bids").GetArrayLength() == 0)
            {
                counts.Heartbeats++;
                return null;
            }
            if (!snapshot && (previous != _sequence || current <= previous))
            {
                counts.Gaps++;
                _sequence = null;
                return null;
            }
            _sequence = sequence = current;
        }
        else
        {
            var field = lane == Lane.Mark ? "markPx" : lane == Lane.Trades ? "px" : "bkPx";
            if (!Number(Field(row, field), out var px) || px <= 0)
                return Reject();
            price = px;
            if (lane != Lane.Mark)
            {
                if (!Number(Field(row, "sz"), out var sz) || sz <= 0 || Field(row, "side") is not ("buy" or "sell"))
                    return Reject();
                size = sz;
            }
            if (lane == Lane.Trades)
            {
                if (!long.TryParse(Field(row, "tradeId"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                    return Reject();
                if (!_trades.TryAdd(id, key) && _trades[id] != key)
                    return Reject();
                key = id.ToString(CultureInfo.InvariantCulture);
            }
        }
        if (!counts.Seen.Add(key))
        {
            counts.Duplicates++;
            return null;
        }
        counts.Valid++;
        if (sampleOut)
        {
            counts.SampledOut++;
            return null;
        }
        return new(lane, DateTimeOffset.FromUnixTimeMilliseconds(millis), received.ToUniversalTime(), price, size, sequence);
    }
}
