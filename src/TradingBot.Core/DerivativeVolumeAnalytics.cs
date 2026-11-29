using System.Text.Json.Serialization;

namespace TradingBot.Core;

public enum FundingSemanticKind
{
    Realized,
    Forecast,
    Unknown
}

public enum PriceOiRelationship
{
    PriceUpOiUp,
    PriceUpOiDown,
    PriceDownOiUp,
    PriceDownOiDown,
    PriceFlat,
    Unknown
}

public sealed record DerivativeVolumeAnalyticsConfiguration
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; }

    public string FormulaVersion { get; }

    public LaneBInputConfiguration? LaneBConfiguration { get; }

    public TimeSpan RollingWindow { get; }

    public int MaximumInputRecords { get; }

    public decimal LiquidationClusterPriceBinSize { get; }

    public int? MinimumLiquidationClusterCount { get; }

    public decimal? MinimumLiquidationClusterQuantity { get; }

    public string? RealizedFundingKind { get; }

    public string? ForecastFundingKind { get; }

    [JsonConstructor]
    public DerivativeVolumeAnalyticsConfiguration(int formatVersion, string formulaVersion,
        LaneBInputConfiguration? laneBConfiguration, TimeSpan rollingWindow,
        int maximumInputRecords, decimal liquidationClusterPriceBinSize,
        int? minimumLiquidationClusterCount, decimal? minimumLiquidationClusterQuantity,
        string? realizedFundingKind, string? forecastFundingKind)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(formatVersion, CurrentFormatVersion);
        ContractGuard.RequireText(formulaVersion, nameof(formulaVersion));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(rollingWindow, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumInputRecords);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(liquidationClusterPriceBinSize, 0m);
        if (minimumLiquidationClusterCount is <= 0
            || minimumLiquidationClusterQuantity is < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumLiquidationClusterCount));
        }

        ValidateOptionalText(realizedFundingKind, nameof(realizedFundingKind));
        ValidateOptionalText(forecastFundingKind, nameof(forecastFundingKind));
        if (realizedFundingKind is not null && realizedFundingKind == forecastFundingKind)
        {
            throw new ArgumentException(
                "Realized and forecast funding kinds must be distinct.",
                nameof(forecastFundingKind));
        }

        FormatVersion = formatVersion;
        FormulaVersion = formulaVersion;
        LaneBConfiguration = laneBConfiguration;
        RollingWindow = rollingWindow;
        MaximumInputRecords = maximumInputRecords;
        LiquidationClusterPriceBinSize = liquidationClusterPriceBinSize;
        MinimumLiquidationClusterCount = minimumLiquidationClusterCount;
        MinimumLiquidationClusterQuantity = minimumLiquidationClusterQuantity;
        RealizedFundingKind = realizedFundingKind;
        ForecastFundingKind = forecastFundingKind;
    }

    public DerivativeVolumeAnalyticsConfiguration(string formulaVersion,
        LaneBInputConfiguration? laneBConfiguration, TimeSpan rollingWindow,
        int maximumInputRecords, decimal liquidationClusterPriceBinSize,
        int? minimumLiquidationClusterCount = null,
        decimal? minimumLiquidationClusterQuantity = null,
        string? realizedFundingKind = null, string? forecastFundingKind = null)
        : this(CurrentFormatVersion, formulaVersion, laneBConfiguration, rollingWindow,
            maximumInputRecords, liquidationClusterPriceBinSize,
            minimumLiquidationClusterCount, minimumLiquidationClusterQuantity,
            realizedFundingKind, forecastFundingKind)
    {
    }

    private static void ValidateOptionalText(string? value, string parameterName)
    {
        if (value is not null && string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("An optional funding kind cannot be blank.", parameterName);
        }
    }
}

public sealed record DerivativeVolumeInput
{
    public InstrumentId InstrumentId { get; }

    public LaneBInput LaneB { get; }

    public ImmutableValueList<LaneBLiquidationObservation> Liquidations { get; }

    public ImmutableValueList<CaptureEnvelope> PriceRecords { get; }

