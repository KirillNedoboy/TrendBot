using System.Diagnostics;
using System.Text.Json;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Services;

public interface IRuntimeControl
{
    Task<RuntimeStatus> StatusAsync(DesktopScope scope, CancellationToken cancellationToken);
    Task<RuntimeStatus> StartAsync(DesktopScope scope, CancellationToken cancellationToken);
    Task<RuntimeStatus> StopAsync(DesktopScope scope, CancellationToken cancellationToken);
}

public sealed class LauncherClient(string repositoryRoot, bool attachReadOnly = false) : IRuntimeControl
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public Task<RuntimeStatus> StatusAsync(DesktopScope scope, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The compatibility launcher probes worker lock files with exclusive read/write
        // opens. An attachment must not touch those locks or launch that script.
        return attachReadOnly ? Task.FromResult(new RuntimeStatus("ReadOnlyAttachment"))
            : InvokeAsync("Status", scope, cancellationToken);
    }

    public Task<RuntimeStatus> StartAsync(DesktopScope scope, CancellationToken cancellationToken) =>
        InvokeMutationAsync("Start", scope, cancellationToken);

    public Task<RuntimeStatus> StopAsync(DesktopScope scope, CancellationToken cancellationToken) =>
        InvokeMutationAsync("Stop", scope, cancellationToken);

    private Task<RuntimeStatus> InvokeMutationAsync(string action, DesktopScope scope, CancellationToken token)
    {
        if (attachReadOnly || scope != DesktopScope.Local)
            throw new InvalidOperationException("This read-only Desktop attachment cannot control workers.");
        return InvokeAsync(action, scope, token);
    }

    private async Task<RuntimeStatus> InvokeAsync(string action, DesktopScope scope, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows launcher controls require Windows.");
        ProcessStartInfo start = new("pwsh.exe")
        {
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string value in new[] { "-NoProfile", "-NonInteractive", "-File",
            Path.Combine(repositoryRoot, "tools", "trendbot-desktop-runtime.ps1"),
            "-Action", action, "-Mode", scope == DesktopScope.Local ? "Local" : "Experiment", "-Repository", repositoryRoot })
            start.ArgumentList.Add(value);
        start.Environment.Remove("TRADINGBOT_TELEGRAM_BOT_TOKEN");
        start.Environment.Remove("TRADINGBOT_TELEGRAM_CHAT_ID");
        start.Environment.Remove("CREDENTIALS_DIRECTORY");
        using Process process = Process.Start(start) ?? throw new IOException("The existing Windows launcher did not start.");
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        Task<string?> stdoutTask = process.StandardOutput.ReadLineAsync(deadline.Token).AsTask();
        Task stderrTask = DrainStandardErrorAsync(process.StandardError, deadline.Token);
        ObserveBackgroundTask(stdoutTask);
        ObserveBackgroundTask(stderrTask);
        Task exitTask = process.WaitForExitAsync(deadline.Token);
        string? json;
        try
        {
            // Detached workers can retain inherited pipe handles after the controller exits.
            // One JSON line, not EOF, is the response boundary; also abort immediately if the
            // controller exits before publishing a response frame.
            Task first = await Task.WhenAny(stdoutTask, exitTask).ConfigureAwait(false);
            if (first == exitTask)
            {
                await exitTask.ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    throw new IOException($"Local launcher failed with exit code {process.ExitCode}.");
                }
                if (!stdoutTask.IsCompleted)
                {
                    using CancellationTokenSource grace = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                    grace.CancelAfter(TimeSpan.FromSeconds(1));
                    try { json = await stdoutTask.WaitAsync(grace.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { json = null; }
                }
                else
                {
                    json = await stdoutTask.ConfigureAwait(false);
                }
            }
            else
            {
                json = await stdoutTask.ConfigureAwait(false);
                await exitTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (action == "Status" && !process.HasExited) process.Kill(entireProcessTree: false);
            throw new TimeoutException("The read-only launcher status or local control did not finish in time.");
        }
        finally
        {
            await deadline.CancelAsync().ConfigureAwait(false);
            await Task.WhenAny(stderrTask, Task.Delay(TimeSpan.FromMilliseconds(50), CancellationToken.None)).ConfigureAwait(false);
        }
        if (process.ExitCode != 0) throw new IOException($"Local launcher failed with exit code {process.ExitCode}.");
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("The launcher returned no response frame.");
        return JsonSerializer.Deserialize<RuntimeStatus>(json, Options)
            ?? throw new InvalidDataException("The launcher returned no process identity.");
    }

    private static async Task DrainStandardErrorAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        char[] buffer = new char[1024];
        while (!cancellationToken.IsCancellationRequested)
        {
            int read = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
        }
    }

    private static void ObserveBackgroundTask(Task task) =>
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
