using System.Security.Cryptography;
using System.Text;

namespace TradingBot.Infrastructure.History;

public sealed partial class SqliteHistoryStore
{
    public string SaveEvidence(string category, string body, CancellationToken cancellationToken = default)
    {
        RequireWriter(cancellationToken);
        if (category is not ("rest-quality" or "archive-quality" or "source-resolutions" or "campaign-approvals")) throw new ArgumentException("Unsupported evidence category.", nameof(category));
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        if (bytes.Length > 256 * 1024) throw new InvalidDataException("Evidence exceeds its byte budget.");
        string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string path = paths.Artifact(category, hash, ".json", createDirectory: true);
        paths.RequireSpace(bytes.Length);
        if (File.Exists(path))
        {
            if (File.ReadAllText(path) != body) throw new InvalidDataException("Conflicting immutable evidence.");
        }
        else
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes); stream.Flush(flushToDisk: true); }
                File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return category + "/" + hash + ".json";
    }

    public string[] ListEvidence(string category)
    {
        if (category is not ("rest-quality" or "archive-quality" or "source-resolutions" or "archive-rejections")) throw new ArgumentException("Unsupported evidence category.", nameof(category));
        string directory = Path.Combine(paths.Options.DataRoot, category);
        HistoryPaths.EnsureNoLinks(directory);
        if (!Directory.Exists(directory)) return [];
        string[] files = Directory.GetFiles(directory, "*.json");
        if (files.Length > 4096) throw new InvalidDataException("Evidence file budget exceeded.");
        return files.Select(file => category + "/" + Path.GetFileName(file)).Order(StringComparer.Ordinal).ToArray();
    }

    public string ReadEvidence(string relativePath)
    {
        string[] parts = relativePath.Split('/');
        if (parts.Length != 2 || parts[0] is not ("rest-quality" or "archive-quality" or "source-resolutions" or "archive-rejections")
            || !parts[1].EndsWith(".json", StringComparison.Ordinal)) throw new ArgumentException("Invalid evidence path.", nameof(relativePath));
        string hash = parts[1][..^5];
        HistoryCodec.RequireHash(hash);
        string path = paths.Artifact(parts[0], hash, ".json", createDirectory: false);
        if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("Evidence exceeds its byte budget.");
        string body = File.ReadAllText(path);
        if (Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body))) != hash)
            throw new InvalidDataException("Evidence hash mismatch.");
        return body;
    }
}
