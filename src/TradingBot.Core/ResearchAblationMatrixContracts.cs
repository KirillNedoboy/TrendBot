using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace TradingBot.Core;

public enum AblationLaneBCMode
{
    None,
    OptionalWhenAvailable,
    Required
}

public enum AblationStopMode
{
    BaselineAtr,
    StructuralSweepExtremum,
    DonchianChannel13
}

public enum AblationExitMode
{
    FixedTarget,
    Trailing21
}

public enum AblationContextGateKind
{
    None,
    UtcVwapDiscount,
    UtcVwapAligned,
    ObservedLiquidation
}

public enum AblationRegimeFilterKind
{
    None,
    FundingCrowding,
    VolatilityExhaustion
}

/// <summary>One preregistered hypothesis cell in the H1–H9 ablation matrix.</summary>
public sealed record ResearchAblationHypothesis
{
    private static readonly HashSet<string> CanonicalIds = new(
        ["H1", "H2", "H3", "H4", "H5", "H6", "H7", "H8", "H9"], StringComparer.Ordinal);

    public string HypothesisId { get; }
    public string Title { get; }
    public SetupType Family { get; }
    public string SetupTimeframe { get; }
    public string ContextTimeframe { get; }
    public AblationLaneBCMode LaneBCMode { get; }
    public AblationStopMode StopMode { get; }
    public AblationExitMode ExitMode { get; }
    public AblationContextGateKind ContextGate { get; }
    public AblationRegimeFilterKind RegimeFilter { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MaxAdverseFundingRateBps { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? StructuralStopBufferAtr { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FailedReclaimProfile? FailedReclaim { get; }

    [JsonConstructor]
    public ResearchAblationHypothesis(
        string hypothesisId,
        string title,
        SetupType family,
        string setupTimeframe,
        string contextTimeframe,
        AblationLaneBCMode laneBCMode,
        AblationStopMode stopMode,
        AblationExitMode exitMode,
        AblationContextGateKind contextGate,
        AblationRegimeFilterKind regimeFilter,
        decimal? maxAdverseFundingRateBps = null,
        decimal? structuralStopBufferAtr = null,
        FailedReclaimProfile? failedReclaim = null)
    {
        ContractGuard.RequireText(hypothesisId, nameof(hypothesisId));
        ContractGuard.RequireText(title, nameof(title));
        ContractGuard.RequireDefined(family, nameof(family));
        ContractGuard.RequireDefined(laneBCMode, nameof(laneBCMode));
        ContractGuard.RequireDefined(stopMode, nameof(stopMode));
        ContractGuard.RequireDefined(exitMode, nameof(exitMode));
        ContractGuard.RequireDefined(contextGate, nameof(contextGate));
        ContractGuard.RequireDefined(regimeFilter, nameof(regimeFilter));

        if (!CanonicalIds.Contains(hypothesisId))
        {
            throw new ArgumentException($"HypothesisId '{hypothesisId}' must be one of H1–H9.", nameof(hypothesisId));
        }

        if (family is not (SetupType.FailedBreakoutReclaim
            or SetupType.DonchianFlowBreakout
            or SetupType.VolatilityCompressionExpansion))
        {
            throw new ArgumentException(
                $"Family '{family}' is excluded from the preregistered H1–H9 ablation matrix.",
                nameof(family));
        }

        if (setupTimeframe is not ("30m" or "1h"))
        {
            throw new ArgumentException(
                $"SetupTimeframe '{setupTimeframe}' is forbidden in H1–H9 (only 30m or 1h allowed).",
                nameof(setupTimeframe));
        }

        if (family == SetupType.DonchianFlowBreakout && setupTimeframe != "1h")
        {
            throw new ArgumentException(
                "Donchian-flow is restricted to 1h in the preregistered H1–H9 matrix (no donchian-30m).",
                nameof(setupTimeframe));
        }

        string? expectedContext = PublicSignalTimeframes.ContextForSetup(setupTimeframe);
        if (!StringComparer.Ordinal.Equals(contextTimeframe, expectedContext))
        {
            throw new ArgumentException(
                $"ContextTimeframe '{contextTimeframe}' must match '{expectedContext}' for setup '{setupTimeframe}'.",
                nameof(contextTimeframe));
        }

        if (regimeFilter == AblationRegimeFilterKind.FundingCrowding)
        {
            if (maxAdverseFundingRateBps is not > 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(maxAdverseFundingRateBps),
                    "FundingCrowding filter requires a positive MaxAdverseFundingRateBps.");
            }
        }
        else if (maxAdverseFundingRateBps is not null)
        {
            throw new ArgumentException(
                "MaxAdverseFundingRateBps is only valid when RegimeFilter is FundingCrowding.",
                nameof(maxAdverseFundingRateBps));
        }

        if (stopMode == AblationStopMode.StructuralSweepExtremum)
        {
            if (family != SetupType.FailedBreakoutReclaim)
            {
                throw new ArgumentException(
                    "StructuralSweepExtremum stop is only valid for FailedBreakoutReclaim.",
                    nameof(stopMode));
            }
            if (structuralStopBufferAtr is not > 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(structuralStopBufferAtr),
                    "StructuralSweepExtremum requires a positive StructuralStopBufferAtr.");
            }
        }
        else if (structuralStopBufferAtr is not null)
        {
            throw new ArgumentException(
                "StructuralStopBufferAtr is only valid when StopMode is StructuralSweepExtremum.",
                nameof(structuralStopBufferAtr));
        }

        if (stopMode == AblationStopMode.DonchianChannel13 && family != SetupType.DonchianFlowBreakout)
        {
            throw new ArgumentException("DonchianChannel13 stop is only valid for DonchianFlowBreakout.", nameof(stopMode));
        }

        HypothesisId = hypothesisId;
        Title = title;
        Family = family;
        SetupTimeframe = setupTimeframe;
        ContextTimeframe = contextTimeframe;
        LaneBCMode = laneBCMode;
        StopMode = stopMode;
        ExitMode = exitMode;
        ContextGate = contextGate;
        RegimeFilter = regimeFilter;
        MaxAdverseFundingRateBps = maxAdverseFundingRateBps;
        StructuralStopBufferAtr = structuralStopBufferAtr;
        FailedReclaim = failedReclaim;
    }
}

/// <summary>
/// Preregistered frozen ablation matrix manifest (H1–H9) with SHA-256 lock and explicit M_total trial accounting.
/// </summary>
public sealed record ResearchAblationMatrixManifest
{
    public const string CurrentVersion = "ablation-matrix-h1-h9-v1";
    private static readonly string[] RequiredOrder = ["H1", "H2", "H3", "H4", "H5", "H6", "H7", "H8", "H9"];

