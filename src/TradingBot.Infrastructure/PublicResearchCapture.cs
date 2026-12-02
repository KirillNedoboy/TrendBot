using System.IO.Compression;
using System.Text;
using System.Globalization;
using System.Text.Json;
using TradingBot.Core;

namespace TradingBot.Infrastructure;

public enum PublicTimestampPrecision
{
    UnixMilliseconds
}

public enum PublicQuantityUnit
{
    Unspecified,
    BaseAsset,
    QuoteAsset
}

public enum PublicTradeAggressorSide
{
    Buy,
    Sell
}

public enum PublicCaptureDiagnosticCode
{
    Duplicate,
    Conflict,
    InputOutOfOrder,
    AggregateIdDiscontinuity
}

public sealed record PublicCaptureDiagnostic(
    PublicCaptureDiagnosticCode Code,
    long? AggregateTradeId,
    long? PreviousAggregateTradeId,
    string Details);

/// <summary>
/// Pure input contract for Binance REST aggregate trades or market-stream aggTrade
/// messages. Event/exchange timestamps and local receive time stay separate.
/// </summary>
public sealed record BinanceAggregateTradeObservation(
    string Symbol,
    long AggregateTradeId,
    decimal Price,
    decimal Quantity,
    long FirstTradeId,
    long LastTradeId,
    long TradeTimeMilliseconds,
    bool IsBuyerMaker,
    long? EventTimeMilliseconds,
    long? ExchangeTimeMilliseconds,
    DateTimeOffset? ReceivedAtUtc,
    long? StableSequence,
    string SourceVersion);

public sealed record BinanceNormalizedAggregateTrade(
    string Symbol,
    long AggregateTradeId,
    decimal Price,
    decimal Quantity,
    long FirstTradeId,
    long LastTradeId,
    long TradeTimeMilliseconds,
    bool IsBuyerMaker,
    PublicTradeAggressorSide AggressorSide,
    PublicQuantityUnit QuantityUnit,
    PublicTimestampPrecision TimestampPrecision,
    long? EventTimeMilliseconds,
    long? ExchangeTimeMilliseconds,
    DateTimeOffset? ReceivedAtUtc,
    long? StableSequence,
    string SourceVersion);

public sealed record BinanceAggregateTradeNormalizationResult(
    ImmutableValueList<BinanceNormalizedAggregateTrade> Trades,
    ImmutableValueList<PublicCaptureDiagnostic> Diagnostics);

/// <summary>
/// Pure, transport-free public market-data parsing and normalization. It does not
/// read credentials, add headers, open sockets, or infer quantity units.
/// </summary>
public static class PublicResearchCapture
{
    public const string BinanceArchiveAggregateTradesSourceVersion =
        "binance-usdm-daily-aggtrades-v1";
    public const string BinanceWebSocketAggregateTradesSourceVersion =
        "binance-usdm-websocket-aggtrade-v1";
    public const string BinanceKlineDirectionalVolumeSourceVersion =
        "binance-usdm-kline-directional-volume-v1";
    public const string BybitAllLiquidationSourceVersion =
        "bybit-v5-all-liquidation-v1";
    public const string UnknownAggregateQuantityUnit =
        "unspecified-by-binance-aggregate-trade-contract";
    public const string HistoricalAvailabilityUnknown =
        "unknown-original-publication-time; no historical latency inferred";
    public const string BybitAllLiquidationCoverage =
        "full-push-batch-per-bybit-allLiquidation-stream";
    public const string BinanceForceOrderCoverage =
        "sampled-forceOrder-events; not full liquidation history";

