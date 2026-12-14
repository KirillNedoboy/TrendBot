using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class ResearchPortfolioStatisticsTests
{
    [Fact]
    public void PortfolioAggregatorEnforcesConcurrencyExposureCapsAndAlignsSimultaneousTradesToUtcBuckets()
    {
        DateTimeOffset t0 = new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero);
        ResearchPortfolioAggregationPolicy policy = new(
            initialEquityUsdt: 10_000m,
            maxOpenPositions: 2,
            maxPerSymbolPositions: 1,
            maxGrossExposureFraction: 1.0m,
            bucketHours: 24);

        ResearchPortfolioTradeRecord[] trades =
        [
            // 1. BTC admitted (notional 4000, active=1, exp=4000)
            new("H1", "BTCUSDT", "q1", "oos", 1.0m, new(t0), new(t0.AddHours(24)), 4000m, 200m, 0.05m, 2.0m),
            // 2. BTC duplicate overlapping -> skipped by per-symbol cap
            new("H1", "BTCUSDT", "q1", "oos", 1.0m, new(t0.AddHours(2)), new(t0.AddHours(20)), 2000m, 100m, 0.05m, 1.0m),
            // 3. ETH admitted (notional 4000, active=2, exp=8000)
            new("H1", "ETHUSDT", "q1", "oos", 1.0m, new(t0.AddHours(3)), new(t0.AddHours(24)), 4000m, -100m, -0.025m, -1.0m),
            // 4. SOL overlapping when 2 already open -> skipped by max open positions
            new("H1", "SOLUSDT", "q1", "oos", 1.0m, new(t0.AddHours(4)), new(t0.AddHours(24)), 1000m, 300m, 0.30m, 3.0m),
            // 5. After day 1 closes (equity=10100), BNB notional 12000 > 10100 -> skipped by gross exposure cap
            new("H1", "BNBUSDT", "q1", "oos", 1.0m, new(t0.AddDays(2)), new(t0.AddDays(3)), 12000m, 500m, 0.04m, 2.0m),
            // 6. XRP on day 3 admitted (notional 3000 <= 10100), closes day 4
            new("H1", "XRPUSDT", "q1", "oos", 1.0m, new(t0.AddDays(3)), new(t0.AddDays(4)), 3000m, 150m, 0.05m, 1.5m)
        ];

        PortfolioAggregationSummary summary = ResearchPortfolioSeriesAggregator.Aggregate(trades, policy);

        Assert.Equal(6, summary.TotalCandidateTrades);
        Assert.Equal(3, summary.AdmittedTrades);
        Assert.Equal(1, summary.SkippedByPerSymbolCap);
        Assert.Equal(1, summary.SkippedByMaxOpenPositions);
        Assert.Equal(1, summary.SkippedByGrossExposureCap);
        Assert.Equal(250m, summary.TotalNetPnlQuote); // 200 - 100 + 150
        Assert.Equal(10_250m, summary.FinalEquityUsdt);

        // Day 0..Day 4 inclusive = 5 daily UTC buckets (quiet days retained as 0.0 return!)
        Assert.Equal(5, summary.Buckets.Count);
        Assert.Equal(0m, summary.Buckets[0].RealizedNetPnlUsdt);
        Assert.Equal(100m, summary.Buckets[1].RealizedNetPnlUsdt); // BTC +200 and ETH -100 aggregated into ONE bucket!
        Assert.Equal(2, summary.Buckets[1].ClosedTradesInBucket);
        Assert.Equal(0m, summary.Buckets[2].RealizedNetPnlUsdt);
        Assert.Equal(0m, summary.Buckets[3].RealizedNetPnlUsdt);
        Assert.Equal(150m, summary.Buckets[4].RealizedNetPnlUsdt);
    }

    [Fact]
    public void StationaryBlockBootstrapIsDeterministicAndSeparatesEdgeFromNoise()
    {
        DateTimeOffset start = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        ResearchPortfolioAggregationPolicy aggPolicy = new(10_000m, 3, 1, 1.5m, 24);
        ResearchBootstrapPolicy bootPolicy = new(iterations: 1000, meanBlockLength: 4.0, seed: 424242UL, minBuckets: 10, minAdmittedTrades: 5);

        // Consistent positive edge across 40 days
        List<ResearchPortfolioTradeRecord> strong = [];
        for (int day = 0; day < 40; day++)
        {
            decimal pnl = day % 5 == 0 ? -40m : 120m;
            strong.Add(new("H1", "BTCUSDT", "q1", "oos", 1.0m,
                new(start.AddDays(day)), new(start.AddDays(day).AddHours(12)), 2000m, pnl, pnl / 2000m, pnl / 50m));
        }

        PortfolioAggregationSummary strongSummary = ResearchPortfolioSeriesAggregator.Aggregate(strong, aggPolicy);
        StationaryBootstrapResult bootA = ResearchPortfolioSeriesAggregator.RunStationaryBootstrap(strongSummary, bootPolicy);
        StationaryBootstrapResult bootB = ResearchPortfolioSeriesAggregator.RunStationaryBootstrap(strongSummary, bootPolicy);

        Assert.True(bootA.SufficientSample);
        Assert.Equal(bootA, bootB); // bitwise deterministic
        Assert.True(bootA.MeanBucketReturnCiLower > 0.0);
        Assert.True(bootA.AnnualizedSharpeCiLower > 0.0);
        Assert.True(bootA.OneSidedMeanPValue < 0.01);

        // Zero-edge alternating noise
        List<ResearchPortfolioTradeRecord> noise = [];
        for (int day = 0; day < 40; day++)
        {
            decimal pnl = day % 2 == 0 ? 50m : -50m;
            noise.Add(new("H1", "BTCUSDT", "q1", "oos", 1.0m,
                new(start.AddDays(day)), new(start.AddDays(day).AddHours(12)), 2000m, pnl, pnl / 2000m, pnl / 50m));
        }

        PortfolioAggregationSummary noiseSummary = ResearchPortfolioSeriesAggregator.Aggregate(noise, aggPolicy);
        StationaryBootstrapResult noiseBoot = ResearchPortfolioSeriesAggregator.RunStationaryBootstrap(noiseSummary, bootPolicy);
        Assert.True(noiseBoot.SufficientSample);
        Assert.True(noiseBoot.MeanBucketReturnCiLower <= 0.0);
        Assert.True(noiseBoot.OneSidedMeanPValue > 0.20);

        // Too few trades fails closed
        PortfolioAggregationSummary tinySummary = ResearchPortfolioSeriesAggregator.Aggregate(strong.Take(2).ToArray(), aggPolicy);
        StationaryBootstrapResult tinyBoot = ResearchPortfolioSeriesAggregator.RunStationaryBootstrap(tinySummary, bootPolicy);
        Assert.False(tinyBoot.SufficientSample);
        Assert.Equal(1.0, tinyBoot.OneSidedMeanPValue);
    }

    [Fact]
    public void NormalDistributionCdfAndInverseCdfMatchReferenceQuantiles()
    {
        Assert.InRange(ResearchNormalDistribution.Cdf(0.0), 0.499999, 0.500001);
        Assert.InRange(ResearchNormalDistribution.Cdf(1.9599639845), 0.974999, 0.975001);
        Assert.InRange(ResearchNormalDistribution.Cdf(-1.9599639845), 0.024999, 0.025001);

        foreach (double z in new[] { -3.0, -1.96, -0.5, 0.0, 0.5, 1.96, 3.0 })
        {
            double roundTrip = ResearchNormalDistribution.InverseCdf(ResearchNormalDistribution.Cdf(z));
            Assert.InRange(Math.Abs(roundTrip - z), 0.0, 5e-5);
        }
    }

    [Fact]
    public void MultipleTestingPenalizesByMTotal441ForHolmBhFdrAndDeflatedSharpeRatio()
    {
        ResearchMultipleTestingPolicy policy = new();
        MultipleTestingInput[] inputs =
        [
            new("H1", RawOneSidedPValue: 0.01, PerBucketSharpe: 0.25, BucketCount: 120, Skewness: 0.0, ExcessKurtosis: 0.0),
            new("H2", RawOneSidedPValue: 0.00005, PerBucketSharpe: 0.45, BucketCount: 120, Skewness: 0.0, ExcessKurtosis: 0.0),
            new("H3", RawOneSidedPValue: 0.50, PerBucketSharpe: 0.00, BucketCount: 120, Skewness: 0.0, ExcessKurtosis: 0.0)
        ];

        ImmutableValueList<MultipleTestingHypothesisResult> atM3 = ResearchMultipleTestingEvaluator.Evaluate(inputs, totalTrialsM: 3, policy);
        ImmutableValueList<MultipleTestingHypothesisResult> atM441 = ResearchMultipleTestingEvaluator.Evaluate(inputs, totalTrialsM: 441, policy);

        // H1 (raw p = 0.01) passes at M=3 (Holm = 0.02), but is crushed at M=441 (Holm = 1.0, BH = 1.0)!
        Assert.True(atM3[0].PassesHolm);
        Assert.False(atM441[0].PassesHolm);
        Assert.False(atM441[0].PassesBhFdr);
        Assert.Equal(1.0, atM441[0].HolmAdjustedPValue);

        // H2 (raw p = 0.00005) still passes Holm (441 * 0.00005 = 0.02205 <= 0.05) and BH at M=441
        Assert.True(atM441[1].PassesHolm);
        Assert.True(atM441[1].PassesBhFdr);
        Assert.InRange(atM441[1].HolmAdjustedPValue, 0.022, 0.0221);

        // DSR strictly decreases when M_total increases from 3 to 441
        Assert.True(atM441[0].ExpectedMaxNullSharpe > atM3[0].ExpectedMaxNullSharpe);
        Assert.True(atM441[0].DeflatedSharpeProbability < atM3[0].DeflatedSharpeProbability);
    }

    [Fact]
    public void LeaveOneOutDetectsSingleSymbolAndSingleWindowDependency()
    {
        DateTimeOffset t0 = new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero);
        ResearchPortfolioAggregationPolicy aggPolicy = new(10_000m, 5, 1, 2.0m, 24);

        // Only SOLUSDT is profitable (+1000); BTC and ETH lose -100 each -> excluding SOL turns net PnL negative!
        ResearchPortfolioTradeRecord[] singleCoinLuck =
        [
            new("H1", "SOLUSDT", "q1", "oos", 1.0m, new(t0), new(t0.AddHours(12)), 2000m, 1000m, 0.50m, 5.0m),
            new("H1", "BTCUSDT", "q1", "oos", 1.0m, new(t0.AddDays(1)), new(t0.AddDays(1).AddHours(12)), 2000m, -100m, -0.05m, -0.5m),
            new("H1", "ETHUSDT", "q2", "oos", 1.0m, new(t0.AddDays(2)), new(t0.AddDays(2).AddHours(12)), 2000m, -100m, -0.05m, -0.5m)
        ];

        LeaveOneOutSummary loso = ResearchLeaveOneOutEvaluator.EvaluateLeaveOneSymbolOut(
            singleCoinLuck, ["BTCUSDT", "ETHUSDT", "SOLUSDT"], aggPolicy);
        Assert.False(loso.AllPositive);
        Assert.Equal(-200m, loso.MinTotalNetPnlQuote);
        Assert.False(loso.Slices.Single(s => s.ExcludedKey == "SOLUSDT").Positive);

        // Excluding q1 leaves only ETH (-100) -> LOWO fails!
        LeaveOneOutSummary lowo = ResearchLeaveOneOutEvaluator.EvaluateLeaveOneWindowOut(
            singleCoinLuck, ["q1", "q2"], aggPolicy);
        Assert.False(lowo.AllPositive);
        Assert.Equal(-100m, lowo.MinTotalNetPnlQuote);
    }

    [Fact]
    public void BlindHoldoutJournalIsSingleUseAndRejectsSecondManifest()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "trendbot-blind-holdout-" + Guid.NewGuid().ToString("N"));
        try
        {
            ResearchBlindHoldoutJournal journal = new(tempDir);
            ResearchBlindHoldoutSpec spec = new(
                "blind-2025-q4",
                new(2025, 10, 15, 0, 0, 0, TimeSpan.Zero),
                new(2025, 11, 15, 0, 0, 0, TimeSpan.Zero),
                new string('d', 64));

            UtcTimestamp now = new(new DateTimeOffset(2026, 12, 10, 21, 0, 0, TimeSpan.Zero));
            BlindHoldoutReceipt first = journal.ConsumeOnce(spec, "manifest-sha-1", now);
            BlindHoldoutReceipt replaySame = journal.ConsumeOnce(spec, "manifest-sha-1", new(now.Value.AddSeconds(10)));
            Assert.Equal(first, replaySame);

            // Second manifest trying to reuse the same blind holdout MUST fail closed!
            InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
                journal.ConsumeOnce(spec, "manifest-sha-2", new(now.Value.AddSeconds(20))));
            Assert.Contains("already consumed", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public void MarkToMarketAggregatorCapturesIntraTradeUnrealizedDrawdownMissedByRealizedPnl()
    {
        // Reproduces exact 4-day multi-day trade: Day 1 -100, Day 2 -200, Day 3 +150, Day 4 closes at +100.
        // Realized MaxDD = 0%, whereas true Mark-to-Market MaxDD = 2.0% (200 / 10,000)!
        DateTimeOffset day0 = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        ResearchPortfolioAggregationPolicy policy = new(10_000m, 3, 1, 1.5m, 24);
        ResearchPortfolioTradeRecord trade = new(
            "H9", "BTCUSDT", "q1", "oos", 1.0m,
            new(day0), new(day0.AddDays(3).AddHours(12)),
            entryNotional: 1_000m, netQuotePnl: 100m, netReturnOnNotional: 0.10m, netRMultiple: 2.0m);
        MarkToMarketTradePosition pos = new(trade, Direction.Long, EntryFillPrice: 100m, Quantity: 10m);

        Dictionary<DateTimeOffset, decimal> markByDayEnd = new()
        {
            [day0.AddDays(1)] = 90m,  // Day 1 unrealized = -100 -> MTM eq = 9,900
            [day0.AddDays(2)] = 80m,  // Day 2 unrealized = -200 -> MTM eq = 9,800 (2% DD!)
            [day0.AddDays(3)] = 115m, // Day 3 unrealized = +150 -> MTM eq = 10,150
            [day0.AddDays(4)] = 110m  // Day 4 closed at +100 -> MTM eq = 10,100
        };

        MarkToMarketPortfolioSummary summary = ResearchPortfolioSeriesAggregator.AggregateMarkToMarket(
            [pos], policy, (_, bucketEnd) => markByDayEnd.TryGetValue(bucketEnd.Value, out decimal px) ? px : null);

        Assert.Equal(0m, summary.RealizedSummary.MaxDrawdownFraction);
        Assert.Equal(0.02m, summary.MtmMaxDrawdownFraction);
        Assert.Equal(4, summary.MtmBuckets.Count);
        Assert.Equal(9_800m, summary.MtmBuckets[1].EndMtmEquityUsdt);
        Assert.Equal(10_100m, summary.MtmBuckets[3].EndMtmEquityUsdt);
        Assert.Equal(0m, summary.PnlWithoutTop5Quote);
    }
}
