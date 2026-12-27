using TradingBot.App;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalFourHourReadinessTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(24, 3, false, false)]
    [InlineData(78, 12, false, false)]
    [InlineData(79, 13, true, false)]
    [InlineData(180, 29, true, false)]
    [InlineData(181, 30, true, true)]
    public void StrategyReadinessUsesCompletedUtcDaysBeforeSetupOpen(int count, int days,
        bool prizrakHasWarmup, bool retestHasWarmup)
    {
        const string warmup = "warmup-insufficient-okx-history";
        const string metadata = "blocked-instrument-metadata";
        var ready = StrategyProposalSignalScanner.DescribeFourHourReadiness(Series(count));

        Assert.Equal(days, ready.PrizrakEligibleUtcDays);
        Assert.Equal(days, ready.RetestEligibleUtcDays);
        Assert.Equal(prizrakHasWarmup ? metadata : warmup, ready.Prizrak);
        Assert.Equal(retestHasWarmup ? metadata : warmup, ready.Retest);
    }

    [Fact]
    public void MissingEarlyDayIsNotInvented()
    {
        var bars = Series(181);
        var readiness = StrategyProposalSignalScanner.DescribeFourHourReadiness(bars.Skip(1).ToArray());
        Assert.Equal(29, readiness.RetestEligibleUtcDays);
        Assert.Equal("warmup-insufficient-okx-history", readiness.Retest);
    }

    [Fact]
    public void AGapForeignSourceOrBulkBackdatingCannotAdmitWarmup()
    {
        var bars = Series(181);
        var gap = StrategyProposalSignalScanner.DescribeFourHourReadiness(bars.Where((_, i) => i != 45).ToArray());
        Assert.Equal("blocked-unproven-4h-history", gap.Prizrak);

        var foreign = StrategyProposalSignalScanner.DescribeFourHourReadiness(Series(181, foreignAt: 45));
        Assert.Equal("blocked-unproven-4h-history", foreign.Retest);

        var bulk = StrategyProposalSignalScanner.DescribeFourHourReadiness(Series(181, lateAt: 45));
        Assert.Equal("blocked-late-4h-history", bulk.Prizrak);
        Assert.Equal("blocked-late-4h-history", bulk.Retest);
    }

    private static ScreenerBar[] Series(int count, int? foreignAt = null, int? lateAt = null)
    {
        InstrumentId instrument = new("BTCUSDT");
        return Enumerable.Range(0, count).Select(i =>
        {
            UtcTimestamp open = new(Start.AddHours(4 * i));
            UtcTimestamp close = new(open.Value.AddHours(4));
            UtcTimestamp available = new(close.Value.AddSeconds(i == lateAt ? 14_400 : 1));
            Bar bar = new($"test:{i}", instrument, close, open, close,
                new(100m), new(101m), new(99m), new(100m), new(12m));
            return new ScreenerBar(i == foreignAt ? "binance:BTCUSDT" : "okx-usdt-swap:BTCUSDT",
                bar, 1200m, available, available, i + 1);
        }).ToArray();
    }
}
