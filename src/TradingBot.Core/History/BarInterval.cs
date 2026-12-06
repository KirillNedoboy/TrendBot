using System.Text.Json.Serialization;

namespace TradingBot.Core.History;

public sealed record HistoryTimeRange
{
    public DateTimeOffset StartUtc { get; }
    public DateTimeOffset EndExclusiveUtc { get; }

    [JsonConstructor]
    public HistoryTimeRange(DateTimeOffset startUtc, DateTimeOffset endExclusiveUtc)
    {
        if (startUtc >= endExclusiveUtc) throw new ArgumentException("An increasing half-open range is required.", nameof(endExclusiveUtc));
        StartUtc = startUtc.ToUniversalTime();
        EndExclusiveUtc = endExclusiveUtc.ToUniversalTime();
    }

    public bool Contains(DateTimeOffset at) => at >= StartUtc && at < EndExclusiveUtc;
    public bool Contains(HistoryTimeRange range) => range.StartUtc >= StartUtc && range.EndExclusiveUtc <= EndExclusiveUtc;
    public bool Overlaps(HistoryTimeRange range) => range.StartUtc < EndExclusiveUtc && StartUtc < range.EndExclusiveUtc;
}

/// <summary>Independent of signal timeframes. Week and month alignment is explicitly UTC calendar based.</summary>
public sealed record BarInterval
{
    public const string CalendarVersion = "utc-calendar-v1";
    public string Code { get; }
    [JsonIgnore]
    public string ArchiveCode => Code == "1M" ? "1mo" : Code;

    [JsonConstructor]
    public BarInterval(string code)
    {
        if (code is not ("1m" or "1h" or "4h" or "1d" or "1w" or "1M"))
            throw new ArgumentException("Unsupported case-sensitive History interval.", nameof(code));
        Code = code;
    }

    public DateTimeOffset Floor(DateTimeOffset at)
    {
        DateTimeOffset utc = at.ToUniversalTime();
        if (Code == "1M") return new(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero);
        if (Code == "1w")
        {
            DateTimeOffset day = new(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero);
            return day.AddDays(-((int)day.DayOfWeek + 6) % 7);
        }
        long ticks = DurationTicks();
        return new(utc.Ticks - utc.Ticks % ticks, TimeSpan.Zero);
    }

    public DateTimeOffset EndExclusive(DateTimeOffset openUtc)
    {
        RequireBoundary(openUtc);
        DateTimeOffset utc = openUtc.ToUniversalTime();
        return Code == "1M" ? utc.AddMonths(1) : utc.AddTicks(DurationTicks());
    }

    public long CountBars(HistoryTimeRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        RequireBoundary(range.StartUtc);
        RequireBoundary(range.EndExclusiveUtc);
        return Code == "1M"
            ? (range.EndExclusiveUtc.Year - range.StartUtc.Year) * 12L + range.EndExclusiveUtc.Month - range.StartUtc.Month
            : (range.EndExclusiveUtc.Ticks - range.StartUtc.Ticks) / DurationTicks();
    }

    public void RequireBoundary(DateTimeOffset at)
    {
        if (Floor(at) != at) throw new ArgumentException("Time is not a native UTC interval boundary.", nameof(at));
    }

    private long DurationTicks() => Code switch
    {
        "1m" => TimeSpan.TicksPerMinute,
        "1h" => TimeSpan.TicksPerHour,
        "4h" => 4 * TimeSpan.TicksPerHour,
        "1d" => TimeSpan.TicksPerDay,
        "1w" => 7 * TimeSpan.TicksPerDay,
        _ => throw new InvalidOperationException("A calendar month has no fixed duration.")
    };
}

public enum HistoryTimestampUnit { Milliseconds, Microseconds }

public sealed record HistoryRawInterval
{
    public long Open { get; }
    public long InclusiveClose { get; }
    public HistoryTimestampUnit Unit { get; }
    [JsonIgnore]
    public DateTimeOffset OpenUtc => Convert(Open, Unit);
    [JsonIgnore]
    public DateTimeOffset EndExclusiveUtc => Convert(checked(InclusiveClose + 1), Unit);

    [JsonConstructor]
    public HistoryRawInterval(long open, long inclusiveClose, HistoryTimestampUnit unit)
    {
        ContractGuard.RequireDefined(unit, nameof(unit));
        if (inclusiveClose < open) throw new ArgumentException("Raw close precedes open.", nameof(inclusiveClose));
        Open = open;
        InclusiveClose = inclusiveClose;
        Unit = unit;
        // Add one in the declared source unit before conversion; never truncate microseconds to milliseconds.
        if (EndExclusiveUtc <= OpenUtc) throw new ArgumentException("An increasing raw interval is required.", nameof(inclusiveClose));
    }

    public static HistoryTimestampUnit BinanceArchiveUnit(HistoryMarketProduct product, DateOnly artifactDate)
    {
        ContractGuard.RequireDefined(product, nameof(product));
        return product == HistoryMarketProduct.Spot && artifactDate >= new DateOnly(2025, 1, 1)
            ? HistoryTimestampUnit.Microseconds : HistoryTimestampUnit.Milliseconds;
    }

    private static DateTimeOffset Convert(long value, HistoryTimestampUnit unit)
    {
        long scale = unit == HistoryTimestampUnit.Microseconds ? 10 : TimeSpan.TicksPerMillisecond;
        return new(checked(DateTimeOffset.UnixEpoch.Ticks + checked(value * scale)), TimeSpan.Zero);
    }
}