    public static BinanceAggregateTradeNormalizationResult NormalizeBinanceAggregateTrades(
        IEnumerable<BinanceAggregateTradeObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        List<BinanceAggregateTradeObservation> input = observations.ToList();
        Dictionary<long, BinanceAggregateTradeObservation> unique = [];
        List<PublicCaptureDiagnostic> diagnostics = [];
        string? symbol = null;
        long? previousId = null;
        long? previousTimestamp = null;

        for (int index = 0; index < input.Count; index++)
        {
            BinanceAggregateTradeObservation observation = input[index];
            ValidateObservation(observation);
            symbol ??= observation.Symbol;
            if (!StringComparer.Ordinal.Equals(symbol, observation.Symbol))
            {
                throw new InvalidDataException("Aggregate-trade input contains multiple symbols.");
            }

            if (previousId is long priorId && observation.AggregateTradeId < priorId
                || previousTimestamp is long priorTime
                    && observation.TradeTimeMilliseconds < priorTime)
            {
                diagnostics.Add(new PublicCaptureDiagnostic(
                    PublicCaptureDiagnosticCode.InputOutOfOrder, observation.AggregateTradeId,
                    previousId, "input order is not monotonic; normalized order is aggregate ID"));
            }

            if (unique.TryGetValue(observation.AggregateTradeId, out BinanceAggregateTradeObservation? prior))
            {
                if (SameMarketPayload(prior, observation))
                {
                    diagnostics.Add(new PublicCaptureDiagnostic(
                        PublicCaptureDiagnosticCode.Duplicate, observation.AggregateTradeId,
                        null, "identical aggregate-trade payload repeated"));
                }
                else
                {
                    diagnostics.Add(new PublicCaptureDiagnostic(
                        PublicCaptureDiagnosticCode.Conflict, observation.AggregateTradeId,
                        null, "one aggregate-trade identity has conflicting market payloads"));
                }
            }
            else
            {
                unique.Add(observation.AggregateTradeId, observation);
            }

            previousId = observation.AggregateTradeId;
            previousTimestamp = observation.TradeTimeMilliseconds;
        }

        List<BinanceNormalizedAggregateTrade> normalized = unique.Values
            .OrderBy(static value => value.AggregateTradeId)
            .Select(ToNormalized)
            .ToList();

        for (int index = 1; index < normalized.Count; index++)
        {
            BinanceNormalizedAggregateTrade previous = normalized[index - 1];
            BinanceNormalizedAggregateTrade current = normalized[index];
            if (current.AggregateTradeId > previous.AggregateTradeId + 1)
            {
                diagnostics.Add(new PublicCaptureDiagnostic(
                    PublicCaptureDiagnosticCode.AggregateIdDiscontinuity,
                    current.AggregateTradeId, previous.AggregateTradeId,
                    "aggregate IDs are discontinuous; this is not evidence of missing trades"));
            }
        }

        diagnostics.Sort(static (left, right) =>
        {
            int code = left.Code.CompareTo(right.Code);
            if (code != 0) return code;
            int id = Nullable.Compare(left.AggregateTradeId, right.AggregateTradeId);
            if (id != 0) return id;
            int previous = Nullable.Compare(left.PreviousAggregateTradeId,
                right.PreviousAggregateTradeId);
            return previous != 0 ? previous : StringComparer.Ordinal.Compare(left.Details, right.Details);
        });

        return new BinanceAggregateTradeNormalizationResult(new(normalized), new(diagnostics));
    }

