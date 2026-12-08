using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;
using TradingBot.Infrastructure.History;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class HistoryChartProjectionTests
{
    private static readonly DateTimeOffset Origin = new(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private static MarketSeriesKey Series => new("BINANCE", HistoryMarketProduct.Spot, "BTCUSDT", new("1h"), HistorySeriesKind.Native, BarInterval.CalendarVersion);

    [Fact]
    public void CoreProjectionMatchesExistingCalculatorsAndRetainsExactCursorValues()
    {
        HistoryReadBar[] bars = Bars(200);
        var profile = DesktopFixtures.Profile("1h");
        HistoryChartBar[] projected = HistoryChartProjection.Create(bars, Series, bars[^1].EndExclusiveUtc, profile);
        ScreenerBar[] input = bars.Select((b, i) => new ScreenerBar("history-chart/" + Series.Identity,
            new Bar(b.RevisionHash + "/" + b.OpenUtc.ToUnixTimeMilliseconds(), new("BTCUSDT"), new(b.EndExclusiveUtc), new(b.OpenUtc), new(b.EndExclusiveUtc),
                new(b.Values.Open), new(b.Values.High), new(b.Values.Low), new(b.Values.Close), new(b.Values.Volume)),
            b.Values.QuoteVolume!.Value, new(b.AvailableAt), new(b.AvailableAt), i + 1L)).ToArray();
        ClosedIndicatorHistory expected = NativeClosedIndicatorHistory.CalculateVisual(new(input, null), profile, new(new(bars[^1].EndExclusiveUtc), input.Length));
        Assert.Equal(expected.Features[^1].KemadMtr!.Center, projected[^1].Core["kemad"]);
        Assert.Equal(expected.Exits[^1].ObvHma22, projected[^1].Core["hma"]);
        Assert.Equal(expected.Channels[^1].Channels.Single(c => c.Period == 55).Upper, projected[^1].Core["d55Upper"]);
        Assert.Contains("Quote 1234.12345678", projected[^1].Exact, StringComparison.Ordinal);
        Assert.Contains("trades 77", projected[^1].Exact, StringComparison.Ordinal);
    }

    [Fact]
    public void PricePrecisionIgnoresSerializedTrailingZeros()
    {
        HistoryReadBar[] bars = Bars(1);
        bars[0] = bars[0] with
        {
            Values = new(100.0000000000m, 100.2500000000m, 99.7500000000m, 100.2500000000m,
                10m, 1234m, 77, 5m, 550m)
        };

        Assert.Equal(2, HistoryChartProjection.PricePrecision(bars));
    }

    [Fact]
    public void RewoundProjectionRejectsBothFutureCloseAndLateAvailability()
    {
        HistoryReadBar[] bars = Bars(3);
        Assert.Throws<InvalidDataException>(() => HistoryChartProjection.Create(bars, Series, bars[1].EndExclusiveUtc, null));
        bars[0] = bars[0] with { AvailableAt = bars[^1].EndExclusiveUtc.AddTicks(1) };
        Assert.Throws<InvalidDataException>(() => HistoryChartProjection.Create(bars, Series, bars[^1].EndExclusiveUtc, null));
    }

    [Fact]
    public void FormingPreviewContainsNoCoreValuesOrCanonicalRevisionClaim()
    {
        var update = HistoryChartLiveSourceTests.Update(Series, Origin, Origin);
        HistoryChartBar bar = HistoryChartProjection.Preview(update);
        Assert.True(bar.Preview); Assert.Empty(bar.Core);
        Assert.Contains("NOT STORED / NO SIGNAL INPUT", bar.Exact, StringComparison.Ordinal);
    }

    [Fact]
    public void FlowSeriesUseTheFrozenCorePolicyWithoutChangingLegacyValues()
    {
        var bars = Bars(200); var profile = DesktopFixtures.Profile("1h");
        ImmutableValueList<string> enabled = new(["1h"]);
        SignalResearchStrategyPolicy research = new(1, "synthetic-frozen", new([]), new([]), new([]), new([]),
            enabled, enabled, enabled, new([]), 5, 14, 3, 20m, 80m, 2m, 14);
        var actual = HistoryChartProjection.Create(bars, Series, bars[^1].EndExclusiveUtc, profile, research);
        var legacy = HistoryChartProjection.Create(bars, Series, bars[^1].EndExclusiveUtc, profile);
        Assert.All(actual.Zip(legacy), pair => Assert.Equal(pair.First.Core["kemad"], pair.Second.Core["kemad"]));
        ScreenerBar[] input = bars.Select((b, i) => new ScreenerBar("history-chart/" + Series.Identity,
            new Bar(b.RevisionHash + "/" + b.OpenUtc.ToUnixTimeMilliseconds(), new("BTCUSDT"), new(b.EndExclusiveUtc), new(b.OpenUtc), new(b.EndExclusiveUtc),
                new(b.Values.Open), new(b.Values.High), new(b.Values.Low), new(b.Values.Close), new(b.Values.Volume)),
            b.Values.QuoteVolume!.Value, new(b.AvailableAt), new(b.AvailableAt), i + 1L)).ToArray();
        var context = new PriceContextFeatureInput(input[0].SourceId, new("BTCUSDT"), "1h", input[0].Bar.OpenTime,
            input, "4h", new(profile.Context!.HistoryStartUtc!.Value), [], []);
        var result = PriceContextFeatureCalculator.Calculate(context, new(input[^1].CloseTime, input.Length), profile.CreatePriceContextConfiguration());
        foreach (var (family, key) in new[] { (SetupType.FlowStochasticRecovery, "flowStochastic"), (SetupType.FlowRsiRecovery, "flowRSI"), (SetupType.FlowAtrRecovery, "flowATR") })
        {
            var expected = SignalResearchStrategyEvaluator.TraceIndicators(result, research, family, out _);
            Assert.Equal(expected.Select(p => p.Value), actual.Select(p => p.Core[key]));
        }
    }

    [Fact]
    public void CompatibleHigherTimeframeUsesCoreContextAndDoesNotInventBoberValues()
    {
        var bars = Bars(200).Select((b, i) => b with
        {
            OpenUtc = Origin.AddHours(4 * i),
            EndExclusiveUtc = Origin.AddHours(4 * (i + 1)),
            AvailableAt = Origin.AddHours(4 * (i + 1))
        }).ToArray();
        var series = new MarketSeriesKey("BINANCE", HistoryMarketProduct.Spot, "BTCUSDT", new("4h"), HistorySeriesKind.Derived, BarInterval.CalendarVersion);
        var projected = HistoryChartProjection.Project(bars, series, bars[^1].EndExclusiveUtc, DesktopFixtures.Profile("1h"));
        Assert.NotNull(projected.Bars[^1].Core["d55Upper"]);
        Assert.All(projected.Bars, b => Assert.Null(b.Core["kemad"]));
        Assert.Equal(105m, projected.Bars[^1].Core["d55Upper"]);
    }

    internal static HistoryReadBar[] Bars(int count) => Enumerable.Range(0, count).Select(i =>
    {
        decimal price = 100m + i % 31 / 10m;
        return new HistoryReadBar(Origin.AddHours(i), Origin.AddHours(i + 1), new(price, price + 2, price - 2, price + .5m,
            10.12345678m, 1234.12345678m, 77, 5, 550), Origin.AddHours(i + 1), new string('a', 64), null);
    }).ToArray();
}
