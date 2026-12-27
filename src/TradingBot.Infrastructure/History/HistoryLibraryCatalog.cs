using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

public sealed record HistoryLibraryChunk(string DatasetId, HistoryTimeRange Range);

public sealed record HistoryLibrarySeries(MarketSeriesKey Series, DateTimeOffset FirstAvailableOpenUtc,
    string FirstAvailableEvidence, DateTimeOffset ClosedThroughUtc, long ExpectedBars, long ActualBars,
    string RevisionSetHash, HistoryCoverageState Coverage, HistoryLibraryChunk[] Chunks);

public sealed record HistoryLibraryCatalog(string Version, string LibraryId, string DataRoot, string RepositoryRoot,
    long MaximumDatabaseBytes, long MinimumFreeBytes, DateTimeOffset UpdatedAt,
    HistoryAccessGrant[] Grants, HistoryAccessExclusion[] Exclusions, HistoryLibrarySeries[] Series, string State,
    string[] QualityEvidence)
{
    public HistoryAccessPolicy AccessPolicy() => new(Grants, Exclusions);
    public HistoryStorageOptions Storage() => new(DataRoot, RepositoryRoot, MaximumDatabaseBytes, MinimumFreeBytes,
        128, 1024, 4096, 32, 65536, 8 * 1024 * 1024);

    public static HistoryLibraryCatalog Read(string path) => Read(path, null);

    /// <summary>Load a catalog from disk and optionally verify its owner before opening its database.</summary>
    public static HistoryLibraryCatalog Read(string path, string? expectedRepositoryRoot)
    {
        FileInfo file = new(Path.GetFullPath(path));
        HistoryPaths.EnsureNoLinks(file.FullName);
        if (file.Length > 256 * 1024) throw new InvalidDataException("History library catalog exceeds its byte budget.");
        string body = File.ReadAllText(file.FullName);
        HistoryLibraryCatalog catalog = CoreJsonSerializer.Deserialize<HistoryLibraryCatalog>(body);
        if (catalog.Version != "history-library-v1" || catalog.Series.Length is < 1 or > 20
            || catalog.Series.Select(s => s.Series.Identity).Distinct(StringComparer.Ordinal).Count() != catalog.Series.Length)
            throw new InvalidDataException("Invalid History library catalog.");
        if (expectedRepositoryRoot is not null && !string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(catalog.RepositoryRoot)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedRepositoryRoot)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("History catalog belongs to another workspace.");
        HistoryStorageOptions storage = catalog.Storage();
        bool latest = string.Equals(Path.GetDirectoryName(file.FullName), storage.DataRoot, StringComparison.OrdinalIgnoreCase)
            && file.Name == "catalog.json";
        bool pinned = string.Equals(Path.GetDirectoryName(file.FullName), Path.Combine(storage.DataRoot, "catalog-revisions"), StringComparison.OrdinalIgnoreCase)
            && file.Name == Hash(body) + ".json";
        if (!latest && !pinned) throw new InvalidDataException("Catalog must be an owned latest pointer or hash-verified immutable revision.");
        using SqliteHistoryStore reader = SqliteHistoryStore.OpenReader(storage, catalog.AccessPolicy(), verifyIntegrity: false);
        return catalog;
    }

    public string Publish()
    {
        HistoryStorageOptions storage = Storage();
        HistoryPaths paths = new(storage, create: false);
        string body = CoreJsonSerializer.Serialize(this);
        if (Encoding.UTF8.GetByteCount(body) > 256 * 1024) throw new InvalidDataException("History catalog exceeds its byte budget.");
        string hash = Hash(body);
        string immutable = paths.Artifact("catalog-revisions", hash, ".json", createDirectory: true);
        if (!File.Exists(immutable)) File.WriteAllText(immutable, body);
        else if (File.ReadAllText(immutable) != body) throw new InvalidDataException("Conflicting immutable History catalog.");
        string latest = Path.Combine(storage.DataRoot, "catalog.json"), temporary = latest + "." + Guid.NewGuid().ToString("N") + ".part";
        HistoryPaths.EnsureNoLinks(latest);
        try { File.WriteAllText(temporary, body); File.Move(temporary, latest, overwrite: true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return latest;
    }

    public string ImmutablePath() => Path.Combine(DataRoot, "catalog-revisions", Hash(CoreJsonSerializer.Serialize(this)) + ".json");
    private static string Hash(string body) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
}
