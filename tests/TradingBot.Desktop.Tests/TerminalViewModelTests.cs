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
    public async Task SelectingSignalsLoadsTheirInstrumentAndTimeframeAndFocusesOnlyThatSignal()
    {
        await using TerminalViewModel model = new(new TestReader(), new TestRuntime(), Immediate,
            new TestClock(DesktopFixtures.Origin.AddHours(10)), new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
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
        Assert.Contains("history Unknown", model.CompactIntegrityText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HistoryReadinessDoesNotCallPartialEvidenceReady()
    {
        BoberResearchPoint features = new("fixture", "bar:19", new UtcTimestamp(DesktopFixtures.Origin),
            1, false, null, null, null, null, null, null, null, null, null, null, null, null, null, null);
        DesktopFrame frame = DesktopFixtures.Frame() with
        {
            Overlays = [new SavedOverlayPoint("bar:19", DesktopFixtures.Origin, features, null, [])],
            History = new(DesktopFixtures.Origin, DesktopFixtures.Origin, 56, 0, 1, true, false, 1, "seed-limited")
        };
        TestReader reader = new((_, _) => Task.FromResult(frame));
        await using TerminalViewModel model = new(reader, new TestRuntime(), Immediate,
            new TestClock(DesktopFixtures.Origin.AddHours(10)), new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Contains("bars limited", model.HistoryReadiness, StringComparison.Ordinal);
        Assert.Contains("indicator values 1/1", model.HistoryReadiness, StringComparison.Ordinal);
        Assert.DoesNotContain("ready", model.HistoryReadiness, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(model.IntegrityBadges, b => b.Text == "History limited" && b.Foreground == "#E2BD7B");
        Assert.Contains(model.IntegrityBadges, b => b.Text == "Live ≠ History ≠ Replay");
    }

    [Fact]
    public async Task LateHistoryFromPreviousSignalCannotReplaceTheLatestSelection()
    {
        DelayedHistoryService history = new();
        TerminalViewModel model = new(new TestReader(), new TestRuntime(), Immediate,
            new TestClock(DesktopFixtures.Origin.AddHours(10)), new TestLiveFeed(), new TestJournalReader(), history);
        bool disposed = false;
        try
        {
            await model.RefreshAsync(TestContext.Current.CancellationToken);
            model.SelectedSignal = new(new('a', 64), "saved", "Donchian", "Long", "100", "95", "110", "Active")
            { Symbol = "ETHUSDT", Timeframe = "1h" };
            await history.HeldRead.Task.WaitAsync(TestContext.Current.CancellationToken);
            model.SelectedSignal = new(new('b', 64), "saved", "Donchian", "Short", "100", "105", "90", "Active")
            { Symbol = "SOLUSDT", Timeframe = "30m" };
            await history.LatestRead.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal("SOLUSDT", model.ChartFrame?.Selection.Symbol);

            history.ReleaseHeldRead.TrySetResult(DesktopFixtures.Frame(DesktopFixtures.Selection("ETHUSDT", "1h")));
            await model.DisposeAsync();
            disposed = true;
            Assert.Equal("SOLUSDT", model.ChartFrame?.Selection.Symbol);
        }
        finally
        {
            if (!disposed) await model.DisposeAsync();
        }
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
