using System.Text.Json.Serialization;

namespace TradingBot.Core;

public enum ResearchStage3Verdict
{
    NoQualifiedScenario,
    QualifiedForStage4ParityOnly
}

/// <summary>One closed modeled-net trade projected into Stage 3 portfolio statistics.</summary>
public sealed record ResearchPortfolioTradeRecord
{
    public string HypothesisId { get; }
    public string Symbol { get; }
    public string Period { get; }
    public string Split { get; }
    public decimal StressMultiplier { get; }
    public UtcTimestamp EnteredAtUtc { get; }
    public UtcTimestamp ExitedAtUtc { get; }
    public decimal EntryNotional { get; }
    public decimal NetQuotePnl { get; }
    public decimal NetReturnOnNotional { get; }
    public decimal? NetRMultiple { get; }

    [JsonConstructor]
    public ResearchPortfolioTradeRecord(
        string hypothesisId,
        string symbol,
        string period,
        string split,
        decimal stressMultiplier,
        UtcTimestamp enteredAtUtc,
        UtcTimestamp exitedAtUtc,
        decimal entryNotional,
        decimal netQuotePnl,
        decimal netReturnOnNotional,
        decimal? netRMultiple)
    {
        ContractGuard.RequireText(hypothesisId, nameof(hypothesisId));
        ContractGuard.RequireText(symbol, nameof(symbol));
        ContractGuard.RequireText(period, nameof(period));
        ContractGuard.RequireText(split, nameof(split));
        ArgumentNullException.ThrowIfNull(enteredAtUtc);
        ArgumentNullException.ThrowIfNull(exitedAtUtc);
        if (stressMultiplier <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(stressMultiplier), "StressMultiplier must be positive.");
        }
        if (exitedAtUtc.Value < enteredAtUtc.Value)
        {
            throw new ArgumentException("ExitedAtUtc cannot precede EnteredAtUtc.", nameof(exitedAtUtc));
        }
        if (entryNotional <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(entryNotional), "EntryNotional must be positive.");
        }

        HypothesisId = hypothesisId;
        Symbol = symbol;
        Period = period;
        Split = split;
        StressMultiplier = stressMultiplier;
        EnteredAtUtc = enteredAtUtc;
        ExitedAtUtc = exitedAtUtc;
        EntryNotional = entryNotional;
        NetQuotePnl = netQuotePnl;
        NetReturnOnNotional = netReturnOnNotional;
        NetRMultiple = netRMultiple;
    }
}

/// <summary>Portfolio-level concurrency and exposure caps for timestamp-aligned aggregation.</summary>
public sealed record ResearchPortfolioAggregationPolicy
{
    public decimal InitialEquityUsdt { get; }
    public int MaxOpenPositions { get; }
    public int MaxPerSymbolPositions { get; }
    public decimal MaxGrossExposureFraction { get; }
    public int BucketHours { get; }

    [JsonConstructor]
    public ResearchPortfolioAggregationPolicy(
        decimal initialEquityUsdt,
        int maxOpenPositions,
        int maxPerSymbolPositions,
        decimal maxGrossExposureFraction,
        int bucketHours = 24)
    {
        if (initialEquityUsdt <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(initialEquityUsdt), "InitialEquityUsdt must be positive.");
        }
        if (maxOpenPositions <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOpenPositions), "MaxOpenPositions must be positive.");
        }
        if (maxPerSymbolPositions <= 0 || maxPerSymbolPositions > maxOpenPositions)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPerSymbolPositions), "MaxPerSymbolPositions must be in [1, MaxOpenPositions].");
        }
        if (maxGrossExposureFraction <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGrossExposureFraction), "MaxGrossExposureFraction must be positive.");
        }
        if (bucketHours is not (1 or 4 or 8 or 12 or 24))
        {
            throw new ArgumentOutOfRangeException(nameof(bucketHours), "BucketHours must divide 24 evenly (1, 4, 8, 12, or 24).");
        }

        InitialEquityUsdt = initialEquityUsdt;
        MaxOpenPositions = maxOpenPositions;
        MaxPerSymbolPositions = maxPerSymbolPositions;
        MaxGrossExposureFraction = maxGrossExposureFraction;
        BucketHours = bucketHours;
    }
}

