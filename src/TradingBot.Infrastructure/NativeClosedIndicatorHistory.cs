using System.Globalization;
using System.Text.Json;
using TradingBot.Core;

namespace TradingBot.Infrastructure;

public sealed record NativeClosedHistory(ScreenerBar[] Bars, DateTimeOffset? LastWebSocketObservation);
public sealed record ClosedIndicatorHistory(ImmutableValueList<BoberResearchPoint> Features,
    ImmutableValueList<BoberExitResearchPoint> Exits, ImmutableValueList<DonchianChannelStep> Channels,
    MarketStructureEvidence? Structure = null, ImmutableValueList<SignalIndicatorPoint>? Indicators = null);

/// <summary>Read-only chart projection. Original receipt clocks and accepted revisions remain authoritative.</summary>
public static class NativeClosedIndicatorHistory
{
    public static NativeClosedHistory Read(NativeBarInputLedgerSnapshot native, string streamId,
        string symbol, string timeframe, CausalEventCursor cut, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(native);
        List<ScreenerBar> bars = [];
        DateTimeOffset? observed = null;
        foreach (NativeBarInputLedgerReceipt receipt in native.Receipts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (receipt.IntakeSequence > cut.MaxStableSequence) continue;
            using JsonDocument document = JsonDocument.Parse(receipt.PayloadJson);
            JsonElement root = document.RootElement;
            if (root.GetProperty("formatVersion").GetInt32() != 1)
                throw new InvalidDataException("Unsupported saved native candle payload.");
            JsonElement metadata = root.GetProperty("sourceMetadata");
            DateTimeOffset? available = Timestamp(metadata, "availabilityTime");
            if (available is null || available > cut.AsOf.Value) continue;
            if (metadata.TryGetProperty("kind", out JsonElement kind) && kind.GetString() == "webSocket"
                && (observed is null || available > observed)) observed = available;
            if (receipt.Status != NativeBarInputReceiptStatus.Accepted || receipt.EventId is null
                || root.GetProperty("symbol").GetString() != symbol) continue;
            JsonElement kline = root.GetProperty("kline");
            if (kline.ValueKind != JsonValueKind.Object || !kline.GetProperty("isClosed").GetBoolean()
                || kline.GetProperty("timeframe").GetString() != timeframe) continue;
            UtcTimestamp closed = new(DateTimeOffset.FromUnixTimeMilliseconds(checked(kline.GetProperty("closeTimeMilliseconds").GetInt64() + 1)));
            if (closed.Value > cut.AsOf.Value) continue;
            UtcTimestamp open = new(DateTimeOffset.FromUnixTimeMilliseconds(kline.GetProperty("openTimeMilliseconds").GetInt64()));
            Bar bar = new(receipt.EventId, new(symbol), closed, open, closed,
                new(Decimal(kline, "open")), new(Decimal(kline, "high")), new(Decimal(kline, "low")),
                new(Decimal(kline, "close")), new(Decimal(kline, "volume")));
            bars.Add(new(streamId, bar, Decimal(kline, "quoteAssetVolume"),
                new(Timestamp(metadata, "receiveTime") ?? available.Value), new(available.Value), receipt.IntakeSequence));
        }
        return new(bars.OrderBy(static b => b.Bar.OpenTime.Value).ThenBy(static b => b.StableSequence).ToArray(), observed);
    }

    public static ClosedIndicatorHistory Calculate(NativeClosedHistory history,
        PublicSignalProfileConfiguration profile, CausalEventCursor cut, SignalResearchStrategyPolicy? research = null) =>
        CalculateCore(history, profile, cut, visual: false, research);

    public static ClosedIndicatorHistory CalculateVisual(NativeClosedHistory history,
        PublicSignalProfileConfiguration profile, CausalEventCursor cut, SignalResearchStrategyPolicy? research = null) =>
        CalculateCore(history, profile, cut, visual: true, research);

    private static ClosedIndicatorHistory CalculateCore(NativeClosedHistory history,
        PublicSignalProfileConfiguration profile, CausalEventCursor cut, bool visual, SignalResearchStrategyPolicy? research)
    {
        if (!profile.IsReady || profile.Setup?.HistoryStartUtc is not { } start
            || profile.Context?.HistoryStartUtc is not { } higherStart)
            throw new InvalidDataException("The exact frozen indicator profile is unavailable.");
        ScreenerBar[] bars = history.Bars.Where(b => b.IsEligible(cut)).ToArray();
        if (bars.Length == 0) return new(new([]), new([]), new([]));
        PriceContextFeatureInput input = new(bars[0].SourceId, bars[0].InstrumentId,
            profile.Setup.Timeframe!, visual ? bars[0].Bar.OpenTime : new(start), bars,
            profile.Context.Timeframe!, new(higherStart), [], []);
        PriceContextStructureTimeline timeline = PriceContextFeatureCalculator.CalculateStructureTimeline(
            input, cut, profile.CreatePriceContextConfiguration(), higherTimeframe: false);
        MarketStructureEvidence structure = MarketStructureEvaluator.Evaluate(timeline);
        List<SignalIndicatorPoint> indicators = [];
        if (research is not null)
        {
            PriceContextFeatureResult context = PriceContextFeatureCalculator.Calculate(input, cut, profile.CreatePriceContextConfiguration());
            (SetupType Family, ImmutableValueList<string> Timeframes)[] families =
            [
                (SetupType.FlowStochasticRecovery, research.FlowStochasticTimeframes),
                (SetupType.FlowRsiRecovery, research.FlowRsiTimeframes),
                (SetupType.FlowAtrRecovery, research.FlowAtrTimeframes)
            ];
            foreach (var family in families)
                if (family.Timeframes.Contains(profile.Setup.Timeframe!))
                    indicators.AddRange(SignalResearchStrategyEvaluator.TraceIndicators(context, research, family.Family, out _));
        }
        return new(BoberResearchAccumulator.CalculateSeries(bars, profile.Setup.Timeframe!),
            BoberExitResearch.CalculateSegments(bars, timeline.Pivots), structure.DonchianTrace, structure, new(indicators));
    }

    private static DateTimeOffset? Timestamp(JsonElement metadata, string name) =>
        metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty(name, out JsonElement time)
        && time.ValueKind == JsonValueKind.Object ? time.GetProperty("value").GetDateTimeOffset() : null;

    private static decimal Decimal(JsonElement parent, string property)
    {
        JsonElement value = parent.GetProperty(property);
        return value.ValueKind == JsonValueKind.String
            ? decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetDecimal();
    }
}
