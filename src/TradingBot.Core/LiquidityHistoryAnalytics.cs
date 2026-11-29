using System.Text.Json.Serialization;

namespace TradingBot.Core;

public sealed record LiquidityHistoryAnalyticsConfiguration
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; }

    public string FormulaVersion { get; }

    public LaneCFeatureConfiguration LaneCConfiguration { get; }

    public decimal MidBandPriceDistance { get; }

    public int MaximumInputRecords { get; }

    [JsonConstructor]
    public LiquidityHistoryAnalyticsConfiguration(int formatVersion, string formulaVersion,
        LaneCFeatureConfiguration laneCConfiguration, decimal midBandPriceDistance,
        int maximumInputRecords)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(formatVersion, CurrentFormatVersion);
        ContractGuard.RequireText(formulaVersion, nameof(formulaVersion));
        ArgumentNullException.ThrowIfNull(laneCConfiguration);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(midBandPriceDistance, 0m);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumInputRecords);
        FormatVersion = formatVersion;
        FormulaVersion = formulaVersion;
        LaneCConfiguration = laneCConfiguration;
        MidBandPriceDistance = midBandPriceDistance;
        MaximumInputRecords = maximumInputRecords;
    }

    public LiquidityHistoryAnalyticsConfiguration(string formulaVersion,
        LaneCFeatureConfiguration laneCConfiguration, decimal midBandPriceDistance,
        int maximumInputRecords)
        : this(CurrentFormatVersion, formulaVersion, laneCConfiguration,
            midBandPriceDistance, maximumInputRecords)
    {
    }
}

public sealed record LiquidityHistoryInput
{
    public InstrumentId InstrumentId { get; }

    public ImmutableValueList<CaptureEnvelope> Records { get; }

    public CausalEventCursor Cursor { get; }

    public string Provenance { get; }

    [JsonConstructor]
    public LiquidityHistoryInput(InstrumentId instrumentId,
        ImmutableValueList<CaptureEnvelope> records, CausalEventCursor cursor,
        string provenance)
        : this(instrumentId, (IEnumerable<CaptureEnvelope>)records, cursor, provenance)
    {
    }

    public LiquidityHistoryInput(InstrumentId instrumentId,
        IEnumerable<CaptureEnvelope> records, CausalEventCursor cursor, string provenance)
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
                "Liquidity capture records must match the input instrument.", nameof(records));
        }

        InstrumentId = instrumentId;
        Records = new ImmutableValueList<CaptureEnvelope>(snapshot);
        Cursor = cursor;
        Provenance = provenance;
    }
}

public sealed record LiquidityHistorySourceRow
{
    public string EventId { get; }

    public UtcTimestamp EventTime { get; }

    public UtcTimestamp ReceiveTime { get; }

    public UtcTimestamp AvailabilityTime { get; }

    public long StableSequence { get; }

    public bool IsSnapshot { get; }

    public long? FirstUpdateId { get; }

    public long? FinalUpdateId { get; }

    public long? PreviousUpdateId { get; }

    public ImmutableValueList<BookLevel> Bids { get; }

    public ImmutableValueList<BookLevel> Asks { get; }

    [JsonConstructor]
    public LiquidityHistorySourceRow(string eventId, UtcTimestamp eventTime,
        UtcTimestamp receiveTime, UtcTimestamp availabilityTime, long stableSequence,
        bool isSnapshot, long? firstUpdateId, long? finalUpdateId, long? previousUpdateId,
        ImmutableValueList<BookLevel> bids, ImmutableValueList<BookLevel> asks)
    {
        ContractGuard.RequireText(eventId, nameof(eventId));
        ArgumentNullException.ThrowIfNull(eventTime);
        ArgumentNullException.ThrowIfNull(receiveTime);
        ArgumentNullException.ThrowIfNull(availabilityTime);
        ArgumentNullException.ThrowIfNull(bids);
        ArgumentNullException.ThrowIfNull(asks);
        if (stableSequence < 0 || availabilityTime.Value < receiveTime.Value)
        {
            throw new ArgumentException("The liquidity source row is invalid.");
        }

        EventId = eventId;
        EventTime = eventTime;
        ReceiveTime = receiveTime;
        AvailabilityTime = availabilityTime;
        StableSequence = stableSequence;
        IsSnapshot = isSnapshot;
        FirstUpdateId = firstUpdateId;
        FinalUpdateId = finalUpdateId;
        PreviousUpdateId = previousUpdateId;
        Bids = new ImmutableValueList<BookLevel>(bids);
        Asks = new ImmutableValueList<BookLevel>(asks);
    }
}

public sealed record LiquidityLevelSummary
{
    public LaneCLevelSide Side { get; }

    public Price Price { get; }

    public decimal CurrentQuantity { get; }

    public decimal MaximumQuantity { get; }

