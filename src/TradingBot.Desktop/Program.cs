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

public sealed record DesktopOptions(string RepositoryRoot, bool Local)
{
    public static DesktopOptions Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string root = Directory.GetCurrentDirectory();
        bool local = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--repository" && i + 1 < args.Length) root = Path.GetFullPath(args[++i]);
            else if (args[i] == "--local") local = true;
            else throw new ArgumentException("Use --repository <checkout> and optional --local.", nameof(args));
        }
        if (!File.Exists(Path.Combine(root, "TradingBot.slnx")))
            throw new DirectoryNotFoundException("Start TrendBot Desktop from its shortcut or specify --repository.");
        return new(root, local);
    }
}
