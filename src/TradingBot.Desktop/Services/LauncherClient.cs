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

public sealed class LauncherClient(string repositoryRoot) : IRuntimeControl
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    public Task<RuntimeStatus> StatusAsync(DesktopScope scope, CancellationToken cancellationToken) =>
        InvokeAsync("Status", scope, cancellationToken);

    public Task<RuntimeStatus> StartAsync(DesktopScope scope, CancellationToken cancellationToken) =>
        InvokeMutationAsync("Start", scope, cancellationToken);

    public Task<RuntimeStatus> StopAsync(DesktopScope scope, CancellationToken cancellationToken) =>
        InvokeMutationAsync("Stop", scope, cancellationToken);

    private Task<RuntimeStatus> InvokeMutationAsync(string action, DesktopScope scope, CancellationToken token)
    {
        if (scope != DesktopScope.Local)
            throw new InvalidOperationException("The active experiment is a read-only Desktop attachment.");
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
        string? json;
        try
        {
            // Detached workers can retain inherited pipe handles after the controller exits.
            // One JSON line, not EOF, is the response boundary.
            json = await process.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (action == "Status" && !process.HasExited) process.Kill(entireProcessTree: false);
            throw new TimeoutException("The read-only launcher status or local control did not finish in time.");
        }
        if (process.ExitCode != 0) throw new IOException($"Local launcher failed with exit code {process.ExitCode}.");
        if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("The launcher returned no response frame.");
        return JsonSerializer.Deserialize<RuntimeStatus>(json, Options)
            ?? throw new InvalidDataException("The launcher returned no process identity.");
    }
}
