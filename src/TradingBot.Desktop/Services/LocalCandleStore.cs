using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Services;

public interface ILocalCandleStore
{
    Task<IReadOnlyList<ChartCandle>> ReadCandlesAsync(
        DesktopScope scope,
        string symbol,
        string timeframe,
        FourHourBook? fourHourBook,
        CancellationToken cancellationToken);
}

/// <summary>
/// Strictly read-only local candle provider reading committed OKX/native bars from
/// <c>native-bars.sqlite</c> and <c>journal.json</c>. Never makes network calls or writes DBs.
/// </summary>
public sealed class LocalCandleStore(string repositoryRoot) : ILocalCandleStore, IDisposable
{
    private sealed record CacheEntry(
        long CheckpointSequence,
        DateTimeOffset? FourHourUpdatedUtc,
        IReadOnlyList<ChartCandle> Candles);

    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly Dictionary<(DesktopScope Scope, string Symbol, string Timeframe), CacheEntry> _cache = [];

    public async Task<IReadOnlyList<ChartCandle>> ReadCandlesAsync(
        DesktopScope scope,
        string symbol,
        string timeframe,
        FourHourBook? fourHourBook,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(symbol) || string.IsNullOrWhiteSpace(timeframe))
        {
            return [];
        }

        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                () => ReadCore(scope, symbol, timeframe, fourHourBook, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _serial.Release();
        }
    }

    private IReadOnlyList<ChartCandle> ReadCore(
        DesktopScope scope,
        string symbol,
        string timeframe,
        FourHourBook? fourHourBook,
        CancellationToken cancellationToken)
    {
        try
        {
            if (timeframe == "4h" && scope == DesktopScope.Local
                && fourHourBook?.Streams.FirstOrDefault(s => s.Symbol == symbol) is { Candles.Count: > 0 } series)
            {
                var key4h = (scope, symbol, timeframe);
                DateTimeOffset updatedUtc = fourHourBook.UpdatedUtc;
                if (_cache.TryGetValue(key4h, out CacheEntry? cached4h)
                    && cached4h.FourHourUpdatedUtc == updatedUtc
                    && cached4h.Candles.Count == series.Candles.Count)
                {
                    return cached4h.Candles;
                }

                ChartCandle[] projected = series.Candles
                    .OrderBy(static c => c.OpenUtc)
                    .Select(static c => new ChartCandle(c.OpenUtc, c.CloseUtc, c.Open, c.High, c.Low, c.Close, c.Volume))
                    .ToArray();
                _cache[key4h] = new CacheEntry(0, updatedUtc, projected);
                return projected;
            }

            string sourceTimeframe = timeframe is "4h" or "1d" ? "1h" : timeframe;
            IReadOnlyList<ChartCandle> baseCandles = ReadNativeCandles(scope, symbol, sourceTimeframe, cancellationToken);
            if (baseCandles.Count == 0)
            {
                return [];
            }

            if (timeframe == sourceTimeframe)
            {
                return baseCandles;
            }

            TimeSpan bucket = timeframe == "4h" ? TimeSpan.FromHours(4) : TimeSpan.FromDays(1);
            return Aggregate(baseCandles, bucket);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or SqliteException or InvalidDataException
            or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private IReadOnlyList<ChartCandle> ReadNativeCandles(
        DesktopScope scope,
        string symbol,
        string timeframe,
        CancellationToken cancellationToken)
    {
        string path = Path.Combine(DesktopPaths.StateDirectory(repositoryRoot, scope), "native-bars.sqlite");
        if (!File.Exists(path))
        {
            return [];
        }

        var key = (scope, symbol, timeframe);
        string streamId = $"binance-usdm-native-kline:{symbol}:{timeframe}";
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.OpenReadOnly(path, 1);
        long sequence = ledger.ReadCheckpoint(streamId).LastIntakeSequence;
        if (_cache.TryGetValue(key, out CacheEntry? cached) && cached.CheckpointSequence == sequence)
        {
            return cached.Candles;
        }

        if (sequence <= 0)
        {
            _cache[key] = new CacheEntry(sequence, null, []);
            return [];
        }

        NativeBarInputLedgerSnapshot snapshot = ledger.Read(streamId);
        CausalEventCursor cut = new(new UtcTimestamp(DateTimeOffset.MaxValue), long.MaxValue);
        NativeClosedHistory history = NativeClosedIndicatorHistory.Read(
            snapshot, streamId, symbol, timeframe, cut, cancellationToken);

        ChartCandle[] candles = history.Bars
            .GroupBy(static b => b.Bar.OpenTime.Value)
            .Select(static g => g.OrderBy(static b => b.StableSequence).Last())
            .OrderBy(static b => b.Bar.OpenTime.Value)
            .Select(static b => new ChartCandle(
                b.Bar.OpenTime.Value,
                b.Bar.CloseTime.Value,
                b.Bar.Open.Value,
                b.Bar.High.Value,
                b.Bar.Low.Value,
                b.Bar.Close.Value,
                b.Bar.Volume.Value))
            .ToArray();

        _cache[key] = new CacheEntry(sequence, null, candles);
        return candles;
    }

    internal static IReadOnlyList<ChartCandle> Aggregate(IReadOnlyList<ChartCandle> hourly, TimeSpan bucket)
    {
        if (hourly.Count == 0 || bucket <= TimeSpan.Zero)
        {
            return [];
        }

        long bucketTicks = bucket.Ticks;
        List<ChartCandle> result = [];
        foreach (IGrouping<long, ChartCandle> group in hourly
            .OrderBy(static c => c.OpenUtc)
            .GroupBy(c => c.OpenUtc.UtcDateTime.Ticks / bucketTicks))
        {
            ChartCandle? first = null;
            ChartCandle? last = null;
            decimal high = decimal.MinValue;
            decimal low = decimal.MaxValue;
            decimal volume = 0m;
            foreach (ChartCandle candle in group)
            {
                first ??= candle;
                last = candle;
                if (candle.High > high) high = candle.High;
                if (candle.Low < low) low = candle.Low;
                volume += candle.Volume;
            }

            if (first is null || last is null) continue;
            DateTimeOffset openUtc = new(group.Key * bucketTicks, TimeSpan.Zero);
            DateTimeOffset closeUtc = openUtc + bucket;
            result.Add(new ChartCandle(openUtc, closeUtc, first.Open, high, low, last.Close, volume));
        }

        return result;
    }

    public void Dispose() => _serial.Dispose();
}
