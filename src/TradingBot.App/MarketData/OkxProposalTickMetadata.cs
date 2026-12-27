using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Backtesting;

namespace TradingBot.App.MarketData;

/// <summary>Point-in-time observations from the public instruments envelopes, not interval evidence.</summary>
internal static class OkxProposalTickMetadata
{
    internal const string RestSource = ProposalTickEvidenceStore.Rest;
    internal const string WebSocketSource = ProposalTickEvidenceStore.Ws;
    internal const int MaxWebSocketBytes = 2 * 1024 * 1024;
    internal const int MaxWebSocketRows = 1024;
    internal const int MaxChanges = 16;

    private static readonly HashSet<string> Watched = new(ResearchUniverse.Catalog, StringComparer.Ordinal);
    private static readonly ReadOnlyCollection<Notice> NoNotices = Array.AsReadOnly(Array.Empty<Notice>());

    // A notice describes a claimed effective time, not when the observer learned of it;
    // a stale notice is retained diagnostically and cannot change an earlier decision.
    internal sealed record Notice(decimal NewTick, DateTimeOffset ClaimedEffectiveUtc);

    internal sealed record Point(string ExactId, string State, decimal? Tick, DateTimeOffset ReceivedUtc,
        string Source, string RawPayloadSha256, IReadOnlyList<Notice> TickNotices);

    internal static Point ParseRest(ReadOnlyMemory<byte> payload, string expectedExactId, DateTimeOffset receivedUtc)
        => ParseRest(payload, expectedExactId, receivedUtc, requireSingleFamily: false);

    internal static Point ParseSingleContractRest(ReadOnlyMemory<byte> payload, string expectedExactId, DateTimeOffset receivedUtc)
        => ParseRest(payload, expectedExactId, receivedUtc, requireSingleFamily: true);

    private static Point ParseRest(ReadOnlyMemory<byte> payload, string expectedExactId, DateTimeOffset receivedUtc,
        bool requireSingleFamily)
    {
        if (!Watched.Contains(expectedExactId)) throw new InvalidDataException("Unexpected requested instrument.");
        var points = Parse(payload, receivedUtc, RestSource, expectedExactId, requireSingleFamily);
        return points.Count == 1 ? points[0] : throw new InvalidDataException("Expected instrument is absent.");
    }

    internal static IReadOnlyList<Point> ParseWebSocketData(ReadOnlyMemory<byte> payload, DateTimeOffset receivedUtc) =>
        Parse(payload, receivedUtc, WebSocketSource, expectedExactId: null);

    // Persistence can retain the observation, but the store's independent interval verifier
    // is the only place a recorded observation window could become eligible for Prizrak.
    internal static bool RecordCurrentPoint(ProposalTickEvidenceStore store, Point observation) =>
        observation.State == "live" && observation.Tick is { } tick
        && store.RecordPoint(observation.ExactId, tick, observation.ReceivedUtc, observation.Source, observation.RawPayloadSha256);