    public static BinanceAggregateTradeObservation ParseBinanceAggregateTradeJson(
        string json, DateTimeOffset receivedAtUtc, long stableSequence)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.TryGetProperty("data", out JsonElement data)) root = data;
        RequireString(root, "e", "aggTrade");
        string symbol = ReadString(root, "s");
        BinanceAggregateTradeObservation observation = new(symbol, ReadInt64(root, "a"),
            ReadDecimal(root, "p"), ReadDecimal(root, "q"), ReadInt64(root, "f"),
            ReadInt64(root, "l"), ReadInt64(root, "T"), ReadBoolean(root, "m"),
            ReadInt64(root, "E"), ReadInt64(root, "T"), receivedAtUtc, stableSequence,
            BinanceWebSocketAggregateTradesSourceVersion);
        ValidateObservation(observation);
        return observation;
    }

    public static BybitAllLiquidationBatch ParseBybitAllLiquidationJson(
        string json, DateTimeOffset receivedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        receivedAtUtc = receivedAtUtc.ToUniversalTime();
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        string topic = ReadString(root, "topic");
        if (!topic.StartsWith("allLiquidation.", StringComparison.Ordinal)
            || topic.Length <= "allLiquidation.".Length)
        {
            throw new InvalidDataException("The Bybit message is not an allLiquidation topic.");
        }

        RequireString(root, "type", "snapshot");
        long messageTime = ReadNonNegativeInt64(root, "ts");
        JsonElement rows = Required(root, "data");
        if (rows.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The Bybit allLiquidation data field must be an array.");
        }

        string topicSymbol = topic["allLiquidation.".Length..];
        List<BybitLiquidationObservation> normalized = [];
        foreach (JsonElement row in rows.EnumerateArray())
        {
            string symbol = ReadString(row, "s");
            if (!StringComparer.Ordinal.Equals(symbol, topicSymbol))
            {
                throw new InvalidDataException("The Bybit liquidation symbol conflicts with its topic.");
            }

            string positionSide = ReadString(row, "S");
            BybitLiquidatedPositionSide liquidatedSide = positionSide switch
            {
                "Buy" => BybitLiquidatedPositionSide.LongPosition,
                "Sell" => BybitLiquidatedPositionSide.ShortPosition,
                _ => throw new InvalidDataException("The Bybit liquidation side is unsupported.")
            };
            normalized.Add(new BybitLiquidationObservation(symbol,
                ReadNonNegativeInt64(row, "T"), liquidatedSide,
                ReadPositiveDecimal(row, "v"), PublicQuantityUnit.Unspecified,
                ReadPositiveDecimal(row, "p"), messageTime, receivedAtUtc));
        }

        return new BybitAllLiquidationBatch(BybitAllLiquidationSourceVersion,
            PublicLiquidationCoverageKind.BybitAllLiquidationPushBatch,
            BybitAllLiquidationCoverage, new(normalized));
    }

    private static BinanceNormalizedAggregateTrade ToNormalized(
        BinanceAggregateTradeObservation observation)
    {
        return new BinanceNormalizedAggregateTrade(observation.Symbol,
            observation.AggregateTradeId, observation.Price, observation.Quantity,
            observation.FirstTradeId, observation.LastTradeId,
            observation.TradeTimeMilliseconds, observation.IsBuyerMaker,
            observation.IsBuyerMaker ? PublicTradeAggressorSide.Sell : PublicTradeAggressorSide.Buy,
            PublicQuantityUnit.Unspecified, PublicTimestampPrecision.UnixMilliseconds,
            observation.EventTimeMilliseconds, observation.ExchangeTimeMilliseconds,
            observation.ReceivedAtUtc, observation.StableSequence, observation.SourceVersion);
    }

    private static bool SameMarketPayload(BinanceAggregateTradeObservation left,
        BinanceAggregateTradeObservation right) =>
        StringComparer.Ordinal.Equals(left.Symbol, right.Symbol)
        && left.AggregateTradeId == right.AggregateTradeId
        && left.Price == right.Price
        && left.Quantity == right.Quantity
        && left.FirstTradeId == right.FirstTradeId
        && left.LastTradeId == right.LastTradeId
        && left.TradeTimeMilliseconds == right.TradeTimeMilliseconds
        && left.IsBuyerMaker == right.IsBuyerMaker;

    private static void ValidateObservation(BinanceAggregateTradeObservation observation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(observation.Symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(observation.SourceVersion);
        ArgumentOutOfRangeException.ThrowIfNegative(observation.AggregateTradeId);
        ArgumentOutOfRangeException.ThrowIfNegative(observation.FirstTradeId);
        ArgumentOutOfRangeException.ThrowIfLessThan(observation.LastTradeId, observation.FirstTradeId);
        ArgumentOutOfRangeException.ThrowIfNegative(observation.TradeTimeMilliseconds);
        if (observation.Price <= 0m || observation.Quantity <= 0m)
        {
            throw new InvalidDataException("Aggregate-trade price and quantity must be positive.");
        }

        if (observation.EventTimeMilliseconds is < 0
            || observation.ExchangeTimeMilliseconds is < 0
            || observation.StableSequence is < 0)
        {
            throw new InvalidDataException("Aggregate-trade causal timestamps are invalid.");
        }
    }

    private static JsonElement Required(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            throw new JsonException($"Required JSON field '{name}' is missing.");
        }

        return value;
    }

    private static string ReadString(JsonElement element, string name)
    {
        JsonElement value = Required(element, name);
        return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new JsonException($"JSON field '{name}' must be a non-empty string.");
    }

    private static void RequireString(JsonElement element, string name, string expected)
    {
        if (!StringComparer.Ordinal.Equals(ReadString(element, name), expected))
        {
            throw new InvalidDataException($"JSON field '{name}' has an unsupported value.");
        }
    }

    private static long ReadInt64(JsonElement element, string name)
    {
        JsonElement value = Required(element, name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long result))
        {
            throw new JsonException($"JSON field '{name}' must be an integer.");
        }

        return result;
    }

    private static long ReadNonNegativeInt64(JsonElement element, string name)
    {
        long value = ReadInt64(element, name);
        ArgumentOutOfRangeException.ThrowIfNegative(value, name);
        return value;
    }

    private static bool ReadBoolean(JsonElement element, string name)
    {
        JsonElement value = Required(element, name);
        if (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False)
        {
            throw new JsonException($"JSON field '{name}' must be a boolean.");
        }

        return value.GetBoolean();
    }

    private static decimal ReadDecimal(JsonElement element, string name)
    {
        JsonElement value = Required(element, name);
        if (value.ValueKind != JsonValueKind.String
            || !decimal.TryParse(value.GetString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out decimal result))
        {
            throw new JsonException($"JSON field '{name}' must be an exact decimal string.");
        }

        return result;
    }

    private static decimal ReadPositiveDecimal(JsonElement element, string name)
    {
        decimal value = ReadDecimal(element, name);
        if (value <= 0m) throw new InvalidDataException($"JSON field '{name}' must be positive.");
        return value;
    }
}

