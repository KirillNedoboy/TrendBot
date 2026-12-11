using System.Text.Json.Serialization;

namespace TradingBot.Core;

public enum ShadowParityVerdict
{
    Pass,
    FailDivergenceExceeded,
    FailEmptyInterval
}

public enum ShadowParityMismatchKind
{
    MissingInReplay,
    MissingInShadow,
    StopLossDivergence,
    TakeProfitDivergence,
    LaneBCVetoDivergence
}

/// <summary>Normalized signal/veto record projected from live shadow journal or quality-replay.</summary>
public sealed record ShadowParitySignalRecord
{
    public string Source { get; }
    public string Symbol { get; }
    public string SetupTimeframe { get; }
    public SetupType Family { get; }
    public Direction Direction { get; }
    public UtcTimestamp BarCloseUtc { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? StopLoss { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? TakeProfit { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LaneBCVetoed { get; }
    public ImmutableValueList<string> LaneBCReasons { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReferenceId { get; }

    [JsonConstructor]
    public ShadowParitySignalRecord(
        string source,
        string symbol,
        string setupTimeframe,
        SetupType family,
        Direction direction,
        UtcTimestamp barCloseUtc,
        decimal? stopLoss,
        decimal? takeProfit,
        bool? laneBCVetoed,
        ImmutableValueList<string> laneBCReasons,
        string? referenceId = null)
    {
        ContractGuard.RequireText(source, nameof(source));
        ContractGuard.RequireText(symbol, nameof(symbol));
        ContractGuard.RequireText(setupTimeframe, nameof(setupTimeframe));
        ContractGuard.RequireDefined(family, nameof(family));
        ContractGuard.RequireDefined(direction, nameof(direction));
        ArgumentNullException.ThrowIfNull(barCloseUtc);
        ArgumentNullException.ThrowIfNull(laneBCReasons);

        Source = source;
        Symbol = symbol;
        SetupTimeframe = setupTimeframe;
        Family = family;
        Direction = direction;
        BarCloseUtc = barCloseUtc;
        StopLoss = stopLoss;
        TakeProfit = takeProfit;
        LaneBCVetoed = laneBCVetoed;
        LaneBCReasons = laneBCReasons;
        ReferenceId = referenceId;
    }
}

/// <summary>Predeclared fail-closed divergence thresholds for Shadow-to-Replay Parity.</summary>
public sealed record ShadowParityThresholds
{
    public double MaxSignalMismatchFraction { get; }
    public decimal MaxPriceLevelDivergenceBps { get; }
    public double MaxLaneBCVetoMismatchFraction { get; }
    public int TimestampToleranceSeconds { get; }
    public bool RequireNonEmptyInterval { get; }

    [JsonConstructor]
    public ShadowParityThresholds(
        double maxSignalMismatchFraction = 0.0,
        decimal maxPriceLevelDivergenceBps = 1.0m,
        double maxLaneBCVetoMismatchFraction = 0.0,
        int timestampToleranceSeconds = 0,
        bool requireNonEmptyInterval = true)
    {
        if (double.IsNaN(maxSignalMismatchFraction) || maxSignalMismatchFraction < 0.0 || maxSignalMismatchFraction > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSignalMismatchFraction), "MaxSignalMismatchFraction must be in [0, 1].");
        }
        if (maxPriceLevelDivergenceBps < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPriceLevelDivergenceBps), "MaxPriceLevelDivergenceBps cannot be negative.");
        }
        if (double.IsNaN(maxLaneBCVetoMismatchFraction) || maxLaneBCVetoMismatchFraction < 0.0 || maxLaneBCVetoMismatchFraction > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLaneBCVetoMismatchFraction), "MaxLaneBCVetoMismatchFraction must be in [0, 1].");
        }
        if (timestampToleranceSeconds < 0 || timestampToleranceSeconds > 300)
        {
            throw new ArgumentOutOfRangeException(nameof(timestampToleranceSeconds), "TimestampToleranceSeconds must be in [0, 300].");
        }

        MaxSignalMismatchFraction = maxSignalMismatchFraction;
        MaxPriceLevelDivergenceBps = maxPriceLevelDivergenceBps;
        MaxLaneBCVetoMismatchFraction = maxLaneBCVetoMismatchFraction;
        TimestampToleranceSeconds = timestampToleranceSeconds;
        RequireNonEmptyInterval = requireNonEmptyInterval;
    }
}

public sealed record ShadowParityMismatch(
    ShadowParityMismatchKind Kind,
    string Symbol,
    string SetupTimeframe,
    SetupType Family,
    Direction Direction,
    UtcTimestamp BarCloseUtc,
    string? ShadowValue,
    string? ReplayValue,
    decimal? DivergenceBps,
    string Detail);

public sealed record ShadowParityReport(
    string Version,
    UtcTimestamp IntervalStartUtc,
    UtcTimestamp IntervalEndUtc,
    ShadowParityThresholds Thresholds,
    int ShadowSignalCount,
    int ReplaySignalCount,
    int MatchedSignalCount,
    int MissingInReplayCount,
    int MissingInShadowCount,
    int StopLossComparedCount,
    int StopLossMismatchCount,
    decimal MaxObservedStopLossBps,
    int TakeProfitComparedCount,
    int TakeProfitMismatchCount,
    decimal MaxObservedTakeProfitBps,
    int LaneBCComparedCount,
    int LaneBCMismatchCount,
    double SignalMismatchFraction,
    double LaneBCVetoMismatchFraction,
    ShadowParityVerdict Verdict,
    string VerdictText,
    bool AutomaticExecutionAllowed,
    ImmutableValueList<string> FailedChecks,
    ImmutableValueList<ShadowParityMismatch> Mismatches);
