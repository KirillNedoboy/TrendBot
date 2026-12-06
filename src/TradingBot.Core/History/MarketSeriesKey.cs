using System.Text.Json.Serialization;

namespace TradingBot.Core.History;

public enum HistoryMarketProduct { Spot, UsdMPerpetual }
public enum HistorySeriesKind { Native, Derived }

public sealed record MarketSeriesKey
{
    public string Venue { get; }
    public HistoryMarketProduct Product { get; }
    public string Instrument { get; }
    public BarInterval Interval { get; }
    public HistorySeriesKind SeriesKind { get; }
    public string CalendarVersion { get; }
    [JsonIgnore]
    public string Identity { get; }

    [JsonConstructor]
    public MarketSeriesKey(string venue, HistoryMarketProduct product, string instrument,
        BarInterval interval, HistorySeriesKind seriesKind, string calendarVersion)
    {
        RequireCanonicalName(venue, nameof(venue));
        RequireCanonicalName(instrument, nameof(instrument));
        ArgumentNullException.ThrowIfNull(interval);
        ContractGuard.RequireDefined(product, nameof(product));
        ContractGuard.RequireDefined(seriesKind, nameof(seriesKind));
        if (calendarVersion != BarInterval.CalendarVersion) throw new ArgumentException("Unsupported History calendar version.", nameof(calendarVersion));
        Venue = venue;
        Product = product;
        Instrument = instrument;
        Interval = interval;
        SeriesKind = seriesKind;
        CalendarVersion = calendarVersion;
        Identity = SignalContractHash.Compute(new { Version = "market-series-v1", Venue, Product, Instrument, Interval = interval.Code, SeriesKind, CalendarVersion });
    }

    internal static void RequireCanonicalName(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Any(c => !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c) && c is not ('-' or '_')))
            throw new ArgumentException("A canonical uppercase market identifier is required.", parameterName);
    }

    internal bool SameMarket(MarketSeriesKey other) => Venue == other.Venue && Product == other.Product
        && Instrument == other.Instrument && CalendarVersion == other.CalendarVersion;
}

public sealed record HistoryBarKey
{
    public MarketSeriesKey Series { get; }
    public DateTimeOffset OpenUtc { get; }

    [JsonConstructor]
    public HistoryBarKey(MarketSeriesKey series, DateTimeOffset openUtc)
    {
        ArgumentNullException.ThrowIfNull(series);
        series.Interval.RequireBoundary(openUtc);
        Series = series;
        OpenUtc = openUtc.ToUniversalTime();
    }
}
