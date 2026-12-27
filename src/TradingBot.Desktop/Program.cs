using System.Security.Cryptography;
using System.Text;
using Avalonia;

namespace TradingBot.Desktop;

internal static class Program
{
    public static DesktopOptions Options { get; private set; } = new(Directory.GetCurrentDirectory(), false);

    [STAThread]
    public static void Main(string[] args)
    {
        Options = DesktopOptions.Parse(args);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime([]);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}

public sealed record DesktopOptions(string RepositoryRoot, bool Local, bool AttachReadOnly = false)
{
    public string? AttachSettingsRoot
    {
        get
        {
            if (!AttachReadOnly) return null;
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RepositoryRoot));
            if (OperatingSystem.IsWindows()) root = root.ToUpperInvariant();
            string identity = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(root)));
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrendBot", "Desktop", "read-only-attach", identity);
        }
    }

    public static DesktopOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string root = Directory.GetCurrentDirectory();
        bool local = false, attachReadOnly = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--repository" && i + 1 < args.Length) root = Path.GetFullPath(args[++i]);
            else if (args[i] == "--local") local = true;
            else if (args[i] == "--attach-read-only") attachReadOnly = true;
            else throw new ArgumentException("Use --repository <checkout> and optional --local or --local --attach-read-only.", nameof(args));
        }
        if (attachReadOnly && !local)
            throw new ArgumentException("--attach-read-only requires --local.", nameof(args));
        if (!File.Exists(Path.Combine(root, "TradingBot.slnx")))
            throw new DirectoryNotFoundException("Start TrendBot Desktop from its shortcut or specify --repository.");
        return new(root, local, attachReadOnly);
    }
}
