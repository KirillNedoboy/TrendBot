using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.Core;

namespace TradingBot.Desktop.Services;

public sealed class HistoryWorkspacePreferences
{
    private const int MaximumBytes = 16 * 1024;
    private readonly string path;

    public HistoryWorkspacePreferences(string repositoryRoot, string? settingsDirectory = null)
    {
        string repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        if (OperatingSystem.IsWindows()) repository = repository.ToUpperInvariant();
        string identity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repository)));
        string directory = settingsDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrendBot", "Desktop");
        path = Path.Combine(directory, "history-workspace-" + identity + ".json");
    }

    public string? Read()
    {
        FileInfo file = new(path);
        if (!file.Exists) return null;
        if (file.Length > MaximumBytes) throw new InvalidDataException("History workspace preference exceeds its byte bound.");
        Selection selection;
        try { selection = CoreJsonSerializer.Deserialize<Selection>(File.ReadAllText(path)); }
        catch (JsonException error) { throw new InvalidDataException("Invalid History workspace preference.", error); }
        if (selection.Version != "desktop-history-selection-v1" || string.IsNullOrWhiteSpace(selection.CatalogPath)
            || !Path.IsPathFullyQualified(selection.CatalogPath)) throw new InvalidDataException("Unsupported History workspace preference.");
        return selection.CatalogPath;
    }

    public void Save(string catalogPath)
    {
        string body = CoreJsonSerializer.Serialize(new Selection("desktop-history-selection-v1", Path.GetFullPath(catalogPath)));
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("History workspace preference exceeds its byte bound.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed record Selection(string Version, string CatalogPath);
}