    public CausalEventCursor Cursor { get; }

    public string Provenance { get; }

    [JsonConstructor]
    public DerivativeVolumeInput(InstrumentId instrumentId, LaneBInput laneB,
        ImmutableValueList<LaneBLiquidationObservation> liquidations,
        ImmutableValueList<CaptureEnvelope> priceRecords, CausalEventCursor cursor,
        string provenance)
        : this(instrumentId, laneB, (IEnumerable<LaneBLiquidationObservation>)liquidations,
            (IEnumerable<CaptureEnvelope>)priceRecords, cursor, provenance)
    {
    }

    public DerivativeVolumeInput(InstrumentId instrumentId, LaneBInput laneB,
        IEnumerable<LaneBLiquidationObservation> liquidations,
        IEnumerable<CaptureEnvelope> priceRecords, CausalEventCursor cursor,
        string provenance)
    {
        ArgumentNullException.ThrowIfNull(instrumentId);
        ArgumentNullException.ThrowIfNull(laneB);
        ArgumentNullException.ThrowIfNull(liquidations);
        ArgumentNullException.ThrowIfNull(priceRecords);
        ArgumentNullException.ThrowIfNull(cursor);
        ContractGuard.RequireText(provenance, nameof(provenance));
        LaneBLiquidationObservation[] liquidationSnapshot = liquidations.ToArray();
        CaptureEnvelope[] priceSnapshot = priceRecords.ToArray();
        if (liquidationSnapshot.Any(item => item is null
                || item.InstrumentId != instrumentId)
            || priceSnapshot.Any(item => item is null
                || item.Payload is not null && item.Payload.InstrumentId != instrumentId)
            || laneB.InstrumentId != instrumentId)
        {
            throw new ArgumentException(
                "Derivative input records must match the input instrument.", nameof(instrumentId));
        }

        InstrumentId = instrumentId;
        LaneB = laneB;
        Liquidations = new ImmutableValueList<LaneBLiquidationObservation>(liquidationSnapshot);
        PriceRecords = new ImmutableValueList<CaptureEnvelope>(priceSnapshot);
        Cursor = cursor;
        Provenance = provenance;
    }
}

public sealed record DerivativeOpenInterestPoint
{
    public string EventId { get; }

    public UtcTimestamp EventTime { get; }

    public UtcTimestamp AvailabilityTime { get; }

    public long StableSequence { get; }

    public decimal OpenInterest { get; }

    public decimal? Delta { get; }

    public decimal? NormalizedChange { get; }

    public decimal? RollingDelta { get; }

    public decimal? Price { get; }

    public PriceOiRelationship PriceRelationship { get; }

    [JsonConstructor]
    public DerivativeOpenInterestPoint(string eventId, UtcTimestamp eventTime,
        UtcTimestamp availabilityTime, long stableSequence, decimal openInterest,
        decimal? delta, decimal? normalizedChange, decimal? rollingDelta, decimal? price,
        PriceOiRelationship priceRelationship)
    {
        ContractGuard.RequireText(eventId, nameof(eventId));
        ArgumentNullException.ThrowIfNull(eventTime);
        ArgumentNullException.ThrowIfNull(availabilityTime);
        ContractGuard.RequireDefined(priceRelationship, nameof(priceRelationship));
        if (stableSequence < 0 || openInterest < 0m)
        {
            throw new ArgumentException("The open-interest point is invalid.");
        }

        EventId = eventId;
        EventTime = eventTime;
        AvailabilityTime = availabilityTime;
        StableSequence = stableSequence;
        OpenInterest = openInterest;
        Delta = delta;
        NormalizedChange = normalizedChange;
        RollingDelta = rollingDelta;
        Price = price;
        PriceRelationship = priceRelationship;
    }
}

public sealed record DerivativeFundingPoint
{
    public string EventId { get; }

    public UtcTimestamp EventTime { get; }

    public UtcTimestamp AvailabilityTime { get; }

    public long StableSequence { get; }

    public decimal FundingRate { get; }

    public string FundingKind { get; }

