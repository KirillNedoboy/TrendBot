using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class TerminalViewModelTests
{
    private static Task Immediate(Action action) { action(); return Task.CompletedTask; }

    [Fact]
    public async Task ASlowPreviousInstrumentCannotOverwriteTheNewSelection()
    {
        TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool held = false;
        TestReader reader = new(async (selection, token) =>
        {
            if (!held && selection.Symbol == "BTCUSDT")
            {
                held = true;
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return DesktopFixtures.Frame(selection);
        });
        await using TerminalViewModel model = new(reader, new TestRuntime(), Immediate, new TestClock(DesktopFixtures.Origin.AddHours(10)), new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        Task old = model.RefreshAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        model.SelectedSymbol = "ETHUSDT";
        Task current = model.RefreshAsync(TestContext.Current.CancellationToken);
        release.TrySetResult();
        await Task.WhenAll(old, current);
        Assert.Equal("ETHUSDT", model.CurrentFrame!.Selection.Symbol);
        Assert.Equal("ETHUSDT", model.SelectedSymbol);
    }

    [Fact]
    public async Task RuntimeAndReadFailuresPreserveOnlyTheCorrectSavedStream()
    {
        TestReader reader = new();
        TestRuntime runtime = new();
        TestClock clock = new(DesktopFixtures.Origin.AddHours(10));
        await using TerminalViewModel model = new(reader, runtime, Immediate, clock, new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        DesktopFrame saved = model.CurrentFrame!;
        reader.Unavailable = true;
        runtime.Status = new("Stopped");
        clock.Advance(TimeSpan.FromSeconds(6));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Same(saved, model.CurrentFrame);
        Assert.Equal("Stopped", model.Status.State);
        Assert.True(model.HasError);
        model.SelectedSymbol = "SOLUSDT";
        Assert.Null(model.CurrentFrame);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(model.CurrentFrame);
    }

    [Theory]
    [InlineData("BTCUSDT", "30m")]
    [InlineData("ETHUSDT", "1h")]
    [InlineData("SOLUSDT", "30m")]
    [InlineData("BNBUSDT", "1h")]
    [InlineData("XRPUSDT", "30m")]
    public async Task InstrumentAndTimeframeSwitchUseTheirOwnEvidence(string symbol, string timeframe)
    {
        await using TerminalViewModel model = new(new TestReader(), new TestRuntime(), Immediate, new TestClock(DesktopFixtures.Origin.AddHours(10)), new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        model.SelectedSymbol = symbol;
        model.SelectedTimeframe = timeframe;
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(symbol, model.CurrentFrame!.Selection.Symbol);
        Assert.Equal(timeframe, model.CurrentFrame.Selection.Timeframe);
        Assert.Contains(symbol, model.ChartTitle, StringComparison.Ordinal);
        Assert.False(model.CanStop);
        Assert.False(model.StartCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ChangingTheStreamClearsThePreviousCandleReadout(int selection)
    {
        await using TerminalViewModel model = new(new TestReader(), new TestRuntime(), Immediate, TimeProvider.System, new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        string hint = model.CursorText;
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        model.CursorText = $"BTCUSDT · O {model.CurrentFrame!.LastCandle!.Open}";
        switch (selection)
        {
            case 0: model.SelectedSymbol = "ETHUSDT"; break;
            case 1: model.SelectedTimeframe = "1h"; break;
            case 2: model.SelectedScope = 1; break;
        }
        Assert.Null(model.CurrentFrame);
        Assert.Equal(hint, model.CursorText);
    }

    [Fact]
    public async Task ClosingTheWindowReaderNeverStartsOrStopsTheRuntime()
    {
        TestRuntime runtime = new();
        TestLiveFeed live = new();
        TerminalViewModel model = new(new TestReader(), runtime, Immediate, TimeProvider.System, live, new TestJournalReader(), new TestHistoryService());
        model.StartMonitoring();
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        await model.DisposeAsync();
        Assert.Equal(0, runtime.Starts);
        Assert.Equal(0, runtime.Stops);
        Assert.Equal("Running", runtime.Status.State);
        Assert.True(live.Disposed);
    }

    [Fact]
    public async Task MissingLocalWorkspaceAllowsStartButNeverStopsTheProtectedExperiment()
    {
        TestRuntime runtime = new() { Status = new("NotPrepared") };
        await using TerminalViewModel model = new(new TestReader { Unavailable = true }, runtime, Immediate, TimeProvider.System, new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.False(model.CanStart);
        model.SelectedScope = 1;
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.True(model.CanStart);
        Assert.False(model.CanStop);
        Assert.Equal(0, runtime.Starts);
        Assert.Equal(0, runtime.Stops);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ActualLauncherClientRejectsExperimentMutationsBeforeSpawning(bool start)
    {
        LauncherClient client = new(Path.GetTempPath());
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (start) await client.StartAsync(DesktopScope.Experiment, TestContext.Current.CancellationToken);
            else await client.StopAsync(DesktopScope.Experiment, TestContext.Current.CancellationToken);
        });
    }
}
