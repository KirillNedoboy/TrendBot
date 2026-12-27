using System.Diagnostics;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using Xunit;

namespace TradingBot.Desktop.Tests;

public sealed class LauncherClientTests
{
    [Fact]
    public async Task StartAsyncReturnsPromptlyWhenDetachedChildInheritsPipeHandles()
    {
        if (!OperatingSystem.IsWindows()) return;

        DirectoryInfo root = CreateTempRepo();
        string pidFile = Path.Combine(root.FullName, "child.pid");
        string childOut = Path.Combine(root.FullName, "child.out");
        string childErr = Path.Combine(root.FullName, "child.err");
        WriteScript(root, $$"""
            param($Action, $Mode, $Repository)
            $child = Start-Process -FilePath (Get-Process -Id $PID).Path `
                -ArgumentList @('-NoProfile', '-Command', 'Start-Sleep -Seconds 20') `
                -WindowStyle Hidden `
                -RedirectStandardOutput '{{EscapePsSingleQuoted(childOut)}}' `
                -RedirectStandardError '{{EscapePsSingleQuoted(childErr)}}' `
                -PassThru
            Set-Content -LiteralPath '{{EscapePsSingleQuoted(pidFile)}}' -Value $child.Id -NoNewline
            @{ State = 'Running'; Pid = $child.Id; MatchingProcessCount = 1; Execution = 'none' } | ConvertTo-Json -Compress
            exit 0
            """);

        try
        {
            LauncherClient client = new(root.FullName);
            Stopwatch elapsed = Stopwatch.StartNew();
            RuntimeStatus status = await client.StartAsync(DesktopScope.Local, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            elapsed.Stop();

            int childPid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(status.IsRunning);
            Assert.Equal(childPid, status.Pid);
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"StartAsync took {elapsed.Elapsed}.");
        }
        finally
        {
            CleanupChildProcess(pidFile);
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task StatusAsyncDrainsLargeStandardErrorWithoutDeadlocking()
    {
        if (!OperatingSystem.IsWindows()) return;

        DirectoryInfo root = CreateTempRepo();
        WriteScript(root, """
            param($Action, $Mode, $Repository)
            [Console]::Error.WriteLine(('x' * 24576))
            @{ State = 'Stopped'; Execution = 'none' } | ConvertTo-Json -Compress
            exit 0
            """);

        try
        {
            LauncherClient client = new(root.FullName);
            RuntimeStatus status = await client.StatusAsync(DesktopScope.Local, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal("Stopped", status.State);
        }
        finally
        {
            DeleteDirectoryWithRetry(root);
        }
    }

    [Fact]
    public async Task StatusAsyncFailsFastOnNonZeroExitWithInheritedPipesAndNoStdout()
    {
        if (!OperatingSystem.IsWindows()) return;

        DirectoryInfo root = CreateTempRepo();
        string pidFile = Path.Combine(root.FullName, "child.pid");
        string childOut = Path.Combine(root.FullName, "child.out");
        string childErr = Path.Combine(root.FullName, "child.err");
        WriteScript(root, $$"""
            param($Action, $Mode, $Repository)
            $child = Start-Process -FilePath (Get-Process -Id $PID).Path `
                -ArgumentList @('-NoProfile', '-Command', 'Start-Sleep -Seconds 20') `
                -WindowStyle Hidden `
                -RedirectStandardOutput '{{EscapePsSingleQuoted(childOut)}}' `
                -RedirectStandardError '{{EscapePsSingleQuoted(childErr)}}' `
                -PassThru
            Set-Content -LiteralPath '{{EscapePsSingleQuoted(pidFile)}}' -Value $child.Id -NoNewline
            [Console]::Error.WriteLine('synthetic launcher failure')
            exit 7
            """);

        try
        {
            LauncherClient client = new(root.FullName);
            IOException error = await Assert.ThrowsAsync<IOException>(() =>
                client.StatusAsync(DesktopScope.Local, TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

            Assert.Contains("7", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            CleanupChildProcess(pidFile);
            DeleteDirectoryWithRetry(root);
        }
    }

    private static DirectoryInfo CreateTempRepo()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("trendbot-launcher-test-");
        Directory.CreateDirectory(Path.Combine(root.FullName, "tools"));
        return root;
    }

    private static void WriteScript(DirectoryInfo root, string content)
    {
        File.WriteAllText(Path.Combine(root.FullName, "tools", "trendbot-desktop-runtime.ps1"), content);
    }

    private static string EscapePsSingleQuoted(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static void CleanupChildProcess(string pidFile)
    {
        if (!File.Exists(pidFile)) return;
        if (!int.TryParse(File.ReadAllText(pidFile).Trim(), out int pid)) return;
        try
        {
            using Process child = Process.GetProcessById(pid);
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(3000);
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private static void DeleteDirectoryWithRetry(DirectoryInfo root)
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                if (root.Exists) root.Delete(recursive: true);
                return;
            }
            catch (Exception error) when (attempt < 14 && error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }
}
