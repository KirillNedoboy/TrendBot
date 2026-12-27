using System.Globalization;
using TradingBot.Core;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.ViewModels;

public sealed record StrategyPerformance(string Family, string Timeframe, string Sample, string Policy,
    int Signals, int Completed, decimal? NetPoints, decimal? DrawdownPoints)
{
    public string Net => NetPoints?.ToString("+0.0000;-0.0000;0.0000", CultureInfo.InvariantCulture) ?? "нет данных";
    public string Drawdown => DrawdownPoints?.ToString("0.0000", CultureInfo.InvariantCulture) ?? "нет данных";
    public string NetBrush => NetPoints switch { > 0 => "#6BC5A8", < 0 => "#E58B88", _ => "#C8D1DD" };

    internal const string Observed = "Наблюдения", Recovery = "Восстановление", History = "История";
    internal const string Donchian = "Donchian", Compression = "Compression / Expansion";
    internal static readonly string[] Families = [Donchian, Compression, FourHourStrategies.Prizrak, FourHourStrategies.Retest];

    private sealed record Outcome(string Id, DateTimeOffset Closed, decimal Net);

    internal static IReadOnlyList<StrategyPerformance> Project(DesktopJournalState journal, IReadOnlyList<SignalRow> signals)
    {
        if (journal.Scope != DesktopScope.Local) return [];
        var exits = journal.Streams.SelectMany(s => s.View.ExitScenarios).Select(s => s.Data)
            .DistinctBy(e => e.ScenarioId).ToLookup(e => e.SignalId, StringComparer.Ordinal);
        List<StrategyPerformance> result = [], alternatives = [];
        foreach (string sample in new[] { Observed, Recovery, History })
            foreach (string family in Families)
            {
                var streams = signals.Where(r => r.Family == family && r.Sample == sample && !r.IsContinuation)
                    .GroupBy(r => r.Timeframe).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
                bool fourHour = family is FourHourStrategies.Prizrak or FourHourStrategies.Retest;
                string primaryTimeframe = fourHour ? "4h" : "1h";
                if (sample == Observed && !streams.Any(s => s.Key == primaryTimeframe))
                    result.Add(new(family, primaryTimeframe, sample, "—", 0, 0, null, null));
                foreach (var stream in streams)
                {
                    if (fourHour)
                    {
                        var closed = stream.Select(r => r.FourHour)
                            .OfType<FourHourSignal>()
                            .Where(s => s is { State: "Closed", EntryUtc: not null, ExitUtc: not null, NetPercent: not null })
                            .Select(s => new Outcome(s.SignalId, s.ExitUtc!.Value, s.NetPercent!.Value));
                        result.Add(Summarize(family, stream.Key, sample, "Динамический SL · 4h / 1d", stream.Count(), closed));
                        continue;
                    }
                    var policies = stream.SelectMany(r => exits[r.SignalId])
                        .GroupBy(e => (e.PolicyKey, e.PolicyVersion))
                        .OrderBy(g => g.Key.PolicyKey, StringComparer.Ordinal)
                        .ThenBy(g => g.Key.PolicyVersion, StringComparer.Ordinal).ToArray();
                    // Both hourly families register fixed-target as a common control. Keep other
                    // versions and exits visible below the four strategies, never pool their returns.
                    var primary = stream.Key == primaryTimeframe ? result : alternatives;
                    if (policies.Length == 0)
                        primary.Add(new(family, stream.Key, sample, "—", stream.Count(), 0, null, null));
                    foreach (var policy in policies)
                    {
                        // A timed exit on the hourly path is Expired, with an entry and a modeled net return.
                        var closed = policy.Where(e => e is
                        {
                            State: SignalExitScenarioState.Closed or SignalExitScenarioState.Expired,
                            EnteredAt: not null, ExitedAt: not null, NetBasePercent: not null
                        })
                            .Select(e => new Outcome(e.SignalId, e.ExitedAt!.Value, e.NetBasePercent!.Value));
                        var rows = policy.Key.PolicyKey == "fixed-target" ? primary : alternatives;
                        rows.Add(Summarize(family, stream.Key, sample, $"{policy.Key.PolicyKey} · {policy.Key.PolicyVersion}", policy.Count(), closed));
                    }
                }
            }
        result.AddRange(alternatives);
        return result;
    }

    private static StrategyPerformance Summarize(string family, string timeframe, string sample, string policy,
        int signals, IEnumerable<Outcome> closed)
    {
        decimal sum = 0, peak = 0, drawdown = 0;
        int completed = 0;
        foreach (Outcome outcome in closed.OrderBy(o => o.Closed).ThenBy(o => o.Id, StringComparer.Ordinal))
        {
            sum += outcome.Net;
            peak = Math.Max(peak, sum);
            drawdown = Math.Max(drawdown, peak - sum);
            completed++;
        }
        return new(family, timeframe, sample, policy, signals, completed, completed == 0 ? null : sum, completed == 0 ? null : drawdown);
    }
}
