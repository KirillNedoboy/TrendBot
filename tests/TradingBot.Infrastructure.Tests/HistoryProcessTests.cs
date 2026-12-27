using System.Diagnostics;
using Microsoft.Data.Sqlite;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryStoreFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed partial class HistoryProcessTests
{
    private const string ChildRoot = "TRENDBOT_MI02_SCRATCH_ROOT";
    private const string ChildMode = "TRENDBOT_MI02_CHILD_MODE";

    [Fact]
    public async Task OtherProcessCannotAcquireWriterLease()
    {
        if (Environment.GetEnvironmentVariable(ChildMode) == "second-writer")
        {
            Assert.Throws<IOException>(() => SqliteHistoryStore.OpenWriter(ChildOptions(), Policy));
            return;
        }
        using HistoryStoreFixture fixture = new();
        using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(fixture.Options, Policy);
        writer.Commit(Batch("seed"), TestContext.Current.CancellationToken);
        using Process child = StartChild(fixture, nameof(OtherProcessCannotAcquireWriterLease), "second-writer");
        await AssertChildSucceeded(child);
        Assert.Equal(1, writer.GetCheckpoint("synthetic-import")!.Version);
    }

    [Fact]
    public async Task KilledWriterRecoversCommittedWalWithoutPartialTransactionOrStuckLease()
    {
        if (Environment.GetEnvironmentVariable(ChildMode) == "crash")
        {
            HistoryStorageOptions options = ChildOptions();
            using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(options, Policy);
            using SqliteConnection keeper = Raw(writer.DatabasePath);
            Execute(keeper, "PRAGMA journal_mode=WAL");
            writer.Commit(Batch("committed"), TestContext.Current.CancellationToken);
            using SqliteTransaction uncommitted = keeper.BeginTransaction(deferred: false);
            Execute(keeper, "UPDATE history_checkpoints SET version=999,cursor='uncommitted'; UPDATE history_meta SET generation=999; DELETE FROM history_accepted", uncommitted);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(options.DataRoot)!, "crash-ready"), "ready");
            await Task.Delay(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            throw new InvalidOperationException("Parent did not terminate its scratch child.");
        }
        using HistoryStoreFixture fixture = new();
        using Process child = StartChild(fixture, nameof(KilledWriterRecoversCommittedWalWithoutPartialTransactionOrStuckLease), "crash");
        Task<string> output = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            string ready = Path.Combine(fixture.Workspace, "crash-ready");
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            while (!File.Exists(ready))
            {
                if (child.HasExited) throw new InvalidOperationException("Scratch child exited before crash boundary: " + await output + await error);
                await Task.Delay(25, deadline.Token);
            }
            Assert.True(new FileInfo(Path.Combine(fixture.Options.DataRoot, "market-history.sqlite-wal")).Length > 0);
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(deadline.Token);
            using SqliteHistoryStore recovered = await OpenWriterAfterChildExitAsync(
                fixture.Options, Policy, deadline.Token);
            Assert.Equal(1, recovered.GetCheckpoint("synthetic-import")!.Version);
            Assert.Equal("cursor-1", recovered.GetCheckpoint("synthetic-import")!.Cursor);
            Assert.Single(recovered.ReadPage(Series, Window, 2, cancellationToken: TestContext.Current.CancellationToken).Bars);
            Assert.Equal(1, Count(recovered.DatabasePath, "history_coverage"));
            Assert.Equal(1, Count(recovered.DatabasePath, "history_commits"));
            Assert.Equal(2, recovered.Commit(Batch("after-crash", 1, [Bar(1)]), TestContext.Current.CancellationToken).CheckpointVersion);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(CancellationToken.None); }
            await output; await error;
        }
    }

    private static async Task<SqliteHistoryStore> OpenWriterAfterChildExitAsync(
        HistoryStorageOptions options, HistoryAccessPolicy policy, CancellationToken cancellationToken)
    {
        // Windows may briefly retain the killed child's exclusive writer.lock handle after WaitForExitAsync returns.
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return SqliteHistoryStore.OpenWriter(options, policy);
            }
            catch (IOException) when (attempt < 30)
            {
                await Task.Delay(50, cancellationToken);
            }
        }
    }

    private static HistoryStorageOptions ChildOptions()
    {
        string workspace = Environment.GetEnvironmentVariable(ChildRoot) ?? throw new InvalidOperationException("Scratch child has no root.");
        return new(Path.Combine(workspace, "history"), Path.Combine(workspace, "repository"),
            4 * 1024 * 1024, 0, 64, 16, 128, 8, 65536, 1024 * 1024);
    }

    private static Process StartChild(HistoryStoreFixture fixture, string method, string mode)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Test process executable is absent.");
        ProcessStartInfo start = new(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(HistoryProcessTests).Assembly.Location);
        start.ArgumentList.Add("-method"); start.ArgumentList.Add(typeof(HistoryProcessTests).FullName + "." + method);
        start.ArgumentList.Add("-failSkips"); start.ArgumentList.Add("-failWarns"); start.ArgumentList.Add("-noColor");
        Dictionary<string, string?> required = new(StringComparer.OrdinalIgnoreCase);
        foreach (string name in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "PATH", "DOTNET_ROOT", "USERPROFILE", "HOME" })
            required[name] = Environment.GetEnvironmentVariable(name);
        start.Environment.Clear();
        foreach ((string name, string? value) in required) if (value is not null) start.Environment[name] = value;
        start.Environment[ChildRoot] = fixture.Workspace; start.Environment[ChildMode] = mode;
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start scratch test child.");
    }

    private static async Task AssertChildSucceeded(Process child)
    {
        Task<string> output = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken), error = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            await child.WaitForExitAsync(deadline.Token);
            string transcript = await output;
            Assert.True(child.ExitCode == 0, "Scratch child failed: " + transcript + await error);
            Assert.Contains("Total: 1,", transcript, StringComparison.Ordinal);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(CancellationToken.None); }
        }
    }
}
