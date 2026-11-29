using System.Text.Json.Serialization;

namespace TradingBot.Core;

public enum AnalyticsQualityStatus
{
    Ready,
    InsufficientCoverage,
    UnknownConfiguration,
    Duplicate,
    Conflict,
    OutOfOrder,
    SequenceGap,
    Unavailable,
    ArithmeticOverflow,
    Stale
}

public sealed record AnalyticsQuality
{
    public AnalyticsQualityStatus Status { get; }

    public ImmutableValueList<string> Reasons { get; }

    [JsonIgnore]
    public bool IsQualifiedReady => Status == AnalyticsQualityStatus.Ready;

    [JsonConstructor]
    public AnalyticsQuality(AnalyticsQualityStatus status, ImmutableValueList<string> reasons)
    {
        ContractGuard.RequireDefined(status, nameof(status));
        ArgumentNullException.ThrowIfNull(reasons);
        if (reasons.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Quality reasons cannot be blank.", nameof(reasons));
        }

        Status = status;
        Reasons = new ImmutableValueList<string>(reasons);
    }
}

public enum AnalyticsHypothesisState
{
    Observed,
    NotObserved,
    Unknown
}

public sealed record AnalyticsHypothesis
{
    public string Name { get; }

    public AnalyticsHypothesisState State { get; }

    public string? Classification { get; }

    public ImmutableValueList<string> Reasons { get; }

    [JsonConstructor]
    public AnalyticsHypothesis(string name, AnalyticsHypothesisState state,
        string? classification, ImmutableValueList<string> reasons)
    {
        ContractGuard.RequireText(name, nameof(name));
        ContractGuard.RequireDefined(state, nameof(state));
        ArgumentNullException.ThrowIfNull(reasons);
        if (reasons.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Hypothesis reasons cannot be blank.", nameof(reasons));
        }

        Name = name;
        State = state;
        Classification = string.IsNullOrWhiteSpace(classification) ? null : classification;
        Reasons = new ImmutableValueList<string>(reasons);
    }

    public static AnalyticsHypothesis Unknown(string name, string reason) =>
        new(name, AnalyticsHypothesisState.Unknown, null,
            new ImmutableValueList<string>([reason]));
}

public enum MarketVolumeAnchorPolicy
{
    UtcDay,
    Rolling,
    Caller
}

public enum MarketVolumeAnchorKind
{
    Structural,
    Event
}

public sealed record MarketVolumeAnchor
{
    public MarketVolumeAnchorKind Kind { get; }

    public UtcTimestamp Start { get; }

    public UtcTimestamp AvailabilityTime { get; }

    public string ReferenceId { get; }

    [JsonConstructor]
    public MarketVolumeAnchor(MarketVolumeAnchorKind kind, UtcTimestamp start,
        UtcTimestamp availabilityTime, string referenceId)
    {
        ContractGuard.RequireDefined(kind, nameof(kind));
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(availabilityTime);
        ContractGuard.RequireText(referenceId, nameof(referenceId));
        Start = start;
        AvailabilityTime = availabilityTime;
        ReferenceId = referenceId;
        Kind = kind;
    }
}

public sealed record MarketAbsorptionEvidence
{
    public string StructuralLocationId { get; }

    public UtcTimestamp StructuralLocationAvailability { get; }

    public UtcTimestamp ReactionConfirmedTime { get; }

    public UtcTimestamp ReactionAvailabilityTime { get; }

    public decimal ReactionPriceMove { get; }

    [JsonConstructor]
    public MarketAbsorptionEvidence(string structuralLocationId,
        UtcTimestamp structuralLocationAvailability, UtcTimestamp reactionConfirmedTime,
        UtcTimestamp reactionAvailabilityTime, decimal reactionPriceMove)
    {
        ContractGuard.RequireText(structuralLocationId, nameof(structuralLocationId));
        ArgumentNullException.ThrowIfNull(structuralLocationAvailability);
        ArgumentNullException.ThrowIfNull(reactionConfirmedTime);
        ArgumentNullException.ThrowIfNull(reactionAvailabilityTime);
        ArgumentOutOfRangeException.ThrowIfLessThan(reactionPriceMove, 0m);

        StructuralLocationId = structuralLocationId;
        StructuralLocationAvailability = structuralLocationAvailability;
        ReactionConfirmedTime = reactionConfirmedTime;
        ReactionAvailabilityTime = reactionAvailabilityTime;
        ReactionPriceMove = reactionPriceMove;
    }
}

public sealed record MarketFailedAuctionEvidence
{
    public string ReferenceId { get; }

    public decimal ReferencePrice { get; }

    public decimal BreakoutPrice { get; }

    public decimal ReactionPrice { get; }

    public UtcTimestamp BreakoutTime { get; }

    public UtcTimestamp BreakoutAvailabilityTime { get; }

    public UtcTimestamp ReactionTime { get; }

    public UtcTimestamp ReactionAvailabilityTime { get; }

    [JsonConstructor]
    public MarketFailedAuctionEvidence(string referenceId, decimal referencePrice,
        decimal breakoutPrice, decimal reactionPrice, UtcTimestamp breakoutTime,
        UtcTimestamp breakoutAvailabilityTime, UtcTimestamp reactionTime,
        UtcTimestamp reactionAvailabilityTime)
    {
        ContractGuard.RequireText(referenceId, nameof(referenceId));
        if (referencePrice <= 0m || breakoutPrice <= 0m || reactionPrice <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(referencePrice));
        }

        ArgumentNullException.ThrowIfNull(breakoutTime);
        ArgumentNullException.ThrowIfNull(breakoutAvailabilityTime);
        ArgumentNullException.ThrowIfNull(reactionTime);
        ArgumentNullException.ThrowIfNull(reactionAvailabilityTime);
        if (reactionTime.Value < breakoutTime.Value)
        {
            throw new ArgumentException("An auction reaction cannot precede its breakout.",
                nameof(reactionTime));
        }

        ReferenceId = referenceId;
        ReferencePrice = referencePrice;
        BreakoutPrice = breakoutPrice;
        ReactionPrice = reactionPrice;
        BreakoutTime = breakoutTime;
        BreakoutAvailabilityTime = breakoutAvailabilityTime;
        ReactionTime = reactionTime;
        ReactionAvailabilityTime = reactionAvailabilityTime;
    }
}

public enum MarketCvdResetPolicy
{
    ResetAtWindowStart,
    CallerSupplied
}

