using System.Reflection;

namespace TradingBot.Desktop;

internal static class BuildInfo
{
    public static string InformationalVersion =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
        ?? "Unknown";
}
