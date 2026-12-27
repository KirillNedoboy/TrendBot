using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Services;

/// <summary>Read-only Desktop attachment has no public transport or display backfill credentials.</summary>
internal sealed class LocalAttachmentMarket : ILiveMarketFeed, IDesktopHistoryService
{
    public string? ConfiguredVenue(DesktopSelection selection) => null;
    public Task RunAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public LiveMarketView Read(string symbol, string timeframe, DateTimeOffset now) => LiveMarketView.Empty(symbol, timeframe);
    public void RequestReconnect() { }
    public Task<DesktopFrame> ReadAsync(DesktopFrame frame, CancellationToken cancellationToken) => Task.FromResult(frame);
    public Task<DesktopFrame> LoadOlderAsync(DesktopFrame frame, CancellationToken cancellationToken) => ReadAsync(frame, cancellationToken);
    public Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame frame, CancellationToken cancellationToken) => ReadAsync(frame, cancellationToken);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
