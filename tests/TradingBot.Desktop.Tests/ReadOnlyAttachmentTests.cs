using TradingBot.Desktop;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ReadOnlyAttachmentTests
{
    [Fact]
    public async Task StartingAndRefreshingAttachmentReadsJournalButNeverCallsAPublicFeed()
    {
        DesktopFrame closed = DesktopFixtures.Frame(new("BTCUSDT", "1h", DesktopScope.Local));
        TestReader journal = new((_, _) => Task.FromResult(closed));
        var committed = new TestJournalReader();
        committed.Set(new(DesktopScope.Local,
            [new(closed.Selection, closed.Snapshot, closed.View, closed.LastClosedAt, null, null)], [], DesktopFixtures.Origin, null));
        var spy = new MarketNetworkSpy();
        await using TerminalViewModel model = new(journal, new TestRuntime(),
            action => { action(); return Task.CompletedTask; }, TimeProvider.System, spy, committed,
            spy, attachReadOnly: true);
        Assert.Equal("1h", model.SelectedTimeframe);
        model.SelectedScope = 1;
        model.SelectedScope = 0;
        Assert.Equal(DesktopScope.Local, model.Selection.Scope);
        Assert.False(model.CanChangeScope);
        model.StartMonitoring();
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        await model.ChangeHistoryAsync(-1);
        await model.ChangeHistoryAsync(1);
        Assert.False(model.ReconnectCommand.CanExecute(null));
        Assert.False(model.LatestHistoryCommand.CanExecute(null));
        model.ReconnectCommand.Execute(null);
        Assert.Same(closed.View, model.CurrentFrame!.View);
        Assert.Same(closed.Snapshot, model.CurrentFrame.Snapshot);
        Assert.Empty(model.CurrentFrame.Candles);
        Assert.Equal("НЕТ ДАННЫХ", model.PriceStateText);
        Assert.Null(model.LiveView.Price);
        Assert.Equal(0, Volatile.Read(ref spy.Calls));
    }

    [Fact]
    public async Task AttachmentDoesNotInferStoppedOrLiveFromAnUnprobedHourlyWorker()
    {
        DesktopSelection selection = new("BTCUSDT", "1h", DesktopScope.Local);
        DesktopFrame frame = DesktopFixtures.Frame(selection) with { ClosedCandleVenue = DesktopMarket.OkxVenue };
        var clock = new TestClock(frame.LastClosedAt!.Value.AddSeconds(2));
        var journals = new TestJournalReader();
        journals.Set(new(DesktopScope.Local, [new(selection, frame.Snapshot, frame.View, frame.LastClosedAt, null, null)],
            [], clock.GetUtcNow(), null));
        var spy = new MarketNetworkSpy();
        LauncherClient attachment = new(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            attachReadOnly: true);
        await using TerminalViewModel model = new(new TestReader((_, _) => Task.FromResult(frame)), attachment,
            action => { action(); return Task.CompletedTask; }, clock, spy, journals, spy, attachReadOnly: true);
        model.SelectedTimeframe = "1h";
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("ReadOnlyAttachment", model.Status.State);
        Assert.False(model.Status.IsRunning);
        Assert.Contains("не проверен", model.RuntimeText, StringComparison.Ordinal);
        Assert.Equal("Unknown", model.SignalReadiness);
        Assert.False(model.HasAnalyticalWarning);
        Assert.Equal("Локальный журнал · биржевые котировки отключены", model.ConnectionText);
        Assert.Contains("Котировки отключены", model.CompactIntegrityText, StringComparison.Ordinal);
        var hourly = model.StrategyOverview.Where(x => x.Text.Contains(" · 1h · ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, hourly.Length);
        Assert.All(hourly, item =>
        {
            Assert.Contains("процесс не проверен", item.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("остановлен", item.Text, StringComparison.Ordinal);
        });

        clock.Advance(TimeSpan.FromHours(1));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Stale", model.SignalReadiness);
        Assert.True(model.HasAnalyticalWarning);
        Assert.Equal(0, Volatile.Read(ref spy.Calls));
    }

    private sealed class MarketNetworkSpy : ILiveMarketFeed, IDesktopHistoryService
    {
        public int Calls;
        public Task RunAsync(CancellationToken token) { Interlocked.Increment(ref Calls); return Task.CompletedTask; }
        public LiveMarketView Read(string symbol, string timeframe, DateTimeOffset now)
        {
            Interlocked.Increment(ref Calls);
            return LiveMarketView.Empty(symbol, timeframe);
        }
        public void RequestReconnect() => Interlocked.Increment(ref Calls);
        public Task<DesktopFrame> ReadAsync(DesktopFrame frame, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(frame);
        }
        public Task<DesktopFrame> LoadOlderAsync(DesktopFrame frame, CancellationToken token) => ReadAsync(frame, token);
        public Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame frame, CancellationToken token) => ReadAsync(frame, token);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    [Fact]
    public void LauncherArgumentsUseLocalPresentationAndAnIsolatedStateRoot()
    {
        DirectoryInfo repo = Directory.CreateTempSubdirectory("trendbot-attachment-");
        try
        {
            File.WriteAllText(Path.Combine(repo.FullName, "TradingBot.slnx"), "");
            DesktopOptions options = DesktopOptions.Parse(["--repository", repo.FullName, "--local", "--attach-read-only"]);
            Assert.True(options.Local);
            Assert.True(options.AttachReadOnly);
            Assert.Equal(repo.FullName, options.RepositoryRoot);
            Assert.Contains("read-only-attach", options.AttachSettingsRoot!, StringComparison.Ordinal);
            Assert.NotEqual(options.AttachSettingsRoot, (options with { RepositoryRoot = repo.FullName + "-other" }).AttachSettingsRoot);
            Assert.Null(DesktopOptions.Parse(["--repository", repo.FullName, "--local"]).AttachSettingsRoot);
            Assert.Throws<ArgumentException>(() => DesktopOptions.Parse(["--repository", repo.FullName, "--attach-read-only"]));
            Assert.Throws<ArgumentException>(() => DesktopOptions.Parse(["--repository", repo.FullName, "--local", "--attach-read-only", "--btc-live"]));
            Assert.Throws<ArgumentException>(() => DesktopOptions.Parse(["--repository", repo.FullName, "--btc-live"]));
        }
        finally { repo.Delete(recursive: true); }
    }

}
