using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class FourHourChartTests
{
    private static DateTimeOffset At(int hour) => DesktopFixtures.Origin.AddHours(hour);

    [Theory]
    [InlineData(FourHourStrategies.Prizrak)]
    [InlineData(FourHourStrategies.Retest)]
    public async Task SelectingEitherFamilyKeepsCausalModelSnapshotsWithoutDisplayHistory(string family)
    {
        var clock = new TestClock(At(4));
        var journal = new TestJournalReader();
        journal.Set(Book());
        var history = new CountingHistory();
        var live = new TestLiveFeed();
        LiveCandle liveBar = new("ETHUSDT", "4h", At(4), At(8), 500, 520, 490, 510, 1, false, At(5), At(5), 1);
        live.Set(new("ETHUSDT", "4h", LiveConnectionState.Connected, [liveBar], 510, At(5), At(5), 1, 0, null));
        await using var model = new TerminalViewModel(new TestReader(), new TestRuntime(), Dispatch, clock, live, journal, history)
        { SelectedScope = 1, SelectedTimeframe = "1h" };
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, history.Reads);
        model.SelectedSignal = model.Signals.Single(s => s.Family == family);
        Assert.Equal(new DesktopSelection("ETHUSDT", "4h", DesktopScope.Local), model.CurrentFrame!.Selection);
        Assert.Null(model.SelectedSignalChartTime);
        Assert.Equal("101", model.LatestPrice);
        Assert.Empty(model.LiveView.Candles);
        Assert.Equal("510", model.SelectedInstrument!.Price);
        Assert.Empty(model.CurrentFrame.Candles);
        Assert.Empty(model.CurrentFrame.Overlays);
        Assert.Contains(family, model.SignalInspector.Headline, StringComparison.Ordinal);
        Assert.Equal("Pending", Assert.Single(model.SignalInspector.Scenarios).State);
        Assert.Equal("90.00", Assert.Single(model.SignalInspector.Scenarios).CurrentStop);
        int focus = model.SignalFocusRevision;
        clock.Advance(TimeSpan.FromHours(1));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Active", Assert.Single(model.SignalInspector.Scenarios).State);
        Assert.Equal("100.00", Assert.Single(model.SignalInspector.Scenarios).Entry);
        Assert.Equal("Unknown", Assert.Single(model.SignalInspector.Scenarios).Exit);
        Assert.DoesNotContain("net", model.SignalInspectorText, StringComparison.Ordinal);
        clock.Advance(TimeSpan.FromHours(7));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(focus, model.SignalFocusRevision);
        Assert.Equal(family, model.SelectedSignal!.Family);
        var closed = Assert.Single(model.SignalInspector.Scenarios);
        Assert.Equal("96.00", closed.CurrentStop);
        Assert.Equal("95.90", closed.Exit);
        Assert.Contains("-4.2500%", model.SignalInspectorText, StringComparison.Ordinal);
        var trade = Assert.Single(model.ModelTrades, t => t.Family == family);
        Assert.Equal("Завершённые", trade.State);
        Assert.Equal("95.9", trade.Exit);
        await model.ChangeHistoryAsync(-1);
        await model.ChangeHistoryAsync(1);
        Assert.Equal(0, history.Reads);
        model.SelectedTimeframe = "1h";
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(model.CurrentFrame);
        Assert.Null(model.SelectedSignalChartTime);
        Assert.False(model.SignalInspector.HasSignal);
    }

    [Fact]
    public async Task MissingCompanionCannotSubstituteBinanceAndRecoveryKeepsThePrimaryWorker()
    {
        var journal = new TestJournalReader();
        journal.Set(DesktopJournalState.Empty(DesktopScope.Local) with { FourHourError = "Нет данных 4h" });
        var history = new CountingHistory();
        var runtime = new TestRuntime();
        await using var model = new TerminalViewModel(new TestReader(), runtime, Dispatch, new TestClock(At(12)),
            new TestLiveFeed(), journal, history)
        { SelectedScope = 1, SelectedSymbol = "ETHUSDT", SelectedTimeframe = "4h" };
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(model.ChartFrame);
        Assert.True(model.HasAnalyticalWarning);
        Assert.Equal("Нет данных 4h", model.AnalyticalWarning);
        Assert.True(model.StartCommand.CanExecute(null));
        journal.Set(Book());
        model.StartCommand.Execute(null);
        Assert.Equal(1, runtime.Starts);
        Assert.Equal(0, runtime.Stops);
        Assert.False(model.StartCommand.CanExecute(null));
        Assert.NotNull(model.ChartFrame?.FourHour);
        Assert.Equal(0, history.Reads);

        model.SelectedScope = 0;
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(model.ChartFrame);
        Assert.Equal(0, history.Reads);
        Assert.False(model.StartCommand.CanExecute(null));
    }

    private static DesktopJournalState Book()
    {
        var candles = Enumerable.Range(0, 3).Select(i =>
            new FourHourCandle(At(i * 4), At(i * 4 + 4), At(i * 4 + 4), 100, 110, 95, 101, 1000)).ToArray();
        FourHourSignal saved = new("prizrak", "ETHUSDT", FourHourStrategies.Prizrak, "Long", At(4), At(5),
            100, 90, 96, "Closed", At(5), At(10), 95.9m, -4, -4.25m, "stop", [new(At(4), 90), new(At(8), 96)])
        { Origin = "Live", AvailableUtc = At(4), ObservedUtc = At(4) };
        var retest = saved with { SignalId = "retest", Strategy = FourHourStrategies.Retest };
        FourHourSeries series = new("ETHUSDT", "ready", null, At(12), "neutral", "neutral", candles, [saved, retest]);
        return new(DesktopScope.Local, [], [], At(12), null)
        { FourHour = new(1, At(12), "running", "okx", "none", [series]) };
    }

    private static Task Dispatch(Action action) { action(); return Task.CompletedTask; }

    private sealed class CountingHistory : IDesktopHistoryService
    {
        public int Reads { get; private set; }
        public Task<DesktopFrame> ReadAsync(DesktopFrame frame, CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(frame);
        }
        public Task<DesktopFrame> LoadOlderAsync(DesktopFrame frame, CancellationToken cancellationToken) => ReadAsync(frame, cancellationToken);
        public Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame frame, CancellationToken cancellationToken) => ReadAsync(frame, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
