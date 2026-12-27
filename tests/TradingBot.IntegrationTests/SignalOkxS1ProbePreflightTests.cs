using TradingBot.App;
using Xunit;
using Probe = TradingBot.App.SignalOkxS1ProbePreflight;

namespace TradingBot.IntegrationTests;

public sealed class SignalOkxS1ProbePreflightTests
{
    [Fact]
    public void CheckedWorstCaseTreatsGrowthAsMarginRatherThanDoubleCountingIt()
    {
        Assert.Equal(5_503_975_424L, Probe.RequiredFreeSpace(0));
        Assert.Equal(5_503_975_424L, Probe.RequiredFreeSpace(128L << 20));
        Assert.Equal(5_503_975_425L, Probe.RequiredFreeSpace((128L << 20) + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Probe.RequiredFreeSpace(-1));
        Assert.Throws<OverflowException>(() => Probe.RequiredFreeSpace(long.MaxValue));
    }

    [Fact]
    public void DiskThresholdIsInclusiveButInsufficientFutureAndStaleReadingsFailClosed()
    {
        var now = new DateTimeOffset(2026, 12, 18, 4, 0, 0, TimeSpan.Zero);
        long required = Probe.RequiredFreeSpace(0);
        string destination = Path.GetFullPath("isolated-session");
        var evidence = new Probe.StorageEvidence(destination, required, required, now);
        var age = TimeSpan.FromSeconds(1);
        Assert.True(Probe.IsStorageSampleSufficient(evidence, destination, 0, now, age));
        Assert.False(Probe.IsStorageSampleSufficient(evidence with { FreeBytes = required - 1 }, destination, 0, now, age));
        Assert.False(Probe.IsStorageSampleSufficient(evidence with { RequiredFreeBytes = 1 }, destination, 0, now, age));
        Assert.False(Probe.IsStorageSampleSufficient(evidence, destination, 0, now.AddSeconds(2), age));
        Assert.False(Probe.IsStorageSampleSufficient(evidence, destination, 0, now.AddTicks(-1), age));
        Assert.False(Probe.IsStorageSampleSufficient(evidence, destination, 0, now, TimeSpan.Zero));
        Assert.False(Probe.IsStorageSampleSufficient(evidence, Path.GetFullPath("other-session"), 0, now, age));
        Assert.False(Probe.IsStorageSampleSufficient(evidence, destination, (128L << 20) + 1, now, age));
        Assert.False(Probe.IsStorageSampleSufficient(evidence, destination, long.MaxValue, now, age));
        Assert.False(Probe.IsStorageSampleSufficient(evidence, destination, 0, now.ToOffset(TimeSpan.FromHours(1)), age));
    }
}