    public int ObservedBookCount { get; }

    public decimal Persistence { get; }

    public decimal RemovedQuantity { get; }

    public decimal? WithdrawalRatio { get; }

    [JsonConstructor]
    public LiquidityLevelSummary(LaneCLevelSide side, Price price, decimal currentQuantity,
        decimal maximumQuantity, int observedBookCount, decimal persistence,
        decimal removedQuantity, decimal? withdrawalRatio)
    {
        ContractGuard.RequireDefined(side, nameof(side));
        ArgumentNullException.ThrowIfNull(price);
        if (currentQuantity < 0m || maximumQuantity < currentQuantity
            || observedBookCount <= 0 || persistence < 0m || persistence > 1m
            || removedQuantity < 0m || (withdrawalRatio is < 0m or > 1m))
        {
            throw new ArgumentException("The liquidity level summary is invalid.");
        }

        Side = side;
        Price = price;
        CurrentQuantity = currentQuantity;
        MaximumQuantity = maximumQuantity;
        ObservedBookCount = observedBookCount;
        Persistence = persistence;
        RemovedQuantity = removedQuantity;
        WithdrawalRatio = withdrawalRatio;
    }
}

public sealed record LiquidityHistoryAnalysisResult
{
    public const string CurrentAlgorithmVersion = "liquidity-history-analytics-v1";

    public string AlgorithmVersion { get; }

    public string ConfigurationVersion { get; }

    public CausalEventCursor Cursor { get; }

    public AnalyticsQuality Quality { get; }

    public LaneCFeatureState SourceState { get; }

    public bool IsConfirmable { get; }

    public decimal? BestBid { get; }

    public decimal? BestAsk { get; }

    public decimal? MidPrice { get; }

    public decimal? Spread { get; }

    public decimal? BidBandDepth { get; }

    public decimal? AskBandDepth { get; }

    public decimal? BidConcentration { get; }

    public decimal? AskConcentration { get; }

    public decimal? OrderFlowImbalance { get; }

    public ImmutableValueList<LiquidityLevelSummary> Levels { get; }

    public ImmutableValueList<LiquidityHistorySourceRow> HistoryRows { get; }

    public ImmutableValueList<LaneCBookFrame> Books { get; }

    public string Provenance { get; }

    [JsonConstructor]
    public LiquidityHistoryAnalysisResult(string algorithmVersion,
        string configurationVersion, CausalEventCursor cursor, AnalyticsQuality quality,
        LaneCFeatureState sourceState, bool isConfirmable, decimal? bestBid,
        decimal? bestAsk, decimal? midPrice, decimal? spread, decimal? bidBandDepth,
        decimal? askBandDepth, decimal? bidConcentration, decimal? askConcentration,
        decimal? orderFlowImbalance, ImmutableValueList<LiquidityLevelSummary> levels,
        ImmutableValueList<LiquidityHistorySourceRow> historyRows, ImmutableValueList<LaneCBookFrame> books, string provenance)
    {
        ContractGuard.RequireText(algorithmVersion, nameof(algorithmVersion));
        ContractGuard.RequireText(configurationVersion, nameof(configurationVersion));
        ArgumentNullException.ThrowIfNull(cursor);
        ArgumentNullException.ThrowIfNull(quality);
        ContractGuard.RequireDefined(sourceState, nameof(sourceState));
        ArgumentNullException.ThrowIfNull(levels);
        ArgumentNullException.ThrowIfNull(historyRows);
        ArgumentNullException.ThrowIfNull(books);
        ContractGuard.RequireText(provenance, nameof(provenance));
        AlgorithmVersion = algorithmVersion;
        ConfigurationVersion = configurationVersion;
        Cursor = cursor;
        Quality = quality;
        SourceState = sourceState;
        IsConfirmable = isConfirmable;
        BestBid = bestBid;
        BestAsk = bestAsk;
        MidPrice = midPrice;
        Spread = spread;
        BidBandDepth = bidBandDepth;
        AskBandDepth = askBandDepth;
        BidConcentration = bidConcentration;
        AskConcentration = askConcentration;
        OrderFlowImbalance = orderFlowImbalance;
        Levels = levels;
        HistoryRows = historyRows;
        Books = books;
        Provenance = provenance;
    }
}

public static class LiquidityHistoryAnalytics
{
    public static LiquidityHistoryAnalysisResult Calculate(LiquidityHistoryInput input,
        LiquidityHistoryAnalyticsConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(configuration);
        if (input.Records.Count > configuration.MaximumInputRecords)
        {
            throw new ArgumentException(
                "The liquidity input exceeds its configured bound.", nameof(input));
        }

        try
        {
            return CalculateCore(input, configuration);
        }
        catch (OverflowException)
        {
            return Empty(input, configuration, ["decimal-overflow"],
                AnalyticsQualityStatus.ArithmeticOverflow, LaneCFeatureState.Conflict);
        }
    }