public sealed record MarketVolumeAnalyticsConfiguration
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; }

    public string FormulaVersion { get; }

    public MarketVolumeAnchorPolicy AnchorPolicy { get; }

    public TimeSpan RollingWindow { get; }

    public TimeSpan FootprintInterval { get; }

    public TimeSpan CvdRollingWindow { get; }

    public decimal TickSize { get; }

    public decimal ValueAreaFraction { get; }

    public int MaximumInputRecords { get; }

    public MarketCvdResetPolicy CvdResetPolicy { get; }

    public decimal? InitialCvd { get; }

    public decimal? HvnMinimumVolume { get; }

    public decimal? LvnMaximumVolume { get; }

    public decimal? DivergenceMinimumPriceChange { get; }

    public decimal? DivergenceMinimumCvdChange { get; }
    public decimal? StackedImbalanceMinimumNormalizedDelta { get; }

    public int? StackedImbalanceMinimumConsecutiveBins { get; }

    public decimal? ExhaustionMaximumDirectionalVolume { get; }

    public decimal? ExhaustionMinimumPriceMove { get; }

    public decimal? AbsorptionMinimumVolume { get; }

    public decimal? AbsorptionMaximumPriceMove { get; }

    [JsonConstructor]
    public MarketVolumeAnalyticsConfiguration(int formatVersion, string formulaVersion,
        MarketVolumeAnchorPolicy anchorPolicy, TimeSpan rollingWindow,
        TimeSpan footprintInterval, TimeSpan cvdRollingWindow, decimal tickSize,
        decimal valueAreaFraction, int maximumInputRecords,
        MarketCvdResetPolicy cvdResetPolicy, decimal? initialCvd,
        decimal? hvnMinimumVolume, decimal? lvnMaximumVolume,
        decimal? divergenceMinimumPriceChange, decimal? divergenceMinimumCvdChange,
        decimal? stackedImbalanceMinimumNormalizedDelta,
        int? stackedImbalanceMinimumConsecutiveBins,
        decimal? exhaustionMaximumDirectionalVolume,
        decimal? exhaustionMinimumPriceMove, decimal? absorptionMinimumVolume,
        decimal? absorptionMaximumPriceMove)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(formatVersion, CurrentFormatVersion);
        ContractGuard.RequireText(formulaVersion, nameof(formulaVersion));
        ContractGuard.RequireDefined(anchorPolicy, nameof(anchorPolicy));
        ContractGuard.RequireDefined(cvdResetPolicy, nameof(cvdResetPolicy));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(rollingWindow, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(footprintInterval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(cvdRollingWindow, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(tickSize, 0m);
        if (valueAreaFraction <= 0m || valueAreaFraction > 1m)
        {
            throw new ArgumentOutOfRangeException(nameof(valueAreaFraction));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumInputRecords);
        if (cvdResetPolicy == MarketCvdResetPolicy.CallerSupplied && initialCvd is null
            || cvdResetPolicy == MarketCvdResetPolicy.ResetAtWindowStart && initialCvd is not null)
        {
            throw new ArgumentException(
                "CVD initial value must match the declared reset policy.", nameof(initialCvd));
        }
        ValidateOptionalNonNegative(lvnMaximumVolume, nameof(lvnMaximumVolume));
        ValidateOptionalNonNegative(hvnMinimumVolume, nameof(hvnMinimumVolume));
        ValidateOptionalNonNegative(divergenceMinimumPriceChange,
            nameof(divergenceMinimumPriceChange));
        ValidateOptionalNonNegative(divergenceMinimumCvdChange,
            nameof(divergenceMinimumCvdChange));
        if ((divergenceMinimumPriceChange is null) != (divergenceMinimumCvdChange is null)
            || (stackedImbalanceMinimumNormalizedDelta is null)
                != (stackedImbalanceMinimumConsecutiveBins is null)
            || (exhaustionMaximumDirectionalVolume is null)
                != (exhaustionMinimumPriceMove is null)
            || (absorptionMinimumVolume is null) != (absorptionMaximumPriceMove is null))
        {
            throw new ArgumentException(
                "Derived hypotheses require complete caller thresholds.");
        }
        ValidateOptionalNormalizedThreshold(stackedImbalanceMinimumNormalizedDelta,
            nameof(stackedImbalanceMinimumNormalizedDelta));
        if (stackedImbalanceMinimumConsecutiveBins is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stackedImbalanceMinimumConsecutiveBins));
        }
        ValidateOptionalNonNegative(exhaustionMaximumDirectionalVolume,
            nameof(exhaustionMaximumDirectionalVolume));
        ValidateOptionalNonNegative(exhaustionMinimumPriceMove,
            nameof(exhaustionMinimumPriceMove));
        ValidateOptionalNonNegative(absorptionMinimumVolume,
            nameof(absorptionMinimumVolume));
        ValidateOptionalNonNegative(absorptionMaximumPriceMove,
            nameof(absorptionMaximumPriceMove));

        FormatVersion = formatVersion;
        FormulaVersion = formulaVersion;
        AnchorPolicy = anchorPolicy;
        RollingWindow = rollingWindow;
        FootprintInterval = footprintInterval;
        CvdRollingWindow = cvdRollingWindow;
        TickSize = tickSize;
        ValueAreaFraction = valueAreaFraction;
        MaximumInputRecords = maximumInputRecords;
        CvdResetPolicy = cvdResetPolicy;
        InitialCvd = initialCvd;
        HvnMinimumVolume = hvnMinimumVolume;
        LvnMaximumVolume = lvnMaximumVolume;
        DivergenceMinimumPriceChange = divergenceMinimumPriceChange;
        DivergenceMinimumCvdChange = divergenceMinimumCvdChange;
        StackedImbalanceMinimumNormalizedDelta = stackedImbalanceMinimumNormalizedDelta;
        StackedImbalanceMinimumConsecutiveBins = stackedImbalanceMinimumConsecutiveBins;
        ExhaustionMaximumDirectionalVolume = exhaustionMaximumDirectionalVolume;
        ExhaustionMinimumPriceMove = exhaustionMinimumPriceMove;
        AbsorptionMinimumVolume = absorptionMinimumVolume;
        AbsorptionMaximumPriceMove = absorptionMaximumPriceMove;
    }

    public MarketVolumeAnalyticsConfiguration(string formulaVersion,
        MarketVolumeAnchorPolicy anchorPolicy, TimeSpan rollingWindow,
        TimeSpan footprintInterval, TimeSpan cvdRollingWindow, decimal tickSize,
        decimal valueAreaFraction, int maximumInputRecords,
        MarketCvdResetPolicy cvdResetPolicy, decimal? initialCvd = null,
        decimal? hvnMinimumVolume = null, decimal? lvnMaximumVolume = null,
        decimal? divergenceMinimumPriceChange = null,
        decimal? divergenceMinimumCvdChange = null,
        decimal? stackedImbalanceMinimumNormalizedDelta = null,
        int? stackedImbalanceMinimumConsecutiveBins = null,
        decimal? exhaustionMaximumDirectionalVolume = null,
        decimal? exhaustionMinimumPriceMove = null, decimal? absorptionMinimumVolume = null,
        decimal? absorptionMaximumPriceMove = null)
        : this(CurrentFormatVersion, formulaVersion, anchorPolicy, rollingWindow,
            footprintInterval, cvdRollingWindow, tickSize, valueAreaFraction,
            maximumInputRecords, cvdResetPolicy, initialCvd, hvnMinimumVolume,
            lvnMaximumVolume, divergenceMinimumPriceChange, divergenceMinimumCvdChange,
            stackedImbalanceMinimumNormalizedDelta, stackedImbalanceMinimumConsecutiveBins,
            exhaustionMaximumDirectionalVolume, exhaustionMinimumPriceMove,
            absorptionMinimumVolume, absorptionMaximumPriceMove)
    {
    }

    private static void ValidateOptionalNormalizedThreshold(decimal? value,
        string parameterName)
    {
        if (value is < 0m or > 1m)
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
    }

    private static void ValidateOptionalNonNegative(decimal? value, string parameterName)
    {
        if (value is < 0m)
        {
            throw new ArgumentOutOfRangeException(parameterName);
        }
    }
}

