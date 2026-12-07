using System.Diagnostics;
using System.Reflection;
using TradingBot.App;
using TradingBot.App.History;
using TradingBot.Core;
using TradingBot.Infrastructure.History;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class HistorySyncTests
{
    [Fact]
    public async Task CrashDuringReservedRequestResumesFromCommittedPrefix()
    {
        string? childRoot = Environment.GetEnvironmentVariable("TRENDBOT_MI04_CRASH_ROOT");
        if (childRoot is not null)
        {
            using Fixture child = new(workspace: childRoot);
            Clock clock = new(Origin.AddHours(6)); Source source = new(child.Series, clock) { BlockAfter = 1 };
            using SqliteHistoryStore writer = child.Writer();
            HistoryCoordinator coordinator = child.Coordinator(writer, source, clock);
            Task<HistorySyncProgress> run = coordinator.RunAsync(TestContext.Current.CancellationToken);
            await source.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(childRoot, "reserved.marker"), "ready", TestContext.Current.CancellationToken);
            await run;
            throw new InvalidOperationException("Crash child must be terminated by its parent.");
        }
        using Fixture fixture = new();
        ProcessStartInfo start = new(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("-method"); start.ArgumentList.Add("*CrashDuringReservedRequestResumesFromCommittedPrefix");
        start.ArgumentList.Add("-noColor");
        start.Environment["TRENDBOT_MI04_CRASH_ROOT"] = fixture.Workspace;
        using Process process = Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
            while (!File.Exists(Path.Combine(fixture.Workspace, "reserved.marker")))
            {
                if (process.HasExited) throw new InvalidOperationException("Crash child exited before its durable checkpoint. " + await stdout + await stderr);
                await Task.Delay(20, deadline.Token);
            }
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
        await stdout; await stderr;
        using SqliteHistoryStore reopened = fixture.Writer();
        Clock resumedClock = new(Origin.AddHours(6)); Source resumed = new(fixture.Series, resumedClock);
        HistoryCoordinator restored = fixture.Coordinator(reopened, resumed, resumedClock);
        Assert.Equal(Origin.AddHours(2), restored.Current.NextOpenUtc); Assert.Equal(2, restored.Current.Requests);
        Assert.Equal(2, reopened.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars.Count);
        Assert.Equal(HistoryJobState.Completed, (await restored.RunAsync(TestContext.Current.CancellationToken)).State);
        Assert.Equal(6, reopened.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars.Count);
        Assert.All(reopened.ReadPage(fixture.Series, fixture.Range, 8, cancellationToken: TestContext.Current.CancellationToken).Bars, bar => Assert.Single(bar.Sources));
    }

    [Fact]
    public async Task ActualCliRejectsMissingConfigurationAndDefaultStartupStaysInert()
    {
        // Actual CLI entrypoint is invoked in a separate process, never replacing process-global Console.Out.
        string assembly = typeof(Bootstrap).Assembly.Location;
        ProcessStartInfo start = new(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (!Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "dotnet.exe");
        start.ArgumentList.Add(assembly); start.ArgumentList.Add("history");
        using Process child = Process.Start(start)!;
        Task<string> output = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await child.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, child.ExitCode); Assert.Contains("history-worker-v1", await output, StringComparison.Ordinal); Assert.Empty(await error);
        Assert.Equal("TradingBot.App scaffold ready.", Bootstrap.StatusMessage);
    }
}
