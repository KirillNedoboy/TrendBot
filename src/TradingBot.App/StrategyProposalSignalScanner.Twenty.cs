using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Exchange.Binance;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // Opt-in signal observer, not S1 qualified capture. Exact public REST provenance is retained.
    // Never use today's listing or tick to qualify historical 4H strategy decisions.
    internal sealed record TwentyRow(UniverseReadiness Readiness, State Scan);

    internal sealed class TwentyFeed(OkxPublicRestClient client, TimeProvider clock)
    {
        private sealed record Cache(IReadOnlyList<ScreenerBar> Bars, DateTimeOffset Observed, TwentyRow Row);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Cache> _last = new(StringComparer.Ordinal);

        internal async Task<List<TwentyRow>> PollAsync(CancellationToken token)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(25));
            using var slots = new SemaphoreSlim(3);
            var tasks = ResearchUniverse.Catalog.Where(id => !Symbols.Contains(id[..^"-USDT-SWAP".Length] + "USDT", StringComparer.Ordinal)).Select(async id =>
            {
                string symbol = id[..^"-USDT-SWAP".Length] + "USDT";
                try
                {
                    await slots.WaitAsync(budget.Token).ConfigureAwait(false);
                    try { return await OneAsync(id, symbol, budget.Token).ConfigureAwait(false); }
                    finally { slots.Release(); }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return Block(id, symbol, "poll-budget");
                }
            });
            return (await Task.WhenAll(tasks).ConfigureAwait(false)).ToList();
        }

        private static TwentyRow Block(string id, string symbol, string reason) =>
            new(new(id, symbol, false, 0, ["public-rest-" + reason]),
                new(symbol, null, 0, 0, "blocked-" + reason, "blocked", "blocked", []));

        private async Task<TwentyRow> OneAsync(string id, string symbol, CancellationToken token)
        {
            var now = clock.GetUtcNow();
            var expected = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);


            _last.TryGetValue(id, out var old);
            if (old is not null && old.Bars[^1].CloseTime.Value == expected && old.Row.Readiness.Enrolled)
            {
                return old.Row;

            }

            try
            {
                if (!await client.ObserverListingAsync(id, token).ConfigureAwait(false))
                    throw new InvalidDataException("listing");
                var raw = await client.GetObserverCandlesAsync(id, token).ConfigureAwait(false);
                var observed = clock.GetUtcNow();
                var bars = TwentyBars(symbol, raw, observed).ToArray();
                if (bars.Length < 94) throw new InvalidDataException("warmup");
                var close = bars[^1].CloseTime.Value;
                if (close != new DateTimeOffset(observed.UtcTicks - observed.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero))
                    throw new InvalidDataException("stale");
                bool successive = old is not null && close == old.Bars[^1].CloseTime.Value.AddHours(1)
                    && old.Observed < close && observed - close < SourceGrace;
                if (old is not null)
                {
                    var prior = old.Bars.ToDictionary(b => b.Bar.OpenTime);
                    for (int i = 0; i < bars.Length; i++)
                    {
                        if (!prior.TryGetValue(bars[i].Bar.OpenTime, out var p)) continue;
                        if (p.Bar.Open != bars[i].Bar.Open || p.Bar.High != bars[i].Bar.High
                            || p.Bar.Low != bars[i].Bar.Low || p.Bar.Close != bars[i].Bar.Close
                            || p.Bar.Volume != bars[i].Bar.Volume || p.QuoteVolume != bars[i].QuoteVolume)
                            throw new InvalidDataException("revision");
                        bars[i] = new(bars[i].SourceId, bars[i].Bar, bars[i].QuoteVolume, p.ReceiveTime, p.ClosedValueAvailableAt, bars[i].StableSequence);
                    }
                }

                // Evaluate the actual implementations even on first startup, but never emit baseline results.
                var evaluated = Evaluate1H(bars).ToArray();
                string phase = successive ? "evaluated-rest-new-close" : "evaluated-rest-baseline";
                var four = AggregateFourHour(bars);
                var readiness = DescribeFourHourReadiness(four);
                var row = new TwentyRow(new(id, symbol, true, 0, []),
                    new(symbol, close, bars.Length, four.Count, phase, phase,
                        "see-per-strategy-readiness", successive ? evaluated : [], readiness, "okx-public-rest", close, observed));
                _last[id] = new(bars, observed, row);
                return row;
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (IsInputFailure(ex) || ex is HttpRequestException or OperationCanceledException or FormatException or KeyNotFoundException))
            {
                string reason = ex is InvalidDataException && ex.Message is "listing" or "warmup" or "stale" or "revision"
                    ? ex.Message : ex.GetType().Name;
                return Block(id, symbol, reason);
            }
        }
    }

    internal static IReadOnlyList<ScreenerBar> TwentyBars(string symbol, IReadOnlyList<BinanceKline> rows, DateTimeOffset observed)
    {
        if (!ResearchUniverse.Catalog.Contains(OkxPublicRestClient.ToOkxInstId(symbol), StringComparer.Ordinal)
            || observed.Offset != TimeSpan.Zero || observed == default || rows.Count > 96)
            throw new InvalidDataException("Invalid public OKX 1H inputs.");
        List<ScreenerBar> bars = [];
        foreach (var candle in rows.Where(c => c.IsClosed).OrderBy(c => c.OpenTimeMilliseconds))
        {
            if (candle.Timeframe != "1h" || candle.OpenTimeMilliseconds % 3_600_000 != 0
                || candle.Low <= 0 || candle.Low > Math.Min(candle.Open, candle.Close)
                || candle.High < Math.Max(candle.Open, candle.Close) || candle.Volume < 0 || candle.QuoteAssetVolume < 0)
                throw new InvalidDataException("Invalid confirmed hour.");
            var source = new BinanceKlineSourceMetadata(BinanceKlineSourceKind.Rest, $"okx-usdt-swap-rest:{symbol}:1h",
                null, new(observed), new(observed), bars.Count);
            var intake = BinanceKlineIngestionBoundary.Evaluate(symbol, candle, source);
            if (intake.CoreBar is not { } bar || bar.CloseTime.Value > observed
                || bars.Count != 0 && bars[^1].CloseTime != bar.OpenTime)
                throw new InvalidDataException("Noncausal, noncontiguous or duplicate confirmed hour.");
            bars.Add(new($"okx-usdt-swap:{symbol}", bar, candle.QuoteAssetVolume, new(observed), new(observed), bars.Count + 1));
        }
        return bars;
    }
}