public sealed record MarketVolumeInput
{
    public InstrumentId InstrumentId { get; }

    public ImmutableValueList<CaptureEnvelope> Records { get; }

    public CausalEventCursor Cursor { get; }

    public MarketVolumeAnchor? Anchor { get; }
    public MarketAbsorptionEvidence? AbsorptionEvidence { get; }

    public MarketFailedAuctionEvidence? FailedAuctionEvidence { get; }

    public string Provenance { get; }
    public UtcTimestamp? CoverageStart { get; }
    public UtcTimestamp? CoverageEndExclusive { get; }

    [JsonConstructor]
    public MarketVolumeInput(InstrumentId instrumentId,
        ImmutableValueList<CaptureEnvelope> records, CausalEventCursor cursor,
        MarketVolumeAnchor? anchor, string provenance,
        MarketAbsorptionEvidence? absorptionEvidence = null,
        MarketFailedAuctionEvidence? failedAuctionEvidence = null,
        UtcTimestamp? coverageStart = null, UtcTimestamp? coverageEndExclusive = null)
        : this(instrumentId, (IEnumerable<CaptureEnvelope>)records, cursor, anchor,
            provenance, absorptionEvidence, failedAuctionEvidence, coverageStart, coverageEndExclusive)
    {
    }

    public MarketVolumeInput(InstrumentId instrumentId, IEnumerable<CaptureEnvelope> records,
        CausalEventCursor cursor, MarketVolumeAnchor? anchor, string provenance,
        MarketAbsorptionEvidence? absorptionEvidence = null,
        MarketFailedAuctionEvidence? failedAuctionEvidence = null,
        UtcTimestamp? coverageStart = null, UtcTimestamp? coverageEndExclusive = null)
    {
        ArgumentNullException.ThrowIfNull(instrumentId);
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(cursor);
        ContractGuard.RequireText(provenance, nameof(provenance));
        CaptureEnvelope[] snapshot = records.ToArray();
        if (snapshot.Any(record => record is null
            || record.Payload is not null && record.Payload.InstrumentId != instrumentId))
        {
            throw new ArgumentException(
                "Market-volume records must be non-null and match the input instrument.",
                nameof(records));
        }

        InstrumentId = instrumentId;
        Records = new ImmutableValueList<CaptureEnvelope>(snapshot);
        Cursor = cursor;
        Anchor = anchor;
        Provenance = provenance;
        AbsorptionEvidence = absorptionEvidence;
        FailedAuctionEvidence = failedAuctionEvidence;
        if ((coverageStart is null) != (coverageEndExclusive is null)
            || coverageStart is not null && coverageStart.Value >= coverageEndExclusive!.Value)
            throw new ArgumentException("Trade coverage must be an explicit increasing interval.");
        CoverageStart = coverageStart;
        CoverageEndExclusive = coverageEndExclusive;
    }
}

public sealed record MarketCvdPoint
{
    public string EventId { get; }

    public UtcTimestamp EventTime { get; }

    public UtcTimestamp AvailabilityTime { get; }

    public long StableSequence { get; }

    public Price Price { get; }

    public Quantity Quantity { get; }

    public TradeSide Side { get; }

    public decimal Delta { get; }

    public decimal CumulativeCvd { get; }

    public decimal RollingCvd { get; }

    [JsonConstructor]
    public MarketCvdPoint(string eventId, UtcTimestamp eventTime,
        UtcTimestamp availabilityTime, long stableSequence, Price price,
        Quantity quantity, TradeSide side, decimal delta, decimal cumulativeCvd,
        decimal rollingCvd)
    {
        ContractGuard.RequireText(eventId, nameof(eventId));
        ArgumentNullException.ThrowIfNull(eventTime);
        ArgumentNullException.ThrowIfNull(availabilityTime);
        ArgumentNullException.ThrowIfNull(price);
        ArgumentNullException.ThrowIfNull(quantity);
        ContractGuard.RequireDefined(side, nameof(side));
        if (stableSequence < 0 || delta == 0m)
        {
            throw new ArgumentException("The CVD point is invalid.");
        }

        EventId = eventId;
        EventTime = eventTime;
        AvailabilityTime = availabilityTime;
        StableSequence = stableSequence;
        Price = price;
        Quantity = quantity;
        Side = side;
        Delta = delta;
        CumulativeCvd = cumulativeCvd;
        RollingCvd = rollingCvd;
    }
}

public sealed record VolumeAtPriceBin
{
    public decimal LowerPrice { get; }

    public decimal UpperPriceExclusive { get; }

    public decimal BuyVolume { get; }

    public decimal SellVolume { get; }

    public decimal TotalVolume { get; }

    public decimal Delta { get; }

    public decimal? Imbalance { get; }

    public int ObservedTradeCount { get; }

    [JsonConstructor]
    public VolumeAtPriceBin(decimal lowerPrice, decimal upperPriceExclusive,
        decimal buyVolume, decimal sellVolume, decimal totalVolume, decimal delta,
        decimal? imbalance, int observedTradeCount)
    {
        if (lowerPrice <= 0m || upperPriceExclusive <= lowerPrice || buyVolume < 0m
            || sellVolume < 0m || totalVolume != buyVolume + sellVolume
            || delta != buyVolume - sellVolume || observedTradeCount < 0
            || totalVolume == 0m && imbalance is not null
            || totalVolume > 0m && imbalance is null)
        {
            throw new ArgumentException("The volume-at-price bin is inconsistent.");
        }

        LowerPrice = lowerPrice;
        UpperPriceExclusive = upperPriceExclusive;
        BuyVolume = buyVolume;
        SellVolume = sellVolume;
        TotalVolume = totalVolume;
        Delta = delta;
        Imbalance = imbalance;
        ObservedTradeCount = observedTradeCount;
    }
}

public sealed record MarketFootprintRow
{
    public UtcTimestamp CandleStart { get; }

    public UtcTimestamp CandleEndExclusive { get; }

    public VolumeAtPriceBin Bin { get; }

