using TradingBot.Infrastructure;

namespace TradingBot.App;

internal static partial class PrizrakStudyCommand
{
    private const string DailyDatasetSha256 = "8e60fc9a1abd6b507a2fbd0225c3865e0bf29c336d3f387f0d405ff62899f87a";

    private static List<ArchiveDigest> VerifyDailySet(List<ArchiveDigest> daily)
    {
        daily.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        if (daily.Count != 20 || Hash(daily.SelectMany(a => Convert.FromHexString(a.Sha256)).ToArray()) != DailyDatasetSha256)
            throw new InvalidDataException("Unexpected daily ZIP set for the 2022 archive gaps.");
        return daily;
    }

    private static ArchiveKline[] Complete2022Month(string root, string symbol, string timeframe, DateOnly month,
        int hours, IReadOnlyList<ArchiveKline> monthly, List<ArchiveDigest> daily, CancellationToken cancellationToken)
    {
        LocalPath(Path.Combine(root, "daily"));
        List<ArchiveKline> supplement = [];
        (int first, int last) = month.Month == 2 ? (26, 28) : (1, 2);
        for (int day = first; day <= last; day++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DateOnly date = new(2022, month.Month, day);
            var candles = ReadKlineArchive(root, symbol, timeframe, date, daily, daily: true);
            if (candles.Count != 24 / hours)
                throw new InvalidDataException($"Incomplete daily {symbol} {timeframe} grid for {date:yyyy-MM-dd}.");
            supplement.AddRange(candles);
        }
        return MergeDailyGrid(month, hours, monthly, supplement);
    }

    internal static ArchiveKline[] MergeDailyGrid(DateOnly month, int hours, IReadOnlyList<ArchiveKline> monthly,
        IReadOnlyList<ArchiveKline> supplement)
    {
        ArchiveKline[] merged = monthly.Concat(supplement).OrderBy(c => c.OpenMilliseconds).ToArray();
        long start = new DateTimeOffset(month.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds();
        if (merged.Length != DateTime.DaysInMonth(month.Year, month.Month) * (24 / hours)
            || merged.Where((row, i) => row.OpenMilliseconds != start + i * hours * 3_600_000L).Any())
            throw new InvalidDataException($"Gap or overlap in supplemented {hours}h candle grid for {month:yyyy-MM}.");
        return merged;
    }
}