/// <summary>Deterministic Politis–Romano stationary block bootstrap configuration.</summary>
public sealed record ResearchBootstrapPolicy
{
    public int Iterations { get; }
    public double MeanBlockLength { get; }
    public ulong Seed { get; }
    public double ConfidenceLevel { get; }
    public int MinBuckets { get; }
    public int MinAdmittedTrades { get; }

    [JsonConstructor]
    public ResearchBootstrapPolicy(
        int iterations,
        double meanBlockLength,
        ulong seed,
        double confidenceLevel = 0.95,
        int minBuckets = 10,
        int minAdmittedTrades = 5)
    {
        if (iterations is < 200 or > 200_000)
        {
            throw new ArgumentOutOfRangeException(nameof(iterations), "Bootstrap iterations must be in [200, 200000].");
        }
        if (double.IsNaN(meanBlockLength) || double.IsInfinity(meanBlockLength) || meanBlockLength < 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(meanBlockLength), "MeanBlockLength must be finite and >= 1.0.");
        }
        if (double.IsNaN(confidenceLevel) || confidenceLevel <= 0.5 || confidenceLevel >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(confidenceLevel), "ConfidenceLevel must be in (0.5, 1.0).");
        }
        if (minBuckets < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(minBuckets), "MinBuckets must be >= 2.");
        }
        if (minAdmittedTrades < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(minAdmittedTrades), "MinAdmittedTrades must be >= 1.");
        }

        Iterations = iterations;
        MeanBlockLength = meanBlockLength;
        Seed = seed;
        ConfidenceLevel = confidenceLevel;
        MinBuckets = minBuckets;
        MinAdmittedTrades = minAdmittedTrades;
    }
}

/// <summary>Predeclared multiple-testing and robustness qualification gates (fail-closed).</summary>
public sealed record ResearchMultipleTestingPolicy
{
    public double Alpha { get; }
    public double MinDeflatedSharpeProbability { get; }
    public bool RequireHolmBonferroni { get; }
    public bool RequireBhFdr { get; }
    public bool RequirePositive15xBootstrapLowerBound { get; }
    public bool RequireNonNegative20xNetPnl { get; }
    public bool RequireAllLosoPositive { get; }
    public bool RequireAllLowoPositive { get; }

    [JsonConstructor]
    public ResearchMultipleTestingPolicy(
        double alpha = 0.05,
        double minDeflatedSharpeProbability = 0.95,
        bool requireHolmBonferroni = true,
        bool requireBhFdr = true,
        bool requirePositive15xBootstrapLowerBound = true,
        bool requireNonNegative20xNetPnl = true,
        bool requireAllLosoPositive = true,
        bool requireAllLowoPositive = true)
    {
        if (double.IsNaN(alpha) || alpha <= 0.0 || alpha >= 0.5)
        {
            throw new ArgumentOutOfRangeException(nameof(alpha), "Alpha must be in (0, 0.5).");
        }
        if (double.IsNaN(minDeflatedSharpeProbability) || minDeflatedSharpeProbability <= 0.5 || minDeflatedSharpeProbability >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minDeflatedSharpeProbability), "MinDeflatedSharpeProbability must be in (0.5, 1.0).");
        }

        Alpha = alpha;
        MinDeflatedSharpeProbability = minDeflatedSharpeProbability;
        RequireHolmBonferroni = requireHolmBonferroni;
        RequireBhFdr = requireBhFdr;
        RequirePositive15xBootstrapLowerBound = requirePositive15xBootstrapLowerBound;
        RequireNonNegative20xNetPnl = requireNonNegative20xNetPnl;
        RequireAllLosoPositive = requireAllLosoPositive;
        RequireAllLowoPositive = requireAllLowoPositive;
    }
}