    [JsonConstructor]
    public MarketFootprintRow(UtcTimestamp candleStart, UtcTimestamp candleEndExclusive,
        VolumeAtPriceBin bin)
    {
        ArgumentNullException.ThrowIfNull(candleStart);
        ArgumentNullException.ThrowIfNull(candleEndExclusive);
        ArgumentNullException.ThrowIfNull(bin);
        if (candleStart.Value >= candleEndExclusive.Value)
        {
            throw new ArgumentException("A footprint candle must have positive duration.");
        }

        CandleStart = candleStart;
        CandleEndExclusive = candleEndExclusive;
        Bin = bin;
    }
}

public sealed record VolumeNodeHypothesis
{
    public AnalyticsHypothesis Assessment { get; }

    public ImmutableValueList<decimal> Prices { get; }

    [JsonConstructor]
    public VolumeNodeHypothesis(AnalyticsHypothesis assessment,
        ImmutableValueList<decimal> prices)
    {
        ArgumentNullException.ThrowIfNull(assessment);
        ArgumentNullException.ThrowIfNull(prices);
        if (prices.Any(static price => price <= 0m))
        {
            throw new ArgumentException("Node prices must be positive.", nameof(prices));
        }

        Assessment = assessment;
        Prices = new ImmutableValueList<decimal>(prices);
    }
}

public sealed record MarketVolumeAnalysisResult
{
    public const string CurrentAlgorithmVersion = "market-volume-analytics-v1";

    public string AlgorithmVersion { get; }

    public string ConfigurationVersion { get; }

    public CausalEventCursor Cursor { get; }

    public UtcTimestamp WindowStart { get; }

    public UtcTimestamp WindowEndExclusive { get; }

    public AnalyticsQuality Quality { get; }

    public int ObservedTradeCount { get; }

    public int? RawTradeCount { get; }

    public string RawTradeCountUnknownReason { get; }

    public decimal? AggressiveBuyVolume { get; }

    public decimal? AggressiveSellVolume { get; }

    public decimal? VolumeDelta { get; }

    public decimal? NormalizedDelta { get; }

    public decimal? CumulativeVolumeDelta { get; }

    public decimal? RollingCvd { get; }

    public decimal? TradeVwap { get; }

    public decimal? AnchoredVwap { get; }

    public decimal? Poc { get; }

    public decimal? Val { get; }

    public decimal? Vah { get; }

    public ImmutableValueList<MarketCvdPoint> CvdPoints { get; }

    public ImmutableValueList<VolumeAtPriceBin> Profile { get; }

    public ImmutableValueList<MarketFootprintRow> Footprint { get; }

    public VolumeNodeHypothesis Hvn { get; }

    public VolumeNodeHypothesis Lvn { get; }

    public AnalyticsHypothesis CvdDivergence { get; }
    public ImmutableValueList<AnalyticsHypothesis> DerivedHypotheses { get; }

    [JsonConstructor]
    public MarketVolumeAnalysisResult(string algorithmVersion, string configurationVersion,
        CausalEventCursor cursor, UtcTimestamp windowStart, UtcTimestamp windowEndExclusive,
        AnalyticsQuality quality, int observedTradeCount, int? rawTradeCount,
        string rawTradeCountUnknownReason, decimal? aggressiveBuyVolume,
        decimal? aggressiveSellVolume, decimal? volumeDelta, decimal? normalizedDelta,
        decimal? cumulativeVolumeDelta, decimal? rollingCvd, decimal? tradeVwap,
        decimal? anchoredVwap, decimal? poc, decimal? val, decimal? vah,
        ImmutableValueList<MarketCvdPoint> cvdPoints,
        ImmutableValueList<VolumeAtPriceBin> profile,
        ImmutableValueList<MarketFootprintRow> footprint, VolumeNodeHypothesis hvn,
        VolumeNodeHypothesis lvn, AnalyticsHypothesis cvdDivergence,
        ImmutableValueList<AnalyticsHypothesis>? derivedHypotheses = null)
    {
        ContractGuard.RequireText(algorithmVersion, nameof(algorithmVersion));
        ContractGuard.RequireText(configurationVersion, nameof(configurationVersion));
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentNullException.ThrowIfNull(windowStart);
        ArgumentNullException.ThrowIfNull(windowEndExclusive);
        ArgumentNullException.ThrowIfNull(quality);
        ContractGuard.RequireText(rawTradeCountUnknownReason, nameof(rawTradeCountUnknownReason));
        ArgumentOutOfRangeException.ThrowIfNegative(observedTradeCount);
        if (windowStart.Value >= windowEndExclusive.Value && quality.Status == AnalyticsQualityStatus.Ready || rawTradeCount is not null
            || (normalizedDelta is null) != (volumeDelta is null)
            || (volumeDelta is not null && (aggressiveBuyVolume is null
                || aggressiveSellVolume is null)))
        {
            throw new ArgumentException("The market-volume analysis is inconsistent.");
        }

        ArgumentNullException.ThrowIfNull(cvdPoints);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(footprint);
        ArgumentNullException.ThrowIfNull(hvn);
        ArgumentNullException.ThrowIfNull(lvn);
        ArgumentNullException.ThrowIfNull(cvdDivergence);
        derivedHypotheses ??= new ImmutableValueList<AnalyticsHypothesis>([]);
        AlgorithmVersion = algorithmVersion;
        ConfigurationVersion = configurationVersion;
        Cursor = cursor;
        WindowStart = windowStart;
        WindowEndExclusive = windowEndExclusive;
        Quality = quality;
        ObservedTradeCount = observedTradeCount;
        RawTradeCount = rawTradeCount;
        RawTradeCountUnknownReason = rawTradeCountUnknownReason;
        AggressiveBuyVolume = aggressiveBuyVolume;
        AggressiveSellVolume = aggressiveSellVolume;
        VolumeDelta = volumeDelta;
        NormalizedDelta = normalizedDelta;
        CumulativeVolumeDelta = cumulativeVolumeDelta;
        RollingCvd = rollingCvd;
        TradeVwap = tradeVwap;
        AnchoredVwap = anchoredVwap;
        Poc = poc;
        Val = val;
        Vah = vah;
        CvdPoints = new ImmutableValueList<MarketCvdPoint>(cvdPoints);
        Profile = new ImmutableValueList<VolumeAtPriceBin>(profile);
        Footprint = new ImmutableValueList<MarketFootprintRow>(footprint);
        Hvn = hvn;
        Lvn = lvn;
        CvdDivergence = cvdDivergence;
        DerivedHypotheses = derivedHypotheses is null ? new([]) : new(derivedHypotheses);
    }
}

public static class MarketVolumeAnalytics
{
    public static MarketVolumeAnalysisResult Calculate(MarketVolumeInput input,
        MarketVolumeAnalyticsConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(configuration);
        if (input.Records.Count > configuration.MaximumInputRecords)
        {
            throw new ArgumentException("The market-volume input exceeds its configured bound.",
                nameof(input));
        }

        if (!TryResolveWindow(input, configuration, out DateTimeOffset start,
            out DateTimeOffset end, out List<string> windowReasons))
        {
            return Empty(input, configuration, windowReasons, AnalyticsQualityStatus.Unavailable,
                start, end);
        }

        try
        {
            return CalculateCore(input, configuration, start, end, windowReasons);
        }
        catch (OverflowException)
        {
            return Empty(input, configuration, ["decimal-overflow"],
                AnalyticsQualityStatus.ArithmeticOverflow, start, end);
        }
    }

