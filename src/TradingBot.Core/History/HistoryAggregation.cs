namespace TradingBot.Core.History;

public sealed record HistoryAggregationResult(HistoryBarRevision? Bar, HistoryCoverage ParentCoverage);

public static class HistoryAggregation
{
    public const string Version = "history-hourly-aggregation-v1";

    public static HistoryAggregationResult Aggregate(HistorySlice source, MarketSeriesKey target, DateTimeOffset openUtc)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        HistoryTimeRange range = new(openUtc, target.Interval.EndExclusive(openUtc));
        source.AccessPolicy.RequireAllowed(target, range);
        source.AccessPolicy.RequireAllowed(source.Series, range);
        if (target.SeriesKind != HistorySeriesKind.Derived || !target.SameMarket(source.Series)
            || target.Interval.Code is not ("4h" or "1d" or "1w" or "1M")
            || source.Series.SeriesKind != HistorySeriesKind.Native || source.Series.Interval.Code != "1h" || source.Range != range)
            throw new ArgumentException("Aggregation requires an exact target range of compatible native hourly parents.", nameof(source));
        if (source.Coverage.State != HistoryCoverageState.Complete || source.Bars.Count == 0 || range.EndExclusiveUtc > source.Cut.AsOf.Value)
            return new(null, source.Coverage);
        HistoryBarValues first = source.Bars[0].Revision.Values, last = source.Bars[^1].Revision.Values;
        decimal high = first.High, low = first.Low, volume = 0m;
        decimal? quote = 0m, takerBase = 0m, takerQuote = 0m;
        long? trades = 0;
        foreach (HistoryBarObservation observation in source.Bars)
        {
            HistoryBarValues values = observation.Revision.Values;
            high = decimal.Max(high, values.High); low = decimal.Min(low, values.Low);
            volume = checked(volume + values.Volume); quote = checked(quote + values.QuoteVolume);
            trades = checked(trades + values.TradeCount); takerBase = checked(takerBase + values.TakerBuyBaseVolume);
            takerQuote = checked(takerQuote + values.TakerBuyQuoteVolume);
        }
        HistoryListingEvidence? partialListing = source.Coverage.Issues.Any(static i => i.Kind == HistoryCoverageIssueKind.NotApplicable) ? source.Listing : null;
        HistoryDerivation derivation = new(source.DatasetId, source.Series,
            new(source.Bars.Select(b => new HistoryParentRevision(b.Revision.Key.OpenUtc, b.Revision.RevisionHash,
                b.StableSequence, b.Revision.AvailableAt(source.AvailabilityMode)!.Value))), Version, source.AvailabilityMode, partialListing);
        return new(new(new(target, range.StartUtc), new(first.Open, high, low, last.Close, volume, quote, trades, takerBase, takerQuote), new([]), derivation), source.Coverage);
    }
}
