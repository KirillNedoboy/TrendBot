using TradingBot.Infrastructure.History;

namespace TradingBot.App.History;

/// <summary>Stable App facade for the immutable, read-only History query used by CLI and Desktop.</summary>
public static class HistoryReadService
{
    public const string Version = ImmutableHistoryQuery.Version;

    public static HistoryReadResponse Read(HistoryLibraryCatalog catalog, HistoryReadRequest request,
        CancellationToken cancellationToken = default) => ImmutableHistoryQuery.Read(catalog, request, cancellationToken);
}
