using System.Globalization;
using System.Text.Json.Serialization;

namespace TradingBot.Core.History;

public enum HistorySourceKind { Archive, Rest, WebSocket }
public enum HistoryAvailabilityMode { Observed, Modeled }

public sealed record HistoryBarValues
{
    public decimal Open { get; }
    public decimal High { get; }
    public decimal Low { get; }
    public decimal Close { get; }
    public decimal Volume { get; }
    public decimal? QuoteVolume { get; }
    public long? TradeCount { get; }
    public decimal? TakerBuyBaseVolume { get; }
    public decimal? TakerBuyQuoteVolume { get; }

    [JsonConstructor]
    public HistoryBarValues(decimal open, decimal high, decimal low, decimal close, decimal volume,
        decimal? quoteVolume, long? tradeCount, decimal? takerBuyBaseVolume, decimal? takerBuyQuoteVolume)
    {
        if (low <= 0m || high < low || open < low || open > high || close < low || close > high
            || volume < 0m || quoteVolume < 0m || tradeCount < 0 || takerBuyBaseVolume < 0m
            || takerBuyBaseVolume > volume || takerBuyQuoteVolume < 0m || takerBuyQuoteVolume > quoteVolume)
            throw new ArgumentException("Invalid exact-decimal History OHLCV values.");
        Open = open; High = high; Low = low; Close = close; Volume = volume;
        QuoteVolume = quoteVolume; TradeCount = tradeCount;
        TakerBuyBaseVolume = takerBuyBaseVolume; TakerBuyQuoteVolume = takerBuyQuoteVolume;
    }

    internal object CanonicalValues() => new
    {
        Open = Text(Open),
        High = Text(High),
        Low = Text(Low),
        Close = Text(Close),
        Volume = Text(Volume),
        QuoteVolume = Text(QuoteVolume),
        TradeCount,
        TakerBuyBaseVolume = Text(TakerBuyBaseVolume),
        TakerBuyQuoteVolume = Text(TakerBuyQuoteVolume)
    };

    private static string? Text(decimal? value) => value?.ToString("G29", CultureInfo.InvariantCulture);
}

public sealed record HistorySourceReceipt
{
    public HistorySourceKind Kind { get; }
    public string ArtifactId { get; }
    public HistoryRawInterval RawInterval { get; }
    public DateTimeOffset RetrievedAt { get; }
    public DateTimeOffset? ObservedAt { get; }
    public DateTimeOffset? ModeledAvailableAt { get; }
    public string AvailabilityModel { get; }
    [JsonIgnore]
    public string Identity { get; }

    [JsonConstructor]
    public HistorySourceReceipt(HistorySourceKind kind, string artifactId, HistoryRawInterval rawInterval,
        DateTimeOffset retrievedAt, DateTimeOffset? observedAt, DateTimeOffset? modeledAvailableAt, string availabilityModel)
    {
        ContractGuard.RequireDefined(kind, nameof(kind));
        ContractGuard.RequireText(artifactId, nameof(artifactId));
        ContractGuard.RequireText(availabilityModel, nameof(availabilityModel));
        ArgumentNullException.ThrowIfNull(rawInterval);
        if (modeledAvailableAt < rawInterval.EndExclusiveUtc) throw new ArgumentException("Modeled availability precedes close.", nameof(modeledAvailableAt));
        Kind = kind; ArtifactId = artifactId; RawInterval = rawInterval;
        RetrievedAt = retrievedAt.ToUniversalTime(); ObservedAt = observedAt?.ToUniversalTime();
        ModeledAvailableAt = modeledAvailableAt?.ToUniversalTime(); AvailabilityModel = availabilityModel;
        Identity = SignalContractHash.Compute(new { Version = "history-source-v1", Kind, ArtifactId, RawInterval, RetrievedAt, ObservedAt, ModeledAvailableAt, AvailabilityModel });
    }

    internal DateTimeOffset? AvailableAt(HistoryAvailabilityMode mode) => mode == HistoryAvailabilityMode.Modeled
        ? ModeledAvailableAt : ObservedAt is { } at ? (at < RawInterval.EndExclusiveUtc ? RawInterval.EndExclusiveUtc : at) : null;
}

public sealed record HistoryParentRevision
{
    public DateTimeOffset OpenUtc { get; }
    public string RevisionHash { get; }
    public long StableSequence { get; }
    public DateTimeOffset AvailableAt { get; }

    [JsonConstructor]
    public HistoryParentRevision(DateTimeOffset openUtc, string revisionHash, long stableSequence, DateTimeOffset availableAt)
    {
        SignalContractHash.RequireSha256(revisionHash, nameof(revisionHash));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stableSequence);
        OpenUtc = openUtc.ToUniversalTime(); RevisionHash = revisionHash;
        StableSequence = stableSequence; AvailableAt = availableAt.ToUniversalTime();
    }
}

public sealed record HistoryDerivation
{
    public string ParentDatasetId { get; }
    public MarketSeriesKey ParentSeries { get; }
    public ImmutableValueList<HistoryParentRevision> Parents { get; }
    public string AggregationVersion { get; }
    public HistoryAvailabilityMode AvailabilityMode { get; }
    public HistoryListingEvidence? Listing { get; }