public enum PublicLiquidationCoverageKind
{
    BybitAllLiquidationPushBatch,
    BinanceForceOrderSampled
}

public enum BybitLiquidatedPositionSide
{
    LongPosition,
    ShortPosition
}

public sealed record BybitLiquidationObservation(
    string Symbol,
    long UpdatedTimeMilliseconds,
    BybitLiquidatedPositionSide LiquidatedPositionSide,
    decimal ExecutedSize,
    PublicQuantityUnit SizeUnit,
    decimal BankruptcyPrice,
    long MessageTimeMilliseconds,
    DateTimeOffset ReceivedAtUtc);

public sealed record BybitAllLiquidationBatch(
    string SourceVersion,
    PublicLiquidationCoverageKind CoverageKind,
    string CoverageDescription,
    ImmutableValueList<BybitLiquidationObservation> Items);

public sealed record BinanceKlineDirectionalVolume(
    string Symbol,
    string Timeframe,
    long OpenMilliseconds,
    long InclusiveCloseMilliseconds,
    decimal TotalBaseVolume,
    decimal TakerBuyBaseVolume,
    decimal AggressiveSellBaseVolume,
    decimal BaseVolumeDelta,
    decimal? NormalizedBaseDelta,
    decimal TotalQuoteVolume,
    decimal TakerBuyQuoteVolume,
    decimal AggressiveSellQuoteVolume,
    decimal QuoteVolumeDelta,
    decimal? NormalizedQuoteDelta,
    decimal CumulativeBaseDelta,
    decimal CvdAnchorBaseDelta,
    string CvdAnchorPolicy,
    PublicQuantityUnit BaseVolumeUnit,
    PublicQuantityUnit QuoteVolumeUnit,
    PublicTimestampPrecision TimestampPrecision,
    string SourceVersion);