    public FundingSemanticKind SemanticKind { get; }

    [JsonConstructor]
    public DerivativeFundingPoint(string eventId, UtcTimestamp eventTime,
        UtcTimestamp availabilityTime, long stableSequence, decimal fundingRate,
        string fundingKind, FundingSemanticKind semanticKind)
    {
        ContractGuard.RequireText(eventId, nameof(eventId));
        ArgumentNullException.ThrowIfNull(eventTime);
        ArgumentNullException.ThrowIfNull(availabilityTime);
        ContractGuard.RequireText(fundingKind, nameof(fundingKind));
        ContractGuard.RequireDefined(semanticKind, nameof(semanticKind));
        if (stableSequence < 0)
        {
            throw new ArgumentException("The funding point is invalid.");
        }

        EventId = eventId;
        EventTime = eventTime;
        AvailabilityTime = availabilityTime;
        StableSequence = stableSequence;
        FundingRate = fundingRate;
        FundingKind = fundingKind;
        SemanticKind = semanticKind;
    }
}

public sealed record LiquidationCluster
{
    public decimal LowerPrice { get; }

    public decimal UpperPriceExclusive { get; }

    public decimal BuyVolume { get; }

    public decimal SellVolume { get; }

    public decimal TotalVolume { get; }

    public decimal? Imbalance { get; }

    public int ObservedCount { get; }

    public AnalyticsHypothesis Assessment { get; }

    [JsonConstructor]
    public LiquidationCluster(decimal lowerPrice, decimal upperPriceExclusive,
        decimal buyVolume, decimal sellVolume, decimal totalVolume, decimal? imbalance,
        int observedCount, AnalyticsHypothesis assessment)
    {
        if (lowerPrice <= 0m || upperPriceExclusive <= lowerPrice || buyVolume < 0m
            || sellVolume < 0m || totalVolume != buyVolume + sellVolume
            || observedCount < 0 || totalVolume == 0m && imbalance is not null
            || totalVolume > 0m && imbalance is null)
        {
            throw new ArgumentException("The liquidation cluster is inconsistent.");
        }

        ArgumentNullException.ThrowIfNull(assessment);
        LowerPrice = lowerPrice;
        UpperPriceExclusive = upperPriceExclusive;
        BuyVolume = buyVolume;
        SellVolume = sellVolume;
        TotalVolume = totalVolume;
        Imbalance = imbalance;
        ObservedCount = observedCount;
        Assessment = assessment;
    }
}

public sealed record DerivativeVolumeAnalysisResult
{
    public const string CurrentAlgorithmVersion = "derivative-volume-analytics-v1";

    public string AlgorithmVersion { get; }

    public string ConfigurationVersion { get; }

    public CausalEventCursor Cursor { get; }

    public AnalyticsQuality Quality { get; }

    public decimal? OpenInterestDelta { get; }

    public decimal? NormalizedOpenInterestChange { get; }

    public decimal? RollingOpenInterestChange { get; }

    public decimal? BuyLiquidationVolume { get; }

    public decimal? SellLiquidationVolume { get; }

    public decimal? LiquidationImbalance { get; }

    public decimal? LatestRealizedFundingRate { get; }

    public decimal? LatestForecastFundingRate { get; }

    public ImmutableValueList<DerivativeOpenInterestPoint> OpenInterest { get; }

    public ImmutableValueList<DerivativeFundingPoint> Funding { get; }

    public ImmutableValueList<LiquidationCluster> LiquidationClusters { get; }

