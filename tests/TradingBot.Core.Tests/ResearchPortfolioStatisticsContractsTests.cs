using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class ResearchPortfolioStatisticsContractsTests
{
    [Fact]
    public void HistoricalLeakageGuardRejectsOosOverlapWithAnyOfTheSevenPreviouslyViewedWindows()
    {
        // Overlaps "strong-rise" (2024-11-01..2024-11-19)
        ResearchWalkForwardFoldSpec leakedFold = new(
            "fold-leaked",
            new(2024, 9, 1, 0, 0, 0, TimeSpan.Zero),
            new(2024, 10, 25, 0, 0, 0, TimeSpan.Zero),
            new(2024, 11, 5, 0, 0, 0, TimeSpan.Zero),
            new(2024, 11, 20, 0, 0, 0, TimeSpan.Zero),
            embargoHours: 96);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            ResearchHistoricalLeakageGuard.ValidateWalkForwardAndHoldout([leakedFold], maxHoldingHorizonHours: 96));
        Assert.Contains("strong-rise", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HistoricalLeakageGuardRejectsEmbargoShorterThanMaxHoldingHorizon()
    {
        ResearchWalkForwardFoldSpec shortEmbargo = new(
            "fold-short-embargo",
            new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new(2025, 1, 10, 0, 0, 0, TimeSpan.Zero),
            new(2025, 1, 13, 0, 0, 0, TimeSpan.Zero),
            new(2025, 1, 20, 0, 0, 0, TimeSpan.Zero),
            embargoHours: 48);

        Assert.Throws<InvalidDataException>(() =>
            ResearchHistoricalLeakageGuard.ValidateWalkForwardAndHoldout([shortEmbargo], maxHoldingHorizonHours: 96));
    }

    [Fact]
    public void HistoricalLeakageGuardAcceptsClean2025WalkForwardAndEmbargoedBlindHoldout()
    {
        ResearchWalkForwardFoldSpec fold1 = new(
            "wf-2025-q1",
            new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new(2025, 1, 10, 0, 0, 0, TimeSpan.Zero),
            new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero),
            new(2025, 1, 26, 0, 0, 0, TimeSpan.Zero),
            embargoHours: 96);
        ResearchBlindHoldoutSpec holdout = new(
            "blind-2025-q4",
            new(2025, 10, 15, 0, 0, 0, TimeSpan.Zero),
            new(2025, 11, 15, 0, 0, 0, TimeSpan.Zero),
            new string('b', 64));

        ResearchHistoricalLeakageGuard.ValidateWalkForwardAndHoldout([fold1], maxHoldingHorizonHours: 96, holdout);
    }

    [Fact]
    public void HistoricalLeakageGuardRejectsBlindHoldoutWithoutEmbargoAfterWalkForward()
    {
        ResearchWalkForwardFoldSpec fold = new(
            "wf-2025-q3",
            new(2025, 7, 1, 0, 0, 0, TimeSpan.Zero),
            new(2025, 7, 10, 0, 0, 0, TimeSpan.Zero),
            new(2025, 7, 15, 0, 0, 0, TimeSpan.Zero),
            new(2025, 7, 26, 0, 0, 0, TimeSpan.Zero),
            embargoHours: 96);
        // Only 24h after OosEndUtc (< 96h embargo)
        ResearchBlindHoldoutSpec tooCloseHoldout = new(
            "blind-too-close",
            new(2025, 7, 27, 0, 0, 0, TimeSpan.Zero),
            new(2025, 8, 10, 0, 0, 0, TimeSpan.Zero),
            new string('c', 64));

        Assert.Throws<InvalidDataException>(() =>
            ResearchHistoricalLeakageGuard.ValidateWalkForwardAndHoldout([fold], maxHoldingHorizonHours: 96, tooCloseHoldout));
    }

    [Fact]
    public void PurgeTrainingTradesRemovesTradesWhoseHoldingSpanEntersEmbargoZone()
    {
        ResearchWalkForwardFoldSpec fold = new(
            "wf-purge-test",
            new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
            new(2025, 1, 10, 0, 0, 0, TimeSpan.Zero),
            new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero),
            new(2025, 1, 25, 0, 0, 0, TimeSpan.Zero),
            embargoHours: 96);

        // Embargo zone starts 2025-01-11 00:00Z (OosStart - 96h)
        ResearchPortfolioTradeRecord safeTrade = new("H1", "BTCUSDT", "p1", "validation", 1.0m,
            new(new(2025, 1, 2, 0, 0, 0, TimeSpan.Zero)),
            new(new(2025, 1, 4, 0, 0, 0, TimeSpan.Zero)),
            1000m, 25m, 0.025m, 0.5m);
        ResearchPortfolioTradeRecord leakedTrade = new("H1", "ETHUSDT", "p1", "validation", 1.0m,
            new(new(2025, 1, 9, 0, 0, 0, TimeSpan.Zero)),
            new(new(2025, 1, 12, 0, 0, 0, TimeSpan.Zero)), // exits inside embargo zone!
            1000m, 40m, 0.04m, 0.8m);

        var (clean, purged) = ResearchHistoricalLeakageGuard.PurgeTrainingTrades([safeTrade, leakedTrade], fold);
        Assert.Equal(1, purged);
        Assert.Single(clean);
        Assert.Equal("BTCUSDT", clean[0].Symbol);
    }
}
