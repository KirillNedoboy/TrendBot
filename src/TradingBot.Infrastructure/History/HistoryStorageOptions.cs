using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TradingBot.Infrastructure.History;

public sealed record HistoryStorageOptions
{
    public string DataRoot { get; }
    public string RepositoryRoot { get; }
    public long MaximumDatabaseBytes { get; }
    public long MinimumFreeBytes { get; }
    public int MaximumBatchBars { get; }
    public int MaximumPageBars { get; }
    public int MaximumSnapshotBars { get; }
    public int MaximumSourcesPerRevision { get; }
    public int MaximumRecordBytes { get; }
    public int MaximumSnapshotBytes { get; }
    internal long WriteReservationBytes => Math.Min(checked(MaximumDatabaseBytes * 3),
        checked(4L * Math.Max(MaximumSnapshotBytes, (long)MaximumBatchBars * MaximumRecordBytes) + 1024 * 1024));

    public HistoryStorageOptions(string dataRoot, string repositoryRoot, long maximumDatabaseBytes,
        long minimumFreeBytes, int maximumBatchBars, int maximumPageBars, int maximumSnapshotBars,
        int maximumSourcesPerRevision, int maximumRecordBytes, int maximumSnapshotBytes)
    {
        if (!Path.IsPathFullyQualified(dataRoot) || !Path.IsPathFullyQualified(repositoryRoot))
            throw new ArgumentException("History roots must be explicit absolute paths.");
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumDatabaseBytes, 65536);
        ArgumentOutOfRangeException.ThrowIfNegative(minimumFreeBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBatchBars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPageBars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSnapshotBars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSourcesPerRevision);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRecordBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSnapshotBytes, maximumRecordBytes);
        DataRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        RepositoryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        if (HistoryPaths.Overlaps(DataRoot, RepositoryRoot))
            throw new ArgumentException("History root must be separate from the repository and all its artifacts.");
        HistoryPaths.RequireOutsideOneDrive(DataRoot);
        MaximumDatabaseBytes = maximumDatabaseBytes; MinimumFreeBytes = minimumFreeBytes;
        MaximumBatchBars = maximumBatchBars; MaximumPageBars = maximumPageBars;
        MaximumSnapshotBars = maximumSnapshotBars; MaximumSourcesPerRevision = maximumSourcesPerRevision;
        MaximumRecordBytes = maximumRecordBytes; MaximumSnapshotBytes = maximumSnapshotBytes;
    }
}

internal sealed class HistoryPaths
{
    private const string Marker = "trendbot-history-root-v1\n";
    internal HistoryStorageOptions Options { get; }
    internal string Database => Path.Combine(Options.DataRoot, "market-history.sqlite");
    internal string Owner { get; }

    internal HistoryPaths(HistoryStorageOptions options, bool create, string? restoredOwner = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
        EnsureNoLinks(options.RepositoryRoot);
        EnsureNoLinks(options.DataRoot);
        string markerPath = Path.Combine(options.DataRoot, "history-root.txt");
        if (!Directory.Exists(options.DataRoot) || !File.Exists(markerPath))
        {
            if (!create) throw new IOException("History root does not exist or is not owned.");
            if (Directory.Exists(options.DataRoot) && Directory.EnumerateFileSystemEntries(options.DataRoot).Any())
                throw new IOException("A nonempty unowned History root cannot be adopted.");
            RequireSpace(options.WriteReservationBytes);
            Directory.CreateDirectory(options.DataRoot);
            string owner = restoredOwner ?? Guid.NewGuid().ToString("N");
            using FileStream marker = new(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] content = Encoding.UTF8.GetBytes(Marker + owner);
            marker.Write(content); marker.Flush(true);
        }
        EnsureNoLinks(markerPath);
        if (new FileInfo(markerPath).Length > 128) throw new InvalidDataException("Invalid History ownership marker.");
        string text = File.ReadAllText(markerPath, Encoding.UTF8);
        if (!text.StartsWith(Marker, StringComparison.Ordinal) || !Guid.TryParseExact(text[Marker.Length..], "N", out _))
            throw new InvalidDataException("Invalid History ownership marker.");
        Owner = text[Marker.Length..];
        ValidateManagedFiles();
    }

    internal static bool Overlaps(string left, string right) => Within(left, right) || Within(right, left);
    private static bool Within(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal void ValidateManagedFiles()
    {
        EnsureNoLinks(Options.DataRoot);
        foreach (string name in new[] { "history-root.txt", "writer.lock", "market-history.sqlite", "market-history.sqlite-wal", "market-history.sqlite-shm", "market-history.sqlite-journal", "research-snapshots", "backups", "archive-cache" })
            EnsureNoLinks(Path.Combine(Options.DataRoot, name));
    }

    internal string Artifact(string directory, string id, string extension, bool createDirectory)
    {
        HistoryCodec.RequireHash(id);
        ValidateManagedFiles();
        string folder = Path.Combine(Options.DataRoot, directory);
        if (createDirectory) Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, id + extension);
        EnsureNoLinks(path);
        return path;
    }

    internal void RequireSpace(long reservation)
    {
        DriveInfo drive = new(Path.GetPathRoot(Options.DataRoot)!);
        if (drive.AvailableFreeSpace < checked(Options.MinimumFreeBytes + reservation))
            throw new IOException("History free-space reserve would be violated.");
    }

    internal static void RequireOutsideOneDrive(string path)
    {
        if (path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(static part => part.Equals("OneDrive", StringComparison.OrdinalIgnoreCase) || part.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("A working History database cannot be placed in OneDrive.");
        foreach (string variable in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } synced && Overlaps(path, Path.TrimEndingDirectorySeparator(Path.GetFullPath(synced))))
                throw new IOException("A working History database cannot overlap a configured OneDrive root.");
    }

    internal static void EnsureNoLinks(string path)
    {
        string? current = Path.GetFullPath(path);
        while (current is not null)
        {
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new IOException("History paths cannot contain links or reparse points.");
            if (info is FileInfo && info.Exists) RequireSingleLink(current);
            current = Path.GetDirectoryName(current);
        }
    }

    private static void RequireSingleLink(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // Metadata-only access also works while writer.lock is held with FileShare.None.
            using SafeFileHandle handle = OpenMetadata(path, 0, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (!GetFileInformationByHandle(handle, out FileInformation information)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (information.Links != 1) throw new IOException("History files cannot be hard-linked.");
        }
        else if (OperatingSystem.IsLinux())
        {
            if (Statx(-100, path, 0x100, 4, out StatxInformation information) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if ((information.Mask & 4) == 0 || information.Links != 1) throw new IOException("History requires reliable single-link metadata.");
        }
        else throw new PlatformNotSupportedException("History physical-path validation supports Windows and Linux only.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxInformation
    {
        [FieldOffset(0)] internal uint Mask;
        [FieldOffset(16)] internal uint Links;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenMetadata(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "statx", SetLastError = true, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, out StatxInformation information);
}
