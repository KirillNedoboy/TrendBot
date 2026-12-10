using TradingBot.Desktop.Charts;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class LivePresentationTests
{
    [Fact]
    public async Task LivePriceChangesCannotModifyConfirmedAnalysisOrItsScenarios()
    {
        TestLiveFeed live = new();
        await using TerminalViewModel model = new(new TestReader(), new TestRuntime(), Dispatch, TimeProvider.System, live, new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        DesktopFrame saved = model.CurrentFrame!;
        var attempts = model.Attempts;
        var signals = model.Signals;
        var scenarios = model.Exits;
        live.Set(View(saved, 121m, 1));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("121", model.LatestPrice);
        live.Set(View(saved, 123m, 2));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("123", model.LatestPrice);
        Assert.Same(saved, model.CurrentFrame);
        Assert.Same(attempts, model.Attempts);
        Assert.Same(signals, model.Signals);
        Assert.Same(scenarios, model.Exits);
        Assert.Equal(120m, model.CurrentFrame!.LastCandle!.Close);
    }

    [Fact]
    public async Task SwitchingSymbolOrTimeframeImmediatelySelectsOnlyItsLiveView()
    {
        TestLiveFeed live = new();
        DesktopFrame btc = DesktopFixtures.Frame();
        DesktopFrame eth = DesktopFixtures.Frame(DesktopFixtures.Selection("ETHUSDT", "1h"));
        live.Set(View(btc, 111m, 1)); live.Set(View(eth, 222m, 2));
        await using TerminalViewModel model = new(new TestReader(), new TestRuntime(), Dispatch, TimeProvider.System, live, new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("111", model.LatestPrice);
        model.SelectedSymbol = "ETHUSDT";
        Assert.Equal("Unknown", model.LatestPrice);
        model.SelectedTimeframe = "1h";
        Assert.Equal("222", model.LatestPrice);
        Assert.Equal("ETHUSDT", model.LiveView.Symbol);
        Assert.Equal("1h", model.LiveView.Timeframe);
    }

    [Fact]
    public async Task PublicLiveDataRemainsVisibleWhenAnalyticalRuntimeIsUnavailable()
    {
        TestLiveFeed live = new();
        live.Set(View(DesktopFixtures.Frame(), 123m, 1));
        TestRuntime runtime = new() { Status = new("Stopped") };
        await using TerminalViewModel model = new(new TestReader { Unavailable = true }, runtime, Dispatch, TimeProvider.System, live, new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(model.CurrentFrame);
        Assert.True(model.HasError);
        Assert.Equal("123", model.LatestPrice);
        Assert.Empty(model.Signals);
        model.ReconnectCommand.Execute(null);
        Assert.Equal(1, live.Reconnects);
        Assert.Equal(0, runtime.Starts);
        Assert.Equal(0, runtime.Stops);
    }

    [Fact]
    public void LiveCandleLayerChangesWithoutRebuildingClosedIndicatorPlotsOrViewport()
    {
        DesktopFrame frame = DesktopFixtures.Frame();
        using TerminalChartDocument chart = new();
        chart.Update(frame, new HashSet<string> { "donchian", "kemad" }, null, resetView: true);
        object[] indicators = chart.Plots[2].PlottableList.ToArray();
        double left = frame.Candles[5].ClosedAt.UtcDateTime.ToOADate();
        double right = frame.Candles[10].ClosedAt.UtcDateTime.ToOADate();
        chart.Plots[0].Axes.SetLimitsX(left, right);
        chart.UpdateLive(View(frame, 121m, 1), followLatest: false);
        chart.UpdateLive(View(frame, 123m, 2), followLatest: false);
        Assert.Equal(frame.Candles.Count, chart.CandleCount);
        Assert.Equal(1, chart.LiveCandleCount);
        Assert.Equal(123m, chart.LastLivePrice);
        Assert.Equal(indicators, chart.Plots[2].PlottableList.Cast<object>());
        Assert.Equal(left, chart.Plots[0].Axes.GetLimits().Left);
        Assert.Equal(right, chart.Plots[0].Axes.GetLimits().Right);
        Assert.Equal(120m, frame.LastCandle!.Close);
    }

    [Fact]
    public void ACommittedCloseRemovesTheDuplicateLiveCandleAndForeignLiveDataCannotLeak()
    {
        DesktopFrame frame = DesktopFixtures.Frame();
        using TerminalChartDocument chart = new();
        chart.Update(frame, new HashSet<string>(), null, resetView: true);
        LiveMarketView view = View(frame, 123m, 1);
        LiveCandle candle = Assert.Single(view.Candles);
        DesktopCandle committed = new("committed", candle.OpenAt, candle.ClosedAt, candle.Open, candle.High,
            candle.Low, candle.Close, candle.Volume, candle.ClosedAt, 21);
        DesktopFrame next = frame with
        {
            Candles = frame.Candles.Append(committed).ToArray(),
            Overlays = frame.Overlays.Append(new("committed", candle.ClosedAt, null, null, [])).ToArray()
        };
        chart.Update(next, new HashSet<string>(), null, resetView: false);
        chart.UpdateLive(view, followLatest: false);
        Assert.Equal(0, chart.LiveCandleCount);
        chart.UpdateLive(view with { Symbol = "ETHUSDT" }, followLatest: true);
        Assert.Equal(0, chart.LiveCandleCount);
        Assert.Null(chart.LastLivePrice);
    }

    internal static LiveMarketView View(DesktopFrame frame, decimal price, long revision)
    {
        DateTimeOffset at = frame.LastClosedAt!.Value;
        LiveCandle candle = new(frame.Selection.Symbol, frame.Selection.Timeframe, at, at + frame.Selection.Interval,
            120m, price + 1m, 119m, price, 25m, false, at.AddMinutes(1), at.AddMinutes(1).AddMilliseconds(100), 1);
        return new(frame.Selection.Symbol, frame.Selection.Timeframe, LiveConnectionState.Connected, [candle],
            price, candle.EventAt, candle.ReceivedAt, revision, 0, null)
        {
            CandleRevision = revision,
            TickerFreshness = DataFreshness.Fresh,
            ClosedCandleFreshness = DataFreshness.Fresh
        };
    }
    private static Task Dispatch(Action action) { action(); return Task.CompletedTask; }
}
