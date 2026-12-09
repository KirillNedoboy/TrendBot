using TradingBot.Core.History;
using TradingBot.Desktop.Services;
using TradingBot.Exchange.Binance.History;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class HistoryChartLiveSessionTests
{
    private static readonly DateTimeOffset Origin = new(2024, 3, 15, 12, 0, 0, TimeSpan.Zero);
    private static MarketSeriesKey Series => new("BINANCE", HistoryMarketProduct.Spot, "BTCUSDT", new("1h"), HistorySeriesKind.Native, BarInterval.CalendarVersion);

    [Fact]
    public async Task MoreThanOneThousandUpdatesAndThreeDisconnectsDoNotEndTheSession()
    {
        var source = new Source { EmptyConnections = 4 };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        int updates = 0;
        await new HistoryChartLiveSession(source, new FastClock()).RunAsync(Series, Origin, update =>
        {
            Assert.Equal(Series, update.Series);
            if (++updates == 2001) stop.Cancel();
            return Task.CompletedTask;
        }, _ => { }, stop.Token);
        Assert.Equal(2001, updates); Assert.Equal(5, source.Connections); Assert.Equal(5, source.Disposed);
    }

    [Fact]
    public async Task ReconnectDoesNotAdvancePastMissingRecoveryBarsAndRetriesTheSamePrefix()
    {
        FastClock clock = new();
        Source source = new() { Recovery = true, Clock = clock, EmptyConnections = 1, MissingFirstPrefix = true };
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        List<DateTimeOffset> requestedStarts = [];
        List<DateTimeOffset> recoveredThrough = [];
        List<string> states = [];
        await new HistoryChartLiveSession(source, clock).RunAsync(Series, Origin, update =>
        {
            if (source.Connections == 2) stop.Cancel();
            return Task.CompletedTask;
        }, states.Add, stop.Token, (page, range, through) =>
        {
            requestedStarts.Add(range.StartUtc);
            recoveredThrough.Add(through);
            return Task.CompletedTask;
        });
        Assert.Equal(2, source.Requests.Count);
        Assert.Equal(new[] { Origin, Origin }, requestedStarts);
        Assert.Equal(new[] { Origin, Origin.AddHours(2) }, recoveredThrough);
        Assert.Contains(states, state => state.StartsWith("History gap:", StringComparison.Ordinal));
        Assert.Equal(2, source.Disposed);
    }

    [Fact]
    public async Task ReconnectRecoversTheMissingClosedPrefixBeforeDisplayingTheNewFormingCandle()
    {
        var clock = new FastClock();
        var source = new Source { Recovery = true, Clock = clock };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        List<DateTimeOffset> recovered = []; List<DateTimeOffset> live = [];
        await new HistoryChartLiveSession(source, clock).RunAsync(Series, Origin, update =>
        {
            live.Add(update.OpenUtc);
            if (source.Connections == 2) stop.Cancel();
            return Task.CompletedTask;
        }, _ => { }, stop.Token, (page, _, _) =>
        {
            recovered.AddRange(page.Bars.Select(b => b.OpenUtc));
            return Task.CompletedTask;
        });
        Assert.Equal(new[] { Origin, Origin.AddHours(1), Origin.AddHours(2) }, recovered);
        Assert.Equal(new[] { Origin.AddHours(2), Origin.AddHours(3) }, live);
        Assert.Equal(2, source.Requests.Count);
        Assert.Equal(Origin.AddHours(2), source.Requests[0].EndExclusiveUtc);
        Assert.Equal(source.Requests[0].EndExclusiveUtc, source.Requests[1].StartUtc);
        Assert.Equal(2, source.Disposed);
    }

    private sealed class FastClock : TimeProvider
    {
        private DateTimeOffset now = Origin.AddHours(2);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance() => now = now.AddHours(1);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            TimeProvider.System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
    }

    private sealed class Source : IHistoryDisplaySource
    {
        public int EmptyConnections { get; init; }
        public bool Recovery { get; init; }
        public bool MissingFirstPrefix { get; init; }
        public FastClock? Clock { get; init; }
        public int Connections { get; private set; }
        public int Disposed { get; set; }
        public List<HistoryTimeRange> Requests { get; } = [];
        public Task<IHistoryDisplaySession> ConnectDisplayAsync(MarketSeriesKey series, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult<IHistoryDisplaySession>(new Session(this, ++Connections));
        }
        public Task<HistoryDisplayPage> GetDisplayClosedAsync(MarketSeriesKey series, HistoryTimeRange range, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Requests.Add(range);
            List<HistoryDisplayBar> bars = [];
            for (DateTimeOffset open = range.StartUtc; open < range.EndExclusiveUtc; open = series.Interval.EndExclusive(open))
                if (!MissingFirstPrefix || Requests.Count != 1 || open != range.StartUtc)
                    bars.Add(HistoryChartLiveSourceTests.Update(series, open, range.EndExclusiveUtc, true));
            return Task.FromResult(new HistoryDisplayPage(bars, "synthetic-recovery", Clock!.GetUtcNow(), []));
        }
        private sealed class Session(Source owner, int connection) : IHistoryDisplaySession
        {
            private int count;
            public Task<HistoryDisplayBar?> ReceiveAsync(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (connection <= owner.EmptyConnections) return Task.FromResult<HistoryDisplayBar?>(null);
                if (owner.Recovery)
                {
                    if (count++ == 0)
                    {
                        DateTimeOffset open = owner.Clock!.GetUtcNow();
                        return Task.FromResult<HistoryDisplayBar?>(HistoryChartLiveSourceTests.Update(Series, open, open.AddMinutes(1)));
                    }
                    owner.Clock!.Advance(); return Task.FromResult<HistoryDisplayBar?>(null);
                }
                return Task.FromResult<HistoryDisplayBar?>(HistoryChartLiveSourceTests.Update(Series, Origin, Origin.AddMilliseconds(++count)));
            }
            public void Dispose() => owner.Disposed++;
        }
    }
}
