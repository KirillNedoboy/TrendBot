using System.Globalization;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;

namespace TradingBot.Desktop.ViewModels;

/// <summary>A saved model scenario, not an exchange order, fill, or additive portfolio position.</summary>
public sealed record ModelTradeRow(string SignalId, string ScenarioId, string Symbol, string Family,
    string Variant, string Version, string Mode, string Origin, string Direction, string Policy,
    string State, bool IsAlternative, string Entry, string Exit, string InitialStop, string CurrentStop,
    string Target, string Gross, string Net, string R, string Mae, string Mfe, string Duration, string Reason)
{
    public string ScenarioKind => IsAlternative ? "Альтернативный сценарий" : "Основная модель";
    public DateTimeOffset? EnteredAt { get; init; }
    public DateTimeOffset? ExitedAt { get; init; }
    public string EntryTime => DisplayText.Utc(EnteredAt);
    public string ExitTime => DisplayText.Utc(ExitedAt);
    public string Source { get; init; } = DisplayText.Unknown;
    public string ExitBasis { get; init; } = DisplayText.Unknown;
}

internal static class ModelTradeProjection
{
    internal static IReadOnlyList<ModelTradeRow> Read(DesktopJournalState journal, DateTimeOffset now)
    {
        List<ModelTradeRow> rows = [];
        string? localMarketVenue = journal.Scope == DesktopScope.Local
            && journal.FourHour?.MarketData?.StartsWith("okx", StringComparison.OrdinalIgnoreCase) == true
            ? "OKX" : null;
        foreach (var stream in journal.Streams)
        {
            var origins = ExitModelJournalProjection.DecisionOrigins(stream.View);
            var cards = stream.View.Signals.Where(c => DateTimeOffset.TryParse(c.DecisionAt, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var decision) && decision <= now).ToLookup(c => c.SignalId, StringComparer.Ordinal);
            foreach (var group in stream.View.ExitScenarios.Select(x => x.Data).GroupBy(s => s.ScenarioId, StringComparer.Ordinal))
            {
                // A conflicting identity is unknown, never arbitrarily selected as a fill.
                var versions = group.Distinct().ToArray();
                if (versions.Length != 1) continue;
                var s = versions[0];
                var matching = cards[s.SignalId].ToArray();
                if (matching.Length != 1 || s.AvailabilityTime.Value > now || s.UpdatedAt.Value > now
                    || s.EnteredAt?.Value > now || s.ExitedAt?.Value > now) continue;
                var card = matching[0];
                bool entered = ExitPresentation.HasModeledEntry(s), realized = entered && ExitPresentation.Realized(s);
                string state = State(s.State.ToString(), entered, realized, s.TerminalReason);
                string origin = ExitModelJournalProjection.ResolveOrigin(s, origins[s.SignalId]);
                decimal? net = realized ? s.NetBasePercent : null;
                decimal? risk = entered ? ExitPresentation.Risk(s.Entry, s.InitialStop) : null;
                rows.Add(new(s.SignalId, s.ScenarioId, card.Instrument, TerminalPresentation.Family(card.Family),
                    card.Family == nameof(SetupType.DonchianFlowBreakout) ? "Original Donchian Flow"
                        : card.Family == nameof(SetupType.VolatilityCompressionExpansion) ? "Original Compression" : card.Family,
                    card.FamilyAlgorithmVersion, card.ProfileVersion, origin, card.Direction.ToUpperInvariant(),
                    ExitModelJournalProjection.Name(s.PolicyKey, s.PolicyVersion), state, true,
                    DisplayText.Number(entered ? s.Entry : null), DisplayText.Number(realized ? ExitPresentation.Exit(s) : null),
                    DisplayText.Number(s.InitialStop), DisplayText.Number(s.CurrentStop), DisplayText.Number(s.Target),
                    DisplayText.Percent(realized ? s.GrossPriceReturnPercent : null), DisplayText.Percent(net),
                    Ratio(net, risk), DisplayText.Percent(entered ? s.MaximumAdversePercent : null),
                    DisplayText.Percent(entered ? s.MaximumFavorablePercent : null), Hours(entered ? s.DurationHours : null),
                    s.TerminalReason ?? s.OutcomeState)
                {
                    EnteredAt = entered ? s.EnteredAt?.Value : null,
                    ExitedAt = realized ? s.ExitedAt?.Value : null,
                    Source = (localMarketVenue ?? card.Venue) + " · journal",
                    ExitBasis = !realized ? DisplayText.Unknown : s.ExitPrice.HasValue ? "Сохранённая модельная цена"
                        : ExitPresentation.Exit(s).HasValue ? "Legacy: восстановлена из gross" : DisplayText.Unknown
                });
            }
        }
        if (journal.Scope == DesktopScope.Local && journal.FourHour is { } book)
        {
            DateTimeOffset cut = book.UpdatedUtc < now ? book.UpdatedUtc : now;
            foreach (var stream in book.Streams)
            {
                foreach (var s in FourHourJournalProjection.VisibleSignals(stream, cut))
                {
                    bool entered = s.EntryUtc.HasValue, realized = entered && s.State == "Closed";
                    string variant = s.Strategy == FourHourStrategies.Prizrak ? "Original C 1+3+4" : "Original Retest";
                    rows.Add(new(s.SignalId, s.SignalId + ":native-4h-v1", s.Symbol, s.Strategy, variant, "four-hour-book-v1",
                        "strict-v1", KnownOrigin(s.Origin), s.Side.ToUpperInvariant(), "Адаптивный SL 4h / 1d · v1",
                        State(s.State, entered, realized, s.Reason), false, DisplayText.Number(entered ? s.Limit : null),
                        DisplayText.Number(realized ? s.ExitPrice : null), DisplayText.Number(s.InitialStop),
                        DisplayText.Number(s.CurrentStop), DisplayText.Unknown, DisplayText.Percent(realized ? s.GrossPercent : null),
                        DisplayText.Percent(realized ? s.NetPercent : null),
                        Ratio(realized ? s.NetPercent : null, entered ? ExitPresentation.Risk(s.Limit, s.InitialStop) : null),
                        DisplayText.Unknown, DisplayText.Unknown,
                        Hours(s.EntryUtc is { } en && s.ExitUtc is { } ex ? (decimal)(ex - en).TotalHours : null),
                        s.Reason ?? s.State)
                    {
                        EnteredAt = s.EntryUtc,
                        ExitedAt = realized ? s.ExitUtc : null,
                        Source = "OKX · native 4h journal",
                        ExitBasis = realized ? "Сохранённая модельная цена" : DisplayText.Unknown
                    });
                    foreach (var a in FourHourJournalProjection.VisibleAlternatives(stream, cut, s))
                    {
                        bool closed = a.Status == "Closed" && a.ExitedAt.HasValue;
                        rows.Add(new(s.SignalId, s.SignalId + ":" + a.Model + ":" + a.Version, s.Symbol, s.Strategy,
                            variant, a.Version, "strict-v1", KnownOrigin(a.Origin), s.Side.ToUpperInvariant(),
                            ExitModelJournalProjection.Name(a.Model, a.Version), State(a.Status, true, closed, a.Reason), true,
                            DisplayText.Number(a.Entry), DisplayText.Number(closed ? a.ExitPrice : null),
                            DisplayText.Number(a.InitialStop), DisplayText.Unknown, DisplayText.Number(a.Target),
                            DisplayText.Percent(closed ? a.GrossPercent : null), DisplayText.Percent(closed ? a.NetPercent : null),
                            DisplayText.Number(closed ? a.NetR : null), DisplayText.Percent(a.MaePercent), DisplayText.Percent(a.MfePercent),
                            Hours(a.DurationHours), a.Reason)
                        {
                            EnteredAt = a.EnteredAt,
                            ExitedAt = closed ? a.ExitedAt : null,
                            Source = "OKX · filled-exit companion",
                            ExitBasis = closed && a.ExitPrice.HasValue ? "Сохранённая модельная цена" : DisplayText.Unknown
                        });
                    }
                }
            }
        }
        if (journal.Scope == DesktopScope.Local && journal.VariantModels is { } variantBook)
        {
            DateTimeOffset cut = variantBook.UpdatedUtc < now ? variantBook.UpdatedUtc : now;
            foreach (UnifiedVariantTrade t in variantBook.Trades)
            {
                if (t.AvailableUtc > cut) continue;
                bool entered = t.EntryUtc.HasValue && t.EntryUtc.Value <= cut;
                bool realized = entered && t.State == "Closed" && t.ExitUtc.HasValue && t.ExitUtc.Value <= cut;
                rows.Add(new(t.SignalId, t.SignalId + ":" + t.Variant, t.Symbol, t.Family, t.Variant, t.Version,
                    t.EntryKind, KnownOrigin(t.Origin), t.Side.ToUpperInvariant(), t.ExitPolicy,
                    State(t.State, entered, realized, t.Reason), false,
                    DisplayText.Number(entered ? t.EntryPrice : null),
                    DisplayText.Number(realized ? t.ExitPrice : null),
                    DisplayText.Number(t.InitialStop),
                    DisplayText.Number(t.CurrentStop),
                    DisplayText.Number(t.Target),
                    DisplayText.Percent(realized ? t.GrossPercent : null),
                    DisplayText.Percent(realized ? t.NetPercent : null),
                    DisplayText.Number(realized ? t.NetR : null),
                    DisplayText.Percent(t.MaePercent),
                    DisplayText.Percent(t.MfePercent),
                    Hours(realized ? t.DurationHours : null),
                    t.Reason)
                {
                    EnteredAt = entered ? t.EntryUtc : null,
                    ExitedAt = realized ? t.ExitUtc : null,
                    Source = "OKX · unified model",
                    ExitBasis = realized ? "Сохранённая модельная цена" : DisplayText.Unknown
                });
                foreach (FourHourExitAlternative a in t.ExitAlternatives)
                {
                    if (a.AvailableAt > cut || a.EnteredAt > cut) continue;
                    bool closed = a.Status == "Closed" && a.ExitedAt.HasValue && a.ExitedAt.Value <= cut;
                    rows.Add(new(t.SignalId, t.SignalId + ":" + a.Model + ":" + a.Version, t.Symbol, t.Family, t.Variant,
                        a.Version, t.EntryKind, KnownOrigin(a.Origin), t.Side.ToUpperInvariant(),
                        ExitModelJournalProjection.Name(a.Model, a.Version), State(a.Status, true, closed, a.Reason), true,
                        DisplayText.Number(a.Entry), DisplayText.Number(closed ? a.ExitPrice : null),
                        DisplayText.Number(a.InitialStop), DisplayText.Unknown, DisplayText.Number(a.Target),
                        DisplayText.Percent(closed ? a.GrossPercent : null), DisplayText.Percent(closed ? a.NetPercent : null),
                        DisplayText.Number(closed ? a.NetR : null), DisplayText.Percent(a.MaePercent), DisplayText.Percent(a.MfePercent),
                        Hours(closed ? a.DurationHours : null), a.Reason)
                    {
                        EnteredAt = a.EnteredAt,
                        ExitedAt = closed ? a.ExitedAt : null,
                        Source = "OKX · unified model companion",
                        ExitBasis = closed && a.ExitPrice.HasValue ? "Сохранённая модельная цена" : DisplayText.Unknown
                    });
                }
            }
        }
        return rows.GroupBy(r => (r.Source, r.ScenarioId)).Where(g => g.Distinct().Count() == 1).Select(g => g.First())
            .OrderByDescending(r => r.EnteredAt).ThenBy(r => r.SignalId, StringComparer.Ordinal).ThenBy(r => r.ScenarioId, StringComparer.Ordinal).ToArray();
    }

    private static string KnownOrigin(string? value) => value is "Live" or "History" or "Recovery" or "Replay" or "Synthetic" ? value : DisplayText.Unknown;
    private static string Ratio(decimal? net, decimal? risk) => net.HasValue && risk is > 0m
        ? (net.Value / risk.Value).ToString("0.###", CultureInfo.InvariantCulture) : DisplayText.Unknown;
    private static string Hours(decimal? hours) => hours?.ToString("0.##' ч'", CultureInfo.InvariantCulture) ?? DisplayText.Unknown;
    private static string State(string state, bool entered, bool realized, string? reason) => realized ? "Завершённые"
        : state is "Canceled" or "Cancelled" || reason is "canceled" or "cancelled" ? "Отменённые"
        : state == "Pending" || state == "Active" && !entered ? "Ожидающие исполнения"
        : state == "Active" && entered ? "Открытые"
        : state is "Rejected" or "Expired" && !entered ? "Неисполненные" : "Неизвестно";
}
