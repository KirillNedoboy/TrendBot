namespace TradingBot.Core.History;

public sealed record HistoryAccessGrant
{
    public MarketSeriesKey Series { get; }
    public HistoryTimeRange Range { get; }

    public HistoryAccessGrant(MarketSeriesKey series, HistoryTimeRange range)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(range);
        Series = series; Range = range;
    }
}

/// <summary>Exclusions span every interval/series kind of the market, independent of dataset identity.</summary>
public sealed record HistoryAccessExclusion
{
    public string Venue { get; }
    public HistoryMarketProduct Product { get; }
    public string Instrument { get; }
    public HistoryTimeRange Range { get; }
    public string Reason { get; }

    public HistoryAccessExclusion(string venue, HistoryMarketProduct product, string instrument, HistoryTimeRange range, string reason)
    {
        MarketSeriesKey.RequireCanonicalName(venue, nameof(venue));
        MarketSeriesKey.RequireCanonicalName(instrument, nameof(instrument));
        ContractGuard.RequireDefined(product, nameof(product));
        ArgumentNullException.ThrowIfNull(range);
        ContractGuard.RequireText(reason, nameof(reason));
        Venue = venue; Product = product; Instrument = instrument; Range = range; Reason = reason;
    }

    internal bool Matches(MarketSeriesKey series) => Venue == series.Venue && Product == series.Product && Instrument == series.Instrument;
}

/// <summary>Pure range authorization, not terms acceptance. Every purpose uses the same fail-closed guard.</summary>
public sealed class HistoryAccessPolicy
{
    public ImmutableValueList<HistoryAccessGrant> Grants { get; }
    public ImmutableValueList<HistoryAccessExclusion> Exclusions { get; }
    public string Identity { get; }

    public HistoryAccessPolicy(IEnumerable<HistoryAccessGrant> grants, IEnumerable<HistoryAccessExclusion> exclusions)
    {
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(exclusions);
        Grants = new(grants.Select(static g => g ?? throw new ArgumentException("Null access grant.", nameof(grants)))
            .Distinct().OrderBy(static g => g.Series.Identity, StringComparer.Ordinal)
            .ThenBy(static g => g.Range.StartUtc).ThenBy(static g => g.Range.EndExclusiveUtc));
        Exclusions = new(exclusions.Select(static e => e ?? throw new ArgumentException("Null access exclusion.", nameof(exclusions)))
            .Distinct().OrderBy(static e => e.Venue, StringComparer.Ordinal)
            .ThenBy(static e => e.Product).ThenBy(static e => e.Instrument, StringComparer.Ordinal)
            .ThenBy(static e => e.Range.StartUtc).ThenBy(static e => e.Range.EndExclusiveUtc).ThenBy(static e => e.Reason, StringComparer.Ordinal));
        Identity = SignalContractHash.Compute(new { Version = "history-access-v1", Grants, Exclusions });
    }

    public bool IsAllowed(MarketSeriesKey series, HistoryTimeRange range)
    {
        ArgumentNullException.ThrowIfNull(series);
        ArgumentNullException.ThrowIfNull(range);
        if (Exclusions.Any(e => e.Matches(series) && e.Range.Overlaps(range))) return false;
        DateTimeOffset covered = range.StartUtc;
        foreach (HistoryAccessGrant grant in Grants)
        {
            if (grant.Series != series || grant.Range.EndExclusiveUtc <= covered) continue;
            if (grant.Range.StartUtc > covered) return false;
            covered = grant.Range.EndExclusiveUtc;
            if (covered >= range.EndExclusiveUtc) return true;
        }
        return false;
    }

    public void RequireAllowed(MarketSeriesKey series, HistoryTimeRange range)
    {
        if (!IsAllowed(series, range)) throw new InvalidOperationException("History range is excluded or not explicitly granted.");
    }
}
