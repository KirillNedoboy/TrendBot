using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class ResearchAblationMatrixContractsTests
{
    private static ResearchExecutionCostProfile DefaultCostProfile() => new(
        "binance-usdm-vip0-conservative-taker-v1",
        makerFeeBps: 2m,
        takerFeeBps: 5m,
        halfSpreadBps: 1.5m,
        slippage: new ResearchVolatilitySlippageModel(1.0m, 0.05m),
        entryLiquidity: ResearchLiquidityRole.Taker,
        targetLiquidity: ResearchLiquidityRole.Taker,
        stopLiquidity: ResearchLiquidityRole.Taker,
        stressMultiplier: 1.0m);

    private static ResearchSizingPolicy DefaultSizing() => new(10_000m, 0.005m, 5_000m, "USDT");

    private static ImmutableValueList<ResearchAblationHypothesis> CanonicalHypotheses() => new(
    [
        new("H1", "Failed-Breakout Reclaim 30m/1h Lane A control", SetupType.FailedBreakoutReclaim, "30m", "1h",
            AblationLaneBCMode.None, AblationStopMode.BaselineAtr, AblationExitMode.FixedTarget,
            AblationContextGateKind.None, AblationRegimeFilterKind.None),
        new("H2", "H1 + Lane B/C OI/trade-window ablation", SetupType.FailedBreakoutReclaim, "30m", "1h",
            AblationLaneBCMode.Required, AblationStopMode.BaselineAtr, AblationExitMode.FixedTarget,
            AblationContextGateKind.None, AblationRegimeFilterKind.None),
        new("H3", "Failed-Breakout Reclaim 1h/4h timeframe ablation", SetupType.FailedBreakoutReclaim, "1h", "4h",
            AblationLaneBCMode.OptionalWhenAvailable, AblationStopMode.BaselineAtr, AblationExitMode.FixedTarget,
            AblationContextGateKind.None, AblationRegimeFilterKind.None),
        new("H4", "Failed-Breakout Reclaim 30m/1h structural sweep SL ablation", SetupType.FailedBreakoutReclaim, "30m", "1h",
            AblationLaneBCMode.OptionalWhenAvailable, AblationStopMode.StructuralSweepExtremum, AblationExitMode.FixedTarget,
            AblationContextGateKind.None, AblationRegimeFilterKind.None,
            structuralStopBufferAtr: 0.1m,
            failedReclaim: new FailedReclaimProfile(6, 0.15m, 2.5m, 0.55m, 1.5m, false, true)),
        new("H5", "Failed-Breakout Reclaim 30m/1h + binary UTC-VWAP v6 context gate", SetupType.FailedBreakoutReclaim, "30m", "1h",
            AblationLaneBCMode.OptionalWhenAvailable, AblationStopMode.BaselineAtr, AblationExitMode.FixedTarget,
            AblationContextGateKind.UtcVwapDiscount, AblationRegimeFilterKind.None),
        new("H6", "Donchian-flow 1h Lane A SL13/TP89 control B", SetupType.DonchianFlowBreakout, "1h", "4h",
            AblationLaneBCMode.None, AblationStopMode.DonchianChannel13, AblationExitMode.FixedTarget,
            AblationContextGateKind.None, AblationRegimeFilterKind.None),
        new("H7", "Donchian-flow 1h trailing channel exit right-tail ablation", SetupType.DonchianFlowBreakout, "1h", "4h",
            AblationLaneBCMode.None, AblationStopMode.DonchianChannel13, AblationExitMode.Trailing21,
            AblationContextGateKind.None, AblationRegimeFilterKind.None),
        new("H8", "H7 + predeclared perpetual funding-crowding filter", SetupType.DonchianFlowBreakout, "1h", "4h",
            AblationLaneBCMode.OptionalWhenAvailable, AblationStopMode.DonchianChannel13, AblationExitMode.Trailing21,
            AblationContextGateKind.None, AblationRegimeFilterKind.FundingCrowding,
            maxAdverseFundingRateBps: 5.0m),
        new("H9", "Compression/Expansion 1h/4h trailing orthogonal comparator", SetupType.VolatilityCompressionExpansion, "1h", "4h",
            AblationLaneBCMode.OptionalWhenAvailable, AblationStopMode.BaselineAtr, AblationExitMode.Trailing21,
            AblationContextGateKind.None, AblationRegimeFilterKind.None)
    ]);

    private static ResearchAblationMatrixManifest CreateManifest(string? declaredHash = null, int priorTrials = 432) => new(
        ResearchAblationMatrixManifest.CurrentVersion,
        new(["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"]),
        DefaultSizing(),
        DefaultCostProfile(),
        new([1.0m, 1.5m, 2.0m]),
        priorTrials,
        CanonicalHypotheses(),
        declaredHash);

    [Fact]
    public void CanonicalH1ToH9ManifestComputesDeterministicSha256LocksHashAndTracksMTotal()
    {
        ResearchAblationMatrixManifest unlocked = CreateManifest(declaredHash: null, priorTrials: 432);
        Assert.Equal(441, unlocked.TotalTrials);
        string hash1 = unlocked.ComputeManifestSha256();
        string hash2 = CreateManifest(declaredHash: null, priorTrials: 432).ComputeManifestSha256();
        Assert.Equal(64, hash1.Length);
        Assert.Equal(hash1, hash2);

        ResearchAblationMatrixManifest locked = unlocked with { DeclaredManifestSha256 = hash1 };
        locked.VerifyDeclaredHash();

        string json = CoreJsonSerializer.Serialize(locked);
        ResearchAblationMatrixManifest roundTrip = CoreJsonSerializer.Deserialize<ResearchAblationMatrixManifest>(json);
        Assert.Equal(locked, roundTrip);
        roundTrip.VerifyDeclaredHash();

        ResearchAblationMatrixManifest tampered = CreateManifest(declaredHash: hash1, priorTrials: 0);
        Assert.Throws<InvalidDataException>(() => tampered.VerifyDeclaredHash());
        Assert.Throws<InvalidDataException>(() => unlocked.VerifyDeclaredHash());
    }

    [Theory]
    [InlineData(SetupType.BoundaryRejection)]
    [InlineData(SetupType.CenterRetest)]
    [InlineData(SetupType.FlowAtrRecovery)]
    [InlineData(SetupType.FlowStochasticRecovery)]
    [InlineData(SetupType.FlowRsiRecovery)]
    [InlineData(SetupType.BreakoutRetestContinuation)]
    public void AblationHypothesisRejectsForbiddenOverloadedFamilies(SetupType forbiddenFamily)
    {
        Assert.Throws<ArgumentException>(() => new ResearchAblationHypothesis(
            "H1", "forbidden", forbiddenFamily, "1h", "4h",
            AblationLaneBCMode.None, AblationStopMode.BaselineAtr, AblationExitMode.FixedTarget,
            AblationContextGateKind.None, AblationRegimeFilterKind.None));
    }

    [Fact]
    public void AblationHypothesisRejectsFiveMinuteAndDonchian30mAndMismatchedHtf()
    {
        Assert.Throws<ArgumentException>(() => new ResearchAblationHypothesis(
            "H1", "5m forbidden", SetupType.FailedBreakoutReclaim, "5m", "15m",
            AblationLaneBCMode.None, AblationStopMode.BaselineAtr, AblationExitMode.FixedTarget,
            AblationContextGateKind.None, AblationRegimeFilterKind.None));

        Assert.Throws<ArgumentException>(() => new ResearchAblationHypothesis(
            "H6", "donchian-30m forbidden", SetupType.DonchianFlowBreakout, "30m", "1h",
            AblationLaneBCMode.None, AblationStopMode.DonchianChannel13, AblationExitMode.FixedTarget,
            AblationContextGateKind.None, AblationRegimeFilterKind.None));

        Assert.Throws<ArgumentException>(() => new ResearchAblationHypothesis(
            "H3", "wrong htf", SetupType.FailedBreakoutReclaim, "1h", "1h",
            AblationLaneBCMode.None, AblationStopMode.BaselineAtr, AblationExitMode.FixedTarget,
            AblationContextGateKind.None, AblationRegimeFilterKind.None));
    }

    [Fact]
    public void ManifestRejectsMissingHypothesesOrMissingStressMultipliers()
    {
        ImmutableValueList<ResearchAblationHypothesis> onlyEight = new(CanonicalHypotheses().Take(8));
        Assert.Throws<ArgumentException>(() => new ResearchAblationMatrixManifest(
            ResearchAblationMatrixManifest.CurrentVersion,
            new(["BTCUSDT"]),
            DefaultSizing(),
            DefaultCostProfile(),
            new([1.0m, 1.5m, 2.0m]),
            432,
            onlyEight));

        Assert.Throws<ArgumentException>(() => new ResearchAblationMatrixManifest(
            ResearchAblationMatrixManifest.CurrentVersion,
            new(["BTCUSDT"]),
            DefaultSizing(),
            DefaultCostProfile(),
            new([1.0m]),
            432,
            CanonicalHypotheses()));
    }
}
