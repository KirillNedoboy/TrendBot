using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TradingBot.Desktop.Services;

/// <summary>Versioned local UI state only. It never opens market, signal or strategy stores.</summary>
public sealed class FinancialChartStateStore
{
    public const int MaximumBytes = 1024 * 1024;
    private readonly string directory;
    private readonly string repositoryId;

    public FinancialChartStateStore(string repositoryRoot, string? settingsDirectory = null)
    {
        string repository = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        repositoryId = Hash(OperatingSystem.IsWindows() ? repository.ToUpperInvariant() : repository);
        directory = settingsDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrendBot", "Desktop", "chart-state");
    }

    public JsonElement? Read(string scope)
    {
        string path = FilePath(scope);
        FileInfo file = new(path);
        if (!file.Exists) return null;
        if (file.Length > MaximumBytes) throw new InvalidDataException("Chart state exceeds its byte bound.");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(path));
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("version", out JsonElement version) || !version.TryGetInt32(out int number) || number != 1
            || !root.TryGetProperty("scope", out JsonElement storedScope) || storedScope.ValueKind != JsonValueKind.String || storedScope.GetString() != scope
            || !root.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Unsupported chart state.");
        return data.Clone();
    }

    public void Save(string scope, JsonElement data)
    {
        string path = FilePath(scope);
        if (data.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Chart state must be an object.");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, scope, data });
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("Chart state exceeds its byte bound.");
        Directory.CreateDirectory(directory);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { stream.Write(bytes); stream.Flush(true); }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private string FilePath(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 256) throw new ArgumentException("Invalid chart state scope.", nameof(scope));
        return Path.Combine(directory, repositoryId + "-" + Hash(scope) + ".json");
    }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