/// <summary>Previously viewed historical window that MUST be excluded from OOS and Blind Holdout.</summary>
public sealed record ResearchExcludedWindow(string Name, DateTimeOffset StartUtc, DateTimeOffset EndUtc)
{
    public bool Overlaps(DateTimeOffset startUtc, DateTimeOffset endUtc) =>
        StartUtc < endUtc && startUtc < EndUtc;
}

/// <summary>One purged and embargoed walk-forward fold.</summary>
public sealed record ResearchWalkForwardFoldSpec
{
    public string FoldId { get; }
    public DateTimeOffset TrainStartUtc { get; }
    public DateTimeOffset TrainEndUtc { get; }
    public DateTimeOffset OosStartUtc { get; }
    public DateTimeOffset OosEndUtc { get; }
    public int EmbargoHours { get; }

    [JsonConstructor]
    public ResearchWalkForwardFoldSpec(
        string foldId,
        DateTimeOffset trainStartUtc,
        DateTimeOffset trainEndUtc,
        DateTimeOffset oosStartUtc,
        DateTimeOffset oosEndUtc,
        int embargoHours)
    {
        ContractGuard.RequireText(foldId, nameof(foldId));
        if (trainStartUtc.Offset != TimeSpan.Zero || trainEndUtc.Offset != TimeSpan.Zero
            || oosStartUtc.Offset != TimeSpan.Zero || oosEndUtc.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("Walk-forward fold timestamps must be explicit UTC.");
        }
        if (trainEndUtc <= trainStartUtc || oosEndUtc <= oosStartUtc)
        {
            throw new ArgumentException("Walk-forward train and OOS intervals must have positive duration.");
        }
        if (embargoHours <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(embargoHours), "EmbargoHours must be positive.");
        }

        FoldId = foldId;
        TrainStartUtc = trainStartUtc;
        TrainEndUtc = trainEndUtc;
        OosStartUtc = oosStartUtc;
        OosEndUtc = oosEndUtc;
        EmbargoHours = embargoHours;
    }
}

/// <summary>Single-use blind holdout specification.</summary>
public sealed record ResearchBlindHoldoutSpec
{
    public string HoldoutId { get; }
    public DateTimeOffset StartUtc { get; }
    public DateTimeOffset EndUtc { get; }
    public string DatasetSha256 { get; }

    [JsonConstructor]
    public ResearchBlindHoldoutSpec(string holdoutId, DateTimeOffset startUtc, DateTimeOffset endUtc, string datasetSha256)
    {
        ContractGuard.RequireText(holdoutId, nameof(holdoutId));
        ContractGuard.RequireText(datasetSha256, nameof(datasetSha256));
        if (startUtc.Offset != TimeSpan.Zero || endUtc.Offset != TimeSpan.Zero || endUtc <= startUtc)
        {
            throw new ArgumentException("Blind holdout requires explicit UTC interval with EndUtc > StartUtc.");
        }

        HoldoutId = holdoutId;
        StartUtc = startUtc;
        EndUtc = endUtc;
        DatasetSha256 = datasetSha256.Trim();
    }
}

