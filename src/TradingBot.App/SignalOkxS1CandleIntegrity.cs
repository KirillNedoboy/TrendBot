using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TradingBot.App;

internal sealed record SignalOkxS1InstrumentMetadata(
    string InstId, string Product, string QuoteCurrency, string SettlementCurrency,
    decimal TickSize, decimal LotSize, decimal MinimumQuantity, decimal ContractValue,
    string ContractValueCurrency, DateTimeOffset EffectiveUtc, string SourceIdentity, string Version, bool Synthetic);

internal sealed record SignalOkxS1Candle(
    string Venue, string Product, string InstId, string Channel, string Timeframe, string SessionId,
    DateTimeOffset OpenUtc, DateTimeOffset InclusiveCloseUtc, DateTimeOffset ExclusiveCloseUtc,
    DateTimeOffset? ExchangePublicationUtc, DateTimeOffset ReceiveUtc, DateTimeOffset AvailabilityUtc,
    decimal Open, decimal High, decimal Low, decimal Close, decimal? ContractVolume, decimal BaseVolume,
    decimal QuoteVolume, long? SourceSequence, long StableSequence, string RevisionSha256,
    string RawFrameSha256, string MetadataSha256, string MetadataVersion, bool Synthetic);

internal sealed record SignalOkxS1CandleBatch(IReadOnlyList<SignalOkxS1Candle> Rows, string? Reason);

/// <summary>Isolated closed-candle projection; no Binance compatibility identity or trading dependencies.</summary>
internal sealed class SignalOkxS1CandleIntegrity
{
    internal const string Venue = "OKX";
    internal const string Product = "SWAP";
    internal const int MaximumFrameBytes = 1_048_576;
    private const int MaximumRows = 128;
    private readonly SignalOkxS1InstrumentMetadata _metadata;
    private readonly string _channel;
    private readonly string _interval;
    private readonly long _intervalMs;
    private readonly string _sessionId;
    private readonly string _metadataSha256;
    private SignalOkxS1Candle? _last;

