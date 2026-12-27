using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

// Ordered, synthetic source vectors only. The ETH symbol selects the built-in tick size.
// These are not deployed profiles. The fixture contains no exchange history.
public sealed class Phase0StrategyDecisionTests
{
    private const string Symbol = "ETHUSDT";
    private static readonly InstrumentId Instrument = new(Symbol);
    private static UtcTimestamp Hour(int hour) => new(DateTimeOffset.UnixEpoch.AddHours(hour));

    private static ScreenerBar Candle(int i, decimal open, decimal high, decimal low, decimal close,
        decimal volume = 10m, int width = 1, bool mirror = false)
    {
        if (mirror)
            (open, high, low, close) = (200m - open, 200m - low, 200m - high, 200m - close);
        var end = Hour(width * (i + 1));
        Bar bar = new(FormattableString.Invariant($"pkg01-{width}-{i}"), Instrument, end, Hour(width * i), end,
            new(open), new(high), new(low), new(close), new(volume));
        return new("synthetic", bar, volume * close, end, end, (i + 1) * 10 * width + width);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void DonchianStrictVolumeInclusiveGuardAndRollingEqualAnchor(Direction side)
    {
        // Previous 19 volumes = 19*37. 57 is exactly 1.5 times the inclusive mean 38.
        var history = Enumerable.Range(0, 56).Select(i => Candle(i, 100, 102, 98, 101, 37)).ToArray();
        bool buy = side == Direction.Long;
        ScreenerBar Trigger(int i, decimal volume, decimal retreat = 0m) => buy
            ? Candle(i, 100, 106 - retreat, 98, 101, volume)
            : Candle(i, 101, 102, 94 + retreat, 97, volume);
        DonchianFlowSignalPolicy guarded = new(0.000001m, 13, 89, new(14, 10, 2, 0.5m));
        var plain = guarded with { VolatilityGuard = null };
        var inputs = new List<object>();
        var outputs = new List<DonchianFlowSignalResult>();
        DonchianFlowSignalResult Cut(ScreenerBar bar, int length, DonchianFlowSignalPolicy policy, int lag = 0)
        {
            ScreenerBar[] bars = [.. history[..length], bar];
            CausalEventCursor cut = new(bar.CloseTime, bar.StableSequence - lag);
            inputs.Add(new { bars, cut, policy });
            var decision = DonchianFlowSignalEvaluator.Evaluate(bars, cut, policy);
            Assert.Equal(decision, DonchianFlowSignalEvaluator.Evaluate(bars, cut, policy));
            outputs.Add(decision);
            return decision;
        }

        var boundary = Cut(Trigger(55, 57), 55, plain);
        Assert.Equal(38m, boundary.VolumeMean);
        Assert.Null(boundary.Direction);
        Assert.Equal(DonchianFlowSignalState.UnknownWarmup, Cut(Trigger(55, 58), 55, plain, 1).State);
        var first = Cut(Trigger(55, 58), 55, plain);
        Assert.Equal(side, first.Direction);
        Assert.Null(first.Upper89);
        Assert.Null(first.Lower89);
        var blocked = Cut(Trigger(55, 58), 55, guarded);
        Assert.Null(blocked.Direction);
        Assert.Equal("donchian-whipsaw-candle", blocked.UnknownReason);
        // One tick below two prior ATRs, no longer a whipsaw. The oldest tied anchor rolled out.
        var next = Cut(Trigger(56, 58, 0.01m), 56, guarded);
        Assert.Equal(side, next.Direction);
        Assert.Equal(first.Upper55, next.Upper55);
        Assert.Equal(first.Lower55, next.Lower55);
        Assert.Equal(history[0], buy ? first.UpperAnchor : first.LowerAnchor);
        Assert.Equal(history[1], buy ? next.UpperAnchor : next.LowerAnchor);
        Assert.Null(Cut(history[55], 55, plain).Direction);
        Phase0BaselineEvidenceTests.Record("Donchian", side.ToString(),
            new { DonchianFlowSignalPolicy.AlgorithmVersion, guarded, plain }, inputs, outputs);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void CompressionReasonMustDiscriminateEqualWidthBoxAndExpansion(Direction side)
    {
        bool mirror = side == Direction.Short;
        SignalResearchStrategyPolicy policy = new(1, "pkg01", new(["1h"]), new(["1h"]),
            new([]), new([]), new([]), new([]), new([]), new(["1h"]), 10, 2, 1, 30m, 70m, 1m, 2,
            compression: new CompressionExpansionProfile(2, true));
        PriceContextFeatureConfiguration config = new("1h", "4h",
            new PriceContextFeatureVersion(PriceContextFeatureCalculator.CurrentAlgorithmVersion),
            1, 1, 2, PriceContextAtrMode.Rma, PriceContextChannelCenterKind.Ema, 2, null,
            PriceContextChannelWidthKind.Atr, 2, 1m, 0.1m, 2, 3,
            PriceContextMovingAverageKind.Ema, 2, null, null, null);
        var inputs = new List<object>();
        var outputs = new List<object>();
        void Check(decimal[] radii, decimal high, decimal close, string reason, bool veto = false, bool missing = false)
        {
            ScreenerBar[] setup = [.. radii.Select((r, i) => Candle(18 + i, 100, 100 + r, 100 - r, 100)),
                Candle(23, 100, high, 100, close, mirror: mirror)];
            ScreenerBar[] higher = missing ? [] : new decimal[] { 10, 8, 14, 16, 18, 20 }
                .Select((x, i) =>
                {
                    decimal p = mirror != veto ? 30 - x : x;
                    return Candle(i, p, p + 1, p - 1, p, width: 4);
                }).ToArray();
            PriceContextFeatureInput input = new("synthetic", Instrument, "1h", Hour(18), setup,
                "4h", Hour(0), higher, []);
            CausalEventCursor cursor = new(Hour(24), 244);
            List<SignalResearchEntryObservation> trace = [];
            var context = PriceContextFeatureCalculator.Calculate(input, cursor, config);
            var decision = SignalResearchStrategyEvaluator.Evaluate(context, policy, trace.Add);
            var observation = Assert.Single(trace, o => o.Direction == side);
            Assert.Contains(reason, observation.ReasonCodes);
            Assert.Equal(decision, SignalResearchStrategyEvaluator.Evaluate(context, policy));
            if (reason == "compression-expansion-breakout-confirmed")
            {
                Assert.Equal("ConfirmedCandidate", observation.State);
                var candidate = Assert.Single(decision.Candidates);
                Assert.Equal(side, candidate.Direction);
                Assert.Equal(setup[^2], candidate.AnchorBar);
                Assert.Equal(setup[^1], candidate.SignalBar);
                Assert.Equal("volatility-compression-expansion-v2", candidate.AlgorithmVersion);
            }
            else
            {
                Assert.Empty(decision.Candidates);
                Assert.Equal(missing ? "Unknown" : "NoSetup", observation.State);
                if (missing)
                    Assert.Contains(reason, decision.UnknownReasons);
            }
            inputs.Add(new { setup, higher, cursor });
            outputs.Add(new { decision, trace, detection = decision.Candidates.Select(c => c.SetupDetectionBar).ToArray() });
        }

        decimal[] compressing = [10, 6, 4, 3, 1];
        Check([3, 3, 3, 3, 3], 12 + 100, 104, "compression-not-new-minimum");
        Check(compressing, 103.1m, 103.1m, "expansion-not-confirmed");
        Check(compressing, 108, 103, mirror ? "close-not-below-compressed-low" : "close-not-above-compressed-high");
        Check(compressing, 108, 103.1m, "compression-htf-context-unavailable", missing: true);
        Check(compressing, 108, 103.1m, "compression-counter-htf-trend", veto: true);
        Check(compressing, 108, 103.1m, "compression-expansion-breakout-confirmed");
        Phase0BaselineEvidenceTests.Record("Compression", side.ToString(), new { config, policy }, inputs, outputs);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void RetestRepeatedTouchCannotRaiseTriggerOrExtendDeadline(Direction side)
    {
        bool mirror = side == Direction.Short;
        ScreenerBar Four(int i, decimal close, decimal low, decimal high, decimal volume = 10m) =>
            Candle(i, close, high, low, close, volume, 4, mirror);
        var setup = Enumerable.Range(0, 180).Select(i =>
        {
            decimal price = 100m + i / 10m;
            return Four(i, price, price - 1, price + 1);
        }).ToList();
        setup.Add(Four(180, 120, 119, 122));
        setup.Add(Four(181, 119.5m, 118.9m, 120));
        setup.Add(Four(182, 119.5m, 118.9m, 121.5m));
        setup.Add(Four(183, 120, 119, 121, 12));
        const ConfirmedBreakoutMode mode = ConfirmedBreakoutMode.Retest;
        var prefix = ConfirmedBreakoutStrategy.Evaluate(setup, mode);
        Assert.Equal("warmup", prefix[179].State);
        Assert.Equal("awaiting-retest", prefix[180].State);
        Assert.All(prefix.Skip(181), f => Assert.Equal("awaiting-confirmation", f.State));
        var inputs = new List<ScreenerBar[]>();
        var outputs = new List<IReadOnlyList<ConfirmedBreakoutFrame>>();
        ConfirmedBreakoutFrame AtDeadline(ScreenerBar terminal, string expected)
        {
            ScreenerBar[] bars = [.. setup, terminal];
            var frames = ConfirmedBreakoutStrategy.Evaluate(bars, mode);
            Assert.Equal(prefix, frames.Take(prefix.Count));
            Assert.Equal(frames.ToArray(), ConfirmedBreakoutStrategy.Evaluate(bars, mode).ToArray());
            Assert.Equal(expected, frames[^1].State);
            inputs.Add(bars);
            outputs.Add(frames);
            return frames[^1];
        }

        // A second touch at 182 must not move trigger 120 to 121.5 or expiry 184 to 185.
        var signal = AtDeadline(Four(184, 121, 120, 121.5m, 12), "confirmed");
        Assert.Equal(side, signal.Signal);
        Assert.Equal(180, signal.SetupIndex);
        // New rolling 13-bar stop begins at 171, not at 167 as at breakout.
        Assert.Equal(mirror ? 83.9m : 116.1m, signal.InitialStop);
        Assert.NotNull(signal.Limit);
        Assert.Null(AtDeadline(Four(184, 121, 120, 121.5m), "expired").Signal);
        Assert.Null(AtDeadline(Four(184, 121, 115.7m, 121.5m, 12), "cancelled").Signal);
        Assert.Null(AtDeadline(Four(184, 123, 120, 124, 12), "awaiting-retest").Signal);
        Phase0BaselineEvidenceTests.Record("Retest", side.ToString(), new { mode, hours = 4 }, inputs, outputs);
    }

    [Theory]
    [InlineData(Direction.Long)]
    [InlineData(Direction.Short)]
    public void PrizrakLastConfirmationHasThreeDistinctFailureBoundaries(Direction side)
    {
        bool mirror = side == Direction.Short;
        const int cut = 365 * 4;
        // Use the known co-trigger path shape with new independent perturbations:
        // level vs center-only reclaim; exact high; exact prior stop; and a fresh daily pivot.
        ScreenerBar[] Path(bool centerOnly, decimal finalClose, decimal finalLow, decimal volume)
        {
            return Enumerable.Range(0, cut).Select(i =>
            {
                decimal price = Math.Min(100m, 80m + i / 24);
                return (i / 4) switch
                {
                    348 => Candle(i, 100, 101, 97, 100, mirror: mirror),
                    360 => Candle(i, 100, 105, 99.5m, 102, mirror: mirror),
                    361 when centerOnly => Candle(i, 100, 100.9m, 99.5m, 100.75m, mirror: mirror),
                    361 => Candle(i, 100, 103, 99.5m, 102, mirror: mirror),
                    362 or 363 => Candle(i, 102, 103, 101, 102, mirror: mirror),
                    364 => Candle(i, 102, 104.5m, finalLow, finalClose, volume, mirror: mirror),
                    _ => Candle(i, price, price + 1, i == 264 ? 70 : price - 1, price, mirror: mirror)
                };
            }).ToArray();
        }

        var inputs = new List<ScreenerBar[]>();
        var outputs = new List<object>();
        void Check(bool centerOnly, decimal finalClose, decimal finalLow, decimal volume, string expected)
        {
            var path = Path(centerOnly, finalClose, finalLow, volume);
            var setup = ConfirmedBreakoutStrategy.AggregateFourHour(path);
            var daily = PrizrakResearch.DailyFromFourHour(setup);
            var frames = PrizrakResearch.CFrames(setup, daily);
            var hybrid = Assert.Single(PrizrakResearch.Evaluate(setup, daily, 0.01m),
                s => s.Variant == PrizrakVariant.Hybrid && s.BarIndex == 361);
            Assert.Equal(side, hybrid.Direction);
            Assert.Equal(mirror ? 95m : 105m, hybrid.Target);
            Assert.Equal(side, frames[361].Regime);
            Assert.NotEqual(mirror ? 103m : 97m, mirror ? frames[350].PivotHigh : frames[350].PivotLow);
            Assert.Equal(mirror ? 103m : 97m, mirror ? frames[351].PivotHigh : frames[351].PivotLow);
            var prefix = FourHourSignalEngine.Evaluate(Symbol, path[..^1], TestContext.Current.CancellationToken);
            Assert.Equal("awaiting-confirmation", prefix.PrizrakState);
            var result = FourHourSignalEngine.Evaluate(Symbol, path, TestContext.Current.CancellationToken);
            Assert.Equal(expected, result.PrizrakState);
            var replay = FourHourSignalEngine.Evaluate(Symbol, path.ToArray(), TestContext.Current.CancellationToken);
            Assert.Equal(result.PrizrakState, replay.PrizrakState);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(result.Signals),
                System.Text.Json.JsonSerializer.Serialize(replay.Signals));
            if (expected == "confirmed")
            {
                var signal = Assert.Single(result.Signals, s => s.Strategy == FourHourStrategies.Prizrak);
                Assert.Equal(side.ToString(), signal.Side);
                Assert.Equal(Hour(cut).Value, signal.DecisionUtc);
                Assert.Equal("Pending", signal.State);
                Assert.Equal(mirror ? 101m : 99m, signal.InitialStop);
            }
            else
            {
                Assert.DoesNotContain(result.Signals, s => s.Strategy == FourHourStrategies.Prizrak);
            }
            inputs.Add(path);
            outputs.Add(new { hybrid, pivot = frames[351], before = prefix.PrizrakState, result.PrizrakState, result.Signals });
        }

        Check(false, 103, 98, 12, "expired");
        Check(false, 104, 97, 12, "cancelled");
        Check(false, 104, 98, 10, "expired");
        Check(false, 104, 98, 12, "confirmed");
        Check(true, 104, 98, 12, "confirmed");
        Phase0BaselineEvidenceTests.Record("Prizrak", side.ToString(),
            new { Symbol, setupHours = 4, strategy = FourHourStrategies.Prizrak, tick = 0.01m }, inputs, outputs);
    }
}