    private static MarketVolumeAnalysisResult CalculateCore(MarketVolumeInput input,
        MarketVolumeAnalyticsConfiguration configuration, DateTimeOffset start,
        DateTimeOffset end, List<string> reasons)
    {
        CaptureEnvelope[] eligible = input.Records
            .Where(record => AnalyticsSupport.IsEligible(record, input.Cursor))
            .ToArray();
        AnalyticsSupport.AddCaptureQualityReasons(eligible, reasons);
        if (AnalyticsSupport.IsOutOfOrder(eligible))
        {
            reasons.Add("out-of-order-input");
        }
        if (input.CoverageStart is null || input.CoverageEndExclusive is null
            || input.CoverageStart.Value > start || input.CoverageEndExclusive.Value < end)
            reasons.Add("trade-coverage-insufficient");

        TradeEntry[] trades = SelectTrades(eligible, start, end, reasons);
        if (trades.Length == 0)
        {
            reasons.Add("trade-coverage-missing");
            return Empty(input, configuration, reasons, AnalyticsQualityStatus.InsufficientCoverage,
                start, end);
        }

        MarketCvdPoint[] cvdPoints = BuildCvdPoints(trades, configuration);
        decimal buy = checked(trades.Where(static entry => entry.Trade.Side == TradeSide.Buy)
            .Sum(static entry => entry.Trade.Quantity.Value));
        decimal sell = checked(trades.Where(static entry => entry.Trade.Side == TradeSide.Sell)
            .Sum(static entry => entry.Trade.Quantity.Value));
        decimal total = checked(buy + sell);
        decimal delta = checked(buy - sell);
        decimal normalized = delta / total;
        decimal vwap = checked(trades.Sum(static entry => entry.Trade.Price.Value
            * entry.Trade.Quantity.Value)) / total;
        VolumeAtPriceBin[] profile = BuildProfile(trades, configuration.TickSize);
        (decimal? poc, decimal? val, decimal? vah) = ValueArea(profile,
            configuration.ValueAreaFraction);
        MarketFootprintRow[] footprint = BuildFootprint(trades, configuration);
        VolumeNodeHypothesis hvn = BuildNodes("hvn", profile,
            configuration.HvnMinimumVolume, static (value, threshold) => value >= threshold);
        VolumeNodeHypothesis lvn = BuildNodes("lvn", profile,
            configuration.LvnMaximumVolume, static (value, threshold) => value <= threshold);
        AnalyticsHypothesis divergence = BuildDivergence(trades, cvdPoints, configuration);
        AnalyticsHypothesis[] derivedHypotheses = BuildDerivedHypotheses(trades,
            footprint, input, configuration);
        AnalyticsQuality quality = AnalyticsSupport.BuildQuality(reasons, hasData: true);

        return new MarketVolumeAnalysisResult(MarketVolumeAnalysisResult.CurrentAlgorithmVersion,
            configuration.FormulaVersion, input.Cursor, new UtcTimestamp(start),
            new UtcTimestamp(end), quality, trades.Length, null,
            "raw-trade-count-unknown-source-semantics", buy, sell, delta, normalized,
            cvdPoints[^1].CumulativeCvd, cvdPoints[^1].RollingCvd, vwap, vwap, poc, val, vah,
            new ImmutableValueList<MarketCvdPoint>(cvdPoints),
            new ImmutableValueList<VolumeAtPriceBin>(profile),
            new ImmutableValueList<MarketFootprintRow>(footprint), hvn, lvn, divergence,
            new ImmutableValueList<AnalyticsHypothesis>(derivedHypotheses));
    }
    private static AnalyticsHypothesis[] BuildDerivedHypotheses(TradeEntry[] trades,
        MarketFootprintRow[] footprint, MarketVolumeInput input,
        MarketVolumeAnalyticsConfiguration configuration)
    {
        return
        [
            BuildStackedImbalance(footprint, configuration),
            BuildExhaustion(trades, configuration),
            BuildAbsorption(trades, input, configuration),
            BuildFailedAuction(input)
        ];
    }

    private static AnalyticsHypothesis BuildStackedImbalance(
        MarketFootprintRow[] footprint, MarketVolumeAnalyticsConfiguration configuration)
    {
        if (configuration.StackedImbalanceMinimumNormalizedDelta is not decimal minimum
            || configuration.StackedImbalanceMinimumConsecutiveBins is not int required)
        {
            return AnalyticsHypothesis.Unknown("stacked-imbalance",
                "stacked-imbalance-threshold-unknown");
        }

        foreach (IGrouping<DateTimeOffset, MarketFootprintRow> candle in footprint
            .GroupBy(static row => row.CandleStart.Value))
        {
            int run = 0;
            int sign = 0;
            foreach (MarketFootprintRow row in candle.OrderBy(
                static value => value.Bin.LowerPrice))
            {
                if (row.Bin.Imbalance is not decimal imbalance
                    || Math.Abs(imbalance) < minimum || row.Bin.Delta == 0m)
                {
                    run = 0;
                    sign = 0;
                    continue;
                }

                int currentSign = row.Bin.Delta > 0m ? 1 : -1;
                run = sign == currentSign ? run + 1 : 1;
                sign = currentSign;
                if (run >= required)
                {
                    return new AnalyticsHypothesis("stacked-imbalance",
                        AnalyticsHypothesisState.Observed,
                        currentSign > 0 ? "buy" : "sell",
                        new ImmutableValueList<string>(["consecutive-bin-rule-met"]));
                }
            }
        }

        return new AnalyticsHypothesis("stacked-imbalance",
            AnalyticsHypothesisState.NotObserved, null,
            new ImmutableValueList<string>(["consecutive-bin-rule-not-met"]));
    }

    private static AnalyticsHypothesis BuildExhaustion(TradeEntry[] trades,
        MarketVolumeAnalyticsConfiguration configuration)
    {
        if (configuration.ExhaustionMaximumDirectionalVolume is not decimal maximum
            || configuration.ExhaustionMinimumPriceMove is not decimal minimum)
        {
            return AnalyticsHypothesis.Unknown("exhaustion", "exhaustion-threshold-unknown");
        }

        decimal move = Math.Abs(trades[^1].Trade.Price.Value - trades[0].Trade.Price.Value);
        bool observed = move >= minimum && trades[^1].Trade.Quantity.Value <= maximum;
        return new AnalyticsHypothesis("exhaustion",
            observed ? AnalyticsHypothesisState.Observed : AnalyticsHypothesisState.NotObserved,
            null, new ImmutableValueList<string>([observed
                ? "edge-volume-and-move-rule-met" : "edge-volume-and-move-rule-not-met"]));
    }