    [JsonConstructor]
    public DerivativeVolumeAnalysisResult(string algorithmVersion,
        string configurationVersion, CausalEventCursor cursor, AnalyticsQuality quality,
        decimal? openInterestDelta, decimal? normalizedOpenInterestChange,
        decimal? rollingOpenInterestChange, decimal? buyLiquidationVolume,
        decimal? sellLiquidationVolume, decimal? liquidationImbalance,
        decimal? latestRealizedFundingRate, decimal? latestForecastFundingRate,
        ImmutableValueList<DerivativeOpenInterestPoint> openInterest,
        ImmutableValueList<DerivativeFundingPoint> funding,
        ImmutableValueList<LiquidationCluster> liquidationClusters)
    {
        ContractGuard.RequireText(algorithmVersion, nameof(algorithmVersion));
        ContractGuard.RequireText(configurationVersion, nameof(configurationVersion));
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentNullException.ThrowIfNull(quality);
        ArgumentNullException.ThrowIfNull(openInterest);
        ArgumentNullException.ThrowIfNull(funding);
        ArgumentNullException.ThrowIfNull(liquidationClusters);
        if ((buyLiquidationVolume is null) != (sellLiquidationVolume is null)
            || (liquidationImbalance is null) != (buyLiquidationVolume is null))
        {
            throw new ArgumentException("The liquidation analysis is inconsistent.");
        }

        AlgorithmVersion = algorithmVersion;
        ConfigurationVersion = configurationVersion;
        Cursor = cursor;
        Quality = quality;
        OpenInterestDelta = openInterestDelta;
        NormalizedOpenInterestChange = normalizedOpenInterestChange;
        RollingOpenInterestChange = rollingOpenInterestChange;
        BuyLiquidationVolume = buyLiquidationVolume;
        SellLiquidationVolume = sellLiquidationVolume;
        LiquidationImbalance = liquidationImbalance;
        LatestRealizedFundingRate = latestRealizedFundingRate;
        LatestForecastFundingRate = latestForecastFundingRate;
        OpenInterest = new ImmutableValueList<DerivativeOpenInterestPoint>(openInterest);
        Funding = new ImmutableValueList<DerivativeFundingPoint>(funding);
        LiquidationClusters = new ImmutableValueList<LiquidationCluster>(liquidationClusters);
    }
}

public static class DerivativeVolumeAnalytics
{
    public static DerivativeVolumeAnalysisResult Calculate(DerivativeVolumeInput input,
        DerivativeVolumeAnalyticsConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(configuration);
        int totalRecords = input.LaneB.OpenInterest.Count + input.LaneB.Funding.Count
            + input.Liquidations.Count + input.PriceRecords.Count;
        if (totalRecords > configuration.MaximumInputRecords)
        {
            throw new ArgumentException(
                "The derivative input exceeds its configured bound.", nameof(input));
        }

        try
        {
            return CalculateCore(input, configuration);
        }
        catch (OverflowException)
        {
            return Empty(input, configuration, ["decimal-overflow"],
                AnalyticsQualityStatus.ArithmeticOverflow);
        }
    }