/// <summary>Canonical registry of the 7 previously viewed retrospective windows excluded from OOS/Holdout.</summary>
public static class ResearchHistoricalLeakageGuard
{
    /// <summary>
    /// Exact 7 previously viewed retrospective windows (warmup -7d through OOS +24h entry +96h follow-up).
    /// Any OOS fold or Blind Holdout intersecting these windows fails closed.
    /// </summary>
    public static ImmutableValueList<ResearchExcludedWindow> ViewedSevenRetrospectiveWindows { get; } = new([
        new("high-volatility", new(2020, 3, 5, 0, 0, 0, TimeSpan.Zero), new(2020, 3, 23, 0, 0, 0, TimeSpan.Zero)),
        new("wide-range", new(2021, 5, 12, 0, 0, 0, TimeSpan.Zero), new(2021, 5, 30, 0, 0, 0, TimeSpan.Zero)),
        new("strong-fall", new(2022, 6, 5, 0, 0, 0, TimeSpan.Zero), new(2022, 6, 23, 0, 0, 0, TimeSpan.Zero)),
        new("narrow-range", new(2023, 7, 31, 0, 0, 0, TimeSpan.Zero), new(2023, 8, 18, 0, 0, 0, TimeSpan.Zero)),
        new("compression", new(2023, 10, 2, 0, 0, 0, TimeSpan.Zero), new(2023, 10, 20, 0, 0, 0, TimeSpan.Zero)),
        new("transition", new(2024, 3, 7, 0, 0, 0, TimeSpan.Zero), new(2024, 3, 25, 0, 0, 0, TimeSpan.Zero)),
        new("strong-rise", new(2024, 11, 1, 0, 0, 0, TimeSpan.Zero), new(2024, 11, 19, 0, 0, 0, TimeSpan.Zero))
    ]);

    public static void ValidateWalkForwardAndHoldout(
        IReadOnlyList<ResearchWalkForwardFoldSpec> folds,
        int maxHoldingHorizonHours,
        ResearchBlindHoldoutSpec? blindHoldout = null,
        IReadOnlyList<ResearchExcludedWindow>? additionalExcludedWindows = null)
    {
        ArgumentNullException.ThrowIfNull(folds);
        if (maxHoldingHorizonHours <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHoldingHorizonHours), "MaxHoldingHorizonHours must be positive.");
        }

        List<ResearchExcludedWindow> excluded = [.. ViewedSevenRetrospectiveWindows];
        if (additionalExcludedWindows is not null)
        {
            excluded.AddRange(additionalExcludedWindows);
        }

        HashSet<string> foldIds = new(StringComparer.Ordinal);
        foreach (ResearchWalkForwardFoldSpec fold in folds)
        {
            if (!foldIds.Add(fold.FoldId))
            {
                throw new InvalidDataException($"Duplicate walk-forward fold id '{fold.FoldId}'.");
            }
            if (fold.EmbargoHours < maxHoldingHorizonHours)
            {
                throw new InvalidDataException(
                    $"Walk-forward fold '{fold.FoldId}' embargo ({fold.EmbargoHours}h) is shorter than max holding horizon ({maxHoldingHorizonHours}h).");
            }
            if (fold.OosStartUtc < fold.TrainEndUtc.AddHours(fold.EmbargoHours))
            {
                throw new InvalidDataException(
                    $"Walk-forward fold '{fold.FoldId}' OOS start ({fold.OosStartUtc:O}) violates train-end + embargo ({fold.TrainEndUtc.AddHours(fold.EmbargoHours):O}).");
            }

            foreach (ResearchExcludedWindow viewed in excluded)
            {
                if (viewed.Overlaps(fold.OosStartUtc, fold.OosEndUtc))
                {
                    throw new InvalidDataException(
                        $"Walk-forward fold '{fold.FoldId}' OOS interval overlaps previously viewed window '{viewed.Name}' ({viewed.StartUtc:O}..{viewed.EndUtc:O}).");
                }
            }
        }

        if (blindHoldout is not null)
        {
            foreach (ResearchExcludedWindow viewed in excluded)
            {
                if (viewed.Overlaps(blindHoldout.StartUtc, blindHoldout.EndUtc))
                {
                    throw new InvalidDataException(
                        $"Blind holdout '{blindHoldout.HoldoutId}' overlaps previously viewed window '{viewed.Name}'.");
                }
            }

            foreach (ResearchWalkForwardFoldSpec fold in folds)
            {
                if (blindHoldout.StartUtc < fold.OosEndUtc.AddHours(maxHoldingHorizonHours)
                    && fold.TrainStartUtc < blindHoldout.EndUtc)
                {
                    throw new InvalidDataException(
                        $"Blind holdout '{blindHoldout.HoldoutId}' overlaps or lacks embargo after walk-forward fold '{fold.FoldId}'.");
                }
            }
        }
    }

    /// <summary>
    /// Purges any training trade whose holding lifespan [EnteredAtUtc, ExitedAtUtc] touches
    /// [OosStartUtc - Embargo, OosEndUtc + Embargo], eliminating label-overlap leakage.
    /// </summary>
    public static (ImmutableValueList<ResearchPortfolioTradeRecord> CleanTrainTrades, int PurgedCount) PurgeTrainingTrades(
        IReadOnlyList<ResearchPortfolioTradeRecord> trainTrades,
        ResearchWalkForwardFoldSpec fold)
    {
        ArgumentNullException.ThrowIfNull(trainTrades);
        ArgumentNullException.ThrowIfNull(fold);

        DateTimeOffset purgeStart = fold.OosStartUtc.AddHours(-fold.EmbargoHours);
        DateTimeOffset purgeEnd = fold.OosEndUtc.AddHours(fold.EmbargoHours);
        List<ResearchPortfolioTradeRecord> kept = [];
        int purged = 0;

        foreach (ResearchPortfolioTradeRecord trade in trainTrades)
        {
            bool touchesForbidden = trade.EnteredAtUtc.Value < purgeEnd && trade.ExitedAtUtc.Value > purgeStart;
            if (touchesForbidden)
            {
                purged++;
            }
            else
            {
                kept.Add(trade);
            }
        }

        return (new ImmutableValueList<ResearchPortfolioTradeRecord>(kept), purged);
    }
}

