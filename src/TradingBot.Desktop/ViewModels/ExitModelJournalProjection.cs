using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.ViewModels;

internal static class ExitModelJournalProjection
{
    internal static IReadOnlyList<ExitModelObservation> Read(DesktopJournalState journal, DateTimeOffset now)
    {
        List<ExitModelObservation> list = [];
        foreach (var stream in journal.Streams)
        {
            var cards = stream.View.Signals.ToLookup(c => c.SignalId, StringComparer.Ordinal);
            var origins = DecisionOrigins(stream.View);
            foreach (var view in stream.View.ExitScenarios)
            {
                var s = view.Data;
                if (s.EnteredAt is null || s.Entry is not > 0 || s.AvailabilityTime.Value > now || s.EnteredAt.Value > now) continue;
                var matches = cards[s.SignalId].ToArray();
                if (matches.Length != 1) continue;
                var card = matches[0];
                string origin = ResolveOrigin(s, origins[s.SignalId]);
                list.Add(new(s.SignalId, card.Instrument, TerminalPresentation.Family(card.Family),
                    s.Direction.ToString().ToUpperInvariant(), NormalizeOrigin(origin), Name(s.PolicyKey, s.PolicyVersion),
                    s.EnteredAt.Value, s.Entry.Value, s.InitialStop, s.State.ToString(), s.ExitedAt?.Value,
                    s.GrossPriceReturnPercent, s.NetBasePercent, s.MaximumFavorablePercent, s.MaximumAdversePercent,
                    s.ReachedPercent, s.UnknownPercent, Stopped(s.TerminalReason))
                {
                    FamilyVariant = card.Family + " · " + card.FamilyAlgorithmVersion,
                    Mode = card.ProfileVersion,
                    Source = journal.Scope + " · " + card.Venue + " · journal"
                });
            }
        }
        if (journal.FourHour is not { } book) return list;
        DateTimeOffset cut = book.UpdatedUtc < now ? book.UpdatedUtc : now;
        foreach (var series in book.Streams)
        {
            var signals = FourHourJournalProjection.VisibleSignals(series, cut).ToLookup(x => x.SignalId, StringComparer.Ordinal);
            foreach (var s in signals.SelectMany(g => g))
            {
                if (s.EntryUtc is not { } entered || s.Limit <= 0m) continue;
                list.Add(new(s.SignalId, s.Symbol, s.Strategy, s.Side.ToUpperInvariant(), NormalizeOrigin(s.Origin),
                    "Адаптивный SL 4h / 1d · v1", entered, s.Limit, s.InitialStop, s.State, s.ExitUtc,
                    s.GrossPercent, s.NetPercent, null, null, null, null, false)
                { FamilyVariant = s.Strategy + " · original", Mode = "strict-v1", Source = "Local · OKX · native 4h journal" });
            }
            var through = series.SourceCloseUtc is { } source && source < cut ? source : cut;
            foreach (var a in series.ExitAlternatives)
            {
                var candidates = signals[a.SignalId].ToArray();
                if (candidates.Length != 1 || candidates[0].EntryUtc is null || a.Entry is not > 0 || a.EnteredAt > through ||
                    a.AvailableAt == default || a.AvailableAt > cut || a.ExitedAt > through || a.MarkedAt > through) continue;
                var s = candidates[0];
                list.Add(new(s.SignalId, s.Symbol, s.Strategy, s.Side.ToUpperInvariant(), NormalizeOrigin(a.Origin),
                    Name(a.Model, a.Version), a.EnteredAt, a.Entry, a.InitialStop, a.Status, a.ExitedAt, a.GrossPercent,
                    a.NetPercent, a.MfePercent, a.MaePercent, a.ReachedPercent, a.UnknownPercent, Stopped(a.Reason))
                { FamilyVariant = s.Strategy + " · original", Mode = "strict-v1", Source = "Local · OKX · native 4h journal" });
            }
        }
        if (journal.VariantModels is { } variantBook)
        {
            DateTimeOffset vCut = variantBook.UpdatedUtc < now ? variantBook.UpdatedUtc : now;
            foreach (UnifiedVariantTrade t in variantBook.Trades)
            {
                if (t.EntryUtc is not { } entered || t.EntryPrice is not > 0m || t.AvailableUtc > vCut || entered > vCut) continue;
                string fv = t.Family + " · " + t.Variant;
                list.Add(new(t.SignalId, t.Symbol, t.Family, t.Side.ToUpperInvariant(), NormalizeOrigin(t.Origin),
                    t.ExitPolicy + " · " + t.Version, entered, t.EntryPrice.Value, t.InitialStop, t.State, t.ExitUtc,
                    t.GrossPercent, t.NetPercent, t.MfePercent, t.MaePercent, null, null, Stopped(t.Reason))
                { FamilyVariant = fv, Mode = t.EntryKind, Source = "Local · OKX · unified model" });
                foreach (FourHourExitAlternative a in t.ExitAlternatives)
                {
                    if (a.Entry is not > 0m || a.EnteredAt > vCut || a.AvailableAt > vCut || a.ExitedAt > vCut) continue;
                    list.Add(new(t.SignalId, t.Symbol, t.Family, t.Side.ToUpperInvariant(), NormalizeOrigin(a.Origin),
                        Name(a.Model, a.Version), a.EnteredAt, a.Entry, a.InitialStop, a.Status, a.ExitedAt,
                        a.GrossPercent, a.NetPercent, a.MfePercent, a.MaePercent, a.ReachedPercent, a.UnknownPercent, Stopped(a.Reason))
                    { FamilyVariant = fv, Mode = t.EntryKind, Source = "Local · OKX · unified model" });
                }
            }
        }
        return list;
    }

    private static string NormalizeOrigin(string? value) => value is "Live" or "History" or "Recovery" or "Replay" or "Synthetic" ? value : "Unknown";
    internal static ILookup<string, string> DecisionOrigins(SignalOnlyJournalView view) => view.Diagnostics
        .SelectMany(d => d.EntryEvaluations ?? []).Where(e => e.SignalId is not null && e.Status == "Confirmed")
        .ToLookup(e => e.SignalId!, e => e.IsRecovery ? "Recovery" : "Live", StringComparer.Ordinal);

    internal static string ResolveOrigin(SignalExitScenarioData scenario, IEnumerable<string> decisionOrigins)
    {
        var known = decisionOrigins.Distinct(StringComparer.Ordinal).Take(2).ToArray();
        // A live decision does not prove the subsequent modeled fill path was live.
        return NormalizeOrigin(scenario.FilledExitRecoveryObserved is true ? "Recovery" : scenario.FilledExitOrigin
            ?? (known.Length == 1 && known[0] == "Recovery" ? "Recovery" : "Unknown"));
    }

    private static bool Stopped(string? reason) => reason is "gap-through-initial-stop" or "initial-stop-intrabar" or "initial-stop-during-passive-fill-hour";
    internal static string Name(string policy, string version) => (policy switch
    {
        "fixed-tp-1pct" => "TP 1%",
        "fixed-tp-2pct" => "TP 2%",
        "fixed-tp-3pct" => "TP 3%",
        "fixed-tp-5pct" => "TP 5%",
        "time-exit-48h" => "Выход через 48 ч",
        "fixed-target" => "Структурный TP",
        "trailing21" => "Трейлинг 21",
        "reverse55" => "Обратный пробой 55",
        _ => policy
    }) + " · " + version;
}