    private static AnalyticsHypothesis BuildAbsorption(TradeEntry[] trades,
        MarketVolumeInput input, MarketVolumeAnalyticsConfiguration configuration)
    {
        if (configuration.AbsorptionMinimumVolume is not decimal minimum
            || configuration.AbsorptionMaximumPriceMove is not decimal maximum)
        {
            return AnalyticsHypothesis.Unknown("absorption", "absorption-threshold-unknown");
        }

        MarketAbsorptionEvidence? evidence = input.AbsorptionEvidence;
        if (evidence is null)
        {
            return AnalyticsHypothesis.Unknown("absorption",
                "absorption-structural-location-or-reaction-unknown");
        }

        DateTimeOffset asOf = input.Cursor.AsOf.Value;
        if (evidence.StructuralLocationAvailability.Value > asOf
            || evidence.ReactionAvailabilityTime.Value > asOf
            || evidence.ReactionConfirmedTime.Value <= trades[^1].Trade.EventTime.Value)
        {
            return AnalyticsHypothesis.Unknown("absorption",
                "absorption-evidence-not-causally-confirmed");
        }

        decimal volume = checked(trades.Sum(static entry => entry.Trade.Quantity.Value));
        decimal move = Math.Abs(trades[^1].Trade.Price.Value - trades[0].Trade.Price.Value);
        bool observed = volume >= minimum && move <= maximum
            && evidence.ReactionPriceMove > 0m;
        return new AnalyticsHypothesis("absorption",
            observed ? AnalyticsHypothesisState.Observed : AnalyticsHypothesisState.NotObserved,
            null, new ImmutableValueList<string>([observed
                ? "aggressive-volume-limited-move-location-reaction-rule-met"
                : "aggressive-volume-limited-move-location-reaction-rule-not-met"]));
    }

    private static AnalyticsHypothesis BuildFailedAuction(MarketVolumeInput input)
    {
        MarketFailedAuctionEvidence? evidence = input.FailedAuctionEvidence;
        if (evidence is null)
        {
            return AnalyticsHypothesis.Unknown("failed-auction",
                "failed-auction-evidence-unknown");
        }

        DateTimeOffset asOf = input.Cursor.AsOf.Value;
        if (evidence.BreakoutAvailabilityTime.Value > asOf
            || evidence.ReactionAvailabilityTime.Value > asOf)
        {
            return AnalyticsHypothesis.Unknown("failed-auction",
                "failed-auction-evidence-not-causally-available");
        }

        bool crossedAbove = evidence.BreakoutPrice > evidence.ReferencePrice
            && evidence.ReactionPrice <= evidence.ReferencePrice;
        bool crossedBelow = evidence.BreakoutPrice < evidence.ReferencePrice
            && evidence.ReactionPrice >= evidence.ReferencePrice;
        bool observed = crossedAbove || crossedBelow;
        return new AnalyticsHypothesis("failed-auction",
            observed ? AnalyticsHypothesisState.Observed : AnalyticsHypothesisState.NotObserved,
            crossedAbove ? "above-reference" : crossedBelow ? "below-reference" : null,
            new ImmutableValueList<string>([observed
                ? "breakout-rejection-rule-met" : "breakout-rejection-rule-not-met"]));
    }



    private sealed record TradeEntry(Trade Trade, UtcTimestamp AvailabilityTime,
        long StableSequence);

    private static TradeEntry[] SelectTrades(CaptureEnvelope[] eligible,
        DateTimeOffset start, DateTimeOffset end, List<string> reasons)
    {
        TradeEntry[] candidates = eligible
            .Where(static record => record.Payload is Trade)
            .Select(static record => new TradeEntry((Trade)record.Payload!,
                record.AvailabilityTime, record.StableSequence))
            .Where(entry => entry.Trade.EventTime.Value >= start
                && entry.Trade.EventTime.Value <= end)
            .ToArray();
        Dictionary<string, TradeEntry> selected = new(StringComparer.Ordinal);
        foreach (TradeEntry entry in candidates
            .OrderBy(static value => value.Trade.EventId, StringComparer.Ordinal)
            .ThenBy(static value => value.StableSequence))
        {
            if (!selected.TryGetValue(entry.Trade.EventId, out TradeEntry? existing))
            {
                selected.Add(entry.Trade.EventId, entry);
            }
            else if (existing.Trade == entry.Trade)
            {
                reasons.Add($"duplicate-trade:{entry.Trade.EventId}");
                if (entry.StableSequence < existing.StableSequence)
                {
                    selected[entry.Trade.EventId] = entry;
                }
            }
            else
            {
                reasons.Add($"conflict-trade:{entry.Trade.EventId}");
                if (string.Compare(CoreJsonSerializer.Serialize(entry.Trade),
                    CoreJsonSerializer.Serialize(existing.Trade), StringComparison.Ordinal) < 0)
                {
                    selected[entry.Trade.EventId] = entry;
                }
            }
        }

        return selected.Values
            .OrderBy(static entry => entry.Trade.EventTime.Value)
            .ThenBy(static entry => entry.StableSequence)
            .ThenBy(static entry => entry.Trade.EventId, StringComparer.Ordinal)
            .ToArray();
    }

    private static MarketCvdPoint[] BuildCvdPoints(TradeEntry[] trades,
        MarketVolumeAnalyticsConfiguration configuration)
    {
        decimal cumulative = configuration.InitialCvd ?? 0m;
        MarketCvdPoint[] points = new MarketCvdPoint[trades.Length];
        decimal rolling = 0m;
        int first = 0;
        for (int index = 0; index < trades.Length; index++)
        {
            TradeEntry entry = trades[index];
            Trade trade = entry.Trade;
            decimal delta = trade.Side == TradeSide.Buy
                ? trade.Quantity.Value : checked(-trade.Quantity.Value);
            cumulative = checked(cumulative + delta);
            DateTimeOffset rollingStart = trade.EventTime.Value - configuration.CvdRollingWindow;
            rolling = checked(rolling + delta);
            while (first < index && trades[first].Trade.EventTime.Value < rollingStart)
            {
                Trade expired = trades[first++].Trade;
                rolling = checked(rolling - (expired.Side == TradeSide.Buy ? expired.Quantity.Value : -expired.Quantity.Value));
            }
            points[index] = new MarketCvdPoint(trade.EventId, trade.EventTime,
                entry.AvailabilityTime, entry.StableSequence, trade.Price, trade.Quantity,
                trade.Side, delta, cumulative, rolling);
        }

        return points;
    }

