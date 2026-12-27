using System.Text.Json;
using TradingBot.Core;
using TradingBot.Exchange.Binance;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    internal const string DogePilotSymbol = "DOGEUSDT";
    internal const int DogePilotLimit = 96;

    internal sealed record DogeOneHourCheck(string Instrument, string Source, string Status,
        DateTimeOffset? LatestCloseUtc, DateTimeOffset ObservedUtc, int ConsecutiveBars, bool LiveTrigger, IReadOnlyList<ProposalHit> Candidates);

    internal static DogeOneHourCheck EvaluateDogeOneHour(IReadOnlyList<BinanceKline> rows, DateTimeOffset observedUtc)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count > DogePilotLimit || observedUtc == default || observedUtc.Offset != TimeSpan.Zero)
            throw new InvalidDataException("Invalid DOGE check inputs.");
        List<ScreenerBar> bars = [];
        long sequence = 0;
        foreach (var kline in rows.OrderBy(k => k.OpenTimeMilliseconds))
        {
            if (kline.Timeframe != "1h" || kline.OpenTimeMilliseconds % 3_600_000 != 0)
                throw new InvalidDataException("Invalid DOGE 1H candle boundary.");
            if (!kline.IsClosed) continue;
            var source = new BinanceKlineSourceMetadata(BinanceKlineSourceKind.Rest,
                "okx-usdt-swap-rest:DOGEUSDT:1h", null, new(observedUtc), new(observedUtc), sequence++);
            var ingestion = BinanceKlineIngestionBoundary.Evaluate(DogePilotSymbol, kline, source);
            if (ingestion.CoreBar is not { } bar || bar.CloseTime.Value > observedUtc
                || (bars.Count > 0 && bars[^1].Bar.OpenTime == bar.OpenTime))
                throw new InvalidDataException("Invalid, future or duplicate DOGE candle.");
            if (bars.Count > 0 && bars[^1].CloseTime != bar.OpenTime)
                bars.Clear();
            bars.Add(new("okx-usdt-swap:DOGEUSDT", bar, kline.QuoteAssetVolume,
                new(observedUtc), new(observedUtc), bars.Count + 1));
        }

        var latest = bars.LastOrDefault()?.CloseTime.Value;
        var currentClose = new DateTimeOffset(observedUtc.UtcTicks - observedUtc.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);
        string status = latest is null ? "no-closed-candle" : latest != currentClose ? "stale-candle"
            : bars.Count < 94 ? "warmup-insufficient" : "evaluated-rest-snapshot";
        // The observer never promotes a REST backfill into a live alert. These are diagnostic candidates only.
        return new("DOGE-USDT-SWAP", "OKX public REST", status,
            latest, observedUtc, bars.Count, false, status == "evaluated-rest-snapshot" ? Evaluate1H(bars).ToArray() : []);
    }

    internal static DogeOneHourCheck EvaluateDogeLiveClose(IReadOnlyList<BinanceKline> warmup,
        DateTimeOffset warmupObservedUtc, BinanceKline live, DateTimeOffset receivedUtc, DateTimeOffset expectedCloseUtc)
    {
        long expectedOpenMs = expectedCloseUtc.ToUnixTimeMilliseconds() - 3_600_000;
        if (warmup.Count > DogePilotLimit || warmupObservedUtc >= expectedCloseUtc
            || warmupObservedUtc.Offset != TimeSpan.Zero || receivedUtc.Offset != TimeSpan.Zero
            || expectedCloseUtc.Offset != TimeSpan.Zero || expectedCloseUtc.UtcTicks % TimeSpan.TicksPerHour != 0
            || receivedUtc < expectedCloseUtc || receivedUtc - expectedCloseUtc >= SourceGrace
            || !live.IsClosed || live.Timeframe != "1h" || live.OpenTimeMilliseconds != expectedOpenMs)
            throw new InvalidDataException("Live candle does not match the approved DOGE close or availability.");

        List<ScreenerBar> bars = [];
        foreach (var candle in warmup.Where(k => k.IsClosed).Append(live).OrderBy(k => k.OpenTimeMilliseconds))
        {
            bool current = ReferenceEquals(candle, live);
            DateTimeOffset available = current ? receivedUtc : warmupObservedUtc;
            if (candle.Timeframe != "1h" || candle.OpenTimeMilliseconds % 3_600_000 != 0
                || (!current && candle.OpenTimeMilliseconds >= expectedOpenMs))
                throw new InvalidDataException("Invalid DOGE warmup timestamp.");
            var metadata = new BinanceKlineSourceMetadata(
                current ? BinanceKlineSourceKind.WebSocket : BinanceKlineSourceKind.Rest,
                current ? "okx-business-DOGEUSDT-1" : "okx-usdt-swap-rest:DOGEUSDT:1h",
                null, new(available), new(available), bars.Count);
            var ingestion = BinanceKlineIngestionBoundary.Evaluate(DogePilotSymbol, candle, metadata);
            if (ingestion.CoreBar is not { } bar || bar.CloseTime.Value > available
                || (bars.Count > 0 && bars[^1].Bar.OpenTime == bar.OpenTime))
                throw new InvalidDataException("Invalid DOGE candle or duplicate open.");
            if (bars.Count > 0 && bars[^1].CloseTime != bar.OpenTime)
                bars.Clear();
            bars.Add(new("okx-usdt-swap:DOGEUSDT", bar, candle.QuoteAssetVolume,
                new(available), new(available), bars.Count + 1));
        }

        return new("DOGE-USDT-SWAP", "OKX public WebSocket + REST warmup",
            bars.Count < 94 ? "live-close-warmup-insufficient" : "evaluated-live-close", expectedCloseUtc,
            receivedUtc, bars.Count, true, bars.Count < 94 ? [] : Evaluate1H(bars).ToArray());
    }

    private static async Task<int> RunDogeLiveCloseAsync(OkxPublicRestClient client, TimeProvider timeProvider,
        TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var close = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero).AddHours(1);
        if (close - now > TimeSpan.FromSeconds(20) || close - now < TimeSpan.FromSeconds(10))
        {
            error.WriteLine("Start DOGE live-close check between 20 and 10 seconds before the UTC hour.");
            return 2;
        }

        try
        {
            var warmup = await client.GetDogePilotCandlesAsync(cancellationToken).ConfigureAwait(false);
            var observed = timeProvider.GetUtcNow();
            if (observed >= close)
            {
                error.WriteLine("DOGE warmup completed after the target hour boundary.");
                return 1;
            }
            var live = await OkxDogecoinClosedCandleStream.ReadAsync(close, cancellationToken).ConfigureAwait(false);
            if (live is null)
            {
                error.WriteLine("No matching verified DOGE WebSocket close arrived within the pilot window.");
                return 1;
            }
            var result = EvaluateDogeLiveClose(warmup, observed, live.Kline, live.ReceivedUtc, close);
            output.WriteLine(JsonSerializer.Serialize(result, Json));
            return result.Status == "evaluated-live-close" ? 0 : 1;
        }
        catch (Exception ex) when (IsInputFailure(ex) || ex is HttpRequestException or OperationCanceledException
            or System.Net.WebSockets.WebSocketException)
        {
            error.WriteLine("DOGE live-close check stopped: " + ex.GetType().Name);
            return 1;
        }
    }

    internal static async Task<int> RunDogeOneHourCheckAsync(OkxPublicRestClient client, TimeProvider timeProvider,
        TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        try
        {
            var candles = await client.GetDogePilotCandlesAsync(cancellationToken).ConfigureAwait(false);
            var result = EvaluateDogeOneHour(candles, timeProvider.GetUtcNow());
            output.WriteLine(JsonSerializer.Serialize(result, Json));
            return result.Status == "evaluated-rest-snapshot" ? 0 : 1;
        }
        catch (Exception ex) when (IsInputFailure(ex) || ex is HttpRequestException or OperationCanceledException)
        {
            error.WriteLine("DOGE check stopped: " + ex.GetType().Name);
            return 1;
        }
    }
}