    private static LiquidityHistoryAnalysisResult CalculateCore(LiquidityHistoryInput input,
        LiquidityHistoryAnalyticsConfiguration configuration)
    {
        List<string> reasons = [];
        CaptureEnvelope[] eligible = input.Records
            .Where(record => AnalyticsSupport.IsEligible(record, input.Cursor))
            .ToArray();
        AnalyticsSupport.AddCaptureQualityReasons(eligible, reasons);
        if (AnalyticsSupport.IsOutOfOrder(eligible))
        {
            reasons.Add("out-of-order-input");
        }

        CaptureEnvelope[] unique = SelectUniqueRecords(eligible, reasons);
        LaneCFeatureInput featureInput = new(input.InstrumentId, unique, input.Cursor,
            input.Provenance);
        LaneCFeatureHistoryResult reconstruction = LaneCFeatureEvaluator.EvaluateWithHistory(featureInput, configuration.LaneCConfiguration);
        LaneCFeatureResult source = reconstruction.Feature;
        reasons.AddRange(source.Reasons);
        LiquidityHistorySourceRow[] rows = BuildHistoryRows(unique,
            input.Cursor.AsOf.Value - configuration.LaneCConfiguration.Window);
        int bookCount = reconstruction.Books.Count;
        LiquidityLevelSummary[] levels = BuildLevels(source.Levels, bookCount);
        decimal? mid = source.BestBid is decimal bid && source.BestAsk is decimal ask
            ? checked((bid + ask) / 2m) : null;
        decimal? bidBand = mid is decimal midPrice
            ? SumBand(source.Levels, LaneCLevelSide.Bid, midPrice,
                configuration.MidBandPriceDistance) : null;
        decimal? askBand = mid is decimal askMid
            ? SumBand(source.Levels, LaneCLevelSide.Ask, askMid,
                configuration.MidBandPriceDistance) : null;
        decimal? bidConcentration = Concentration(source.Levels, LaneCLevelSide.Bid,
            configuration.LaneCConfiguration.TopN);
        decimal? askConcentration = Concentration(source.Levels, LaneCLevelSide.Ask,
            configuration.LaneCConfiguration.TopN);
        decimal? ofi = source.AddedBidLiquidity is decimal addedBid
            && source.RemovedBidLiquidity is decimal removedBid
            && source.AddedAskLiquidity is decimal addedAsk
            && source.RemovedAskLiquidity is decimal removedAsk
            ? checked((addedBid - removedBid) - (addedAsk - removedAsk)) : null;
        AnalyticsQuality quality = BuildQuality(source.State, reasons,
            source.Levels.Count > 0 || rows.Length > 0);
        bool confirmable = quality.IsQualifiedReady && source.State == LaneCFeatureState.Ready;
        return new LiquidityHistoryAnalysisResult(
            LiquidityHistoryAnalysisResult.CurrentAlgorithmVersion,
            configuration.FormulaVersion, input.Cursor, quality, source.State, confirmable,
            source.BestBid, source.BestAsk, mid, source.Spread, bidBand, askBand,
            bidConcentration, askConcentration, ofi,
            new ImmutableValueList<LiquidityLevelSummary>(levels),
            new ImmutableValueList<LiquidityHistorySourceRow>(rows), reconstruction.Books, input.Provenance);
    }

    private static CaptureEnvelope[] SelectUniqueRecords(CaptureEnvelope[] eligible,
        List<string> reasons)
    {
        Dictionary<string, CaptureEnvelope> selected = new(StringComparer.Ordinal);
        foreach (CaptureEnvelope record in eligible
            .OrderBy(static item => item.StableSequence)
            .ThenBy(static item => item.EventTime.Value)
            .ThenBy(static item => item.StreamId, StringComparer.Ordinal))
        {
            string identity = record.Payload is MarketEvent payload
                ? $"{payload.GetType().Name}\u001f{payload.EventId}"
                : $"diagnostic\u001f{record.StreamId}\u001f{record.StableSequence}";
            if (!selected.TryGetValue(identity, out CaptureEnvelope? existing))
            {
                selected.Add(identity, record);
            }
            else if (existing == record)
            {
                reasons.Add($"duplicate-capture:{identity}");
            }
            else
            {
                reasons.Add($"conflict-capture:{identity}");
                if (string.Compare(CoreJsonSerializer.Serialize(record),
                    CoreJsonSerializer.Serialize(existing), StringComparison.Ordinal) < 0)
                {
                    selected[identity] = record;
                }
            }
        }

        Dictionary<long, CaptureEnvelope> uniqueStable = new();
        foreach (CaptureEnvelope record in selected.Values.OrderBy(
            static item => item.StableSequence))
        {
            if (!uniqueStable.TryGetValue(record.StableSequence, out CaptureEnvelope? existing))
            {
                uniqueStable.Add(record.StableSequence, record);
            }
            else if (existing != record)
            {
                reasons.Add($"conflict-stable-sequence:{record.StableSequence}");
                if (string.Compare(CoreJsonSerializer.Serialize(record),
                    CoreJsonSerializer.Serialize(existing), StringComparison.Ordinal) < 0)
                {
                    uniqueStable[record.StableSequence] = record;
                }
            }
            else
            {
                reasons.Add($"duplicate-stable-sequence:{record.StableSequence}");
            }
        }

        return uniqueStable.Values.OrderBy(static item => item.StableSequence).ToArray();
    }

