using System.Diagnostics;
using System.Text;
using TradingBot.Core;
using TradingBot.Infrastructure.History;

namespace TradingBot.Desktop.Services;

public interface IHistoryQueryClient
{
    Task<HistoryReadResponse> QueryAsync(string catalogPath, HistoryReadRequest request, CancellationToken cancellationToken);
}

/// <summary>Explicit read-only App subprocess. Never starts ingestion or a signal runtime.</summary>
public sealed class HistoryClient(string repositoryRoot) : IHistoryQueryClient
{
    public async Task<HistoryReadResponse> QueryAsync(string catalogPath, HistoryReadRequest request, CancellationToken cancellationToken)
    {
        string app = Path.Combine(repositoryRoot, "src", "TradingBot.App", "bin", "Release", "net10.0", "TradingBot.App.dll");
        if (!File.Exists(app)) throw new IOException("Build the Release History App before opening this workspace.");
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        ProcessStartInfo start = new(host)
        {
            WorkingDirectory = repositoryRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string value in new[] { app, "history", "query", "--catalog", catalogPath }) start.ArgumentList.Add(value);
        foreach (string key in start.Environment.Keys.Where(k => k.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
            || k.Contains("SECRET", StringComparison.OrdinalIgnoreCase) || k.Contains("CREDENTIAL", StringComparison.OrdinalIgnoreCase)
            || k.Contains("API_KEY", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(key);
        using Process child = Process.Start(start) ?? throw new IOException("History reader did not start.");
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            Task<string> output = ReadBoundedAsync(child.StandardOutput, 1024 * 1024, deadline.Token);
            Task<string> errors = ReadBoundedAsync(child.StandardError, 8192, deadline.Token);
            await child.StandardInput.WriteLineAsync(CoreJsonSerializer.Serialize(request).AsMemory(), deadline.Token).ConfigureAwait(false);
            child.StandardInput.Close();
            await Task.WhenAll(output, errors, child.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            if (child.ExitCode != 0 || errors.Result.Length != 0) throw new IOException("History query failed; no alternate source was used.");
            HistoryReadEnvelope envelope = CoreJsonSerializer.Deserialize<HistoryReadEnvelope>(output.Result);
            if (envelope.Version != "history-read-v1" || envelope.Kind != "data" || envelope.Data is not { } data
                || data.Series != request.Series || data.AsOfUtc != request.AsOfUtc || data.Bars.Length > request.MaximumBars
                || data.Bars.Any(b => b.EndExclusiveUtc > request.AsOfUtc || b.AvailableAt > request.AsOfUtc))
                throw new InvalidDataException("Invalid or non-causal History response.");
            return data;
        }
        finally
        {
            // Only the process created by this read is owned here, never the existing experiment.
            if (!child.HasExited) { child.Kill(entireProcessTree: false); await child.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maximumCharacters, CancellationToken token)
    {
        StringBuilder text = new(); char[] buffer = new char[4096];
        while (true)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) return text.ToString();
            if (text.Length > maximumCharacters - count) throw new InvalidDataException("History output exceeds its protocol bound.");
            text.Append(buffer, 0, count);
        }
    }
}
