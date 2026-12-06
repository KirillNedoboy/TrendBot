using TradingBot.Core.History;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class HistoryCalendarTests
{
    [Theory]
    [InlineData(2023, 2, 28)]
    [InlineData(2024, 2, 29)]
    [InlineData(2024, 4, 30)]
    [InlineData(2024, 1, 31)]
    [InlineData(2024, 12, 31)]
    public void MonthUsesActualCalendarLengthAndYearRollover(int year, int month, int days)
    {
        BarInterval interval = new("1M");
        DateTimeOffset open = new(year, month, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset end = interval.EndExclusive(open);
        Assert.Equal(days, (end - open).TotalDays);
        Assert.Equal(month == 12 ? year + 1 : year, end.Year);
        Assert.Equal(month == 12 ? 1 : month + 1, end.Month);
        Assert.Equal(1, interval.CountBars(new(open, end)));
        Assert.Equal(open, interval.Floor(end.AddTicks(-1)));
    }

    [Theory]
    [InlineData(2024, 12, 29, 2024, 12, 23)]
    [InlineData(2024, 12, 30, 2024, 12, 30)]
    [InlineData(2025, 1, 1, 2024, 12, 30)]
    [InlineData(2024, 2, 29, 2024, 2, 26)]
    public void WeekStartsMondayUtcAcrossYearAndLeapBoundaries(int year, int month, int day, int startYear, int startMonth, int startDay)
    {
        BarInterval week = new("1w");
        DateTimeOffset start = week.Floor(new(year, month, day, 23, 59, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(startYear, startMonth, startDay, 0, 0, 0, TimeSpan.Zero), start);
        Assert.Equal(DayOfWeek.Monday, start.DayOfWeek);
        Assert.Equal(7, (week.EndExclusive(start) - start).TotalDays);
    }

    [Theory]
    [InlineData("1m", 60)]
    [InlineData("1h", 3600)]
    [InlineData("4h", 14400)]
    [InlineData("1d", 86400)]
    public void FixedIntervalsNormalizeOffsetsAndRejectOffGridStarts(string code, int seconds)
    {
        BarInterval interval = new(code);
        DateTimeOffset offset = HistoryFixtures.Origin.ToOffset(TimeSpan.FromHours(5));
        Assert.Equal(TimeSpan.Zero, interval.Floor(offset).Offset);
        Assert.Equal(HistoryFixtures.Origin, interval.Floor(offset));
        Assert.Equal(seconds, (interval.EndExclusive(offset) - offset).TotalSeconds);
        Assert.Throws<ArgumentException>(() => interval.EndExclusive(offset.AddTicks(1)));
    }

    [Fact]
    public void MonthCannotAliasMinuteOrArchiveSpelling()
    {
        BarInterval month = new("1M"), minute = new("1m");
        Assert.NotEqual(month.EndExclusive(HistoryFixtures.Origin), minute.EndExclusive(HistoryFixtures.Origin));
        Assert.Equal("1mo", month.ArchiveCode);
        Assert.Throws<ArgumentException>(() => new BarInterval("1mo"));
        Assert.Throws<ArgumentException>(() => new BarInterval("1H"));
        Assert.Throws<ArgumentException>(() => new BarInterval("30d"));
        Assert.Equal(14, month.CountBars(new(new(2023, 12, 1, 0, 0, 0, TimeSpan.Zero), new(2025, 2, 1, 0, 0, 0, TimeSpan.Zero))));
    }

    [Theory]
    [InlineData(HistoryMarketProduct.Spot, 2024, 12, 31, HistoryTimestampUnit.Milliseconds)]
    [InlineData(HistoryMarketProduct.Spot, 2025, 1, 1, HistoryTimestampUnit.Microseconds)]
    [InlineData(HistoryMarketProduct.UsdMPerpetual, 2025, 1, 1, HistoryTimestampUnit.Milliseconds)]
    public void ArchiveUnitComesFromDeclaredProductAndArtifactDate(HistoryMarketProduct product, int year, int month, int day, HistoryTimestampUnit expected)
    {
        HistoryTimestampUnit unit = HistoryRawInterval.BinanceArchiveUnit(product, new(year, month, day));
        Assert.Equal(expected, unit);
        DateTimeOffset open = new(year, month, day, 0, 0, 0, TimeSpan.Zero);
        long scale = unit == HistoryTimestampUnit.Microseconds ? 1000 : 1;
        HistoryRawInterval raw = new(open.ToUnixTimeMilliseconds() * scale, open.AddHours(1).ToUnixTimeMilliseconds() * scale - 1, unit);
        Assert.Equal(open, raw.OpenUtc);
        Assert.Equal(open.AddHours(1), raw.EndExclusiveUtc);
        Assert.Equal(unit, raw.Unit);
    }

    [Fact]
    public void RawCloseIncrementPrecedesConversionAndDoesNotLoseMicroseconds()
    {
        HistoryRawInterval raw = new(0, 1000, HistoryTimestampUnit.Microseconds);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddTicks(10010), raw.EndExclusiveUtc);
        Assert.Throws<OverflowException>(() => new HistoryRawInterval(0, long.MaxValue, HistoryTimestampUnit.Microseconds));
        Assert.Throws<OverflowException>(() => new HistoryRawInterval(long.MaxValue - 1, long.MaxValue - 1, HistoryTimestampUnit.Milliseconds));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BarInterval("1M").EndExclusive(new(9999, 12, 1, 0, 0, 0, TimeSpan.Zero)));
        MarketSeriesKey series = HistoryFixtures.Series();
        HistorySourceReceipt bad = new(HistorySourceKind.Archive, "sub-ms", new(1, 3_600_000_000 - 1, HistoryTimestampUnit.Microseconds),
            DateTimeOffset.UnixEpoch.AddDays(1), null, DateTimeOffset.UnixEpoch.AddHours(1), "synthetic");
        Assert.Throws<ArgumentException>(() => new HistoryBarRevision(new(series, DateTimeOffset.UnixEpoch), HistoryFixtures.Values(), new([bad]), null));
    }
}
