using System.Net.WebSockets;
using TradingBot.Core.History;
using TradingBot.Exchange.Binance.History;

namespace TradingBot.Desktop.Services;

/// <summary>Continuous read-only display session. Reconnect recovery never writes canonical History or signal stores.</summary>
public sealed class HistoryChartLiveSession(IHistoryDisplaySource source, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    public async Task RunAsync(MarketSeriesKey series, DateTimeOffset pinnedThrough,
        Func<HistoryDisplayBar, Task> display, Action<string> status, CancellationToken token,
        Func<HistoryDisplayPage, HistoryTimeRange, Task>? recovered = null)
    {
        ArgumentNullException.ThrowIfNull(series); ArgumentNullException.ThrowIfNull(display); ArgumentNullException.ThrowIfNull(status);
        BinanceHistoryPublicSource.RequireDisplaySeries(series);
        HistoryDisplayBar? previous = null;
        DateTimeOffset closedThrough = pinnedThrough;
        int failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                TimeSpan? retryAfter = null;
                try
                {
                    status(failures == 0 ? "Connecting" : "Reconnecting");
                    using IHistoryDisplaySession session = await source.ConnectDisplayAsync(series, token).ConfigureAwait(false);
                    if (recovered is not null)
                    {
                        DateTimeOffset end = series.Interval.Floor(time.GetUtcNow());
                        while (closedThrough < end)
                        {
                            DateTimeOffset pageEnd = closedThrough;
                            for (int i = 0; i < 256 && pageEnd < end; i++) pageEnd = series.Interval.EndExclusive(pageEnd);
                            HistoryDisplayPage page = await source.GetDisplayClosedAsync(series, new(closedThrough, pageEnd), token).ConfigureAwait(false);
                            if (page.Bars.Any(b => b.Series != series || b.OpenUtc < closedThrough || b.EndExclusiveUtc > pageEnd))
                                throw new InvalidDataException("Recovery escaped its market or requested closed range.");
                            await recovered(page, new(closedThrough, pageEnd)).ConfigureAwait(false);
                            if (page.Bars.Count == 0 || page.Issues.Count != 0) status("History gap: incomplete public recovery");
                            closedThrough = pageEnd;
                        }
                    }
                    while (true)
                    {
                        HistoryDisplayBar? update = await session.ReceiveAsync(token).ConfigureAwait(false);
                        if (update is null) break;
                        if (update.Series != series || update.ExchangeAt is null) throw new InvalidDataException("Invalid live display identity or exchange clock.");
                        if (update.OpenUtc < closedThrough || previous is not null
                            && (update.OpenUtc < previous.OpenUtc || update.ExchangeAt.Value <= previous.ExchangeAt!.Value
                                || update.OpenUtc == previous.OpenUtc && previous.IsClosed && !update.IsClosed)) continue;
                        previous = update;
                        if (update.IsClosed) closedThrough = update.EndExclusiveUtc;
                        failures = 0; status("Connected");
                        await display(update).ConfigureAwait(false);
                    }
                }
                catch (InvalidDataException) { status("Blocked: invalid display data"); return; }
                catch (HistorySourceException error) when (!error.Transient)
                { status("Blocked: " + error.Message); return; }
                catch (HistorySourceException error)
                { retryAfter = error.RetryAt is { } retry ? retry - time.GetUtcNow() : null; status("Reconnecting: public source cooldown"); }
                catch (Exception error) when (error is IOException or WebSocketException or TimeoutException
                    || error is OperationCanceledException && !token.IsCancellationRequested)
                { status("Reconnecting: " + error.GetType().Name); }
                TimeSpan delay = TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures++, 5)));
                if (retryAfter is { } required && required > delay) delay = required;
                await Task.Delay(delay, time, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { status("Stopped"); }
    }
}