    internal SignalOkxS1CandleIntegrity(SignalOkxS1InstrumentMetadata metadata, string channel, string sessionId = "s1")
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (!IsValidMetadata(metadata))
        {
            throw new ArgumentException("Invalid S1 instrument metadata.", nameof(metadata));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _metadata = metadata;
        _channel = channel;
        _interval = OkxPublicRestClient.FromOkxChannel(channel)
            ?? throw new ArgumentException("Unsupported candle channel.", nameof(channel));
        _intervalMs = OkxPublicRestClient.IntervalMilliseconds(_interval);
        _sessionId = sessionId;
        _metadataSha256 = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(metadata)));
    }

    internal static bool IsSupportedChannel(string channel) => OkxPublicRestClient.FromOkxChannel(channel) is not null;

    internal static bool IsValidMetadata(SignalOkxS1InstrumentMetadata metadata)
    {
        if (metadata is null || metadata.Product != Product || metadata.QuoteCurrency != "USDT" ||
            metadata.SettlementCurrency != "USDT" || metadata.EffectiveUtc == default ||
            metadata.EffectiveUtc.Offset != TimeSpan.Zero || !IsIdentifier(metadata.SourceIdentity, 128) ||
            !IsIdentifier(metadata.Version, 64) || metadata.TickSize <= 0m || metadata.LotSize <= 0m ||
            metadata.MinimumQuantity <= 0m || metadata.MinimumQuantity % metadata.LotSize != 0m ||
            metadata.ContractValue <= 0m || metadata.InstId is null || metadata.InstId.Length > 32)
        {
            return false;
        }

        string[] parts = metadata.InstId.Split('-');
        return parts.Length == 3 && parts[1] == metadata.QuoteCurrency && parts[2] == metadata.Product &&
            parts[0].Length is > 0 and <= 16 &&
            parts[0].All(static c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c)) &&
            (metadata.ContractValueCurrency == parts[0] || metadata.ContractValueCurrency == parts[1]);
    }

    internal SignalOkxS1CandleBatch Process(string json, DateTimeOffset receivedUtc, DateTimeOffset availableUtc,
        int maxRows = MaximumRows, int maxDepth = 12, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(json);
        cancellationToken.ThrowIfCancellationRequested();
        if (maxRows is < 0 or > MaximumRows || maxDepth is < 1 or > 12)
        {
            return Reject("invalid-parser-limits");
        }
        if (Encoding.UTF8.GetByteCount(json) > MaximumFrameBytes)
        {
            return Reject("frame-too-large");
        }

        if (receivedUtc.Offset != TimeSpan.Zero || availableUtc.Offset != TimeSpan.Zero || availableUtc < receivedUtc)
        {
            return Reject("invalid-clock");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = maxDepth });
            JsonElement root = document.RootElement;
            if (!UniqueObject(root) || !root.TryGetProperty("arg", out JsonElement arg) || !UniqueObject(arg) ||
                !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array ||
                data.GetArrayLength() is < 1 or > MaximumRows)
            {
                return Reject("invalid-frame");
            }

            if (!TryString(arg, "instId", out string inst) || inst != _metadata.InstId)
            {
                return Reject("invalid-instrument");
            }

            if ((arg.TryGetProperty("instType", out JsonElement type) &&
                (type.ValueKind != JsonValueKind.String || type.GetString() != Product)) ||
                (arg.TryGetProperty("venue", out JsonElement venue) &&
                (venue.ValueKind != JsonValueKind.String || venue.GetString() != Venue)))
            {
                return Reject("invalid-source-identity");
            }

            if (!TryString(arg, "channel", out string channel) || channel != _channel)
            {
                return Reject("unexpected-channel");
            }

            long? sourceSequence = null;
            if (root.TryGetProperty("seqId", out JsonElement sourceSequenceElement))
            {
                if (!TryLong(sourceSequenceElement, out long parsedSequence) || parsedSequence < 0)
                {
                    return Reject("invalid-source-sequence");
                }

                sourceSequence = parsedSequence;
            }

            if (data.GetArrayLength() > maxRows)
            {
                return Reject("record-budget-exhausted");
            }

            string? frameSha256 = null;
            bool sawForming = false;
            bool sawClosed = false;
            List<SignalOkxS1Candle> rows = new(data.GetArrayLength());
            SignalOkxS1Candle? cursor = _last;
            foreach (JsonElement row in data.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 9 ||
                    !TryLong(row[0], out long openMs) || openMs < 0 || openMs % _intervalMs != 0 ||
                    !TryExactDecimal(row[1], out decimal open) || !TryExactDecimal(row[2], out decimal high) ||
                    !TryExactDecimal(row[3], out decimal low) || !TryExactDecimal(row[4], out decimal close) ||
                    !TryExactDecimal(row[6], out decimal baseVolume) || !TryExactDecimal(row[7], out decimal quoteVolume))
                {
                    return Reject("malformed-candle");
                }

                if (row[8].ValueKind != JsonValueKind.String || row[8].GetString() is not ("0" or "1"))
                {
                    return Reject("invalid-confirmation");
                }

                bool isClosed = row[8].ValueEquals("1"u8);

                decimal? contractVolume = null;
                if (row[5].ValueKind != JsonValueKind.Null)
                {
                    if (!TryExactDecimal(row[5], out decimal parsedContractVolume))
                    {
                        return Reject("malformed-candle");
                    }

                    contractVolume = parsedContractVolume;
                }

                if (baseVolume < 0m || quoteVolume < 0m || contractVolume < 0m)
                {
                    return Reject("negative-volume");
                }

                if (low <= 0m || open < low || close < low || open > high || close > high)
                {
                    return Reject("invalid-ohlc");
                }

                if (open % _metadata.TickSize != 0m || high % _metadata.TickSize != 0m ||
                    low % _metadata.TickSize != 0m || close % _metadata.TickSize != 0m ||
                    (contractVolume.HasValue && contractVolume.Value % _metadata.LotSize != 0m))
                {
                    return Reject("metadata-grid-mismatch");
                }

                DateTimeOffset openUtc = DateTimeOffset.FromUnixTimeMilliseconds(openMs);
                DateTimeOffset exclusiveCloseUtc = DateTimeOffset.FromUnixTimeMilliseconds(checked(openMs + _intervalMs));
                if (isClosed && exclusiveCloseUtc > receivedUtc)
                {
                    return Reject("close-after-receive");
                }

                if (_metadata.EffectiveUtc > openUtc)
                {
                    return Reject("metadata-not-effective");
                }

                if (!isClosed)
                {
                    if (openUtc > receivedUtc)
                    {
                        return Reject("open-after-receive");
                    }

                    sawForming = true;
                    continue;
                }

                sawClosed = true;
                frameSha256 ??= HashText(json);

                // Canonical normalized values distinguish revisions without treating decimal formatting as a revision.
                string revision = HashText(string.Join('|', Venue, Product, inst, channel,
                    openMs.ToString(CultureInfo.InvariantCulture), Canonical(open), Canonical(high), Canonical(low),
                    Canonical(close), contractVolume is null ? "unknown" : Canonical(contractVolume.Value),
                    Canonical(baseVolume), Canonical(quoteVolume)));
                if (cursor is not null && openUtc <= cursor.OpenUtc)
                {
                    return Reject(openUtc < cursor.OpenUtc ? "out-of-order-candle" :
                        cursor.RevisionSha256 == revision ? "duplicate-candle" : "conflicting-revision");
                }

                if (cursor is not null && openUtc != cursor.ExclusiveCloseUtc)
                {
                    return Reject("candle-gap");
                }

                cursor = new SignalOkxS1Candle(Venue, Product, inst, channel, _interval, _sessionId, openUtc,
                    exclusiveCloseUtc.AddMilliseconds(-1), exclusiveCloseUtc, null, receivedUtc, availableUtc,
                    open, high, low, close, contractVolume, baseVolume, quoteVolume, sourceSequence,
                    checked((cursor?.StableSequence ?? -1L) + 1), revision, frameSha256, _metadataSha256,
                    _metadata.Version, _metadata.Synthetic);
                rows.Add(cursor);
            }

            if (sawForming)
            {
                return Reject(sawClosed ? "mixed-candle-confirmation" : "non-closed-candle");
            }

            cancellationToken.ThrowIfCancellationRequested();
            _last = cursor; // A rejected multi-row batch never poisons the state of the next frame.
            return new SignalOkxS1CandleBatch(rows, null);
        }
        catch (JsonException)
        {
            return Reject("malformed-json");
        }
        catch (ArgumentOutOfRangeException)
        {
            return Reject("invalid-timestamp");
        }
        catch (OverflowException)
        {
            return Reject("numeric-overflow");
        }
    }

    private static SignalOkxS1CandleBatch Reject(string reason) => new([], reason);

    private static bool IsIdentifier(string value, int maximum) => !string.IsNullOrEmpty(value) &&
        value.Length <= maximum && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/');

    private static bool UniqueObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        HashSet<string> names = new(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => names.Add(p.Name));
    }

    private static bool TryString(JsonElement element, string field, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(field, out JsonElement property) || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString()!;
        return true;
    }

    private static bool TryLong(JsonElement element, out long number)
    {
        if (element.ValueKind == JsonValueKind.Number)
        {
            return element.TryGetInt64(out number);
        }

        number = 0;
        return element.ValueKind == JsonValueKind.String &&
            long.TryParse(element.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Canonical(decimal value) => value.ToString("0.############################",
        CultureInfo.InvariantCulture);

    private static bool TryExactDecimal(JsonElement element, out decimal number)
    {
        string? text = element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            _ => null
        };
        number = 0;
        if (text is null || text.Length is < 1 or > 64 || !decimal.TryParse(text,
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number))
        {
            return false;
        }

        // decimal.TryParse can round input. Compare exact normalized text before declaring the value measured.
        bool negative = text[0] == '-';
        ReadOnlySpan<char> digits = text.AsSpan(text[0] is '-' or '+' ? 1 : 0);
        int point = digits.IndexOf('.');
        ReadOnlySpan<char> whole = (point < 0 ? digits : digits[..point]).TrimStart('0');
        ReadOnlySpan<char> fraction = (point < 0 ? ReadOnlySpan<char>.Empty : digits[(point + 1)..]).TrimEnd('0');
        string integer = whole.IsEmpty ? "0" : whole.ToString();
        string normalized = fraction.IsEmpty ? integer : integer + "." + fraction.ToString();
        if (negative && normalized != "0")
        {
            normalized = "-" + normalized;
        }

        return normalized == Canonical(number);
    }
}

