using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class FailedBreakoutReclaimV2Tests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly InstrumentId Instrument = new("TESTUSDT");

    private static FailedReclaimProfile DefaultProfile(bool rejectCounterHtf = true) => new(
        maxReclaimAgeBars: 6,
        minBreachAtr: 0.15m,
        maxBreachAtr: 2.5m,
        minDirectionalCloseLocation: 0.55m,
        maxReclaimExtensionAtr: 1.5m,
        rejectCounterHtfTrend: rejectCounterHtf,
        useSweepExtremeStop: true);

    [Fact]
    public void FailedReclaimProfileRoundTripsInPolicyAndRejectsInvalidBounds()
    {
        FailedReclaimProfile profile = DefaultProfile();
        SignalResearchStrategyPolicy policy = Policy(profile, maxAge: 96);
        string json = CoreJsonSerializer.Serialize(policy);
        SignalResearchStrategyPolicy parsed = CoreJsonSerializer.Deserialize<SignalResearchStrategyPolicy>(json);
        Assert.Equal(policy, parsed);
        Assert.Equal(profile, parsed.FailedReclaim);

        Assert.Throws<ArgumentOutOfRangeException>(() => new FailedReclaimProfile(0, 0.15m, 2.5m, 0.55m, 1.5m, true, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FailedReclaimProfile(6, 3.0m, 2.5m, 0.55m, 1.5m, true, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FailedReclaimProfile(6, 0.15m, 2.5m, 1.1m, 1.5m, true, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => Policy(profile, maxAge: 4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnhancedReclaimTracksMultiBarSweepExtremeAndComputesStructuralStop(bool shortDirection)
    {
        // Pivot at bar 1 (Low=90 for Long / High=110 for Short), confirmed by bar 2.
        // Bar 4 sweeps to 87 (below 90), bar 5 sweeps deeper to 85, bar 6 reclaims to 92 with strong close (low 89, high 93).
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 105m, 95m, 100m),
            Bar(1, 100m, 101m, 90m, 95m),
            Bar(2, 95m, 101m, 94m, 97m),
            Bar(3, 97m, 100m, 91m, 95m),
            Bar(4, 95m, 96m, 87m, 89m),
            Bar(5, 89m, 90m, 85m, 88m),
            Bar(6, 88m, 93m, 88m, 92m)
        ];
        if (shortDirection) bars = bars.Select(Mirror).ToArray();

        PriceContextFeatureResult context = Context(bars, htfRegime: shortDirection ? PriceContextHtfRegime.Bear : PriceContextHtfRegime.Bull);
        SignalResearchStrategyEvaluation result = SignalResearchStrategyEvaluator.Evaluate(context, Policy(DefaultProfile()));

        SignalResearchStrategyCandidate candidate = Assert.Single(result.Candidates,
            item => item.Family == SetupType.FailedBreakoutReclaim
                && item.Direction == (shortDirection ? Direction.Short : Direction.Long));
        Assert.Equal("failed-breakout-reclaim-v2", candidate.AlgorithmVersion);
        Assert.True(SignalResearchStrategyEvaluator.TryParseSweepExtreme(candidate.Reasons, out decimal sweepExtreme));
        decimal expectedExtreme = shortDirection ? 115m : 85m;
        Assert.Equal(expectedExtreme, sweepExtreme);

        SignalPriceLevelPolicy levelPolicy = CreatePriceLevelPolicy();
        SignalPriceLevels levels = SignalPriceLevelEvaluator.Evaluate(context, candidate.SignalBar,
            SetupType.FailedBreakoutReclaim, candidate.Direction, levelPolicy, sweepExtreme);
        Assert.Equal(SignalPriceLevelsState.Ready, levels.State);
        Assert.Equal(expectedExtreme, levels.SignalBarExtreme);
        if (shortDirection)
        {
            Assert.True(levels.StopLoss > expectedExtreme);
        }
        else
        {
            Assert.True(levels.StopLoss < expectedExtreme);
        }
    }

    [Fact]
    public void EnhancedReclaimExpiresSlowRecoveryBeyondMaxReclaimAgeBars()
    {
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 105m, 95m, 100m),
            Bar(1, 100m, 101m, 90m, 95m),
            Bar(2, 95m, 101m, 94m, 97m),
            Bar(3, 97m, 100m, 91m, 95m),
            Bar(4, 95m, 96m, 87m, 89m),
            Bar(5, 89m, 90m, 88m, 89m),
            Bar(6, 89m, 90m, 88m, 89m),
            Bar(7, 89m, 93m, 88m, 92m)
        ];
        FailedReclaimProfile strictAge = new(2, 0.15m, 2.5m, 0.55m, 1.5m, true, true);
        PriceContextFeatureResult context = Context(bars, htfRegime: PriceContextHtfRegime.Neutral);

        // V1 (structuralMaximumAgeBars=96) would still accept bar 7, but v2 (maxReclaimAgeBars=2) expires it.
        Assert.Single(SignalResearchStrategyEvaluator.Evaluate(context, Policy(null, maxAge: 96)).Candidates,
            item => item.Family == SetupType.FailedBreakoutReclaim && item.Direction == Direction.Long);
        Assert.Empty(SignalResearchStrategyEvaluator.Evaluate(context, Policy(strictAge, maxAge: 96)).Candidates);
    }

    [Fact]
    public void EnhancedReclaimRejectsShallowOneTickNoiseSweep()
    {
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 105m, 95m, 100m),
            Bar(1, 100m, 101m, 90m, 95m),
            Bar(2, 95m, 101m, 94m, 97m),
            Bar(3, 97m, 100m, 91m, 95m),
            Bar(4, 95m, 96m, 89.9m, 90m),
            Bar(5, 90m, 94m, 89.95m, 93m)
        ];
        List<SignalResearchEntryObservation> observations = [];
        PriceContextFeatureResult context = Context(bars, htfRegime: PriceContextHtfRegime.Neutral);
        SignalResearchStrategyEvaluation result = SignalResearchStrategyEvaluator.Evaluate(
            context, Policy(DefaultProfile()), observations.Add);

        Assert.Empty(result.Candidates);
        Assert.Contains(observations, o => o.Direction == Direction.Long
            && o.State == "NoSetup"
            && o.ReasonCodes.Contains("failed-breakout-sweep-too-shallow"));
    }

    [Fact]
    public void EnhancedReclaimAbortsDeepBreakdown()
    {
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 105m, 95m, 100m),
            Bar(1, 100m, 101m, 90m, 95m),
            Bar(2, 95m, 101m, 94m, 97m),
            Bar(3, 97m, 100m, 91m, 95m),
            Bar(4, 95m, 96m, 65m, 70m),
            Bar(5, 70m, 94m, 70m, 92m)
        ];
        PriceContextFeatureResult context = Context(bars, htfRegime: PriceContextHtfRegime.Neutral);
        SignalResearchStrategyEvaluation result = SignalResearchStrategyEvaluator.Evaluate(
            context, Policy(DefaultProfile()));

        Assert.Empty(result.Candidates);
    }

    [Fact]
    public void EnhancedReclaimRejectsWeakReclaimCloseAndOverextendedSpike()
    {
        // Weak close: low 88, high 100, close 91 -> close location = 3/12 = 0.25 < 0.55.
        ScreenerBar[] weakClose =
        [
            Bar(0, 100m, 105m, 95m, 100m),
            Bar(1, 100m, 101m, 90m, 95m),
            Bar(2, 95m, 101m, 94m, 97m),
            Bar(3, 97m, 100m, 91m, 95m),
            Bar(4, 95m, 96m, 87m, 89m),
            Bar(5, 89m, 100m, 88m, 91m)
        ];
        List<SignalResearchEntryObservation> weakObs = [];
        Assert.Empty(SignalResearchStrategyEvaluator.Evaluate(
            Context(weakClose, htfRegime: PriceContextHtfRegime.Neutral), Policy(DefaultProfile()), weakObs.Add).Candidates);
        Assert.Contains(weakObs, o => o.Direction == Direction.Long
            && o.ReasonCodes.Contains("failed-breakout-reclaim-weak-close"));

        // Overextended close: reclaim closes at 120 (30 points above 90 -> far > 1.5 * ATR).
        ScreenerBar[] overextended =
        [
            Bar(0, 100m, 105m, 95m, 100m),
            Bar(1, 100m, 101m, 90m, 95m),
            Bar(2, 95m, 101m, 94m, 97m),
            Bar(3, 97m, 100m, 91m, 95m),
            Bar(4, 95m, 96m, 87m, 89m),
            Bar(5, 89m, 121m, 88m, 120m)
        ];
        List<SignalResearchEntryObservation> extObs = [];
        Assert.Empty(SignalResearchStrategyEvaluator.Evaluate(
            Context(overextended, htfRegime: PriceContextHtfRegime.Neutral), Policy(DefaultProfile()), extObs.Add).Candidates);
        Assert.Contains(extObs, o => o.Direction == Direction.Long
            && o.ReasonCodes.Contains("failed-breakout-reclaim-overextended"));
    }

    [Fact]
    public void EnhancedReclaimRejectsCounterHtfTrendAndFailsClosedWhenHtfUnavailable()
    {
        ScreenerBar[] bars =
        [
            Bar(0, 100m, 105m, 95m, 100m),
            Bar(1, 100m, 101m, 90m, 95m),
            Bar(2, 95m, 101m, 94m, 97m),
            Bar(3, 97m, 100m, 91m, 95m),
            Bar(4, 95m, 96m, 87m, 89m),
            Bar(5, 89m, 94m, 88m, 93m)
        ];

        // Counter-HTF (Bear) rejects Long.
        List<SignalResearchEntryObservation> bearObs = [];
        Assert.Empty(SignalResearchStrategyEvaluator.Evaluate(
            Context(bars, htfRegime: PriceContextHtfRegime.Bear), Policy(DefaultProfile()), bearObs.Add).Candidates);
        Assert.Contains(bearObs, o => o.Direction == Direction.Long
            && o.State == "NoSetup"
            && o.ReasonCodes.Contains("failed-breakout-counter-htf-trend"));

        // Unavailable HTF fails closed with Unknown.
        List<SignalResearchEntryObservation> unknownObs = [];
        Assert.Empty(SignalResearchStrategyEvaluator.Evaluate(
            Context(bars, htfRegime: null), Policy(DefaultProfile()), unknownObs.Add).Candidates);
        Assert.Contains(unknownObs, o => o.Direction == Direction.Long
            && o.State == "Unknown"
            && o.ReasonCodes.Contains("failed-breakout-htf-context-unavailable"));

        // Neutral HTF allows Long.
        Assert.Single(SignalResearchStrategyEvaluator.Evaluate(
            Context(bars, htfRegime: PriceContextHtfRegime.Neutral), Policy(DefaultProfile())).Candidates);
    }

    [Fact]
    public void EnhancedReclaimDetectsPreviousUtcDayLowSweepWithVolumeAndRejectsLowVolumeOrTwoSidedWhipsaw()
    {
        // Build a complete UTC day (96 bars of 15m = 24h) where previous day Low = 92 at bar 40,
        // then on day 2 bar 98 sweeps below 92 to 90 with elevated volume (25 vs 10 mean), and bar 99 reclaims to 94.
        List<ScreenerBar> list = [];
        for (int i = 0; i < 96; i++)
        {
            decimal low = i == 40 ? 92m : 96m;
            decimal close = i == 40 ? 97m : 100m;
            list.Add(Bar(i, 100m, 102m, low, close, volume: 10m));
        }
        // Day 2: bar 96 and 97 stay above 92 (no new lower pivot), bar 98 sweeps PDL=92 down to 89.5 with high volume, bar 99 reclaims cleanly.
        list.Add(Bar(96, 100m, 102m, 97m, 99m, volume: 10m));
        list.Add(Bar(97, 99m, 100m, 95m, 96m, volume: 10m));
        list.Add(Bar(98, 96m, 96.5m, 89.5m, 91m, volume: 25m));
        list.Add(Bar(99, 91m, 95m, 91m, 94.5m, volume: 15m));

        FailedReclaimProfile withPdlAndVol = new(
            maxReclaimAgeBars: 6,
            minBreachAtr: 0.15m,
            maxBreachAtr: 2.5m,
            minDirectionalCloseLocation: 0.55m,
            maxReclaimExtensionAtr: 1.5m,
            rejectCounterHtfTrend: true,
            useSweepExtremeStop: true,
            includePreviousUtcDayExtremes: true,
            minSweepVolumeRatio: 1.2m,
            maxWhipsawRangeAtr: 2.0m,
            maxWhipsawBodyRatio: 0.25m);

        SignalResearchStrategyEvaluation ok = SignalResearchStrategyEvaluator.Evaluate(
            Context(list.ToArray(), htfRegime: PriceContextHtfRegime.Neutral), Policy(withPdlAndVol));
        SignalResearchStrategyCandidate candidate = Assert.Single(ok.Candidates,
            c => c.Family == SetupType.FailedBreakoutReclaim && c.Direction == Direction.Long);
        Assert.Contains("level-source:previous-utc-day", candidate.Reasons);
        Assert.Equal("bar-40", candidate.AnchorBar.Bar.EventId);
        Assert.True(SignalResearchStrategyEvaluator.TryParseSweepExtreme(candidate.Reasons, out decimal extreme));
        Assert.Equal(89.5m, extreme);

        // Same bars but flat/low volume (10 vs 10 = 1.0 < 1.2) -> rejected.
        List<ScreenerBar> lowVol = [.. list[..98], Bar(98, 96m, 96.5m, 89.5m, 91m, volume: 10m), Bar(99, 91m, 95m, 91m, 94.5m, volume: 10m)];
        Assert.Empty(SignalResearchStrategyEvaluator.Evaluate(
            Context(lowVol.ToArray(), htfRegime: PriceContextHtfRegime.Neutral), Policy(withPdlAndVol)).Candidates);

        // Two-sided whipsaw reclaim bar (huge TR >= 2*ATR, tiny body <= 0.25, huge upper & lower wicks) -> rejected.
        List<ScreenerBar> whipsaw = [.. list[..99], Bar(99, 92.5m, 102m, 86m, 94.8m, volume: 20m)];
        Assert.Empty(SignalResearchStrategyEvaluator.Evaluate(
            Context(whipsaw.ToArray(), htfRegime: PriceContextHtfRegime.Neutral), Policy(withPdlAndVol)).Candidates);
    }

    [Fact]
    public void DonchianVolatilityGuardBlocksExhaustedDailyAtrAndWhipsawBreakouts()
    {
        // Build 60 clean 1h bars: 59 calm bars (body=1, range=2, ATR=2, daily proxy = 2 * sqrt(24) ~= 9.8).
        DateTimeOffset dayStart = new(2026, 1, 3, 0, 0, 0, TimeSpan.Zero);
        List<ScreenerBar> calm = [];
        for (int i = 0; i < 60; i++)
        {
            UtcTimestamp openTime = new(dayStart.AddHours(i - 55));
            UtcTimestamp closeTime = new(openTime.Value.AddHours(1));
            decimal o = 100m + (i * 0.1m);
            decimal h = o + 1.5m;
            decimal l = o - 0.5m;
            decimal c = o + 1.0m;
            if (i == 59)
            {
                // Valid Donchian Long breakout: close > upper55 (107.3), high volume (50), normal range & normal daily excursion.
                o = 107.0m; h = 109.5m; l = 106.8m; c = 109.0m;
            }
            decimal vol = i == 59 ? 50m : 10m;
            calm.Add(HourBar(i, openTime, closeTime, o, h, l, c, vol));
        }

        CausalEventCursor cursor = new(new UtcTimestamp(calm[^1].CloseTime.Value.AddSeconds(2)), 10_000);
        DonchianVolatilityGuard guard = new(atrPeriodBars: 14, maxDailyRangeMultiple: 1.25m,
            maxWhipsawRangeAtr: 2.0m, maxWhipsawBodyRatio: 0.25m);
        DonchianFlowSignalPolicy guardedPolicy = new(0.000001m, 13, 89, guard);

        // Normal healthy breakout passes.
        DonchianFlowSignalResult healthy = DonchianFlowSignalEvaluator.Evaluate(calm, cursor, guardedPolicy);
        Assert.Equal(DonchianFlowSignalState.Ready, healthy.State);
        Assert.Equal(Direction.Long, healthy.Direction);

        // Exhausted UTC day move: day opened around 105.5, price rallies +15 (> 1.25 * 9.8 ~= 12.25) -> blocked.
        List<ScreenerBar> exhausted = [.. calm[..59]];
        exhausted.Add(HourBar(59, calm[59].Bar.OpenTime, calm[59].CloseTime, 118.5m, 121.5m, 118.0m, 121.0m, 50m));
        DonchianFlowSignalResult exhaustedResult = DonchianFlowSignalEvaluator.Evaluate(exhausted, cursor, guardedPolicy);
        Assert.Equal(DonchianFlowSignalState.Ready, exhaustedResult.State);
        Assert.Null(exhaustedResult.Direction);
        Assert.Equal("donchian-daily-atr-exhausted", exhaustedResult.UnknownReason);

        // Whipsaw breakout bar: huge TR=10 (>= 2*2=4), tiny body=0.5 (bodyRatio = 0.05 <= 0.25) -> blocked.
        List<ScreenerBar> whipsaw = [.. calm[..59]];
        whipsaw.Add(HourBar(59, calm[59].Bar.OpenTime, calm[59].CloseTime, 108.0m, 113.5m, 103.5m, 108.5m, 50m));
        DonchianFlowSignalResult whipsawResult = DonchianFlowSignalEvaluator.Evaluate(whipsaw, cursor, guardedPolicy);
        Assert.Equal(DonchianFlowSignalState.Ready, whipsawResult.State);
        Assert.Null(whipsawResult.Direction);
        Assert.Equal("donchian-whipsaw-candle", whipsawResult.UnknownReason);
    }

    private static PriceContextFeatureResult Context(ScreenerBar[] bars, PriceContextHtfRegime? htfRegime)
    {
        PriceContextFeatureInput input = new("fixture", Instrument,
            "15m", new UtcTimestamp(Start), bars, "1h", new UtcTimestamp(Start), [], []);
        CausalEventCursor cursor = new(new UtcTimestamp(bars[^1].CloseTime.Value.AddSeconds(2)), 10_000);
        PriceContextFeatureConfiguration configuration = new("15m", "1h",
            new PriceContextFeatureVersion(PriceContextFeatureCalculator.CurrentAlgorithmVersion),
            1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
            PriceContextChannelWidthKind.Atr, 2, 1m, 1m, 1, 2,
            PriceContextMovingAverageKind.Ema, 1, null, null, null);
        PriceContextFeatureResult calculated = PriceContextFeatureCalculator.Calculate(input, cursor, configuration);
        PriceContextLocalTrend local = new(PriceContextFeatureState.Ready,
            PriceContextTrendDirection.Bull, 1m, 1m, bars[^1].Close.Value, bars[^1],
            new ImmutableValueList<string>([]));
        PriceContextHtfContext htf = htfRegime is { } regime
            ? new PriceContextHtfContext(PriceContextFeatureState.Ready, null, 0, regime,
                100m, 100m, bars[^1].Close.Value, null, null, bars[^1],
                new ImmutableValueList<ScreenerBar>([]), new ImmutableValueList<string>([]))
            : new PriceContextHtfContext(PriceContextFeatureState.UnknownWarmup, null, 0, null,
                null, null, null, null, null, null,
                new ImmutableValueList<ScreenerBar>([]), new ImmutableValueList<string>(["htf-unavailable"]));
        return new PriceContextFeatureResult(configuration, input, cursor, calculated.Quality,
            calculated.ConfirmedPivots, calculated.StructuralLevels, calculated.Channel,
            local, htf, calculated.Vwap, calculated.Poc);
    }

    private static SignalResearchStrategyPolicy Policy(FailedReclaimProfile? failedReclaim, int maxAge = 96) =>
        new(1, "fixture-policy", new([]), new([]), new(["15m"]), new([]),
            new([]), new([]), new([]), new([]), maxAge, 2, 1, 30m, 70m, 1m, 2, failedReclaim);

    private static SignalPriceLevelPolicy CreatePriceLevelPolicy()
    {
        SetupType[] families = Enum.GetValues<SetupType>()
            .Where(static family => family != SetupType.DonchianFlowBreakout).ToArray();
        return new SignalPriceLevelPolicy(SignalPriceLevelPolicy.ScaledFormatVersion,
            "fixture-levels", SignalPriceLevelPolicy.ScaledFormulaVersion, 2,
            new ImmutableValueList<SignalPriceLevelParameters>(families.Select(static family =>
                new SignalPriceLevelParameters(family, 0.5m, 0.1m, 1m, 2m, 1m))));
    }

    private static ScreenerBar Mirror(ScreenerBar bar) => Bar((int)(bar.Bar.OpenTime.Value - Start).TotalMinutes / 15,
        200m - bar.Bar.Open.Value, 200m - bar.Bar.Low.Value,
        200m - bar.Bar.High.Value, 200m - bar.Close.Value);

    private static ScreenerBar Bar(int index, decimal open, decimal high, decimal low, decimal close, decimal volume = 10m)
    {
        UtcTimestamp openTime = new(Start.AddMinutes(index * 15));
        UtcTimestamp closeTime = new(Start.AddMinutes((index + 1) * 15));
        Bar bar = new($"bar-{index}", Instrument, closeTime, openTime, closeTime,
            new Price(open), new Price(high), new Price(low), new Price(close), new Quantity(volume));
        UtcTimestamp available = new(closeTime.Value.AddSeconds(1));
        return new ScreenerBar("fixture", bar, 100m, available, available, index + 1);
    }

    private static ScreenerBar HourBar(int index, UtcTimestamp openTime, UtcTimestamp closeTime,
        decimal open, decimal high, decimal low, decimal close, decimal volume)
    {
        Bar bar = new($"hbar-{index}", Instrument, closeTime, openTime, closeTime,
            new Price(open), new Price(high), new Price(low), new Price(close), new Quantity(volume));
        UtcTimestamp available = new(closeTime.Value.AddSeconds(1));
        return new ScreenerBar("fixture", bar, 100m, available, available, index + 1);
    }
}
