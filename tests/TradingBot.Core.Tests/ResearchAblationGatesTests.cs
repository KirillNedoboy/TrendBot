using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class ResearchAblationGatesTests
{
    private static readonly DateTimeOffset Day1 = new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly InstrumentId Instrument = new("BTCUSDT");

    [Fact]
    public void CausalUtcVwapComputesExactCurrentUtcDayRatioAndFailsClosedOnZeroVolume()
    {
        ScreenerBar[] bars =
        [
            // Previous UTC day bar must NOT contaminate today's UTC-VWAP!
            Bar(Day1.AddHours(-1), 200m, 200m, 200m, 200m, volume: 100m, quoteVolume: 20_000m, seq: 1),
            // Current UTC day bars: (1000 + 2200) / (10 + 20) = 3200 / 30 = 106.6666...
            Bar(Day1.AddHours(0), 100m, 102m, 98m, 100m, volume: 10m, quoteVolume: 1_000m, seq: 2),
            Bar(Day1.AddHours(1), 108m, 112m, 107m, 110m, volume: 20m, quoteVolume: 2_200m, seq: 3)
        ];

        AblationGateEvaluation longDiscount = ResearchAblationGates.EvaluateUtcVwapGate(
            bars, barIndex: 2, Direction.Long, AblationContextGateKind.UtcVwapDiscount);
        Assert.Equal(AblationGateState.Rejected, longDiscount.State);
        Assert.Equal("ablation-utc-vwap-discount-rejected", longDiscount.Reason);
        Assert.NotNull(longDiscount.ObservedValue);
        Assert.Equal(3200m / 30m, longDiscount.ObservedValue!.Value);

        // Close=110 >= VWAP=106.67 -> Short discount gate passes; Long aligned gate passes!
        AblationGateEvaluation shortDiscount = ResearchAblationGates.EvaluateUtcVwapGate(
            bars, barIndex: 2, Direction.Short, AblationContextGateKind.UtcVwapDiscount);
        Assert.Equal(AblationGateState.Allowed, shortDiscount.State);

        AblationGateEvaluation longAligned = ResearchAblationGates.EvaluateUtcVwapGate(
            bars, barIndex: 2, Direction.Long, AblationContextGateKind.UtcVwapAligned);
        Assert.Equal(AblationGateState.Allowed, longAligned.State);

        // Zero volume -> fail-closed Unknown (never zero / never pass).
        ScreenerBar[] zeroVol = [Bar(Day1, 100m, 100m, 100m, 100m, volume: 0m, quoteVolume: 0m, seq: 1)];
        AblationGateEvaluation unknown = ResearchAblationGates.EvaluateUtcVwapGate(
            zeroVol, barIndex: 0, Direction.Long, AblationContextGateKind.UtcVwapDiscount);
        Assert.Equal(AblationGateState.Unknown, unknown.State);
        Assert.Equal("ablation-utc-vwap-zero-volume", unknown.Reason);
    }

    [Fact]
    public void CausalFundingCrowdingGateUsesStrictlyPriorFundingRateAndFailsClosedWithoutCoverage()
    {
        DateTimeOffset decisionTime = new(2026, 2, 1, 12, 0, 0, TimeSpan.Zero);
        DateTimeOffset t08 = new(2026, 2, 1, 8, 0, 0, TimeSpan.Zero);
        DateTimeOffset t16 = new(2026, 2, 1, 16, 0, 0, TimeSpan.Zero);
        ResearchFundingSeries series = new("BTCUSDT",
            new(["2026-02"]),
            new([
                // 08:00 UTC: +8 bps (+0.0008) -> crowded longs!
                ResearchFundingRateObservation.Create("BTCUSDT", t08.ToUnixTimeMilliseconds(), 8, 0.0008m),
                // 16:00 UTC (FUTURE relative to 12:00!): -1 bps -> MUST NOT be visible at 12:00!
                ResearchFundingRateObservation.Create("BTCUSDT", t16.ToUnixTimeMilliseconds(), 8, -0.0001m)
            ]));

        // At 12:00 UTC, latest causal rate is +8 bps (> 5 bps cap): Long rejected, Short allowed!
        AblationGateEvaluation longCrowded = ResearchAblationGates.EvaluateFundingCrowdingGate(
            series, decisionTime, Direction.Long, maxAdverseFundingRateBps: 5.0m);
        Assert.Equal(AblationGateState.Rejected, longCrowded.State);
        Assert.Equal("ablation-funding-crowding-rejected", longCrowded.Reason);
        Assert.Equal(8.0m, longCrowded.ObservedValue);

        AblationGateEvaluation shortOk = ResearchAblationGates.EvaluateFundingCrowdingGate(
            series, decisionTime, Direction.Short, maxAdverseFundingRateBps: 5.0m);
        Assert.Equal(AblationGateState.Allowed, shortOk.State);

        // Missing funding coverage -> fail-closed Unknown!
        AblationGateEvaluation missing = ResearchAblationGates.EvaluateFundingCrowdingGate(
            null, decisionTime, Direction.Long, maxAdverseFundingRateBps: 5.0m);
        Assert.Equal(AblationGateState.Unknown, missing.State);
        Assert.Equal("ablation-funding-coverage-unknown", missing.Reason);

        // Unverified month -> fail-closed Unknown!
        ResearchFundingSeries unverified = new("BTCUSDT", new([]), new([]));
        AblationGateEvaluation unverifiedResult = ResearchAblationGates.EvaluateFundingCrowdingGate(
            unverified, decisionTime, Direction.Long, maxAdverseFundingRateBps: 5.0m);
        Assert.Equal(AblationGateState.Unknown, unverifiedResult.State);
    }

    [Fact]
    public void LaneBCGateFailsClosedWhenRequiredAndAbsentButPassesLaneAWhenOptional()
    {
        AblationGateEvaluation requiredMissing = ResearchAblationGates.EvaluateLaneBCGate(
            AblationLaneBCMode.Required, historicalAllowed: null);
        Assert.Equal(AblationGateState.Unknown, requiredMissing.State);
        Assert.Equal("ablation-lane-bc-coverage-unavailable", requiredMissing.Reason);

        AblationGateEvaluation optionalMissing = ResearchAblationGates.EvaluateLaneBCGate(
            AblationLaneBCMode.OptionalWhenAvailable, historicalAllowed: null);
        Assert.Equal(AblationGateState.Allowed, optionalMissing.State);
        Assert.Equal("ablation-lane-a-only-no-lane-bc-archive", optionalMissing.Reason);

        AblationGateEvaluation requiredAllowed = ResearchAblationGates.EvaluateLaneBCGate(
            AblationLaneBCMode.Required, historicalAllowed: true);
        Assert.Equal(AblationGateState.Allowed, requiredAllowed.State);

        AblationGateEvaluation requiredRejected = ResearchAblationGates.EvaluateLaneBCGate(
            AblationLaneBCMode.Required, historicalAllowed: false);
        Assert.Equal(AblationGateState.Rejected, requiredRejected.State);
    }

    private static ScreenerBar Bar(DateTimeOffset open, decimal o, decimal h, decimal l, decimal c,
        decimal volume, decimal quoteVolume, long seq)
    {
        UtcTimestamp openTs = new(open);
        UtcTimestamp closeTs = new(open.AddHours(1));
        Bar raw = new($"bar-{seq}", Instrument, closeTs, openTs, closeTs,
            new Price(o), new Price(h), new Price(l), new Price(c), new Quantity(volume));
        return new ScreenerBar("fixture", raw, quoteVolume, closeTs, closeTs, seq);
    }
}
