using TradingBot.Core;

namespace TradingBot.Desktop.Services;

internal static class ExitPresentation
{
    private static readonly int[] Thresholds = [1, 2, 3, 5];

    internal static string? SelectPolicy(IEnumerable<string> policies, string? preferred)
    {
        var keys = policies.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return keys.Contains(preferred, StringComparer.Ordinal) ? preferred
            : keys.Contains("trailing21", StringComparer.Ordinal) ? "trailing21" : keys.FirstOrDefault();
    }

    internal static bool Realized(SignalExitScenarioData s) => s.EnteredAt is not null && s.ExitedAt is not null
        && (s.State == SignalExitScenarioState.Closed || s.State == SignalExitScenarioState.Expired
            && s.TerminalReason == "declared-time-exit-next-open" && s.GrossPriceReturnPercent is not null);

    internal static bool CanInferLegacyExit(string key) => key is "fixed-target" or "reverse55" or "trailing21" or "obv-di" or "pivot-supertrend";

    // Legacy gross is the signed, non-leveraged price return (not Net); never substitute the candle close.
    internal static decimal? Exit(SignalExitScenarioData s) =>
        !Realized(s) || s.Entry is not > 0m ? null :
        s.ExitPrice ?? (CanInferLegacyExit(s.PolicyKey) && s.GrossPriceReturnPercent is { } gross ? s.Entry * (1m + (s.Direction == Direction.Long ? gross : -gross) / 100m) : null);

    internal static string Levels(IEnumerable<int>? reached, IEnumerable<int>? unknown)
    {
        if (reached is null) return "н/д";
        return string.Join("  ", Thresholds.Select(k =>
            $"{k}% {(reached.Contains(k) ? "✓" : unknown?.Contains(k) == true ? "?" : "—")}"));
    }

    internal static decimal? Risk(decimal? entry, decimal? stop) =>
        entry is > 0 && stop is > 0 && entry != stop ? 100m * Math.Abs(entry.Value - stop.Value) / entry.Value : null;

    internal static bool HasModeledEntry(SignalExitScenarioData s) => s.EnteredAt is not null && s.Entry is > 0m
        && s.State != SignalExitScenarioState.Rejected && s.InitialStop is > 0m
        && (s.Direction == Direction.Long ? s.Entry > s.InitialStop : s.Entry < s.InitialStop);

    internal static decimal? CommonEntry(IEnumerable<SignalExitScenarioData> alternatives)
    {
        var entries = alternatives.Where(HasModeledEntry)
            .Select(x => x.Entry).Distinct().Take(2).ToArray();
        return entries.Length == 1 ? entries[0] : null;
    }
}