/// <summary>
/// Standalone projection over the official twelve-column Binance kline CSV.
/// Legacy ArchiveKline DTOs and their identities are not changed.
/// </summary>
public static class BinanceArchiveKlineDirectionalVolume
{
    private const string Header =
        "open_time,open,high,low,close,volume,close_time,quote_volume,count,"
        + "taker_buy_volume,taker_buy_quote_volume,ignore";
    private const int MaximumCompressedBytes = 64 * 1024 * 1024;
    private const long MaximumDecompressedBytes = 256L * 1024 * 1024;
    private const int MaximumRows = 100_000;
    private const string CvdAnchorPolicy = "caller-supplied-initial-cumulative-delta";

    public static ImmutableValueList<BinanceKlineDirectionalVolume> Parse(
        byte[] zipBytes,
        string symbol,
        string timeframe,
        DateOnly periodStart,
        BinanceArchivePeriod period = BinanceArchivePeriod.Monthly,
        decimal initialCumulativeDelta = 0m)
    {
        ArgumentNullException.ThrowIfNull(zipBytes);
        ValidateIdentity(symbol, timeframe, periodStart, period);
        if (zipBytes.Length > MaximumCompressedBytes)
        {
            throw new InvalidDataException("The kline archive exceeds its compressed bound.");
        }

        using MemoryStream source = new(zipBytes, writable: false);
        using ZipArchive archive = new(source, ZipArchiveMode.Read);
        string expected = ExpectedMemberName(symbol, timeframe, periodStart, period);
        if (archive.Entries.Count != 1 || !StringComparer.Ordinal.Equals(
                archive.Entries[0].FullName, expected)
            || Path.IsPathRooted(archive.Entries[0].FullName)
            || archive.Entries[0].FullName.Contains('\\')
            || archive.Entries[0].FullName.Split('/').Any(static part => part is "" or "." or "..")
            || archive.Entries[0].Length < 0
            || archive.Entries[0].Length > MaximumDecompressedBytes)
        {
            throw new InvalidDataException("The kline archive member is invalid.");
        }

        using StreamReader reader = new(archive.Entries[0].Open(),
            new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, bufferSize: 4096);
        string? firstLine = reader.ReadLine();
        bool hasHeader = StringComparer.Ordinal.Equals(firstLine, Header);

        List<BinanceKlineDirectionalVolume> result = [];
        decimal cumulative = initialCumulativeDelta;
        long decompressedBytes = hasHeader ? Encoding.UTF8.GetByteCount(Header) + 1 : 0;
        long duration = DurationMilliseconds(timeframe);
        long? previousOpen = null;
        string? pending = hasHeader ? null : firstLine;
        string? line;
        while ((line = pending ?? reader.ReadLine()) is not null)
        {
            pending = null;
            decompressedBytes = checked(decompressedBytes + Encoding.UTF8.GetByteCount(line) + 1);
            if (decompressedBytes > MaximumDecompressedBytes || line.Length > 4096)
            {
                throw new InvalidDataException("The kline CSV exceeds its configured bound.");
            }

            string[] values = line.Split(',', StringSplitOptions.None);
            if (values.Length != 12 || result.Count >= MaximumRows)
            {
                throw new InvalidDataException("The kline CSV row schema or bound is invalid.");
            }

            long open = ParseLong(values[0], "open time");
            long close = ParseLong(values[6], "close time");
            decimal openPrice = ParseDecimal(values[1], "open");
            decimal high = ParseDecimal(values[2], "high");
            decimal low = ParseDecimal(values[3], "low");
            decimal closePrice = ParseDecimal(values[4], "close");
            decimal totalBase = ParseNonNegativeDecimal(values[5], "volume");
            decimal totalQuote = ParseNonNegativeDecimal(values[7], "quote volume");
            _ = ParseLong(values[8], "trade count");
            decimal takerBuyBase = ParseNonNegativeDecimal(values[9], "taker buy volume");
            decimal takerBuyQuote = ParseNonNegativeDecimal(values[10], "taker buy quote volume");
            DateOnly rowDate = DateOnly.FromDateTime(
                DateTimeOffset.FromUnixTimeMilliseconds(open).UtcDateTime.Date);
            if (open <= 0 || close != open + duration - 1
                || period == BinanceArchivePeriod.Daily && rowDate != periodStart
                || period == BinanceArchivePeriod.Monthly
                    && (rowDate.Year != periodStart.Year || rowDate.Month != periodStart.Month)
                || previousOpen is long prior && open <= prior
                || open % duration != 0
                || openPrice <= 0m || high < Math.Max(openPrice, closePrice)
                || low > Math.Min(openPrice, closePrice) || high < low
                || takerBuyBase > totalBase || takerBuyQuote > totalQuote)
            {
                throw new InvalidDataException("The kline directional-volume row is invalid.");
            }

            decimal aggressiveSellBase = totalBase - takerBuyBase;
            decimal baseDelta = checked(takerBuyBase - aggressiveSellBase);
            decimal? normalizedBase = totalBase == 0m ? null : baseDelta / totalBase;
            decimal aggressiveSellQuote = totalQuote - takerBuyQuote;
            decimal quoteDelta = checked(takerBuyQuote - aggressiveSellQuote);
            decimal? normalizedQuote = totalQuote == 0m ? null : quoteDelta / totalQuote;
            cumulative = checked(cumulative + baseDelta);
            result.Add(new BinanceKlineDirectionalVolume(symbol, timeframe, open, close,
                totalBase, takerBuyBase, aggressiveSellBase, baseDelta, normalizedBase,
                totalQuote, takerBuyQuote, aggressiveSellQuote, quoteDelta, normalizedQuote,
                cumulative, initialCumulativeDelta, CvdAnchorPolicy,
                PublicQuantityUnit.BaseAsset, PublicQuantityUnit.QuoteAsset,
                PublicTimestampPrecision.UnixMilliseconds,
                PublicResearchCapture.BinanceKlineDirectionalVolumeSourceVersion));
            previousOpen = open;
        }

        if (result.Count == 0)
        {
            throw new InvalidDataException("The kline directional-volume archive is empty.");
        }

        return new(result);
    }

