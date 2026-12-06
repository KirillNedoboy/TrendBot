using System.Globalization;
using System.Text.Json.Serialization;
using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

public enum HistoryArchivePeriod { Monthly, Daily }
public enum HistoryArchiveState { Verified, Missing404 }

public sealed record HistoryArchiveKey
{
    public MarketSeriesKey Series { get; }
    public HistoryArchivePeriod Period { get; }
    public DateOnly Date { get; }
    [JsonIgnore] public HistoryTimeRange Range { get; }
    [JsonIgnore] public string RelativePath { get; }
    [JsonIgnore] public string ArchiveName { get; }
    [JsonIgnore] public string CsvName => ArchiveName[..^4] + ".csv";
    [JsonIgnore] public string Identity { get; }

    [JsonConstructor]
    public HistoryArchiveKey(MarketSeriesKey series, HistoryArchivePeriod period, DateOnly date)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (series.Venue != "BINANCE" || series.Instrument != "BTCUSDT" || series.SeriesKind != HistorySeriesKind.Native
            || series.Interval.Code is not ("1h" or "1d") || !Enum.IsDefined(period) || period == HistoryArchivePeriod.Monthly && date.Day != 1)
            throw new ArgumentException("MI-03 supports explicit BTC Spot/USD-M native 1h/1d day/month archives only.");
        Series = series; Period = period; Date = date;
        DateTimeOffset start = new(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        Range = new(start, period == HistoryArchivePeriod.Monthly ? start.AddMonths(1) : start.AddDays(1));
        string frequency = period == HistoryArchivePeriod.Monthly ? "monthly" : "daily";
        string market = series.Product == HistoryMarketProduct.Spot ? "spot" : "futures/um";
        string dateText = date.ToString(period == HistoryArchivePeriod.Monthly ? "yyyy-MM" : "yyyy-MM-dd", CultureInfo.InvariantCulture);
        ArchiveName = $"BTCUSDT-{series.Interval.Code}-{dateText}.zip";
        RelativePath = $"data/{market}/{frequency}/klines/BTCUSDT/{series.Interval.Code}/{ArchiveName}";
        Identity = HistoryCodec.Hash(RelativePath);
    }
}

/// <summary>Caller records explicit source eligibility/terms assent and a development-only access policy.</summary>
public sealed record HistoryArchiveAuthorization
{
    public string ApprovalId { get; }
    public DateTimeOffset ApprovedAt { get; }
    public string TermsVersion { get; }
    public HistoryAccessPolicy AccessPolicy { get; }

    public HistoryArchiveAuthorization(string approvalId, DateTimeOffset approvedAt, string termsVersion,
        bool termsAndEligibilityConfirmed, bool personalNonProductionResearch, HistoryAccessPolicy accessPolicy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(termsVersion);
        ArgumentNullException.ThrowIfNull(accessPolicy);
        if (!termsAndEligibilityConfirmed || !personalNonProductionResearch)
            throw new InvalidOperationException("Explicit eligible personal non-production research assent is required before archive access.");
        ApprovalId = approvalId; ApprovedAt = approvedAt.ToUniversalTime(); TermsVersion = termsVersion; AccessPolicy = accessPolicy;
    }
}

public sealed record HistoryArchiveOptions
{
    public long MaximumZipBytes { get; init; } = 2 * 1024 * 1024;
    public long MaximumCsvBytes { get; init; } = 8 * 1024 * 1024;
    public int MaximumLineBytes { get; init; } = 2048;
    public int MaximumRows { get; init; } = 744;
    public int BatchRows { get; init; } = 128;
    public int MaximumArtifacts { get; init; } = 128;
    public int MaximumRequests { get; init; } = 256;
    public long MaximumNetworkBytes { get; init; } = 32 * 1024 * 1024;
    public long MaximumCacheBytes { get; init; } = 32 * 1024 * 1024;
    public int MaximumCacheFiles { get; init; } = 1024;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan RunTimeout { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan MinimumRequestInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MissingTtl { get; init; } = TimeSpan.FromHours(6);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumZipBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumCsvBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumLineBytes, 128);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(BatchRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumArtifacts);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRequests);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumNetworkBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumCacheBytes, MaximumZipBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumCacheFiles);
        if (RequestTimeout <= TimeSpan.Zero || RunTimeout <= TimeSpan.Zero || MissingTtl <= TimeSpan.Zero || MinimumRequestInterval < TimeSpan.Zero)
            throw new ArgumentException("Positive deadlines/negative-cache TTL and nonnegative pacing are required.");
    }
}

public sealed record HistoryArchiveReceipt(string Version, HistoryArchiveKey Key, HistoryArchiveState State, DateTimeOffset CheckedAt,
    DateTimeOffset? RetryAt, string? Sha256, string? Checksum, string? ContentId, DateTimeOffset? RetrievedAt,
    long CompressedBytes, long CsvBytes, int RowCount, string ApprovalId, string TermsVersion, string AccessPolicyId,
    string ResponseStage)
{
    [JsonIgnore] public string Identity => HistoryCodec.Hash(CoreJsonSerializer.Serialize(this));
}

public sealed record HistoryArchiveProgress(string Version, string ContentId, int NextRow, int TotalRows);
public sealed record HistoryArchiveImportResult(HistoryArchiveReceipt Receipt, int NewlyCommittedRows,
    HistoryCoverageReceipt Coverage);
public sealed record HistoryArchiveMetrics(int Requests, long NetworkBytes, int Artifacts);

public static class HistoryArchivePlan
{
    /// <summary>No implicit earliest date or listing inference. Whole fetched artifacts must be authorized.</summary>
    public static ImmutableValueList<HistoryArchiveKey> Create(MarketSeriesKey series, HistoryTimeRange range,
        HistoryAccessPolicy policy, int maximumArtifacts)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumArtifacts);
        policy.RequireAllowed(series, range);
        if (range.StartUtc.TimeOfDay != TimeSpan.Zero || range.EndExclusiveUtc.TimeOfDay != TimeSpan.Zero)
            throw new ArgumentException("Archive planning requires whole UTC days.", nameof(range));
        List<HistoryArchiveKey> months = [], days = [];
        DateOnly date = DateOnly.FromDateTime(range.StartUtc.UtcDateTime);
        DateOnly end = DateOnly.FromDateTime(range.EndExclusiveUtc.UtcDateTime);
        while (date < end)
        {
            bool wholeMonth = date.Day == 1 && date.AddMonths(1) <= end;
            HistoryArchiveKey key = new(series, wholeMonth ? HistoryArchivePeriod.Monthly : HistoryArchivePeriod.Daily, date);
            policy.RequireAllowed(series, key.Range);
            if (months.Count + days.Count == maximumArtifacts) throw new InvalidOperationException("Archive plan exceeds its artifact budget; narrow the range.");
            (wholeMonth ? months : days).Add(key);
            date = wholeMonth ? date.AddMonths(1) : date.AddDays(1);
        }
        return new(months.Concat(days));
    }
}