    public string Version { get; }
    public ImmutableValueList<string> Symbols { get; }
    public ResearchSizingPolicy Sizing { get; }
    public ResearchExecutionCostProfile CostProfile { get; }
    public ImmutableValueList<decimal> StressMultipliers { get; }
    public int PriorEvaluatedTrials { get; }
    public ImmutableValueList<ResearchAblationHypothesis> Hypotheses { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeclaredManifestSha256 { get; init; }

    /// <summary>Explicit cumulative trial counter M_total = PriorEvaluatedTrials + Hypotheses.Count.</summary>
    [JsonIgnore]
    public int TotalTrials => checked(PriorEvaluatedTrials + Hypotheses.Count);

    [JsonConstructor]
    public ResearchAblationMatrixManifest(
        string version,
        ImmutableValueList<string> symbols,
        ResearchSizingPolicy sizing,
        ResearchExecutionCostProfile costProfile,
        ImmutableValueList<decimal> stressMultipliers,
        int priorEvaluatedTrials,
        ImmutableValueList<ResearchAblationHypothesis> hypotheses,
        string? declaredManifestSha256 = null)
    {
        if (!StringComparer.Ordinal.Equals(version, CurrentVersion))
        {
            throw new ArgumentException($"Unsupported ablation matrix version '{version}'.", nameof(version));
        }

        ArgumentNullException.ThrowIfNull(symbols);
        ArgumentNullException.ThrowIfNull(sizing);
        ArgumentNullException.ThrowIfNull(costProfile);
        ArgumentNullException.ThrowIfNull(stressMultipliers);
        ArgumentNullException.ThrowIfNull(hypotheses);
        ArgumentOutOfRangeException.ThrowIfNegative(priorEvaluatedTrials);

        if (symbols.Count == 0
            || symbols.Any(static s => string.IsNullOrWhiteSpace(s)
                || !StringComparer.Ordinal.Equals(s, s.Trim().ToUpperInvariant()))
            || symbols.Distinct(StringComparer.Ordinal).Count() != symbols.Count)
        {
            throw new ArgumentException("Ablation symbols must be non-empty, unique, uppercase instruments.", nameof(symbols));
        }

        if (!stressMultipliers.Contains(1.0m) || !stressMultipliers.Contains(1.5m) || !stressMultipliers.Contains(2.0m)
            || stressMultipliers.Any(static m => m <= 0m)
            || stressMultipliers.Distinct().Count() != stressMultipliers.Count)
        {
            throw new ArgumentException("StressMultipliers must be unique, positive, and include 1.0, 1.5, and 2.0.", nameof(stressMultipliers));
        }

        if (hypotheses.Count != RequiredOrder.Length)
        {
            throw new ArgumentException("The preregistered ablation matrix must contain exactly 9 hypotheses (H1–H9).", nameof(hypotheses));
        }

        for (int index = 0; index < RequiredOrder.Length; index++)
        {
            if (hypotheses[index] is null || !StringComparer.Ordinal.Equals(hypotheses[index].HypothesisId, RequiredOrder[index]))
            {
                throw new ArgumentException(
                    $"Hypotheses must be ordered canonically H1–H9 (expected '{RequiredOrder[index]}' at index {index}).",
                    nameof(hypotheses));
            }
        }

        Version = version;
        Symbols = symbols;
        Sizing = sizing;
        CostProfile = costProfile;
        StressMultipliers = stressMultipliers;
        PriorEvaluatedTrials = priorEvaluatedTrials;
        Hypotheses = hypotheses;
        DeclaredManifestSha256 = string.IsNullOrWhiteSpace(declaredManifestSha256) ? null : declaredManifestSha256.Trim();
    }

    public string ComputeManifestSha256()
    {
        string canonical = CoreJsonSerializer.Serialize(new
        {
            Version,
            Symbols,
            Sizing,
            CostProfile,
            StressMultipliers,
            PriorEvaluatedTrials,
            Hypotheses
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public void VerifyDeclaredHash()
    {
        if (string.IsNullOrWhiteSpace(DeclaredManifestSha256))
        {
            throw new InvalidDataException("Preregistered ablation manifest requires a non-empty DeclaredManifestSha256.");
        }

        string computed = ComputeManifestSha256();
        if (!StringComparer.Ordinal.Equals(DeclaredManifestSha256, computed))
        {
            throw new InvalidDataException(
                $"Ablation manifest SHA-256 mismatch: declared '{DeclaredManifestSha256}', computed '{computed}'.");
        }
    }
}