    private static DerivativeVolumeAnalysisResult CalculateCore(DerivativeVolumeInput input,
        DerivativeVolumeAnalyticsConfiguration configuration)
    {
        List<string> reasons = [];
        LaneBInputSelection selection = input.LaneB.Select(input.Cursor,
            configuration.LaneBConfiguration);
        reasons.AddRange(selection.Reasons);
        if (configuration.LaneBConfiguration is null)
        {
            reasons.Add("lane-b-configuration-unknown");
        }

        if (IsOutOfOrder(input.LaneB.OpenInterest, input.LaneB.Funding, input.Liquidations))
        {
            reasons.Add("out-of-order-input");
        }

        CaptureEnvelope[] eligiblePrices = input.PriceRecords
            .Where(record => AnalyticsSupport.IsEligible(record, input.Cursor))
            .ToArray();
        AnalyticsSupport.AddCaptureQualityReasons(eligiblePrices, reasons);
        TradePrice[] prices = SelectPrices(eligiblePrices, reasons);
        if (selection.OpenInterest.Count > 0 && prices.Length == 0)
        {
            reasons.Add("price-coverage-missing");
        }
        DerivativeOpenInterestPoint[] openInterest = BuildOpenInterest(selection, prices,
            configuration, reasons);
        LaneBFundingObservation[] fundingObservations = SelectFunding(input.LaneB.Funding,
            input.Cursor, configuration, reasons);
        DerivativeFundingPoint[] funding = BuildFunding(fundingObservations, configuration);
        LaneBLiquidationObservation[] liquidations = SelectLiquidations(input.Liquidations,
            input.Cursor, reasons);
        LiquidationCluster[] clusters = BuildLiquidationClusters(liquidations, configuration);

        decimal? buy = liquidations.Length == 0 ? null
            : checked(liquidations.Where(static item => item.Side == TradeSide.Buy)
                .Sum(static item => item.Quantity.Value));
        decimal? sell = liquidations.Length == 0 ? null
            : checked(liquidations.Where(static item => item.Side == TradeSide.Sell)
                .Sum(static item => item.Quantity.Value));
        decimal? imbalance = buy is decimal buyValue && sell is decimal sellValue
            ? checked(buyValue - sellValue) / checked(buyValue + sellValue) : null;
        if (liquidations.Length > 0 && imbalance is null)
        {
            reasons.Add("liquidation-zero-denominator");
        }

        decimal? latestRealized = funding.LastOrDefault(item =>
            item.SemanticKind == FundingSemanticKind.Realized)?.FundingRate;
        decimal? latestForecast = funding.LastOrDefault(item =>
            item.SemanticKind == FundingSemanticKind.Forecast)?.FundingRate;
        if (funding.Any(item => item.SemanticKind == FundingSemanticKind.Unknown))
        {
            reasons.Add("funding-semantic-configuration-unknown");
        }

        bool hasData = openInterest.Length > 0 || funding.Length > 0 || liquidations.Length > 0;
        if (!hasData)
        {
            reasons.Add("derivative-coverage-missing");
        }

        AnalyticsQuality quality = BuildQuality(selection.Status, reasons, hasData);
        decimal? oiDelta = openInterest.Length == 0 ? null : openInterest[^1].Delta;
        decimal? oiNormalized = openInterest.Length == 0 ? null : openInterest[^1].NormalizedChange;
        decimal? oiRolling = openInterest.Length == 0 ? null : openInterest[^1].RollingDelta;
        return new DerivativeVolumeAnalysisResult(
            DerivativeVolumeAnalysisResult.CurrentAlgorithmVersion,
            configuration.FormulaVersion, input.Cursor, quality, oiDelta, oiNormalized,
            oiRolling, buy, sell, imbalance, latestRealized, latestForecast,
            new ImmutableValueList<DerivativeOpenInterestPoint>(openInterest),
            new ImmutableValueList<DerivativeFundingPoint>(funding),
            new ImmutableValueList<LiquidationCluster>(clusters));
    }

    private static DerivativeOpenInterestPoint[] BuildOpenInterest(
        LaneBInputSelection selection, TradePrice[] prices,
        DerivativeVolumeAnalyticsConfiguration configuration, List<string> reasons)
    {
        LaneBOpenInterestObservation[] observations = selection.OpenInterest
            .OrderBy(static item => item.EventTime.Value)
            .ThenBy(static item => item.StableSequence)
            .ThenBy(static item => item.EventId, StringComparer.Ordinal)
            .ToArray();
        DerivativeOpenInterestPoint[] result = new DerivativeOpenInterestPoint[observations.Length];
        for (int index = 0; index < observations.Length; index++)
        {
            LaneBOpenInterestObservation current = observations[index];
            LaneBOpenInterestObservation? previous = index == 0 ? null : observations[index - 1];
            decimal? delta = previous is null ? null
                : checked(current.Value - previous.Value);
            decimal? normalized = delta is decimal deltaValue && previous!.Value != 0m
                ? deltaValue / previous.Value : null;
            if (delta is not null && normalized is null)
            {
                reasons.Add("open-interest-normalization-zero-denominator");
            }

            DateTimeOffset rollingStart = current.EventTime.Value - configuration.RollingWindow;
            LaneBOpenInterestObservation? rollingBase = observations
                .Take(index)
                .LastOrDefault(item => item.EventTime.Value <= rollingStart);
            decimal? rolling = rollingBase is null ? null
                : checked(current.Value - rollingBase.Value);
            if (rolling is null && index > 0)
            {
                reasons.Add("open-interest-rolling-history-insufficient");
            }

            TradePrice? price = prices
                .Where(item => item.EventTime <= current.EventTime.Value
                    && item.AvailabilityTime <= current.AvailabilityTime.Value)
                .Select(static item => (TradePrice?)item)
                .LastOrDefault();
            decimal? previousPrice = index == 0 ? null : result[index - 1].Price;
            PriceOiRelationship relationship = Relationship(previousPrice, price?.Price,
                delta);
            result[index] = new DerivativeOpenInterestPoint(current.EventId,
                current.EventTime, current.AvailabilityTime, current.StableSequence,
                current.Value, delta, normalized, rolling, price?.Price, relationship);
        }

        return result;
    }

