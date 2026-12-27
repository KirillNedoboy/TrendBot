using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ClosedFrameRefreshTests
{
    [Fact]
    public async Task NewCommittedCloseUpdatesAnalyticalStateWithoutReconstructingChartCandles()
    {
        var first = SignalInspectorTests.WithMarket(DesktopFixtures.Frame());
        DateTimeOffset closed = first.LastClosedAt!.Value + first.Selection.Interval;
        var candle = new DesktopCandle("next-close", first.LastClosedAt.Value, closed,
            120m, 125m, 119m, 124m, 25m, closed, 21);
        var next = SignalInspectorTests.WithMarket(first with { Candles = [.. first.Candles, candle] }, sequence: 21);
        var journal = TestJournalReader.WithFrames(first);
        await using var model = new TerminalViewModel(new TestReader(), new TestRuntime(), Dispatch,
            new TestClock(closed.AddSeconds(1)), new TestLiveFeed(), journal, new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(first.LastClosedAt, model.CurrentFrame!.LastClosedAt);
        int revision = model.ChartRevision;
        journal.Set(new(first.Selection.Scope,
            [new(next.Selection, next.Snapshot, next.View, next.LastClosedAt, null, null)], [], closed, null));
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Same(next.View, model.CurrentFrame!.View);
        Assert.Same(next.View.CurrentMarketState, model.CurrentFrame.View.CurrentMarketState);
        Assert.Equal(closed, model.CurrentFrame.CapturedAt);
        Assert.Equal(closed, model.CurrentFrame.LastClosedAt);
        Assert.Equal(21, model.CurrentFrame.View.CurrentMarketState!.Cursor.MaxStableSequence);
        Assert.Empty(model.CurrentFrame.Candles);
        Assert.Empty(model.CurrentFrame.Overlays);
        Assert.True(model.ChartRevision > revision);
        Assert.Empty(model.Signals);
        Assert.Equal("Unknown", model.LatestPrice);
    }

    private static Task Dispatch(Action action) { action(); return Task.CompletedTask; }
}
