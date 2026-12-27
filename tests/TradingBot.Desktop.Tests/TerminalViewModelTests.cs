using TradingBot.Core;

using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class TerminalViewModelTests
{
    private static Task Immediate(Action action) { action(); return Task.CompletedTask; }

    [Fact]
    public async Task ReadOnlyMarketExposesTwentyWithoutExpandingLegacySelectors()
    {
        TestClock clock = new(DesktopFixtures.Origin.AddHours(10));
        DesktopFrame doge = DesktopFixtures.Frame(new("DOGEUSDT", "1h", DesktopScope.Local));
        await using TerminalViewModel attached = new(new TestReader(), new TestRuntime(), Immediate, clock,
            new TestLiveFeed(), TestJournalReader.WithFrames(doge), new TestHistoryService(), attachReadOnly: true);
        await using TerminalViewModel legacy = new(new TestReader(), new TestRuntime(), Immediate, clock,
            new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        Assert.Equal(20, attached.Instruments.Count);
        Assert.Equal(20, legacy.Instruments.Count);
        Assert.Equal(21, attached.SignalSymbols.Count);
        attached.SelectedSymbol = "DOGEUSDT";
        await attached.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("DOGEUSDT", attached.SelectedSymbol);
        Assert.Equal("DOGEUSDT", attached.CurrentFrame!.Selection.Symbol);
        Assert.False(attached.StartCommand.CanExecute(null));
        Assert.False(attached.StopCommand.CanExecute(null));
    }

    [Fact]
    public async Task SelectingSignalsLoadsTheirInstrumentAndTimeframeAndFocusesOnlyThatSignal()
    {
        await using TerminalViewModel model = new(new TestReader(), new TestRuntime(), Immediate,
            new TestClock(DesktopFixtures.Origin.AddHours(10)), new TestLiveFeed(), TestJournalReader.WithFrames(
                DesktopFixtures.Frame(new("ETHUSDT", "1h", DesktopScope.Experiment)),
                DesktopFixtures.Frame(new("SOLUSDT", "30m", DesktopScope.Experiment))), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        SignalRow first = new(new('a', 64), "saved", "Donchian", "Long", "100", "95", "110", "Active")
        { Symbol = "ETHUSDT", Timeframe = "1h" };
        SignalRow second = new(new('b', 64), "saved", "Donchian", "Short", "100", "105", "90", "Active")
        { Symbol = "SOLUSDT", Timeframe = "30m" };

        model.SelectedSignal = first;
        Assert.Equal("ETHUSDT", model.SelectedSymbol);
        Assert.Equal("1h", model.SelectedTimeframe);
        Assert.Equal(first.SignalId, model.SelectedSignalId);
        Assert.Equal(first.SignalId, model.FocusedSignalId);
        Assert.Equal(model.Selection, model.ChartFrame?.Selection);

        model.SelectedSignal = second;
        Assert.Equal("SOLUSDT", model.SelectedSymbol);
        Assert.Equal("30m", model.SelectedTimeframe);
        Assert.Equal(second.SignalId, model.SelectedSignalId);
        Assert.Equal(second.SignalId, model.FocusedSignalId);
        Assert.Equal(model.Selection, model.ChartFrame?.Selection);
        int revision = model.ChartRevision;
        model.SignalOverlayEnabled = false;
        Assert.False(model.SignalOverlayEnabled);
        Assert.Equal(revision + 1, model.ChartRevision);

        model.SelectedSignal = null;
        Assert.Null(model.SelectedSignalId);
        Assert.Null(model.FocusedSignalId);
    }
    [Fact]
    public async Task RuntimeLeaseExpiryIsDistinctFromLiveAndMissingSignalState()
    {
        TestRuntime runtime = new();
        TestClock clock = new(DesktopFixtures.Origin.AddHours(10));
        await using TerminalViewModel model = new(new TestReader(), runtime, Immediate, clock,
            new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Unknown", model.SignalReadiness);

        runtime.Status = new("Expired");
        clock.Advance(TimeSpan.FromSeconds(5));
        await model.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal("Runtime lease: Expired", model.RuntimeText);
        Assert.Equal("Unknown", model.SignalReadiness);
        Assert.Contains("ticker Unknown", model.CompactIntegrityText, StringComparison.Ordinal);
        Assert.Contains("close Unknown", model.CompactIntegrityText, StringComparison.Ordinal);
        Assert.DoesNotContain("Fresh", model.CompactIntegrityText, StringComparison.Ordinal);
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

    [Theory]
    [InlineData("Running")]
    [InlineData("Stopped")]
    public async Task ReadOnlyAttachmentKeepsLocalPresentationButCannotControlWorkers(string state)
    {
        TestRuntime runtime = new() { Status = new(state, state == "Running" ? 1234 : null, MatchingProcessCount: 1) };
        await using TerminalViewModel model = new(new TestReader(), runtime, Immediate, TimeProvider.System,
            new TestLiveFeed(), new TestJournalReader(), new TestHistoryService(), attachReadOnly: true);
        model.SelectedScope = 1;
        model.SelectedTimeframe = "4h";
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(DesktopScope.Local, model.Selection.Scope);
        Assert.Contains("4h", model.SignalTimeframes);
        Assert.Contains("только чтение", model.ModeNote, StringComparison.Ordinal);
        Assert.False(model.CanStart);
        Assert.False(model.CanStop);
        model.StartCommand.Execute(null);
        model.StopCommand.Execute(null);
        Assert.Equal(0, runtime.Starts);
        Assert.Equal(0, runtime.Stops);
    }

    [Fact]
    public async Task AttachmentLauncherRejectsEvenLocalMutationsBeforeSpawning()
    {
        LauncherClient client = new(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")), attachReadOnly: true);
        Assert.Equal("ReadOnlyAttachment", (await client.StatusAsync(DesktopScope.Local, TestContext.Current.CancellationToken)).State);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.StartAsync(DesktopScope.Local, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await client.StopAsync(DesktopScope.Local, TestContext.Current.CancellationToken));
    }
    private sealed class DelayedHistoryService : IDesktopHistoryService
    {
        public TaskCompletionSource HeldRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LatestRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<DesktopFrame> ReleaseHeldRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<DesktopFrame> ReadAsync(DesktopFrame frame, CancellationToken cancellationToken)
        {
            if (frame.Selection.Symbol == "ETHUSDT")
            {
                HeldRead.TrySetResult();
                return ReleaseHeldRead.Task;
            }
            if (frame.Selection.Symbol == "SOLUSDT") LatestRead.TrySetResult();
            return Task.FromResult(frame);
        }
        public Task<DesktopFrame> LoadOlderAsync(DesktopFrame frame, CancellationToken cancellationToken) => Task.FromResult(frame);
        public Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame frame, CancellationToken cancellationToken) => Task.FromResult(frame);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

}
