using System.Globalization;

namespace TradingBot.Desktop.ViewModels;

/// <summary>One latest persisted scenario, never an inferred fill or a current quote.</summary>
internal sealed record ExitModelObservation(string SignalId, string Instrument, string Family, string Side, string Origin,
    string Policy, DateTimeOffset Entered, decimal Entry, decimal? InitialStop, string Status, DateTimeOffset? Exited,
    decimal? Gross, decimal? Net, decimal? Mfe, decimal? Mae, IReadOnlyList<int>? Reached,
    IReadOnlyList<int>? Indeterminate, bool AtInitialStop)
{
    public string FamilyVariant { get; init; } = "Unknown";
    public string Mode { get; init; } = "Unknown";
    public string Source { get; init; } = "Unknown";
    public bool Closed => Exited >= Entered && (Status == "Closed" || Status == "Expired" && Gross.HasValue);
    public decimal? NetR => Entry > 0 && InitialStop is > 0 && (Side == "LONG" ? InitialStop.Value < Entry : Side == "SHORT" && InitialStop.Value > Entry) && Net.HasValue
        ? Net.Value / (100m * Math.Abs(Entry - InitialStop.Value) / Entry) : null;
}

internal sealed record ExitModelFilters(string Family, string Instrument, string Side, string Policy, string Origin,
    DateTimeOffset? From, DateTimeOffset Through)
{
    public const string All = "Все";
    public bool Includes(ExitModelObservation x) => (Family == All || x.Family == Family)
        && (Instrument == All || x.Instrument == Instrument) && (Side == All || x.Side == Side)
        && (Origin == All || x.Origin == Origin) && (From is null || x.Entered >= From) && x.Entered <= Through;
}

public sealed record ExitModelStatisticRow(string Policy, string Origin, int Entries, int Closed, int KnownNet, string WinRate,
    string Gross, string Net, string ProfitFactor, string MeanR, string Mfe, string Mae, string Hours,
    string Level1, string Level2, string Level3, string Level5)
{
    public string FamilyVariant { get; init; } = "Unknown";
    public string Mode { get; init; } = "Unknown";
    public string Source { get; init; } = "Unknown";
}

internal static class ExitModelStatistics
{
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("ru-RU");
    internal static IReadOnlyList<ExitModelStatisticRow> Calculate(IReadOnlyList<ExitModelObservation> source, ExitModelFilters filter)
    {
        // Keep different entries and origins isolated even when a counterfactual outcome resolves a milestone.
        var selected = source.Where(x => x.Entry > 0 && x.Status != "Rejected" && filter.Includes(x)).ToArray();
        var selectedModels = selected.Where(x => filter.Policy == ExitModelFilters.All || x.Policy == filter.Policy)
            .GroupBy(x => (x.Policy, x.Origin, x.FamilyVariant, x.Mode, x.Source)).OrderBy(g => g.Key.Policy, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Origin, StringComparer.Ordinal).ThenBy(g => g.Key.FamilyVariant, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Mode, StringComparer.Ordinal).ThenBy(g => g.Key.Source, StringComparer.Ordinal);
        var evidence = selected.ToLookup(x => (x.SignalId, x.Origin, x.Entered, x.Entry, x.InitialStop, x.Side, x.Instrument, x.FamilyVariant, x.Mode, x.Source));
        List<ExitModelStatisticRow> result = [];
        foreach (var model in selectedModels)
        {
            // Adapters expose latest snapshots. Refuse conflicting duplicate identities instead of picking one.
            var entries = model.GroupBy(x => (x.SignalId, x.Origin)).Where(g => g.All(x => Equivalent(g.First(), x))).Select(g => g.First()).ToArray();
            var closed = entries.Where(x => x.Closed && x.Exited <= filter.Through).ToArray();
            var nets = closed.Where(x => x.Net.HasValue).Select(x => x.Net!.Value).ToArray();
            decimal gains = nets.Where(n => n > 0).Sum(), losses = -nets.Where(n => n < 0).Sum();
            string level(int threshold)
            {
                int known = 0, hit = 0;
                foreach (var entry in entries)
                {
                    bool yes = false, no = false;
                    foreach (var alt in evidence[(entry.SignalId, entry.Origin, entry.Entered, entry.Entry, entry.InitialStop, entry.Side, entry.Instrument, entry.FamilyVariant, entry.Mode, entry.Source)])
                    {
                        if (alt.Reached is null || alt.Indeterminate is null) continue;
                        if (alt.Reached.Contains(threshold)) yes = true;
                        else if (alt.AtInitialStop && alt.Closed && !alt.Indeterminate.Contains(threshold)) no = true;
                    }
                    if (yes == no) continue; // unknown, ambiguous, contradictory, or still under observation
                    known++; if (yes) hit++;
                }
                return Rate(hit, known);
            }
            result.Add(new(model.Key.Policy, model.Key.Origin, entries.Length, closed.Length, nets.Length, Rate(nets.Count(n => n > 0), nets.Length),
                Mean(closed.Select(x => x.Gross)), Mean(closed.Select(x => x.Net)),
                losses > 0 ? Number(gains / losses) : gains > 0 ? "∞" : "—", Mean(closed.Select(x => x.NetR)),
                Mean(closed.Select(x => x.Mfe)), Mean(closed.Select(x => x.Mae)),
                Mean(closed.Select(x => (decimal?)(x.Exited!.Value - x.Entered).Ticks / TimeSpan.TicksPerHour)),
                level(1), level(2), level(3), level(5))
            { FamilyVariant = model.Key.FamilyVariant, Mode = model.Key.Mode, Source = model.Key.Source });
        }
        return result;
    }
    private static bool Equivalent(ExitModelObservation a, ExitModelObservation b) =>
        ReferenceEquals(a, b) || (a with { Reached = null, Indeterminate = null }) == (b with { Reached = null, Indeterminate = null })
        && SameLevels(a.Reached, b.Reached) && SameLevels(a.Indeterminate, b.Indeterminate);

    private static bool SameLevels(IReadOnlyList<int>? a, IReadOnlyList<int>? b) =>
        ReferenceEquals(a, b) || a is not null && b is not null && a.SequenceEqual(b);
    private static string Number(decimal value) => value.ToString("0.##", Culture);
    private static string Mean(IEnumerable<decimal?> values) => values.Average() is decimal v ? Number(v) : "—";
    private static string Rate(int yes, int known) => known == 0 ? "—" : $"{Number(100m * yes / known)}% ({yes}/{known})";
}
