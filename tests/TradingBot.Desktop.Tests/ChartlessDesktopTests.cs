using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ChartlessDesktopTests
{
    [Fact]
    public void ShippingAssemblyContainsNoArchiveBridgeOrChartImplementation()
    {
        var assembly = typeof(TerminalViewModel).Assembly;
        Assert.DoesNotContain(assembly.GetTypes(), type => type.Namespace == "TradingBot.Desktop.Charts");
        Assert.Null(assembly.GetType("TradingBot.Desktop.Services.BtcArchiveHistorySource"));
        Assert.Null(assembly.GetType("TradingBot.Desktop.Services.DesktopHistoryService"));
        Assert.Null(assembly.GetType("TradingBot.Desktop.Services.FinancialChartProjection"));
        Assert.Null(assembly.GetType("TradingBot.Desktop.Services.HistoryChartLiveSession"));
        Assert.Null(assembly.GetType("TradingBot.Desktop.OkxPublicDisplayView"));
        Assert.Null(assembly.GetType("TradingBot.Desktop.ViewModels.HistoryWorkspaceViewModel"));
        Assert.NotNull(assembly.GetType("TradingBot.Desktop.Services.FourHourJournalProjection"));
    }

    [Fact]
    public async Task RefreshUsesCommittedJournalWithoutReconstructingDisplayHistory()
    {
        DesktopFrame saved = DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: "1h", scope: DesktopScope.Local));
        DesktopStreamJournal stream = new(saved.Selection, saved.Snapshot, saved.View, saved.LastClosedAt, null, null);
        var journal = new ControlledJournal(new(DesktopScope.Local, [stream], [], DesktopFixtures.Origin, null));
        var display = new ForbiddenDisplayReader();
        var history = new ForbiddenHistory();
        var runtime = new TestRuntime();
        await using var model = new TerminalViewModel(display, runtime, Dispatch, TimeProvider.System,
            new TestLiveFeed(), journal, history, attachReadOnly: true);

        await model.RefreshAsync(TestContext.Current.CancellationToken);
        await model.ChangeHistoryAsync(-1);
        await model.ChangeHistoryAsync(1);

        Assert.NotNull(model.CurrentFrame);
        Assert.Same(saved.View, model.CurrentFrame.View);
        Assert.Same(saved.Snapshot, model.CurrentFrame.Snapshot);
        Assert.Empty(model.CurrentFrame.Candles);
        Assert.Empty(model.CurrentFrame.Overlays);
        Assert.False(model.IsHistoryBusy);
        Assert.Equal(0, display.Calls);
        Assert.Equal(0, history.Calls);
        Assert.Equal(0, runtime.Starts);
        Assert.Equal(0, runtime.Stops);
    }

    [Fact]
    public async Task FailedReadRetainsLastGoodFrameAndSelectionChangeClearsIt()
    {
        DesktopFrame saved = DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: "1h", scope: DesktopScope.Local));
        var journal = new ControlledJournal(new(DesktopScope.Local,
            [new(saved.Selection, saved.Snapshot, saved.View, saved.LastClosedAt, null, null)], [], DesktopFixtures.Origin, null));
        await using var model = new TerminalViewModel(new ForbiddenDisplayReader(), new TestRuntime(), Dispatch,
            TimeProvider.System, new TestLiveFeed(), journal, new ForbiddenHistory(), attachReadOnly: true);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        DesktopFrame lastGood = model.CurrentFrame!;

        journal.Unavailable = true;
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Same(lastGood, model.CurrentFrame);
        Assert.True(model.HasError);

        model.SelectedSymbol = "SOLUSDT";
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(model.CurrentFrame);
        Assert.True(model.HasError);
    }

    private static Task Dispatch(Action action) { action(); return Task.CompletedTask; }

    [Fact]
    public async Task LateJournalReadCannotOverwriteTheNewInstrument()
    {
        var first = DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: "1h", scope: DesktopScope.Local));
        var next = DesktopFixtures.Frame(DesktopFixtures.Selection("SOLUSDT", "1h", DesktopScope.Local));
        var state = new DesktopJournalState(DesktopScope.Local,
            [new(first.Selection, first.Snapshot, first.View, first.LastClosedAt, null, null),
             new(next.Selection, next.Snapshot, next.View, next.LastClosedAt, null, null)], [], DesktopFixtures.Origin, null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource<DesktopJournalState>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var journal = new DelegateJournal((_, token) =>
        {
            if (Interlocked.Increment(ref calls) != 1) return Task.FromResult(state);
            entered.TrySetResult();
            return held.Task.WaitAsync(token);
        });
        await using var model = new TerminalViewModel(new ForbiddenDisplayReader(), new TestRuntime(), Dispatch,
            TimeProvider.System, new TestLiveFeed(), journal, new ForbiddenHistory(), attachReadOnly: true);
        Task oldRead = model.RefreshAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        model.SelectedSymbol = "SOLUSDT";
        held.SetResult(state);
        await oldRead;
        Assert.Null(model.CurrentFrame);
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("SOLUSDT", model.CurrentFrame!.Selection.Symbol);
        Assert.Same(next.View, model.CurrentFrame.View);
    }

    [Fact]
    public async Task CancellationReleasesTheRefreshGateForTheNextRead()
    {
        var saved = DesktopFixtures.Frame(DesktopFixtures.Selection(timeframe: "1h", scope: DesktopScope.Local));
        var state = new DesktopJournalState(DesktopScope.Local,
            [new(saved.Selection, saved.Snapshot, saved.View, saved.LastClosedAt, null, null)], [], DesktopFixtures.Origin, null);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool delay = true;
        var journal = new DelegateJournal(async (_, token) =>
        {
            if (delay)
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return state;
        });
        await using var model = new TerminalViewModel(new ForbiddenDisplayReader(), new TestRuntime(), Dispatch,
            TimeProvider.System, new TestLiveFeed(), journal, new ForbiddenHistory(), attachReadOnly: true);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task pending = model.RefreshAsync(stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        delay = false;
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Same(saved.View, model.CurrentFrame!.View);
    }

    private sealed class DelegateJournal(Func<DesktopScope, CancellationToken, Task<DesktopJournalState>> read) : IDesktopJournalReader
    {
        public Task<DesktopJournalState> ReadAsync(DesktopScope scope, CancellationToken cancellationToken) => read(scope, cancellationToken);
    }

    private sealed class ControlledJournal(DesktopJournalState state) : IDesktopJournalReader
    {
        public bool Unavailable { get; set; }
        public Task<DesktopJournalState> ReadAsync(DesktopScope scope, CancellationToken cancellationToken) =>
            Unavailable ? Task.FromException<DesktopJournalState>(new IOException("Synthetic unavailable journal."))
                : Task.FromResult(state);
    }

    private sealed class ForbiddenDisplayReader : ISavedStateReader
    {
        public int Calls { get; private set; }
        public Task<DesktopFrame> ReadAsync(DesktopSelection selection, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Chartless refresh must not read display candles.");
        }
    }

    private sealed class ForbiddenHistory : IDesktopHistoryService
    {
        public int Calls { get; private set; }
        public Task<DesktopFrame> ReadAsync(DesktopFrame frame, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("Chartless refresh must not request history.");
        }
        public Task<DesktopFrame> LoadOlderAsync(DesktopFrame frame, CancellationToken cancellationToken) => ReadAsync(frame, cancellationToken);
        public Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame frame, CancellationToken cancellationToken) => ReadAsync(frame, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