    private static void ValidateIdentity(string symbol, string timeframe,
        DateOnly periodStart, BinanceArchivePeriod period)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentException.ThrowIfNullOrWhiteSpace(timeframe);
        if (symbol.Length is < 2 or > 24
            || symbol.Any(static c => !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c))
            || timeframe is not ("15m" or "30m" or "1h" or "4h")
            || !Enum.IsDefined(period))
        {
            throw new ArgumentException("The kline archive identity is invalid.");
        }

        if (period == BinanceArchivePeriod.Monthly && periodStart.Day != 1)
        {
            throw new ArgumentException("The monthly archive period must start on day one.",
                nameof(periodStart));
        }
    }

    private static string ExpectedMemberName(string symbol, string timeframe,
        DateOnly periodStart, BinanceArchivePeriod period) =>
        period == BinanceArchivePeriod.Daily
            ? $"{symbol}-{timeframe}-{periodStart:yyyy-MM-dd}.csv"
            : $"{symbol}-{timeframe}-{periodStart:yyyy-MM}.csv";

    private static long DurationMilliseconds(string timeframe) => timeframe switch
    {
        "15m" => 900_000,
        "30m" => 1_800_000,
        "1h" => 3_600_000,
        "4h" => 14_400_000,
        _ => throw new ArgumentException("Unsupported native timeframe.", nameof(timeframe))
    };

    private static long ParseLong(string value, string field)
    {
        if (!long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                out long result) || result < 0)
        {
            throw new InvalidDataException($"The kline {field} is invalid.");
        }

        return result;
    }

    private static decimal ParseDecimal(string value, string field)
    {
        if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
                out decimal result))
        {
            throw new InvalidDataException($"The kline {field} is invalid.");
        }

        return result;
    }

    private static decimal ParseNonNegativeDecimal(string value, string field)
    {
        decimal result = ParseDecimal(value, field);
        if (result < 0m) throw new InvalidDataException($"The kline {field} is negative.");
        return result;
    }
}