    private static VolumeAtPriceBin[] BuildProfile(TradeEntry[] trades, decimal tickSize)
    {
        Dictionary<decimal, (decimal Buy, decimal Sell, int Count)> bins = [];
        foreach (TradeEntry entry in trades)
        {
            Trade trade = entry.Trade;
            decimal lower = decimal.Truncate(trade.Price.Value / tickSize) * tickSize;
            (decimal Buy, decimal Sell, int Count) value =
                bins.TryGetValue(lower, out (decimal Buy, decimal Sell, int Count) current)
                    ? current : (0m, 0m, 0);
            value = trade.Side == TradeSide.Buy
                ? (checked(value.Buy + trade.Quantity.Value), value.Sell, value.Count + 1)
                : (value.Buy, checked(value.Sell + trade.Quantity.Value), value.Count + 1);
            bins[lower] = value;
        }

        return bins.OrderBy(static pair => pair.Key)
            .Select(pair =>
            {
                decimal total = checked(pair.Value.Buy + pair.Value.Sell);
                decimal delta = checked(pair.Value.Buy - pair.Value.Sell);
                return new VolumeAtPriceBin(pair.Key, checked(pair.Key + tickSize),
                    pair.Value.Buy, pair.Value.Sell, total, delta,
                    total == 0m ? null : delta / total, pair.Value.Count);
            }).ToArray();
    }


    private static (decimal? Poc, decimal? Val, decimal? Vah) ValueArea(
        VolumeAtPriceBin[] profile, decimal fraction)
    {
        if (profile.Length == 0)
        {
            return (null, null, null);
        }

        int pocIndex = 0;
        decimal total = 0m;
        for (int index = 0; index < profile.Length; index++)
        {
            total = checked(total + profile[index].TotalVolume);
            if (profile[index].TotalVolume > profile[pocIndex].TotalVolume)
            {
                pocIndex = index;
            }
        }

        decimal target = checked(total * fraction);
        decimal covered = profile[pocIndex].TotalVolume;
        int low = pocIndex;
        int high = pocIndex;
        while (covered < target && (low > 0 || high < profile.Length - 1))
        {
            decimal left = low > 0 ? profile[low - 1].TotalVolume : decimal.MinValue;
            decimal right = high < profile.Length - 1
                ? profile[high + 1].TotalVolume : decimal.MinValue;
            if (left >= right && low > 0)
            {
                low--;
                covered = checked(covered + profile[low].TotalVolume);
            }
            else if (high < profile.Length - 1)
            {
                high++;
                covered = checked(covered + profile[high].TotalVolume);
            }
            else
            {
                break;
            }
        }

        return (profile[pocIndex].LowerPrice, profile[low].LowerPrice,
            profile[high].UpperPriceExclusive);
    }

    private static MarketFootprintRow[] BuildFootprint(TradeEntry[] trades,
        MarketVolumeAnalyticsConfiguration configuration)
    {
        Dictionary<(DateTimeOffset Candle, decimal Price), (decimal Buy, decimal Sell, int Count)> rows = [];
        foreach (TradeEntry entry in trades)
        {
            Trade trade = entry.Trade;
            DateTimeOffset candle = AnalyticsSupport.FloorUtc(trade.EventTime.Value,
                configuration.FootprintInterval);
            decimal price = decimal.Truncate(trade.Price.Value / configuration.TickSize)
                * configuration.TickSize;
            (decimal Buy, decimal Sell, int Count) value =
                rows.TryGetValue((candle, price),
                    out (decimal Buy, decimal Sell, int Count) current)
                    ? current : (0m, 0m, 0);
            value = trade.Side == TradeSide.Buy
                ? (checked(value.Buy + trade.Quantity.Value), value.Sell, value.Count + 1)
                : (value.Buy, checked(value.Sell + trade.Quantity.Value), value.Count + 1);
            rows[(candle, price)] = value;
        }

        return rows.OrderBy(static row => row.Key.Candle).ThenBy(static row => row.Key.Price)
            .Select(row =>
            {
                decimal total = checked(row.Value.Buy + row.Value.Sell);
                decimal delta = checked(row.Value.Buy - row.Value.Sell);
                VolumeAtPriceBin bin = new(row.Key.Price,
                    checked(row.Key.Price + configuration.TickSize), row.Value.Buy,
                    row.Value.Sell, total, delta, total == 0m ? null : delta / total,
                    row.Value.Count);
                return new MarketFootprintRow(new UtcTimestamp(row.Key.Candle),
                    new UtcTimestamp(row.Key.Candle + configuration.FootprintInterval), bin);
            }).ToArray();
    }

    private static VolumeNodeHypothesis BuildNodes(string name, VolumeAtPriceBin[] profile,
        decimal? threshold, Func<decimal, decimal, bool> predicate)
    {
        if (threshold is null)
        {
            return new VolumeNodeHypothesis(AnalyticsHypothesis.Unknown(name,
                $"{name}-threshold-unknown"), new ImmutableValueList<decimal>([]));
        }

        decimal[] prices = profile.Where(item => predicate(item.TotalVolume, threshold.Value))
            .Select(static item => item.LowerPrice).ToArray();
        AnalyticsHypothesisState state = prices.Length == 0
            ? AnalyticsHypothesisState.NotObserved : AnalyticsHypothesisState.Observed;
        return new VolumeNodeHypothesis(new AnalyticsHypothesis(name, state, null,
            new ImmutableValueList<string>([state == AnalyticsHypothesisState.Observed
                ? $"{name}-threshold-met" : $"{name}-threshold-not-met"])),
            new ImmutableValueList<decimal>(prices));
    }

    private static AnalyticsHypothesis BuildDivergence(TradeEntry[] trades,
        MarketCvdPoint[] points, MarketVolumeAnalyticsConfiguration configuration)
    {
        if (configuration.DivergenceMinimumPriceChange is not decimal minimumPrice
            || configuration.DivergenceMinimumCvdChange is not decimal minimumCvd)
        {
            return AnalyticsHypothesis.Unknown("cvd-divergence", "cvd-divergence-threshold-unknown");
        }

        decimal priceChange = checked(trades[^1].Trade.Price.Value
            - trades[0].Trade.Price.Value);
        decimal cvdChange = checked(points[^1].CumulativeCvd - points[0].CumulativeCvd);
        if (Math.Abs(priceChange) < minimumPrice || Math.Abs(cvdChange) < minimumCvd)
        {
            return new AnalyticsHypothesis("cvd-divergence",
                AnalyticsHypothesisState.NotObserved, null,
                new ImmutableValueList<string>(["cvd-divergence-threshold-not-met"]));
        }

        string? classification = priceChange < 0m && cvdChange > 0m ? "bullish"
            : priceChange > 0m && cvdChange < 0m ? "bearish" : null;
        if (classification is null)
        {
            return new AnalyticsHypothesis("cvd-divergence",
                AnalyticsHypothesisState.NotObserved, null,
                new ImmutableValueList<string>(["cvd-and-price-move-aligned"]));
        }

        return new AnalyticsHypothesis("cvd-divergence", AnalyticsHypothesisState.Observed,
            classification, new ImmutableValueList<string>(["declared-divergence-rule-met"]));
    }