    private static DerivativeFundingPoint[] BuildFunding(
        IEnumerable<LaneBFundingObservation> observations,
        DerivativeVolumeAnalyticsConfiguration configuration) => observations
        .OrderBy(static item => item.EventTime.Value)
        .ThenBy(static item => item.StableSequence)
        .ThenBy(static item => item.EventId, StringComparer.Ordinal)
        .Select(item => new DerivativeFundingPoint(item.EventId, item.EventTime,
            item.AvailabilityTime, item.StableSequence, item.FundingRate, item.FundingKind,
            FundingKind(item.FundingKind, configuration)))
        .ToArray();

    private static LaneBFundingObservation[] SelectFunding(
        IEnumerable<LaneBFundingObservation> source, CausalEventCursor cursor,
        DerivativeVolumeAnalyticsConfiguration configuration, List<string> reasons)
    {
        Dictionary<string, LaneBFundingObservation> selected = new(StringComparer.Ordinal);
        foreach (LaneBFundingObservation item in source
            .Where(value => value.IsEligible(cursor))
            .OrderBy(static value => value.EventId, StringComparer.Ordinal)
            .ThenBy(static value => value.StableSequence))
        {
            if (configuration.LaneBConfiguration?.FundingUnit is string unit
                && !StringComparer.Ordinal.Equals(unit, item.Unit))
            {
                reasons.Add($"incompatible-funding-unit:{item.EventId}");
                continue;
            }

            string identity = $"{item.SourceId}\u001f{item.EventId}";
            if (!selected.TryGetValue(identity, out LaneBFundingObservation? existing))
            {
                selected.Add(identity, item);
            }
            else if (existing == item)
            {
                reasons.Add($"duplicate-funding:{item.EventId}");
            }
            else
            {
                reasons.Add($"conflict-funding:{item.EventId}");
                if (string.Compare(CoreJsonSerializer.Serialize(item),
                    CoreJsonSerializer.Serialize(existing), StringComparison.Ordinal) < 0)
                {
                    selected[identity] = item;
                }
            }
        }

        return selected.Values
            .OrderBy(static value => value.EventTime.Value)
            .ThenBy(static value => value.StableSequence)
            .ThenBy(static value => value.EventId, StringComparer.Ordinal)
            .ToArray();
    }

    private static LaneBLiquidationObservation[] SelectLiquidations(
        IEnumerable<LaneBLiquidationObservation> source, CausalEventCursor cursor,
        List<string> reasons)
    {
        Dictionary<string, LaneBLiquidationObservation> selected = new(StringComparer.Ordinal);
        foreach (LaneBLiquidationObservation item in source
            .Where(value => value.IsEligible(cursor))
            .OrderBy(static value => value.EventId, StringComparer.Ordinal)
            .ThenBy(static value => value.StableSequence))
        {
            string identity = $"{item.SourceId}\u001f{item.EventId}";
            if (!selected.TryGetValue(identity, out LaneBLiquidationObservation? existing))
            {
                selected.Add(identity, item);
            }
            else if (existing == item)
            {
                reasons.Add($"duplicate-liquidation:{item.EventId}");
            }
            else
            {
                reasons.Add($"conflict-liquidation:{item.EventId}");
                if (string.Compare(CoreJsonSerializer.Serialize(item),
                    CoreJsonSerializer.Serialize(existing), StringComparison.Ordinal) < 0)
                {
                    selected[identity] = item;
                }
            }
        }

        return selected.Values
            .OrderBy(static value => value.EventTime.Value)
            .ThenBy(static value => value.StableSequence)
            .ThenBy(static value => value.EventId, StringComparer.Ordinal)
            .ToArray();
    }

