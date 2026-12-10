using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.ViewModels;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class ClosedFrameRefreshTests
{
    [Fact]
    public async Task ANewClosedFrameRefreshesFeaturesAndCandlesWithoutANewSignal()
    {
        DesktopFrame first = DesktopFixtures.Frame();
        DateTimeOffset closed = first.LastClosedAt!.Value + first.Selection.Interval;
        DesktopCandle candle = new("next-close", first.LastClosedAt.Value, closed,
            120m, 125m, 119m, 124m, 25m, closed, 21);
        BoberResearchPoint feature = new(BoberResearchAccumulator.Version, candle.EventId, new(closed), 21, false,
            6m, 9m, 4m, null, null, 2.25m, 1.5m, null, null, null, null, null, null, null);
        DesktopFrame next = first with
        {
            CommitHash = new string('e', 64),
            Candles = first.Candles.Append(candle).ToArray(),
            Overlays = first.Overlays.Append(new(candle.EventId, closed, feature, null, [])).ToArray()
        };
        DesktopFrame selected = first;
        TestReader reader = new((_, _) => Task.FromResult(selected));
        await using TerminalViewModel model = new(reader, new TestRuntime(), Dispatch, TimeProvider.System, new TestLiveFeed(), new TestJournalReader(), new TestHistoryService());
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        int oldRevision = model.ChartRevision;
        selected = next;
        await model.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Same(next, model.CurrentFrame);
        Assert.Equal("Journal close 124", model.ClosedPriceText);
        Assert.Contains("ATR8 9", model.FeatureText, StringComparison.Ordinal);
        Assert.Contains("MTR8 4", model.FeatureText, StringComparison.Ordinal);
        Assert.True(model.ChartRevision > oldRevision);
        Assert.Empty(model.Signals);
        Assert.Equal("Unknown", model.LatestPrice);
    }

    private static Task Dispatch(Action action) { action(); return Task.CompletedTask; }
}
