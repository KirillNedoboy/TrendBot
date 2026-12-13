using System.Text.Json.Serialization;

namespace TradingBot.Core;

/// <summary>Optional structural quality and sweep-extremum policy for Failed Breakout Reclaim (v2).</summary>
public sealed record FailedReclaimProfile
{
    public int MaxReclaimAgeBars { get; }
    public decimal MinBreachAtr { get; }
    public decimal MaxBreachAtr { get; }
    public decimal MinDirectionalCloseLocation { get; }
    public decimal MaxReclaimExtensionAtr { get; }
    public bool RejectCounterHtfTrend { get; }
    public bool UseSweepExtremeStop { get; }
    public bool IncludePreviousUtcDayExtremes { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MinSweepVolumeRatio { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxWhipsawRangeAtr { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxWhipsawBodyRatio { get; }

    [JsonConstructor]
    public FailedReclaimProfile(int maxReclaimAgeBars, decimal minBreachAtr, decimal maxBreachAtr,
        decimal minDirectionalCloseLocation, decimal maxReclaimExtensionAtr,
        bool rejectCounterHtfTrend, bool useSweepExtremeStop,
        bool includePreviousUtcDayExtremes = false,
        decimal? minSweepVolumeRatio = null,
        decimal? maxWhipsawRangeAtr = null,
        decimal? maxWhipsawBodyRatio = null)
    {
        if (maxReclaimAgeBars <= 0
            || minBreachAtr < 0m
            || maxBreachAtr <= 0m
            || minBreachAtr > maxBreachAtr
            || minDirectionalCloseLocation < 0m || minDirectionalCloseLocation > 1m
            || maxReclaimExtensionAtr <= 0m
            || minSweepVolumeRatio is <= 0m
            || (maxWhipsawRangeAtr is null != maxWhipsawBodyRatio is null)
            || maxWhipsawRangeAtr is <= 0m
            || maxWhipsawBodyRatio is <= 0m or > 1m)
        {
            throw new ArgumentOutOfRangeException(nameof(maxReclaimAgeBars),
                "Failed-reclaim profile parameters must be explicit and valid.");
        }
        MaxReclaimAgeBars = maxReclaimAgeBars;
        MinBreachAtr = minBreachAtr;
        MaxBreachAtr = maxBreachAtr;
        MinDirectionalCloseLocation = minDirectionalCloseLocation;
        MaxReclaimExtensionAtr = maxReclaimExtensionAtr;
        RejectCounterHtfTrend = rejectCounterHtfTrend;
        UseSweepExtremeStop = useSweepExtremeStop;
        IncludePreviousUtcDayExtremes = includePreviousUtcDayExtremes;
        MinSweepVolumeRatio = minSweepVolumeRatio;
        MaxWhipsawRangeAtr = maxWhipsawRangeAtr;
        MaxWhipsawBodyRatio = maxWhipsawBodyRatio;
    }
}

/// <summary>Optional multi-bar consolidation box and HTF trend alignment policy for Volatility Compression/Expansion (v2).</summary>
public sealed record CompressionExpansionProfile
{
    public int BoxBreakoutBars { get; }
    public bool RequireHtfTrendAlignment { get; }

    [JsonConstructor]
    public CompressionExpansionProfile(int boxBreakoutBars, bool requireHtfTrendAlignment)
    {
        if (boxBreakoutBars <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(boxBreakoutBars),
                "Compression-expansion box breakout bars must be positive.");
        }
        BoxBreakoutBars = boxBreakoutBars;
        RequireHtfTrendAlignment = requireHtfTrendAlignment;
    }
}

/// <summary>Explicit, independent public-research strategy settings.</summary>
public sealed record SignalResearchStrategyPolicy
{
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; }
    public string PolicyVersion { get; }
    public ImmutableValueList<string> BoundaryTimeframes { get; }
    public ImmutableValueList<string> CenterRetestTimeframes { get; }
    public ImmutableValueList<string> FailedReclaimTimeframes { get; }
    public ImmutableValueList<string> BreakoutRetestTimeframes { get; }
    public ImmutableValueList<string> FlowStochasticTimeframes { get; }
    public ImmutableValueList<string> FlowRsiTimeframes { get; }
    public ImmutableValueList<string> FlowAtrTimeframes { get; }
    public ImmutableValueList<string> CompressionTimeframes { get; }
    public int StructuralMaximumAgeBars { get; }
    public int FlowLookbackBars { get; }
    public int FlowSmoothingBars { get; }
    public decimal FlowLowerExtreme { get; }
    public decimal FlowUpperExtreme { get; }
    public decimal FlowAtrScale { get; }
    public int CompressionLookbackBars { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FailedReclaimProfile? FailedReclaim { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompressionExpansionProfile? Compression { get; }

    [JsonConstructor]
    public SignalResearchStrategyPolicy(int formatVersion, string policyVersion,
        ImmutableValueList<string> boundaryTimeframes,
        ImmutableValueList<string> centerRetestTimeframes,
        ImmutableValueList<string> failedReclaimTimeframes,
        ImmutableValueList<string> breakoutRetestTimeframes,
        ImmutableValueList<string> flowStochasticTimeframes,
        ImmutableValueList<string> flowRsiTimeframes,
        ImmutableValueList<string> flowAtrTimeframes,
        ImmutableValueList<string> compressionTimeframes, int structuralMaximumAgeBars,
        int flowLookbackBars, int flowSmoothingBars, decimal flowLowerExtreme,
        decimal flowUpperExtreme, decimal flowAtrScale, int compressionLookbackBars,
        FailedReclaimProfile? failedReclaim = null,
        CompressionExpansionProfile? compression = null)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(formatVersion, CurrentFormatVersion);
        ContractGuard.RequireText(policyVersion, nameof(policyVersion));
        if (structuralMaximumAgeBars <= 0 || flowLookbackBars < 2
            || flowSmoothingBars <= 0 || flowLowerExtreme <= 0m
            || flowUpperExtreme >= 100m || flowLowerExtreme >= flowUpperExtreme
            || flowAtrScale <= 0m || compressionLookbackBars < 2
            || (failedReclaim is not null && failedReclaim.MaxReclaimAgeBars > structuralMaximumAgeBars)
            || (compression is not null && compression.BoxBreakoutBars > compressionLookbackBars))
        {
            throw new ArgumentOutOfRangeException(nameof(structuralMaximumAgeBars),
                "Research strategy periods and thresholds must be explicit and valid.");
        }
        FormatVersion = formatVersion;
        PolicyVersion = policyVersion;
        BoundaryTimeframes = ValidateTimeframes(boundaryTimeframes);
        CenterRetestTimeframes = ValidateTimeframes(centerRetestTimeframes);
        FailedReclaimTimeframes = ValidateTimeframes(failedReclaimTimeframes);
        BreakoutRetestTimeframes = ValidateTimeframes(breakoutRetestTimeframes);
        FlowStochasticTimeframes = ValidateTimeframes(flowStochasticTimeframes);
        FlowRsiTimeframes = ValidateTimeframes(flowRsiTimeframes);
        FlowAtrTimeframes = ValidateTimeframes(flowAtrTimeframes);
        CompressionTimeframes = ValidateTimeframes(compressionTimeframes);
        StructuralMaximumAgeBars = structuralMaximumAgeBars;
        FlowLookbackBars = flowLookbackBars;
        FlowSmoothingBars = flowSmoothingBars;
        FlowLowerExtreme = flowLowerExtreme;
        FlowUpperExtreme = flowUpperExtreme;
        FlowAtrScale = flowAtrScale;
        CompressionLookbackBars = compressionLookbackBars;
        FailedReclaim = failedReclaim;
        Compression = compression;
    }

    private static ImmutableValueList<string> ValidateTimeframes(
        ImmutableValueList<string> timeframes)
    {
        ArgumentNullException.ThrowIfNull(timeframes);
        if (timeframes.Any(static timeframe => PublicSignalTimeframes.ContextForSetup(timeframe) is null)
            || timeframes.Distinct(StringComparer.Ordinal).Count() != timeframes.Count)
        {
            throw new ArgumentException("Research strategy timeframes must be unique and supported.",
                nameof(timeframes));
        }
        return new ImmutableValueList<string>(timeframes.Order(StringComparer.Ordinal));
    }
}
