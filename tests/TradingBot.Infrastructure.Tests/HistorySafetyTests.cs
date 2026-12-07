using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryStoreFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistorySafetyTests
{
    [Fact]
    public void RepositoryAndNonemptyUnownedRootsAreRefusedBeforeMutation()
    {
        using HistoryStoreFixture fixture = new();
        Assert.Throws<ArgumentException>(() => new HistoryStorageOptions(Path.Combine(fixture.Repository, "history"), fixture.Repository,
            1024 * 1024, 0, 4, 4, 4, 4, 4096, 65536));
        Assert.Throws<ArgumentException>(() => new HistoryStorageOptions(fixture.Workspace, fixture.Repository,
            1024 * 1024, 0, 4, 4, 4, 4, 4096, 65536));
        Directory.CreateDirectory(fixture.Options.DataRoot);
        string existing = Path.Combine(fixture.Options.DataRoot, "signal.sqlite"); File.WriteAllText(existing, "protected synthetic journal");
        byte[] before = File.ReadAllBytes(existing);
        Assert.Throws<IOException>(() => SqliteHistoryStore.OpenWriter(fixture.Options, Policy));
        Assert.Equal(before, File.ReadAllBytes(existing));
        Assert.Single(Directory.EnumerateFileSystemEntries(fixture.Options.DataRoot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryAliasesAndAliasedAncestorsAreRefused(bool ancestor)
    {
        using HistoryStoreFixture fixture = new();
        string alias = Path.Combine(fixture.Workspace, "alias");
        CreateDirectoryAlias(alias, fixture.Repository);
        try
        {
            HistoryStorageOptions options = new(ancestor ? Path.Combine(alias, "history") : alias, fixture.Repository,
                1024 * 1024, 0, 4, 4, 4, 4, 4096, 65536);
            Assert.Throws<IOException>(() => SqliteHistoryStore.OpenWriter(options, Policy));
            Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.Repository));
        }
        finally { Directory.Delete(alias); }
    }

    [Theory]
    [InlineData("market-history.sqlite")]
    [InlineData("market-history.sqlite-wal")]
    [InlineData("market-history.sqlite-shm")]
    [InlineData("writer.lock")]
    [InlineData("history-root.txt")]
    public void HardLinkedManagedFilesNeverOpenProtectedTargets(string name)
    {
        using HistoryStoreFixture fixture = new();
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy)) writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken);
        string protectedFile = Path.Combine(fixture.Repository, "protected.sqlite");
        File.WriteAllText(protectedFile, "immutable synthetic protected input");
        byte[] before = SHA256.HashData(File.ReadAllBytes(protectedFile));
        string target = Path.Combine(fixture.Options.DataRoot, name);
        File.Delete(target); CreateHardLink(target, protectedFile);
        Assert.Throws<IOException>(() => SqliteHistoryStore.OpenWriter(fixture.Options, Policy));
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(protectedFile)));
    }

    [Fact]
    public void ArtifactHardLinksAndDirectoryAliasesAreRefusedWithoutOverwriting()
    {
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("seed"), cancellationToken: TestContext.Current.CancellationToken);
        string id = writer.Freeze(Series, Window, Cut, TradingBot.Core.History.HistoryAvailabilityMode.Modeled, cancellationToken: TestContext.Current.CancellationToken).DatasetId;
        string path = writer.ExportSnapshot(id, Series, Window, cancellationToken: TestContext.Current.CancellationToken);
        string protectedFile = Path.Combine(fixture.Repository, "protected.json"); File.WriteAllText(protectedFile, "protected");
        File.Delete(path); CreateHardLink(path, protectedFile);
        Assert.Throws<IOException>(() => writer.ExportSnapshot(id, Series, Window, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Throws<IOException>(() => writer.ReadExport(id, Series, Window));
        Assert.Equal("protected", File.ReadAllText(protectedFile));
        File.Delete(path); Directory.Delete(Path.GetDirectoryName(path)!);
        CreateDirectoryAlias(Path.GetDirectoryName(path)!, fixture.Repository);
        try { Assert.Throws<IOException>(() => writer.ExportSnapshot(id, Series, Window, cancellationToken: TestContext.Current.CancellationToken)); }
        finally { Directory.Delete(Path.GetDirectoryName(path)!); }
    }

    [Fact]
    public void LogicalDatabaseCapDoesNotRequirePreallocatingWholeBackupCopies()
    {
        using HistoryStoreFixture fixture = new();
        long free = new DriveInfo(Path.GetPathRoot(fixture.Workspace)!).AvailableFreeSpace;
        HistoryStorageOptions options = fixture.Configuration("large-logical-cap", databaseBytes: checked(free * 2));
        using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(options, Policy))
            writer.Commit(Batch("bounded-small-transaction"), TestContext.Current.CancellationToken);
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(options, Policy);
        Assert.Equal(105m, Assert.Single(reader.ReadPage(Series, Window, 16,
            cancellationToken: TestContext.Current.CancellationToken).Bars).Values.Close);
    }

    internal static void CreateHardLink(string link, string target)
    {
        bool succeeded = OperatingSystem.IsWindows() ? CreateHardLinkWindows(link, target, IntPtr.Zero) : LinkUnix(target, link) == 0;
        if (!succeeded) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }
    private static void CreateDirectoryAlias(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        ProcessStartInfo start = new("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("/c"); start.ArgumentList.Add("mklink"); start.ArgumentList.Add("/J"); start.ArgumentList.Add(link); start.ArgumentList.Add(target);
        using Process child = Process.Start(start)!;
        string output = child.StandardOutput.ReadToEnd() + child.StandardError.ReadToEnd();
        if (!child.WaitForExit(5000) || child.ExitCode != 0) throw new IOException("Scratch junction creation failed: " + output);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkWindows(string file, string existing, IntPtr security);
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "link", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int LinkUnix([MarshalAs(UnmanagedType.LPUTF8Str)] string existing, [MarshalAs(UnmanagedType.LPUTF8Str)] string file);
}
