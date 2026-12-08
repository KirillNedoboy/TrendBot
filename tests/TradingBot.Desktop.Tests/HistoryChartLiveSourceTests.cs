using TradingBot.Core.History;
using TradingBot.Desktop.Services;
using TradingBot.Exchange.Binance.History;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class HistoryChartLiveSourceTests
{
    private static readonly DateTimeOffset Origin = new(2024, 3, 15, 12, 0, 0, TimeSpan.Zero);
    private static MarketSeriesKey Series(HistoryMarketProduct product) => new("BINANCE", product, "BTCUSDT", new("1h"), HistorySeriesKind.Native, BarInterval.CalendarVersion);

    [Theory]
    [InlineData(HistoryMarketProduct.Spot)]
    [InlineData(HistoryMarketProduct.UsdMPerpetual)]
    public async Task DisplayDropsPinnedOverlapDuplicatesLateUpdatesAndClosedToFormingRegression(HistoryMarketProduct product)
    {
        MarketSeriesKey series = Series(product);
        HistoryDisplayBar first = Update(series, Origin, Origin.AddMinutes(1));
        HistoryDisplayBar closed = Update(series, Origin, Origin.AddHours(1), true);
        Source source = new([
            Update(series, Origin.AddHours(-1), Origin), first, first,
            Update(series, Origin, Origin.AddSeconds(1)), closed,
            Update(series, Origin, Origin.AddHours(1).AddSeconds(1)),
            Update(series, Origin.AddHours(1), Origin.AddHours(1).AddMinutes(1))]);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        List<HistoryDisplayBar> displayed = [];
        await new HistoryChartLiveSession(source).RunAsync(series, Origin, update =>
        {
            displayed.Add(update); if (displayed.Count == 3) stop.Cancel(); return Task.CompletedTask;
        }, _ => { }, stop.Token);
        Assert.Equal(3, displayed.Count); Assert.Equal(first, displayed[0]); Assert.Equal(closed, displayed[1]);
        Assert.Equal(Origin.AddHours(1), displayed[2].OpenUtc);
        Assert.All(displayed, u => Assert.Equal(product, u.Series.Product));
        Assert.Equal(1, source.Connections);
    }

    [Fact]
    public async Task SourceRefusalStopsWithoutRetryOrFallback()
    {
        Source source = new([]) { Refuse = true }; List<string> states = [];
        await new HistoryChartLiveSession(source).RunAsync(Series(HistoryMarketProduct.Spot), Origin,
            _ => throw new InvalidOperationException("Refused source must not display data."), states.Add, TestContext.Current.CancellationToken);
        Assert.Equal(1, source.Connections); Assert.Contains(states, s => s.StartsWith("Blocked:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancellationDisposesThePendingSessionBeforeAnyLateDisplay()
    {
        Source source = new([]); List<HistoryDisplayBar> displayed = [];
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Task running = new HistoryChartLiveSession(source).RunAsync(Series(HistoryMarketProduct.Spot), Origin,
            u => { displayed.Add(u); return Task.CompletedTask; }, _ => { }, stop.Token);
        await source.Waiting.Task.WaitAsync(TestContext.Current.CancellationToken);
        await stop.CancelAsync(); await running;
        Assert.Empty(displayed); Assert.True(source.Disposed);
    }

    internal static HistoryDisplayBar Update(MarketSeriesKey series, DateTimeOffset open, DateTimeOffset exchange, bool closed = false)
    {
        HistoryRawInterval raw = new(open.ToUnixTimeMilliseconds(), series.Interval.EndExclusive(open).ToUnixTimeMilliseconds() - 1, HistoryTimestampUnit.Milliseconds);
        return new(series, raw, new(100, 120, 90, 110, 10, 1100, 77, 5, 550), closed, exchange, exchange, "synthetic-display", new('a', 64));
    }

    private sealed class Source(HistoryDisplayBar[] updates) : IHistoryDisplaySource
    {
        internal int Connections { get; private set; }
        internal bool Refuse { get; init; }
        internal bool Disposed { get; set; }
        internal TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<HistoryDisplayPage> GetDisplayClosedAsync(MarketSeriesKey series, HistoryTimeRange range, CancellationToken cancellationToken) => throw new NotSupportedException("This test exercises only streaming.");
        public Task<IHistoryDisplaySession> ConnectDisplayAsync(MarketSeriesKey series, CancellationToken cancellationToken)
        {
            Connections++;
            if (Refuse) throw new HistorySourceException(451, null, false);
            return Task.FromResult<IHistoryDisplaySession>(new Session(this, new(updates)));
        }
        private sealed class Session(Source owner, Queue<HistoryDisplayBar> queue) : IHistoryDisplaySession
        {
            public async Task<HistoryDisplayBar?> ReceiveAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (queue.TryDequeue(out HistoryDisplayBar? update)) return update;
                owner.Waiting.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); return null;
            }
            public void Dispose() => owner.Disposed = true;
        }
    }
}
