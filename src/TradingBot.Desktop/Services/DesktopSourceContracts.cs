using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Services;

public interface ISavedStateReader
{
    Task<DesktopFrame> ReadAsync(DesktopSelection selection, CancellationToken cancellationToken);
}

public interface IDesktopHistoryService : IAsyncDisposable
{
    string? ConfiguredVenue(DesktopSelection selection) => DesktopMarket.Venue;
    Task<DesktopFrame> ReadAsync(DesktopFrame analyticalFrame, CancellationToken cancellationToken);
    Task<DesktopFrame> LoadOlderAsync(DesktopFrame analyticalFrame, CancellationToken cancellationToken);
    Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame analyticalFrame, CancellationToken cancellationToken);
}

public static class DesktopMarket
{
    public const string Venue = "BINANCE:USD-M-PERPETUAL";
    public const string OkxVenue = "OKX:USDT-SWAP";

    internal static IReadOnlyList<string> AttachmentSymbols { get; } =
    [
        "BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT",
        "DOGEUSDT", "ADAUSDT", "AVAXUSDT", "LINKUSDT", "LTCUSDT",
        "BCHUSDT", "DOTUSDT", "NEARUSDT", "SUIUSDT", "APTUSDT",
        "TRXUSDT", "AAVEUSDT", "UNIUSDT", "FILUSDT", "ETCUSDT"
    ];
}
