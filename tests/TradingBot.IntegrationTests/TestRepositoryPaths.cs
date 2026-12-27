using System.Reflection;

namespace TradingBot.IntegrationTests;

internal static class TestRepositoryPaths
{
    public static string FindRoot()
    {
        string? metadataRoot = typeof(TestRepositoryPaths).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(static attribute => attribute.Key == "RepositoryRoot")
            ?.Value;
        if (!string.IsNullOrWhiteSpace(metadataRoot)
            && File.Exists(Path.Combine(metadataRoot, "TradingBot.slnx")))
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(metadataRoot));
        }

        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            DirectoryInfo? directory = new(start);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "TradingBot.slnx")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing TradingBot.slnx.");
    }
}