    [JsonConstructor]
    public HistoryDerivation(string parentDatasetId, MarketSeriesKey parentSeries,
        ImmutableValueList<HistoryParentRevision> parents, string aggregationVersion,
        HistoryAvailabilityMode availabilityMode, HistoryListingEvidence? listing)
    {
        SignalContractHash.RequireSha256(parentDatasetId, nameof(parentDatasetId));
        ArgumentNullException.ThrowIfNull(parentSeries);
        ArgumentNullException.ThrowIfNull(parents);
        ContractGuard.RequireText(aggregationVersion, nameof(aggregationVersion));
        ContractGuard.RequireDefined(availabilityMode, nameof(availabilityMode));
        if (parentSeries.SeriesKind != HistorySeriesKind.Native || parentSeries.Interval.Code != "1h" || parents.Count == 0)
            throw new ArgumentException("Derivation requires native hourly parents.", nameof(parents));
        HashSet<long> sequences = [];
        for (int i = 0; i < parents.Count; i++)
        {
            HistoryParentRevision parent = parents[i] ?? throw new ArgumentException("Null parent revision.", nameof(parents));
            DateTimeOffset end = parentSeries.Interval.EndExclusive(parent.OpenUtc);
            if (parent.AvailableAt < end || i > 0 && parents[i - 1].OpenUtc.AddHours(1) != parent.OpenUtc)
                throw new ArgumentException("Parent ranges must be contiguous, closed and available.", nameof(parents));
            if (!sequences.Add(parent.StableSequence)) throw new ArgumentException("Parent dataset sequences must be unique.", nameof(parents));
        }
        if (listing is not null && (listing.Series != parentSeries || listing.FirstOpenUtc != parents[0].OpenUtc))
            throw new ArgumentException("Listing must prove the first parent.", nameof(listing));
        ParentDatasetId = parentDatasetId; ParentSeries = parentSeries; Parents = parents;
        AggregationVersion = aggregationVersion; AvailabilityMode = availabilityMode; Listing = listing;
    }
}

public sealed record HistoryBarRevision
{
    public HistoryBarKey Key { get; }
    public HistoryBarValues Values { get; }
    public ImmutableValueList<HistorySourceReceipt> Sources { get; }
    public HistoryDerivation? Derivation { get; }
    [JsonIgnore]
    public DateTimeOffset EndExclusiveUtc { get; }
    [JsonIgnore]
    public string RevisionHash { get; }
    [JsonIgnore]
    public bool PartialListingPeriod => Derivation?.Listing is not null;

    [JsonConstructor]
    public HistoryBarRevision(HistoryBarKey key, HistoryBarValues values,
        ImmutableValueList<HistorySourceReceipt> sources, HistoryDerivation? derivation)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(sources);
        Key = key; Values = values; EndExclusiveUtc = key.Series.Interval.EndExclusive(key.OpenUtc);
        if (key.Series.SeriesKind == HistorySeriesKind.Native)
        {
            if (sources.Count == 0 || derivation is not null) throw new ArgumentException("Native revisions require source receipts, not derivation.");
            foreach (HistorySourceReceipt source in sources)
                if (source is null || source.RawInterval.OpenUtc != key.OpenUtc || source.RawInterval.EndExclusiveUtc != EndExclusiveUtc)
                    throw new ArgumentException("Source raw boundaries differ from the native bar.", nameof(sources));
        }
        else
        {
            if (sources.Count != 0 || derivation is null || !key.Series.SameMarket(derivation.ParentSeries)
                || key.Series.Interval.Code is not ("4h" or "1d" or "1w" or "1M"))
                throw new ArgumentException("Derived revisions require compatible hourly lineage.", nameof(derivation));
            if (derivation.Parents[0].OpenUtc < key.OpenUtc || derivation.Parents[^1].OpenUtc.AddHours(1) != EndExclusiveUtc
                || (derivation.Listing is null ? derivation.Parents[0].OpenUtc != key.OpenUtc : derivation.Parents[0].OpenUtc <= key.OpenUtc))
                throw new ArgumentException("Only a proven pre-listing prefix may be absent from a derived bar.", nameof(derivation));
        }
        Sources = new(sources.DistinctBy(static s => s.Identity).OrderBy(static s => s.Identity, StringComparer.Ordinal));
        Derivation = derivation;
        RevisionHash = SignalContractHash.Compute(new { Version = "history-bar-revision-v1", Series = key.Series.Identity, key.OpenUtc, EndExclusiveUtc, Values = values.CanonicalValues(), Derivation });
    }

    public HistoryBarRevision MergeSources(HistoryBarRevision duplicate)
    {
        ArgumentNullException.ThrowIfNull(duplicate);
        if (Key != duplicate.Key || RevisionHash != duplicate.RevisionHash)
            throw new InvalidOperationException("Conflicting revisions must remain separate; no accepted value is overwritten.");
        return new(Key, Values, new(Sources.Concat(duplicate.Sources)), Derivation);
    }

    public DateTimeOffset? AvailableAt(HistoryAvailabilityMode mode)
    {
        ContractGuard.RequireDefined(mode, nameof(mode));
        if (Derivation is { } derived)
        {
            if (derived.AvailabilityMode != mode) return null;
            return derived.Parents.Aggregate(EndExclusiveUtc, static (latest, parent) => parent.AvailableAt > latest ? parent.AvailableAt : latest);
        }
        DateTimeOffset? earliest = null;
        foreach (HistorySourceReceipt source in Sources)
            if (source.AvailableAt(mode) is { } at && (earliest is null || at < earliest)) earliest = at;
        return earliest;
    }
}
