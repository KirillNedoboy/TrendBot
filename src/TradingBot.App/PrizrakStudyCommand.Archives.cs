using System.Security.Cryptography;
using System.Text;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

internal static partial class PrizrakStudyCommand
{
    private const string KlineClock = "retrospective-modeled-availability-at-exclusive-close-not-observed-latency";
    private const string FundingClock = "retrospective-official-funding-archive-settlement-clock-with-ms-jitter-normalization";
    // SHA-256 of concatenated binary ZIP hashes in Symbols, month, 1h/4h/fundingRate order.
    private const string DatasetSha256 = "18824f0685594c994a797eeb2ef4037c46408a0a745cea0260aa818cf19da77c";

    private sealed record ArchiveDigest(string RelativePath, string Sha256, string ReceiptSha256, int Rows);

    private static PrizrakMarket ReadMarket(string root, string symbol, ResearchSymbolFilters filters,
        StudyPeriod period, List<ArchiveDigest> digests, List<ArchiveDigest> daily, CancellationToken cancellationToken)
    {
        List<ScreenerBar> setup = [], higher = [];
        List<(DateOnly Month, ArchiveFundingCapture Capture)> funding = [];
        for (DateTimeOffset start = period.DataStart; start < period.DataEnd; start = start.AddMonths(1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateOnly month = DateOnly.FromDateTime(start.UtcDateTime);
            string key = month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
            List<ArchiveKline> rows = [];
            ReadKlines("1h", 1);
            ReadKlines("4h", 4);
            // At a shared exclusive close the higher timeframe is available before the setup cut.
            foreach (ArchiveKline row in rows.OrderBy(r => r.ExchangeCloseMilliseconds).ThenBy(r => r.OpenMilliseconds))
            {
                UtcTimestamp open = new(DateTimeOffset.FromUnixTimeMilliseconds(row.OpenMilliseconds));
                UtcTimestamp close = new(DateTimeOffset.FromUnixTimeMilliseconds(row.ExchangeCloseMilliseconds + 1));
                Bar bar = new($"archive:{symbol}:{row.Timeframe}:{row.OpenMilliseconds}", new(symbol), close, open, close,
                    new(row.Open), new(row.High), new(row.Low), new(row.Close), new(row.Volume));
                ScreenerBar input = new("official-binance-archive", bar, row.QuoteVolume, close, close, setup.Count + higher.Count + 1);
                (row.Timeframe == "1h" ? setup : higher).Add(input);
            }

            string name = $"{symbol}-fundingRate-{key}.zip";
            string relative = $"data/futures/um/monthly/fundingRate/{symbol}/{name}";
            string path = Path.Combine(root, "funding-archives", name);
            byte[] receiptBytes = ReadBounded(path + ".receipt.json", 16 * 1024);
            ArchiveFundingCapture receipt = CoreJsonSerializer.Deserialize<ArchiveFundingCapture>(Encoding.UTF8.GetString(receiptBytes));
            if (receipt.RelativePath != relative || receipt.AvailabilityModel != FundingClock
                || receipt.State != "Verified" || receipt.Rows is not { Count: 0 })
                throw new InvalidDataException($"Funding receipt mismatch for {name}.");
            byte[] payload = VerifiedPayload(path, receipt.Sha256, 4 * 1024 * 1024);
            var settlements = BinanceArchiveFundingRates.Parse(payload, symbol, month);
            if (symbol == "SOLUSDT" && month == new DateOnly(2022, 11, 1))
                RequireSolNovember2022Grid(settlements);
            else
                RequireFundingGrid(start, settlements);
            funding.Add((month, receipt with { Rows = settlements }));
            digests.Add(new(relative, receipt.Sha256!, Hash(receiptBytes), settlements.Count));

            void ReadKlines(string timeframe, int hours)
            {
                var candles = ReadKlineArchive(root, symbol, timeframe, month, digests, daily: false);
                if (month is { Year: 2022, Month: 2 or 4 } && symbol is "SOLUSDT" or "XRPUSDT")
                {
                    rows.AddRange(Complete2022Month(root, symbol, timeframe, month, hours, candles, daily, cancellationToken));
                    return;
                }
                // Parse already guarantees native alignment, strict order, exclusive closes and UTC month membership.
                if (candles.Count != DateTime.DaysInMonth(month.Year, month.Month) * (24 / hours))
                    throw new InvalidDataException($"Incomplete candle grid in {symbol}-{timeframe}-{key}.zip.");
                rows.AddRange(candles);
            }
        }

        return new(symbol, setup, higher, BinanceArchiveFundingRates.BuildSeries(symbol, funding), filters);
    }

    private static ImmutableValueList<ArchiveKline> ReadKlineArchive(string root, string symbol, string timeframe,
        DateOnly date, List<ArchiveDigest> digests, bool daily)
    {
        string key = date.ToString(daily ? "yyyy-MM-dd" : "yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        string file = $"{symbol}-{timeframe}-{key}.zip";
        string expected = $"data/futures/um/{(daily ? "daily" : "monthly")}/klines/{symbol}/{timeframe}/{file}";
        string zip = Path.Combine(root, daily ? "daily" : "archives", file);
        byte[] bytes = ReadBounded(zip + ".receipt.json", 16 * 1024);
        ArchiveCapture capture = CoreJsonSerializer.Deserialize<ArchiveCapture>(Encoding.UTF8.GetString(bytes));
        if (capture.RelativePath != expected || capture.AvailabilityModel != KlineClock
            || capture.State != "Verified" || capture.Rows is not { Count: 0 })
            throw new InvalidDataException($"Kline receipt mismatch for {file}.");
        byte[] payload = VerifiedPayload(zip, capture.Sha256, 16 * 1024 * 1024);
        var candles = daily ? BinanceArchiveKlines.ParseDaily(payload, symbol, timeframe, date)
            : BinanceArchiveKlines.Parse(payload, symbol, timeframe, date);
        digests.Add(new(expected, capture.Sha256!, Hash(bytes), candles.Count));
        return candles;
    }

    internal static void RequireFundingGrid(DateTimeOffset start, IReadOnlyList<ResearchFundingRateObservation> observations)
    {
        // Regular months have an uninterrupted 00/08/16 UTC schedule.
        if (observations.Count != DateTime.DaysInMonth(start.Year, start.Month) * 3
            || observations.Where((row, i) => row.FundingIntervalHours != 8
                || row.SettlementTime.Value != start.AddHours(i * 8)).Any())
            throw new InvalidDataException($"Incomplete or off-grid funding settlements for {start:yyyy-MM}.");
    }

    internal static void RequireSolNovember2022Grid(IReadOnlyList<ResearchFundingRateObservation> observations)
    {
        // The first 2h row is at 04:00, four hours after the last 4h row.
        // Require the exact archive schedule, without synthesizing a 02:00 settlement.
        int index = 0;
        CheckSegment(1, 0, 8, 27);
        CheckSegment(9, 20, 4, 2);
        CheckSegment(10, 4, 2, 99);
        CheckSegment(18, 16, 8, 37);
        if (index != observations.Count)
            throw new InvalidDataException("Unexpected additional SOLUSDT funding settlement for 2022-11.");

        void CheckSegment(int day, int hour, int interval, int count)
        {
            DateTimeOffset first = new(2022, 11, day, hour, 0, 0, TimeSpan.Zero);
            for (int i = 0; i < count; i++, index++)
            {
                if (index >= observations.Count || observations[index].Symbol != "SOLUSDT"
                    || observations[index].FundingIntervalHours != interval
                    || observations[index].SettlementTime.Value != first.AddHours(i * interval))
                    throw new InvalidDataException("Incomplete or off-grid SOLUSDT funding settlements for 2022-11.");
            }
        }
    }

    private static byte[] VerifiedPayload(string path, string? sha256, int limit)
    {
        byte[] payload = ReadBounded(path, limit);
        if (Hash(payload) != sha256)
            throw new InvalidDataException($"ZIP SHA-256 mismatch for {Path.GetFileName(path)}.");
        return payload;
    }

    private static byte[] ReadBounded(string path, int limit)
    {
        FileInfo file = new(path);
        if (!file.Exists || file.LinkTarget is not null || file.Length <= 0 || file.Length > limit)
            throw new InvalidDataException($"Missing, linked or oversized input {file.Name}.");
        return File.ReadAllBytes(path);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
