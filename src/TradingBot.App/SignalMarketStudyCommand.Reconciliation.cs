using System.Security.Cryptography;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public static partial class SignalMarketStudyCommand
{
    private static void ReconcileDirectionalVolume(SignalMarketStudyRequest request, BinanceArchiveTradesCapture capture, string root)
    {
        if (request.KlineArchiveDirectory is null)
        {
            Write(root, "directional-volume-reconciliation.json", new { State = "UNKNOWN-no-declared-kline-cache" });
            return;
        }
        DateOnly month = new(request.UtcDate.Year, request.UtcDate.Month, 1);
        string file = Path.Combine(request.KlineArchiveDirectory, $"{request.Symbol}-1h-{month:yyyy-MM}.zip");
        try
        {
            using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException("Reconciliation kline archive exceeds 16 MiB.");
            byte[] bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
            BinanceKlineDirectionalVolume[] klines = BinanceArchiveKlineDirectionalVolume.Parse(bytes, request.Symbol, "1h", month)
                .Where(row => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(row.OpenMilliseconds).UtcDateTime) == request.UtcDate).ToArray();
            decimal buy = 0m, sell = 0m;
            foreach (BinanceNormalizedAggregateTrade trade in capture.Trades)
                if (trade.IsBuyerMaker) sell = checked(sell + trade.Quantity); else buy = checked(buy + trade.Quantity);
            decimal klineBuy = klines.Sum(row => row.TakerBuyBaseVolume), klineSell = klines.Sum(row => row.AggressiveSellBaseVolume);
            Write(root, "directional-volume-reconciliation.json", new
            {
                State = klines.Length == 24 ? "DESCRIPTIVE_COMPLETE_DAY_COMPARISON" : "UNKNOWN-incomplete-native-kline-day",
                request.Symbol,
                request.UtcDate,
                capture.Manifest.Sha256,
                KlineArchiveSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                KlineBars = klines.Length,
                AggregateNativeBuy = buy,
                AggregateNativeSell = sell,
                KlineBaseBuy = klineBuy,
                KlineBaseSell = klineSell,
                BuyDifference = buy - klineBuy,
                SellDifference = sell - klineSell,
                Interpretation = "Numerical cross-source diagnostic, not a proven native/base unit binding or all-market completeness test. Aggregate grouping/time boundaries and provider coverage may differ.",
                AutomaticExecutionAllowed = false
            });
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        { Write(root, "directional-volume-reconciliation.json", new { State = "UNKNOWN-kline-reconciliation-unavailable", Reason = exception.GetType().Name }); }
    }
}