    private static LiquidationCluster[] BuildLiquidationClusters(
        LaneBLiquidationObservation[] liquidations,
        DerivativeVolumeAnalyticsConfiguration configuration)
    {
        Dictionary<decimal, (decimal Buy, decimal Sell, int Count)> bins = [];
        foreach (LaneBLiquidationObservation item in liquidations)
        {
            decimal lower = decimal.Truncate(item.Price.Value
                / configuration.LiquidationClusterPriceBinSize)
                * configuration.LiquidationClusterPriceBinSize;
            (decimal Buy, decimal Sell, int Count) value = bins.TryGetValue(lower,
                out (decimal Buy, decimal Sell, int Count) current) ? current : (0m, 0m, 0);
            value = item.Side == TradeSide.Buy
                ? (checked(value.Buy + item.Quantity.Value), value.Sell, value.Count + 1)
                : (value.Buy, checked(value.Sell + item.Quantity.Value), value.Count + 1);
            bins[lower] = value;
        }

        return bins.OrderBy(static pair => pair.Key).Select(pair =>
        {
            decimal total = checked(pair.Value.Buy + pair.Value.Sell);
            decimal? imbalance = total == 0m ? null
                : checked(pair.Value.Buy - pair.Value.Sell) / total;
            bool thresholdKnown = configuration.MinimumLiquidationClusterCount is not null
                || configuration.MinimumLiquidationClusterQuantity is not null;
            bool countMet = configuration.MinimumLiquidationClusterCount is null
                || pair.Value.Count >= configuration.MinimumLiquidationClusterCount.Value;
            bool quantityMet = configuration.MinimumLiquidationClusterQuantity is null
                || total >= configuration.MinimumLiquidationClusterQuantity.Value;
            AnalyticsHypothesis assessment = !thresholdKnown
                ? AnalyticsHypothesis.Unknown("liquidation-cluster",
                    "liquidation-cluster-threshold-unknown")
                : new AnalyticsHypothesis("liquidation-cluster",
                    countMet && quantityMet ? AnalyticsHypothesisState.Observed
                        : AnalyticsHypothesisState.NotObserved, null,
                    new ImmutableValueList<string>([countMet && quantityMet
                        ? "liquidation-cluster-threshold-met"
                        : "liquidation-cluster-threshold-not-met"]));
            return new LiquidationCluster(pair.Key,
                checked(pair.Key + configuration.LiquidationClusterPriceBinSize),
                pair.Value.Buy, pair.Value.Sell, total, imbalance, pair.Value.Count,
                assessment);
        }).ToArray();
    }

    private static TradePrice[] SelectPrices(CaptureEnvelope[] records, List<string> reasons)
    {
        Dictionary<string, TradePrice> selected = new(StringComparer.Ordinal);
        foreach (CaptureEnvelope record in records.Where(static item => item.Payload is Trade))
        {
            Trade trade = (Trade)record.Payload!;
            TradePrice value = new(trade.EventTime.Value, record.AvailabilityTime.Value,
                trade.Price.Value);
            if (!selected.TryGetValue(trade.EventId, out TradePrice existing))
            {
                selected.Add(trade.EventId, value);
            }
            else if (existing.EventTime == value.EventTime && existing.Price == value.Price)
            {
                reasons.Add($"duplicate-price-trade:{trade.EventId}");
                if (value.AvailabilityTime < existing.AvailabilityTime)
                {
                    selected[trade.EventId] = value;
                }
            }
            else
            {
                reasons.Add($"conflict-price-trade:{trade.EventId}");
            }
        }

        return selected.Values.OrderBy(static item => item.EventTime)
            .ThenBy(static item => item.AvailabilityTime).ToArray();
    }

