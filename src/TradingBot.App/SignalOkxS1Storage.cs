namespace TradingBot.App;

// Accounting in logical bytes, not allocated disk blocks. The lease excludes only this process's S1 writers.
internal static class SignalOkxS1Storage
{
    private const int MaxEntries = 512;
    private const int MaxDirectoryDepth = 8;
    private static readonly object Gate = new();
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly HashSet<string> ActiveVolumes = new(PathComparer);

    internal static Lease Acquire(string directory, long sessionLimitBytes, long aggregateLimitBytes,
        long reserveBytes, long externalGrowthBytes, Func<string, long>? freeBytes = null, string? storageRoot = null)
    {
        if (sessionLimitBytes <= 0 || aggregateLimitBytes < sessionLimitBytes ||
            reserveBytes < 0 || externalGrowthBytes < 0 || externalGrowthBytes > long.MaxValue - reserveBytes ||
            sessionLimitBytes > long.MaxValue - reserveBytes - externalGrowthBytes)
        {
            throw new StorageException("storage-invalid-limit");
        }

        string target = ValidateDestination(directory, storageRoot);
        string root = storageRoot is null ? target : Normalize(storageRoot);
        string volume = Path.GetPathRoot(target)!;
        DriveInfo drive = new(volume);

        lock (Gate)
        {
            if (!ActiveVolumes.Add(volume))
            {
                throw new StorageException("storage-active-volume");
            }
        }

        var lease = new Lease(target, root, volume, sessionLimitBytes,
            aggregateLimitBytes, reserveBytes + externalGrowthBytes, freeBytes ?? (_ => drive.AvailableFreeSpace));
        try
        {
            // Reserve the worst total new logical output, including pending/summary and gzip overhead.
            // After admission check only the incremental write; the free-space sample already reflects prior writes.
            lease.RequireSpace(sessionLimitBytes);
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static string ValidateDestination(string directory, string? storageRoot = null)
    {
        string target = Normalize(directory);
        string root = storageRoot is null ? target : Normalize(storageRoot);
        if (storageRoot is not null && !PathComparer.Equals(Path.GetDirectoryName(target), root))
        {
            throw new StorageException("storage-outside-root");
        }

        string volume = Path.GetPathRoot(target)!;
        if (PathComparer.Equals(volume, target) || PathComparer.Equals(volume, root))
        {
            throw new StorageException("storage-volume-root");
        }

        // A mount/reparse path cannot be used to bypass the fixed-volume lease or the quota tree.
        VerifyDirectoryChain(target, mustExist: false);
        DriveInfo drive = new(volume);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed ||
            (OperatingSystem.IsWindows() && drive.DriveFormat != "NTFS"))
        {
            throw new StorageException("storage-volume-unsupported");
        }

        return target;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly string _root;
        private readonly string _volume;
        private readonly long _sessionLimit;
        private readonly long _aggregateLimit;
        private readonly long _reserveAndGrowth;
        private readonly Func<string, long> _freeBytes;
        private int _disposed;

        internal Lease(string target, string root, string volume, long sessionLimit,
            long aggregateLimit, long reserveAndGrowth, Func<string, long> freeBytes)
        {
            DirectoryPath = target;
            _root = root;
            _volume = volume;
            _sessionLimit = sessionLimit;
            _aggregateLimit = aggregateLimit;
            _reserveAndGrowth = reserveAndGrowth;
            _freeBytes = freeBytes;
        }

        internal string DirectoryPath { get; }

        internal void RequireSpace(long additionalBytes)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (additionalBytes < 0 || additionalBytes > _sessionLimit)
            {
                throw new StorageException("storage-invalid-write-size");
            }

            VerifyDirectoryChain(DirectoryPath, mustExist: false);
            long free = _freeBytes(DirectoryPath);
            if (free < 0)
            {
                throw new StorageException("storage-free-space-unknown");
            }

            // Both quantities were checked against MaxValue before the lease was created.
            if (free < _reserveAndGrowth + additionalBytes)
            {
                throw new StorageException("storage-free-space-insufficient");
            }

            // Include the logical size of old, pending and unrecognized files. Never delete any of them.
            ReadTreeWithin(_root, _aggregateLimit - additionalBytes);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                lock (Gate)
                {
                    ActiveVolumes.Remove(_volume);
                }
            }
        }
    }

    internal sealed class StorageException(string reason) : IOException(reason)
    {
        internal string Reason { get; } = reason;
    }

    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            (OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal)))
        {
            throw new StorageException("storage-invalid-path");
        }

        int rootLength = Path.GetPathRoot(path)!.Length;
        foreach (string part in path[rootLength..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                (OperatingSystem.IsWindows() && (part.EndsWith(' ') || part.EndsWith('.') || IsDosDevice(part))))
            {
                throw new StorageException("storage-invalid-path");
            }
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool IsDosDevice(string part)
    {
        string name = part.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (name.Length == 4 && (name[3] is (>= '0' and <= '9') or '¹' or '²' or '³') &&
             (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)));
    }

    private static void VerifyDirectoryChain(string path, bool mustExist)
    {
        string? current = path;
        while (current is not null)
        {
            FileAttributes? attributes = ReadAttributes(current);
            if (attributes is null)
            {
                if (mustExist)
                {
                    throw new StorageException("storage-root-missing");
                }
            }
            else if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
            {
                throw new StorageException("storage-reparse-point");
            }
            else if ((attributes.Value & FileAttributes.Directory) == 0)
            {
                throw new StorageException("storage-not-directory");
            }
            current = Path.GetDirectoryName(current);
            mustExist = true; // Only the target leaf may be absent.
        }
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void ReadTreeWithin(string root, long remaining)
    {
        if (ReadAttributes(root) is null)
        {
            return;
        }

        int entries = 0;
        var pending = new Stack<(DirectoryInfo Directory, int Depth)>();
        pending.Push((new(root), 0));
        while (pending.TryPop(out var item))
        {
            foreach (FileSystemInfo entry in item.Directory.EnumerateFileSystemInfos())
            {
                if (++entries > MaxEntries || item.Depth >= MaxDirectoryDepth)
                {
                    throw new StorageException("storage-inventory-limit");
                }
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new StorageException("storage-reparse-point");
                }
                if (entry is DirectoryInfo subtree)
                {
                    pending.Push((subtree, item.Depth + 1));
                    continue;
                }
                long size = ((FileInfo)entry).Length;
                if (size < 0 || size > remaining)
                {
                    throw new StorageException("storage-aggregate-quota");
                }
                remaining -= size;
            }
        }
    }
}

