using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

public sealed record HistoryReadRequest(string Version, MarketSeriesKey Series, HistoryTimeRange Range,
    DateTimeOffset AsOfUtc, HistoryAvailabilityMode AvailabilityMode, int MaximumBars,
    string? ExpectedCatalogId, DateTimeOffset? AfterOpenUtc);

public sealed record HistoryReadBar(DateTimeOffset OpenUtc, DateTimeOffset EndExclusiveUtc,
    HistoryBarValues Values, DateTimeOffset AvailableAt, string RevisionHash, string? ParentDatasetId);

public sealed record HistoryReadResponse(string Version, string CatalogId, string LibraryId,
    MarketSeriesKey Series, HistoryTimeRange Range, DateTimeOffset AsOfUtc,
    HistoryAvailabilityMode AvailabilityMode, string DatasetLabel, HistoryReadBar[] Bars,
    DateTimeOffset? NextAfterOpenUtc, string[] QualityReasons, HistoryCoverageIssue[] Gaps);

public sealed record HistoryReadEnvelope(string Version, string Kind, HistoryReadResponse? Data, string? ErrorCode);

public sealed record HistoryWorkspaceCatalog(string Version, string RepositoryRoot, string[] CatalogPaths)
{
    public static HistoryLibraryCatalog[] ReadLibraries(string path)
    {
        FileInfo file = new(Path.GetFullPath(path));
        HistoryPaths.EnsureNoLinks(file.FullName);
        if (file.Length > 256 * 1024) throw new InvalidDataException("History workspace metadata exceeds its bound.");
        string body = File.ReadAllText(file.FullName);
        using System.Text.Json.JsonDocument json = System.Text.Json.JsonDocument.Parse(body);
        if (json.RootElement.GetProperty("version").GetString() == "history-library-v1") return [HistoryLibraryCatalog.Read(file.FullName)];
        HistoryWorkspaceCatalog workspace = TradingBot.Core.CoreJsonSerializer.Deserialize<HistoryWorkspaceCatalog>(body);
        if (workspace.Version != "history-workspace-v1" || workspace.CatalogPaths.Length is < 1 or > 5)
            throw new InvalidDataException("Unsupported History workspace catalog.");
        HistoryLibraryCatalog[] libraries = workspace.CatalogPaths.Select(HistoryLibraryCatalog.Read).ToArray();
        if (libraries.Any(c => c.RepositoryRoot != workspace.RepositoryRoot)
            || libraries.SelectMany(c => c.Series).GroupBy(s => s.Series.Identity, StringComparer.Ordinal).Any(g => g.Count() != 1))
            throw new InvalidDataException("Workspace mixes repositories or duplicate market series.");
        return libraries;
    }
}