    private static bool IsOutOfOrder(
        IEnumerable<LaneBOpenInterestObservation> openInterest,
        IEnumerable<LaneBFundingObservation> funding,
        IEnumerable<LaneBLiquidationObservation> liquidations) =>
        IsDecreasing(openInterest.Cast<ILaneBCausalObservation>())
        || IsDecreasing(funding.Cast<ILaneBCausalObservation>())
        || IsDecreasing(liquidations.Cast<ILaneBCausalObservation>());

    private static bool IsDecreasing(IEnumerable<ILaneBCausalObservation> observations)
    {
        long previous = -1;
        foreach (ILaneBCausalObservation item in observations)
        {
            if (item.StableSequence < previous)
            {
                return true;
            }

            previous = item.StableSequence;
        }

        return false;
    }

    private static FundingSemanticKind FundingKind(string kind,
        DerivativeVolumeAnalyticsConfiguration configuration) =>
        configuration.RealizedFundingKind is not null
            && StringComparer.Ordinal.Equals(kind, configuration.RealizedFundingKind)
            ? FundingSemanticKind.Realized
            : configuration.ForecastFundingKind is not null
                && StringComparer.Ordinal.Equals(kind, configuration.ForecastFundingKind)
                ? FundingSemanticKind.Forecast
                : FundingSemanticKind.Unknown;

    private static PriceOiRelationship Relationship(decimal? previousPrice,
        decimal? currentPrice, decimal? oiDelta)
    {
        if (previousPrice is not decimal before || currentPrice is not decimal after
            || oiDelta is not decimal change)
        {
            return PriceOiRelationship.Unknown;
        }

        if (after == before)
        {
            return PriceOiRelationship.PriceFlat;
        }

        return after > before
            ? change > 0m ? PriceOiRelationship.PriceUpOiUp : PriceOiRelationship.PriceUpOiDown
            : change > 0m ? PriceOiRelationship.PriceDownOiUp
                : PriceOiRelationship.PriceDownOiDown;
    }

    private static AnalyticsQuality BuildQuality(LaneBInputStatus selectionStatus,
        IEnumerable<string> reasons, bool hasData)
    {
        List<string> all = reasons.ToList();
        if (selectionStatus == LaneBInputStatus.UnknownConfiguration)
        {
            all.Add("lane-b-configuration-unknown");
        }
        else if (selectionStatus is LaneBInputStatus.Conflict)
        {
            all.Add("lane-b-conflict");
        }
        else if (selectionStatus is LaneBInputStatus.Incompatible or LaneBInputStatus.Unavailable)
        {
            all.Add("lane-b-unavailable");
        }
        else if (selectionStatus is LaneBInputStatus.ArithmeticOverflow)
        {
            all.Add("lane-b-overflow");
        }
        else if (selectionStatus is LaneBInputStatus.MissingData
            or LaneBInputStatus.InsufficientHistory)
        {
            all.Add("lane-b-coverage-insufficient");
        }

        return AnalyticsSupport.BuildQuality(all, hasData);
    }

    private static DerivativeVolumeAnalysisResult Empty(
        DerivativeVolumeInput input, DerivativeVolumeAnalyticsConfiguration configuration,
        IEnumerable<string> reasons, AnalyticsQualityStatus status)
    {
        AnalyticsQuality quality = new(status,
            new ImmutableValueList<string>(AnalyticsSupport.StableReasons(reasons)));
        return new DerivativeVolumeAnalysisResult(
            DerivativeVolumeAnalysisResult.CurrentAlgorithmVersion,
            configuration.FormulaVersion, input.Cursor, quality, null, null, null, null,
            null, null, null, null,
            new ImmutableValueList<DerivativeOpenInterestPoint>([]),
            new ImmutableValueList<DerivativeFundingPoint>([]),
            new ImmutableValueList<LiquidationCluster>([]));
    }

    private readonly record struct TradePrice(DateTimeOffset EventTime,
        DateTimeOffset AvailabilityTime, decimal Price);
}