    private static ReadOnlyCollection<Point> Parse(ReadOnlyMemory<byte> payload, DateTimeOffset receivedUtc,
        string source, string? expectedExactId, bool requireSingleFamily = false)
    {
        bool rest = expectedExactId is not null;
        int byteLimit = rest ? OkxInstrumentMetadataParser.MaxPayloadBytes : MaxWebSocketBytes;
        if (payload.Length == 0 || payload.Length > byteLimit || receivedUtc == default || receivedUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("Invalid instruments payload or receive clock.");

        try
        {
            // Copy once after checking the bound so the receipt always identifies the parsed bytes.
            byte[] snapshot = payload.ToArray();
            using var doc = JsonDocument.Parse(snapshot, new JsonDocumentOptions { MaxDepth = 8 });
            var root = Object(doc.RootElement);
            if (rest && RequiredString(root, "code") != "0")
                throw new InvalidDataException("Instruments REST result is not successful.");
            if (!rest)
            {
                if (root.TryGetProperty("event", out _) || root.TryGetProperty("code", out _))
                    throw new InvalidDataException("Expected instruments data, not a WebSocket control frame.");
                var arg = Object(Member(root, "arg"));
                if (RequiredString(arg, "channel") != "instruments" || RequiredString(arg, "instType") != "SWAP")
                    throw new InvalidDataException("Unexpected instruments subscription.");
            }

            var rows = Member(root, "data");
            int rowLimit = rest ? 256 : MaxWebSocketRows;
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0 || rows.GetArrayLength() > rowLimit
                || (requireSingleFamily && rows.GetArrayLength() != 1))
                throw new InvalidDataException("Invalid instruments row count.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<Point>();
            string? digest = null;
            foreach (var item in rows.EnumerateArray())
            {
                var row = Object(item);
                var exactId = RequiredString(row, "instId");
                if (rest ? exactId != expectedExactId : !Watched.Contains(exactId)) continue;
                if (!seen.Add(exactId)) throw new InvalidDataException("Duplicate watched instrument.");
                if (RequiredString(row, "instType") != "SWAP" || RequiredString(row, "ctType") != "linear"
                    || RequiredString(row, "settleCcy") != "USDT"
                    || (requireSingleFamily && RequiredString(row, "instFamily") != exactId[..^"-SWAP".Length])
                    || (row.TryGetProperty("quoteCcy", out var quote) &&
                        (quote.ValueKind != JsonValueKind.String || quote.GetString() is not ("" or "USDT"))))
                    throw new InvalidDataException("Watched instrument identity mismatch.");

                string state = RequiredString(row, "state");
                decimal? tick = state == "live" ? ParsePositiveTick(RequiredString(row, "tickSz")) : null;
                digest ??= Convert.ToHexString(SHA256.HashData(snapshot));
                result.Add(new(exactId, state, tick, receivedUtc, source, digest, ParseNotices(row)));
            }

            return result.AsReadOnly();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Malformed instruments payload.", ex);
        }
    }

    private static ReadOnlyCollection<Notice> ParseNotices(JsonElement row)
    {
        if (!row.TryGetProperty("upcChg", out var changes)) return NoNotices;
        if (changes.ValueKind != JsonValueKind.Array || changes.GetArrayLength() > MaxChanges)
            throw new InvalidDataException("Invalid pending instruments updates.");
        var seen = new HashSet<DateTimeOffset>();
        var notices = new List<Notice>();
        foreach (var entry in changes.EnumerateArray())
        {
            var change = Object(entry);
            if (RequiredString(change, "param") != "tickSz") continue;
            var tick = ParsePositiveTick(RequiredString(change, "newValue"));
            var timeText = RequiredString(change, "effTime");
            if (!long.TryParse(timeText, NumberStyles.None, CultureInfo.InvariantCulture, out long timeMs)
                || timeMs <= 0 || timeMs > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
                throw new InvalidDataException("Invalid tick announcement time.");
            var time = DateTimeOffset.FromUnixTimeMilliseconds(timeMs);
            if (!seen.Add(time)) throw new InvalidDataException("Ambiguous simultaneous tick announcements.");
            notices.Add(new(tick, time));
        }

        notices.Sort((a, b) => a.ClaimedEffectiveUtc.CompareTo(b.ClaimedEffectiveUtc));
        return notices.AsReadOnly();
    }

    private static JsonElement Object(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected instruments object.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
            if (!names.Add(field.Name)) throw new InvalidDataException("Duplicate instruments property.");
        return element;
    }

    private static JsonElement Member(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value : throw new InvalidDataException("Missing instruments field: " + name);

    private static string RequiredString(JsonElement element, string name)
    {
        var value = Member(element, name);
        return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text : throw new InvalidDataException("Invalid instruments field: " + name);
    }

    private static decimal ParsePositiveTick(string text)
    {
        if (text.Length > 29 || !char.IsAsciiDigit(text[0]) || !char.IsAsciiDigit(text[^1])
            || !text.All(c => char.IsAsciiDigit(c) || c == '.')
            || !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value)
            || value <= 0m) throw new InvalidDataException("Invalid instrument tick.");
        return value;
    }
}