/// <summary>Complete preregistered Stage 3 portfolio & overfitting-protection policy.</summary>
public sealed record ResearchStage3Policy
{
    public const string CurrentVersion = "stage3-portfolio-stats-v1";

    public string Version { get; }
    public int MaxHoldingHorizonHours { get; }
    public ResearchPortfolioAggregationPolicy Aggregation { get; }
    public ResearchBootstrapPolicy Bootstrap { get; }
    public ResearchMultipleTestingPolicy MultipleTesting { get; }
    public ImmutableValueList<ResearchWalkForwardFoldSpec> WalkForwardFolds { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResearchBlindHoldoutSpec? BlindHoldout { get; }

    [JsonConstructor]
    public ResearchStage3Policy(
        string version,
        int maxHoldingHorizonHours,
        ResearchPortfolioAggregationPolicy aggregation,
        ResearchBootstrapPolicy bootstrap,
        ResearchMultipleTestingPolicy multipleTesting,
        ImmutableValueList<ResearchWalkForwardFoldSpec> walkForwardFolds,
        ResearchBlindHoldoutSpec? blindHoldout = null)
    {
        if (!StringComparer.Ordinal.Equals(version, CurrentVersion))
        {
            throw new ArgumentException($"Unsupported Stage 3 policy version '{version}'.", nameof(version));
        }
        ArgumentNullException.ThrowIfNull(aggregation);
        ArgumentNullException.ThrowIfNull(bootstrap);
        ArgumentNullException.ThrowIfNull(multipleTesting);
        ArgumentNullException.ThrowIfNull(walkForwardFolds);
        ResearchHistoricalLeakageGuard.ValidateWalkForwardAndHoldout(walkForwardFolds, maxHoldingHorizonHours, blindHoldout);

        Version = version;
        MaxHoldingHorizonHours = maxHoldingHorizonHours;
        Aggregation = aggregation;
        Bootstrap = bootstrap;
        MultipleTesting = multipleTesting;
        WalkForwardFolds = walkForwardFolds;
        BlindHoldout = blindHoldout;
    }
}
