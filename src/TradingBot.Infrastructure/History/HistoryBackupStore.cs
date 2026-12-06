using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace TradingBot.Infrastructure.History;

public sealed record HistoryBackupReceipt(string Id, long Bytes);

public sealed partial class SqliteHistoryStore
{
    /// <summary>SQLite's online backup includes committed WAL pages. Cancellation brackets the bounded native copy.</summary>
    public HistoryBackupReceipt CreateBackup(CancellationToken cancellationToken = default)
    {
        RequireWriter(cancellationToken);
        string folder = Path.Combine(paths.Options.DataRoot, "backups");
        HistoryPaths.EnsureNoLinks(folder); Directory.CreateDirectory(folder);
        string temporary = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (FileStream allocation = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            using (SqliteConnection source = HistorySchema.Open(paths, false))
            using (SqliteConnection destination = new(new SqliteConnectionStringBuilder { DataSource = temporary, Pooling = false, Mode = SqliteOpenMode.ReadWrite, DefaultTimeout = 1 }.ToString()))
            {
                destination.Open();
                source.BackupDatabase(destination);
                HistorySchema.Execute(destination, null, "PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL");
                HistorySchema.Validate(destination, paths.Owner);
            }
            cancellationToken.ThrowIfCancellationRequested();
            using (FileStream flush = new(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) flush.Flush(true);
            HistoryBackupReceipt receipt = HashBackup(temporary, paths.Options.MaximumDatabaseBytes, cancellationToken);
            string target = paths.Artifact("backups", receipt.Id, ".sqlite", true);
            if (File.Exists(target))
            {
                if (HashBackup(target, paths.Options.MaximumDatabaseBytes, cancellationToken) != receipt)
                    throw new InvalidDataException("Immutable backup bytes differ.");
            }
            else File.Move(temporary, target, overwrite: false);
            return receipt;
        }
        finally
        {
            foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
                if (File.Exists(temporary + suffix)) File.Delete(temporary + suffix);
        }
    }

    /// <summary>Restores only to a fresh separate owned root. Never replaces an existing database or root.</summary>
    public static void RestoreBackup(HistoryStorageOptions sourceOptions, HistoryBackupReceipt receipt,
        HistoryStorageOptions destinationOptions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        cancellationToken.ThrowIfCancellationRequested(); HistoryCodec.RequireHash(receipt.Id);
        HistoryPaths source = new(sourceOptions, false);
        if (HistoryPaths.Overlaps(sourceOptions.DataRoot, destinationOptions.DataRoot))
            throw new IOException("Restore requires a separate root, not the source or its descendants.");
        HistoryPaths.EnsureNoLinks(destinationOptions.DataRoot);
        if (Directory.Exists(destinationOptions.DataRoot) && Directory.EnumerateFileSystemEntries(destinationOptions.DataRoot).Any())
            throw new IOException("Restore destination must be fresh and empty.");
        string backup = source.Artifact("backups", receipt.Id, ".sqlite", false);
        if (HashBackup(backup, Math.Min(sourceOptions.MaximumDatabaseBytes, destinationOptions.MaximumDatabaseBytes), cancellationToken) != receipt)
            throw new InvalidDataException("Backup hash/size differs from its receipt.");
        using (SqliteConnection verify = new(new SqliteConnectionStringBuilder { DataSource = backup, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1 }.ToString()))
        {
            verify.Open(); HistorySchema.Validate(verify, source.Owner);
        }
        HistoryPaths destination = new(destinationOptions, true, source.Owner);
        destination.RequireSpace(checked(destinationOptions.MaximumDatabaseBytes * 3));
        string temporary = destination.Database + ".restore-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream input = new(backup, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = input.Read(buffer)) != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested(); output.Write(buffer, 0, read);
                }
                output.Flush(true);
            }
            if (HashBackup(temporary, destinationOptions.MaximumDatabaseBytes, cancellationToken) != receipt)
                throw new InvalidDataException("Restored backup checksum mismatch.");
            cancellationToken.ThrowIfCancellationRequested(); destination.ValidateManagedFiles();
            File.Move(temporary, destination.Database, overwrite: false);
            using SqliteConnection connection = HistorySchema.Open(destination, true, initialize: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static HistoryBackupReceipt HashBackup(string path, long maximumBytes, CancellationToken cancellationToken)
    {
        HistoryPaths.EnsureNoLinks(path);
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > maximumBytes) throw new InvalidDataException("Backup exceeds the database byte budget.");
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        int read;
        while ((read = stream.Read(buffer)) != 0)
        {
            cancellationToken.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, read);
        }
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()), stream.Length);
    }
}