    private static bool TryResolveWindow(MarketVolumeInput input,
        MarketVolumeAnalyticsConfiguration configuration, out DateTimeOffset start,
        out DateTimeOffset end, out List<string> reasons)
    {
        end = input.Cursor.AsOf.Value;
        reasons = [];
        start = configuration.AnchorPolicy switch
        {
            MarketVolumeAnchorPolicy.UtcDay => new DateTimeOffset(end.UtcDateTime.Date,
                TimeSpan.Zero),
            MarketVolumeAnchorPolicy.Rolling => end - configuration.RollingWindow,
            MarketVolumeAnchorPolicy.Caller when input.Anchor is not null => input.Anchor.Start.Value,
            _ => end
        };
        if (configuration.AnchorPolicy == MarketVolumeAnchorPolicy.Caller)
        {
            if (input.Anchor is null)
            {
                reasons.Add("caller-anchor-missing");
            }
            else if (input.Anchor.AvailabilityTime.Value > end)
            {
                reasons.Add("anchor-not-causally-available");
            }
        }

        if (start >= end)
        {
            reasons.Add("volume-window-invalid");
        }

        return reasons.Count == 0;
    }

    private static MarketVolumeAnalysisResult Empty(MarketVolumeInput input,
        MarketVolumeAnalyticsConfiguration configuration, IEnumerable<string> reasons,
        AnalyticsQualityStatus status, DateTimeOffset start, DateTimeOffset end)
    {
        List<string> stableReasons = AnalyticsSupport.StableReasons(reasons).ToList();
        if (stableReasons.Count == 0)
        {
            stableReasons.Add("analytics-unavailable");
        }

        AnalyticsQuality quality = new(status, new ImmutableValueList<string>(stableReasons));
        VolumeNodeHypothesis unknownHvn = new(AnalyticsHypothesis.Unknown("hvn",
            "hvn-coverage-unknown"), new ImmutableValueList<decimal>([]));
        VolumeNodeHypothesis unknownLvn = new(AnalyticsHypothesis.Unknown("lvn",
            "lvn-coverage-unknown"), new ImmutableValueList<decimal>([]));
        return new MarketVolumeAnalysisResult(MarketVolumeAnalysisResult.CurrentAlgorithmVersion,
            configuration.FormulaVersion, input.Cursor, new UtcTimestamp(start),
            new UtcTimestamp(end), quality, 0, null,
            "raw-trade-count-unknown-source-semantics", null, null, null, null, null,
            null, null, null, null, null, null,
            new ImmutableValueList<MarketCvdPoint>([]),
            new ImmutableValueList<VolumeAtPriceBin>([]),
            new ImmutableValueList<MarketFootprintRow>([]), unknownHvn, unknownLvn,
            AnalyticsHypothesis.Unknown("cvd-divergence", "cvd-coverage-unknown"));
    }
}

internal static class AnalyticsSupport
{
    public static bool IsEligible(CaptureEnvelope record, CausalEventCursor cursor) =>
        record.EventTime.Value <= cursor.AsOf.Value
        && record.AvailabilityTime.Value <= cursor.AsOf.Value
        && record.StableSequence <= cursor.MaxStableSequence;

    public static bool IsOutOfOrder(IEnumerable<CaptureEnvelope> records)
    {
        long previous = -1;
        foreach (CaptureEnvelope record in records)
        {
            if (record.StableSequence < previous)
            {
                return true;
            }

            previous = record.StableSequence;
        }

        return false;
    }

    public static void AddCaptureQualityReasons(IEnumerable<CaptureEnvelope> records,
        List<string> reasons)
    {
        foreach (CaptureEnvelope record in records)
        {
            if (record.Diagnostic is not CaptureDiagnostic diagnostic)
            {
                continue;
            }

            string code = diagnostic.Code.ToLowerInvariant();
            if (code.Contains("gap", StringComparison.Ordinal))
            {
                reasons.Add("capture-sequence-gap");
            }
            else if (code.Contains("conflict", StringComparison.Ordinal))
            {
                reasons.Add("capture-conflict");
            }
        }
    }

    public static AnalyticsQuality BuildQuality(IEnumerable<string> reasons, bool hasData)
    {
        List<string> stable = StableReasons(reasons).ToList();
        AnalyticsQualityStatus status = stable.Any(static reason => reason.Contains("overflow",
                StringComparison.Ordinal)) ? AnalyticsQualityStatus.ArithmeticOverflow
            : stable.Any(static reason => reason.Contains("configuration-unknown",
                StringComparison.Ordinal)) ? AnalyticsQualityStatus.UnknownConfiguration
            : stable.Any(static reason => reason.Contains("unavailable",
                StringComparison.Ordinal)
                || reason.Contains("zero-denominator", StringComparison.Ordinal))
                ? AnalyticsQualityStatus.Unavailable
            : stable.Any(static reason => reason.Contains("conflict", StringComparison.Ordinal))
                ? AnalyticsQualityStatus.Conflict
            : stable.Any(static reason => reason.Contains("gap", StringComparison.Ordinal))
                ? AnalyticsQualityStatus.SequenceGap
            : stable.Any(static reason => reason.Contains("duplicate", StringComparison.Ordinal))
                ? AnalyticsQualityStatus.Duplicate
            : stable.Any(static reason => reason.Contains("out-of-order",
                StringComparison.Ordinal)) ? AnalyticsQualityStatus.OutOfOrder
            : stable.Any(static reason => reason.Contains("stale", StringComparison.Ordinal)) ? AnalyticsQualityStatus.Stale
            : stable.Any(static reason => reason.Contains("coverage-insufficient",
                StringComparison.Ordinal)
                || reason.Contains("coverage-missing", StringComparison.Ordinal)
                || reason.Contains("history-insufficient", StringComparison.Ordinal)
                || reason.Contains("price-coverage-missing", StringComparison.Ordinal))
                ? AnalyticsQualityStatus.InsufficientCoverage
            : hasData ? AnalyticsQualityStatus.Ready : AnalyticsQualityStatus.InsufficientCoverage;
        if (!hasData && status == AnalyticsQualityStatus.Ready)
        {
            status = AnalyticsQualityStatus.InsufficientCoverage;
        }

        if (stable.Count == 0 && !hasData)
        {
            stable.Add("analytics-coverage-missing");
        }

        return new AnalyticsQuality(status, new ImmutableValueList<string>(stable));
    }

    public static IEnumerable<string> StableReasons(IEnumerable<string> reasons) => reasons
        .Where(static reason => !string.IsNullOrWhiteSpace(reason))
        .Distinct(StringComparer.Ordinal)
        .OrderBy(static reason => reason, StringComparer.Ordinal);

    public static DateTimeOffset FloorUtc(DateTimeOffset value, TimeSpan interval)
    {
        long ticks = value.UtcDateTime.Ticks;
        long intervalTicks = interval.Ticks;
        long bucket = ticks - ticks % intervalTicks;
        return new DateTimeOffset(new DateTime(bucket, DateTimeKind.Utc));
    }
}