    private static LiquidityHistorySourceRow[] BuildHistoryRows(
        CaptureEnvelope[] records, DateTimeOffset windowStart)
    {
        return records.Where(record => record.Payload is BookDelta
                && record.EventTime.Value >= windowStart)
            .OrderBy(static record => record.StableSequence)
            .Select(record =>
            {
                BookDelta depth = (BookDelta)record.Payload!;
                CaptureDepthMetadata? metadata = record.Provenance.DepthMetadata;
                return new LiquidityHistorySourceRow(depth.EventId, record.EventTime,
                    record.ReceiveTime, record.AvailabilityTime, record.StableSequence,
                    metadata?.IsSnapshot ?? false, metadata?.FirstUpdateId,
                    metadata?.FinalUpdateId, metadata?.PreviousUpdateId,
                    depth.Bids, depth.Asks);
            }).ToArray();
    }

    private static LiquidityLevelSummary[] BuildLevels(
        IEnumerable<LaneCLevelFeature> source, int bookCount)
    {
        if (bookCount == 0)
        {
            return [];
        }

        return source.Select(level =>
        {
            decimal persistence = (decimal)level.ObservedBookCount / bookCount;
            decimal? withdrawalRatio = level.MaximumQuantity + level.RemovedQuantity == 0m
                ? null : level.RemovedQuantity
                    / (level.MaximumQuantity + level.RemovedQuantity);
            return new LiquidityLevelSummary(level.Side, level.Price,
                level.CurrentQuantity, level.MaximumQuantity, level.ObservedBookCount,
                persistence, level.RemovedQuantity, withdrawalRatio);
        }).ToArray();
    }

    private static decimal SumBand(IEnumerable<LaneCLevelFeature> levels,
        LaneCLevelSide side, decimal mid, decimal distance) => checked(levels
        .Where(level => level.Side == side
            && Math.Abs(level.Price.Value - mid) <= distance)
        .Sum(static level => level.CurrentQuantity));

    private static decimal? Concentration(IEnumerable<LaneCLevelFeature> levels,
        LaneCLevelSide side, int topN)
    {
        decimal[] quantities = levels.Where(level => level.Side == side)
            .Select(static level => level.CurrentQuantity).ToArray();
        decimal total = checked(quantities.Sum());
        return total == 0m ? null
            : checked(quantities.OrderByDescending(static value => value).Take(topN).Sum())
                / total;
    }

    private static AnalyticsQuality BuildQuality(LaneCFeatureState sourceState,
        IEnumerable<string> reasons, bool hasData)
    {
        List<string> all = reasons.ToList();
        if (sourceState == LaneCFeatureState.SequenceGap)
        {
            all.Add("depth-sequence-gap");
        }
        else if (sourceState == LaneCFeatureState.Conflict)
        {
            all.Add("depth-conflict");
        }
        else if (sourceState == LaneCFeatureState.Stale)
        {
            all.Add("depth-stale");
        }
        else if (sourceState is LaneCFeatureState.WarmingUp
            or LaneCFeatureState.InsufficientData)
        {
            all.Add("liquidity-coverage-insufficient");
        }

        return AnalyticsSupport.BuildQuality(all, hasData);
    }

    private static LiquidityHistoryAnalysisResult Empty(LiquidityHistoryInput input,
        LiquidityHistoryAnalyticsConfiguration configuration, IEnumerable<string> reasons,
        AnalyticsQualityStatus status, LaneCFeatureState sourceState)
    {
        AnalyticsQuality quality = new(status,
            new ImmutableValueList<string>(AnalyticsSupport.StableReasons(reasons)));
        return new LiquidityHistoryAnalysisResult(
            LiquidityHistoryAnalysisResult.CurrentAlgorithmVersion,
            configuration.FormulaVersion, input.Cursor, quality, sourceState, false, null,
            null, null, null, null, null, null, null, null,
            new ImmutableValueList<LiquidityLevelSummary>([]),
            new ImmutableValueList<LiquidityHistorySourceRow>([]), new([]), input.Provenance);
    }
}
