using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class LivePresentationTests
{
    [Fact]
    public async Task LivePriceChangesCannotModifyConfirmedAnalysisOrItsScenarios()
    {
        TestLiveFeed live = new();
        DesktopFrame source = DesktopFixtures.Frame();
        await using TerminalViewModel model = new(new TestReader(), new TestRuntime(), Dispatch, TimeProvider.System, live, TestJournalReader.WithFrames(source), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        DesktopFrame saved = model.CurrentFrame!;
        var attempts = model.Attempts;
        var signals = model.Signals;
        var scenarios = model.Exits;
        live.Set(View(source, 121m, 1));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("121", model.LatestPrice);
        live.Set(View(source, 123m, 2));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("123", model.LatestPrice);
        Assert.Same(saved, model.CurrentFrame);
        Assert.Same(attempts, model.Attempts);
        Assert.Same(signals, model.Signals);
        Assert.Same(scenarios, model.Exits);
        Assert.Same(source.Snapshot, model.CurrentFrame!.Snapshot);
        Assert.Empty(model.CurrentFrame.Candles);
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
        await using TerminalViewModel model = new(new TestReader { Unavailable = true }, runtime, Dispatch, TimeProvider.System, live, new TestJournalReader { Unavailable = true }, new TestHistoryService());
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
