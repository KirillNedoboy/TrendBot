using TradingBot.App;
using Xunit;
using Storage = TradingBot.App.SignalOkxS1Storage;

namespace TradingBot.IntegrationTests;

// The guard intentionally excludes any simultaneous S1 writer on this physical drive within this process.
[CollectionDefinition(nameof(SignalOkxS1VolumeExclusive), DisableParallelization = true)]
public sealed class SignalOkxS1VolumeExclusive;

[Collection(nameof(SignalOkxS1VolumeExclusive))]
public sealed class SignalOkxS1StorageTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tb-p03-s1-storage-");

    [Theory]
    [InlineData(19, false)]
    [InlineData(20, true)]
    [InlineData(21, true)]
    public void InitialAdmissionRequiresWholeSessionPlusReserveAndExternalAllowance(long available, bool allowed)
    {
        string target = Path.Combine(_root.FullName, "attempt");
        if (allowed)
        {
            using var lease = Storage.Acquire(target, 10, 10, 7, 3, _ => available);
            Assert.Equal(target, lease.DirectoryPath);
        }
        else
        {
            Assert.Equal("storage-free-space-insufficient",
                Assert.Throws<Storage.StorageException>(() =>
                    Storage.Acquire(target, 10, 10, 7, 3, _ => available)).Reason);
        }

        Assert.False(Directory.Exists(target));
    }

    [Theory]
    [InlineData(0, 10, 0, 0)]
    [InlineData(-1, 10, 0, 0)]
    [InlineData(11, 10, 0, 0)]
    [InlineData(10, 10, -1, 0)]
    [InlineData(10, 10, 0, -1)]
    [InlineData(1, 1, long.MaxValue, 0)]
    [InlineData(1, 1, long.MaxValue - 1, 2)]
    public void BadLimitOrOverflowIsDeniedBeforeProbingFreeSpace(long session, long aggregate, long reserve, long growth)
    {
        int calls = 0;
        Assert.Equal("storage-invalid-limit", Assert.Throws<Storage.StorageException>(() =>
            Storage.Acquire(_root.FullName, session, aggregate, reserve, growth, _ => { calls++; return long.MaxValue; })).Reason);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void FreshSpaceIsCheckedForIncrementRatherThanAlreadyWrittenBytes()
    {
        long free = 20;
        int calls = 0;
        using var lease = Storage.Acquire(_root.FullName, 10, 10, 7, 3, _ => { calls++; return free; });
        File.WriteAllBytes(Path.Combine(_root.FullName, "payload.part"), new byte[5]);
        free = 15;
        lease.RequireSpace(5);
        Assert.Equal(2, calls);

        Assert.Equal("storage-invalid-write-size",
            Assert.Throws<Storage.StorageException>(() => lease.RequireSpace(-1)).Reason);
        Assert.Equal("storage-invalid-write-size",
            Assert.Throws<Storage.StorageException>(() => lease.RequireSpace(11)).Reason);
        free--;
        Assert.Equal("storage-free-space-insufficient",
            Assert.Throws<Storage.StorageException>(() => lease.RequireSpace(5)).Reason);
        free = -1;
        Assert.Equal("storage-free-space-unknown",
            Assert.Throws<Storage.StorageException>(() => lease.RequireSpace(0)).Reason);
    }

    [Fact]
    public void AggregateIncludesExistingAndPendingLogicalBytesAndRefusesGrowthAtBoundary()
    {
        string existing = _root.CreateSubdirectory("previous").FullName;
        string staged = Path.Combine(existing, "capture-summary.json.pending");
        File.WriteAllBytes(staged, new byte[8]);
        string target = Path.Combine(_root.FullName, "next");
        Assert.Equal("storage-aggregate-quota",
            Assert.Throws<Storage.StorageException>(() =>
                Storage.Acquire(target, 12, 19, 0, 0, _ => 100, _root.FullName)).Reason);

        using var lease = Storage.Acquire(target, 12, 20, 0, 0, _ => 100, _root.FullName);
        File.WriteAllBytes(Path.Combine(existing, "extra.part"), new byte[1]);
        Assert.Equal("storage-aggregate-quota",
            Assert.Throws<Storage.StorageException>(() => lease.RequireSpace(12)).Reason);
        lease.RequireSpace(11);
        Assert.Equal(8, new FileInfo(staged).Length);
    }

    [Fact]
    public void SecondPathCannotClaimSameVolumeUntilFirstLeaseIsReleased()
    {
        string first = Path.Combine(_root.FullName, "first");
        string second = Path.Combine(_root.FullName, "second");
        using var lease = Storage.Acquire(first, 10, 20, 0, 0, _ => 100, _root.FullName);
        Assert.Equal("storage-active-volume", Assert.Throws<Storage.StorageException>(() =>
            Storage.Acquire(first, 10, 20, 0, 0, _ => 100, _root.FullName)).Reason);
        Assert.Equal("storage-active-volume", Assert.Throws<Storage.StorageException>(() =>
            Storage.Acquire(second, 10, 20, 0, 0, _ => 100, _root.FullName)).Reason);
        lease.Dispose();
        using var successor = Storage.Acquire(second, 10, 20, 0, 0, _ => 100, _root.FullName);
        lease.Dispose(); // No ABA bug: disposing the old handle must not release successor's lease.
        Assert.Equal("storage-active-volume", Assert.Throws<Storage.StorageException>(() =>
            Storage.Acquire(first, 10, 20, 0, 0, _ => 100, _root.FullName)).Reason);
        Assert.Empty(_root.GetFileSystemInfos());
    }

    [Fact]
    public void RejectsTraversalMissingDesignatedRootAndFileDestinations()
    {
        var entry = new FileInfo(Path.Combine(_root.FullName, "not-directory"));
        File.WriteAllBytes(entry.FullName, [0x42]);
        string absent = Path.Combine(_root.FullName, "absent");
        Assert.Equal("storage-not-directory", Assert.Throws<Storage.StorageException>(() =>
            Storage.ValidateDestination(entry.FullName)).Reason);
        Assert.Equal("storage-invalid-path", Assert.Throws<Storage.StorageException>(() =>
            Storage.ValidateDestination(Path.Combine(_root.FullName, "..", "escape"))).Reason);
        Assert.Equal("storage-root-missing", Assert.Throws<Storage.StorageException>(() =>
            Storage.ValidateDestination(Path.Combine(absent, "session"), absent)).Reason);
        Assert.Equal("storage-root-missing", Assert.Throws<Storage.StorageException>(() =>
            Storage.ValidateDestination(Path.Combine(absent, "session"))).Reason);
        Assert.Equal("storage-outside-root", Assert.Throws<Storage.StorageException>(() =>
            Storage.ValidateDestination(Path.Combine(absent, "session"), _root.FullName)).Reason);
        Assert.Equal("storage-volume-root", Assert.Throws<Storage.StorageException>(() =>
            Storage.ValidateDestination(Path.GetPathRoot(absent)!)).Reason);
        Assert.Equal("storage-invalid-path", Assert.Throws<Storage.StorageException>(() =>
            Storage.ValidateDestination("relative")).Reason);
        Assert.Equal(new byte[] { 0x42 }, File.ReadAllBytes(entry.FullName));
    }

    [Fact]
    public void BoundsDirectoryInventoryWithoutCreatingOrDeletingAnything()
    {
        for (int i = 0; i < 513; i++)
        {
            File.WriteAllBytes(Path.Combine(_root.FullName, $"fixture-{i}"), []);
        }
        Assert.Equal("storage-inventory-limit", Assert.Throws<Storage.StorageException>(() =>
            Storage.Acquire(Path.Combine(_root.FullName, "next"), 1, 1, 0, 0, _ => 100, _root.FullName)).Reason);
        Assert.Equal(513, _root.GetFiles().Length);
    }

    public void Dispose() => _root.Delete(recursive: true);
}

