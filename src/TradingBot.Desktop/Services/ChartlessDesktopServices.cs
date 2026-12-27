using System.Text.Json;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Services;

/// <summary>
/// Chartless Desktop deliberately has no display-history reader.  The journal reader is
/// the only source for analytical state; this adapter exists to keep the old constructor
/// seam explicit and fail closed if a retired chart path is accidentally called.
/// </summary>
internal sealed class ChartlessSavedStateReader : ISavedStateReader, IDisposable
{
    public Task<DesktopFrame> ReadAsync(DesktopSelection selection, CancellationToken cancellationToken) =>
        Task.FromException<DesktopFrame>(new InvalidOperationException(
            "Chartless Desktop does not read native candles or reconstruct display history."));

    public void Dispose() { }
}

/// <summary>
/// Provides only the configured market provenance needed by live quote gating.  It never
/// creates a public history client, archive bridge, cache writer, or rendering workload.
/// </summary>
internal sealed class ChartlessHistoryService(string repositoryRoot) : IDesktopHistoryService
{
    private readonly string repositoryRoot = repositoryRoot;

    public string? ConfiguredVenue(DesktopSelection selection) => selection.Scope == DesktopScope.Experiment
        ? DesktopMarket.Venue
        : ReadLocalVenue(repositoryRoot);

    public Task<DesktopFrame> ReadAsync(DesktopFrame frame, CancellationToken cancellationToken) =>
        Task.FromResult(frame);

    public Task<DesktopFrame> LoadOlderAsync(DesktopFrame frame, CancellationToken cancellationToken) =>
        Task.FromResult(frame);

    public Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame frame, CancellationToken cancellationToken) =>
        Task.FromResult(frame);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string? ReadLocalVenue(string root)
    {
        string path = Path.Combine(DesktopPaths.StateDirectory(root, DesktopScope.Local), "launch.json");
        try
        {
            using FileStream input = File.OpenRead(path);
            if (input.Length > 16 * 1024) return null;
            using JsonDocument document = JsonDocument.Parse(input);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("marketData", out JsonElement value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString() switch
                {
                    "okx" => DesktopMarket.OkxVenue,
                    "binance" => DesktopMarket.Venue,
                    _ => null
                }
                : null;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
