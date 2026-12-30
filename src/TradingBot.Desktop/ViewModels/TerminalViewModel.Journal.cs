using System.Globalization;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.ViewModels;

public sealed partial class TerminalViewModel
{
    private readonly IDesktopJournalReader _journalReader;
    private readonly IDesktopHistoryService _history;
    private DesktopJournalState _journal = DesktopJournalState.Empty(DesktopScope.Experiment);
    private string? _journalFingerprint;
    private DateTimeOffset _fourHourCut, _expectedSourceHour;
    private IReadOnlyList<SignalRow> _hourlyRows = [];
    private bool _applyingSignalRows;
    private DesktopFrame? _chartFrame;
    private const string ChartlessHistoryMessage = "Display history disabled; committed journal snapshot is used.";
    private string _signalSymbol = "Все", _signalTimeframe = "Все", _signalStrategy = "Все", _signalStatus = "Все";
    private int _acknowledgedEntries, _entryCount, _acknowledgedEvents, _outboxEvents, _integrityIssues;

    public AsyncCommand LoadOlderCommand { get; }
    public AsyncCommand LatestHistoryCommand { get; }
    public AsyncCommand OpenSignalChartCommand { get; }
    public IReadOnlyList<string> SignalSymbols { get; private set; } = ["Все", .. Symbols];
    public IReadOnlyList<string> SignalTimeframes => IsReadOnly ? ["Все", "30m", "1h"] : ["Все", "30m", "1h", "4h"];
    private static readonly string[] ReadOnlyFamilies = ["Donchian", "Failed Breakout Reclaim"];
    public IReadOnlyList<string> SignalStrategies { get; private set; } = ["Все", .. ReadOnlyFamilies];
    public IReadOnlyList<string> SignalStatuses { get; } = ["Все", "Candidate", "Pending", "Active", "Closed", "Expired", "Rejected", "Ambiguous", "Unknown", "Mixed"];
    public IReadOnlyList<string> SignalSamples { get; } = ["Все", StrategyPerformance.Observed, StrategyPerformance.Recovery, StrategyPerformance.History, "Кандидаты · происхождение Unknown"];
    private string _signalSample = "Все";
    public string SignalSample { get => _signalSample; set { if (value is not null && Set(ref _signalSample, value)) FilterSignals(); } }
    public string SignalSymbol { get => _signalSymbol; set { if (value is not null && Set(ref _signalSymbol, value)) FilterSignals(); } }
    public string SignalTimeframe { get => _signalTimeframe; set { if (value is not null && Set(ref _signalTimeframe, value)) FilterSignals(); } }
    public string SignalStrategy { get => _signalStrategy; set { if (value is not null && Set(ref _signalStrategy, value)) FilterSignals(); } }
    public string SignalStatus { get => _signalStatus; set { if (value is not null && Set(ref _signalStatus, value)) FilterSignals(); } }
    public IReadOnlyList<SignalRow> VisibleSignals { get; private set; } = [];
    public IReadOnlyList<StreamHealthRow> StreamHealth { get; private set; } = [];
    public DesktopFrame? ChartFrame
    {
        get => _chartFrame;
        private set
        {
            if (Set(ref _chartFrame, value))
            {
                Raise(nameof(SnapshotText)); Raise(nameof(HistoryText)); Raise(nameof(CompactIntegrityText)); Raise(nameof(IntegrityBadges));
                Raise(nameof(HistoryReadiness)); Raise(nameof(TechnicalDiagnosticsText)); Raise(nameof(SignalInspectorText)); Raise(nameof(SignalInspectorDetailsText)); Raise(nameof(SignalInspector));
                NotifyCommands();
            }
        }
    }
    public bool IsHistoryBusy { get; }
    public string HistoryText => ChartFrame?.FourHour is not null
        ? $"{HistoryReadiness} · закрытие {DisplayText.Utc(ChartFrame.LastClosedAt)} UTC"
        : ChartlessHistoryMessage;
    public string SignalSummary => $"Все инструменты: {Signals.Count} Signal ID · "
        + (_showCandidates || _candidateRows.Count == 0
            ? $"кандидатов {_candidateRows.Count}"
            : $"архив кандидатов {_candidateRows.Count} (скрыт)")
        + $" · показано {VisibleUnifiedSignals.Count} · входы Telegram Ack {_acknowledgedEntries}/{_entryCount} · события Ack {_acknowledgedEvents}/{_outboxEvents}"
        + (_integrityIssues == 0 ? "" : $" · несогласованных связей: {_integrityIssues}")
        + (_journal.DeliveryError is null ? "" : " · Telegram receipt: Unknown");
    public string SignalInspectorDetailsText => SelectedSignal switch
    {
        null => "Выберите сигнал в таблице; новые значения не рассчитываются.",
        { IsCandidate: true } => SignalInspectorText,
        { VariantTrade: not null } or { FourHour: not null } => SignalLifecycle,
        _ => SignalInspectorText
    };

    public string SignalInspectorText
    {
        get
        {
            if (SelectedSignal is not { } row) return "Выберите сигнал в таблице; новые значения не рассчитываются.";
            if (row.IsCandidate) return $"Candidate ID: {row.SignalId}\n{row.Source} · {row.Mode} · {row.Variant}\n"
                + $"Доступен {DisplayText.Utc(row.AvailableAt)} UTC · {row.Reason}";
            if (row.VariantTrade is not null)
            {
                SignalInspectorView inspector = SignalInspector;
                return string.Join(Environment.NewLine, new[] { inspector.Headline, inspector.StatusMessage }.Concat(inspector.Lifecycle));
            }
            if (row.FourHour is not null)
            {
                SignalInspectorView inspector = SignalInspector;
                return string.Join(Environment.NewLine, new[] { inspector.Headline, inspector.StatusMessage }.Concat(inspector.Lifecycle));
            }
            if (CurrentFrame is not { } frame || frame.Selection.Symbol != row.Symbol || frame.Selection.Timeframe != row.Timeframe)
                return "Journal выбранного потока загружается; пока доступны только сохранённые поля строки.";
            SignalOnlySignalCard? signal = frame.View.Signals.FirstOrDefault(item => item.SignalId == row.SignalId);
            if (signal is null || frame.CapturedAt is not { } cut
                || !DateTimeOffset.TryParse(signal.DecisionAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset decision)
                || decision > cut) return "Достоверный snapshot выбранного сигнала недоступен на этом cut.";
            SignalScenarioEvent[] events = frame.Snapshot.ScenarioEvents.Where(e => e.SignalId == row.SignalId
                    && e.EventTime.Value <= cut && e.AvailabilityTime.Value <= cut)
                .OrderBy(e => e.AvailabilityTime.Value).ThenBy(e => e.StableSequence).ToArray();
            SignalExitScenarioData[] snapshots = events.Where(e => e.ExitScenario is not null)
                .Select(e => e.ExitScenario!).Concat(frame.View.ExitScenarios.Select(x => x.Data)
                    .Where(x => x.SignalId == row.SignalId && x.UpdatedAt.Value <= cut && x.AvailabilityTime.Value <= cut))
                .OrderBy(x => x.AvailabilityTime.Value).ThenBy(x => x.StableSequence).ToArray();
            decimal? initialStop = snapshots.FirstOrDefault()?.InitialStop ?? signal.PriceLevels.StopLoss;
            SignalExitScenarioData[] distinctScenarios = snapshots.GroupBy(s => s.ScenarioId, StringComparer.Ordinal).Select(group => group.Last()).ToArray();
            string? selectedPolicyKey = SelectedInspectorScenario?.Policy
                ?? ExitPresentation.SelectPolicy(distinctScenarios.Select(static s => s.PolicyKey), _preferredPolicy);
            SignalExitScenarioData? selectedSnapshot = selectedPolicyKey is null
                ? null
                : distinctScenarios.FirstOrDefault(s => StringComparer.Ordinal.Equals(s.PolicyKey, selectedPolicyKey));
            var decisionOrigins = ExitModelJournalProjection.DecisionOrigins(frame.View);
            string fallbackDecisionOrigin = decisionOrigins[signal.SignalId].Distinct(StringComparer.Ordinal).ToArray() is [var singleOrigin]
                ? singleOrigin : "Unknown";
            string originLabel = FormatOriginLabel(selectedSnapshot is not null
                ? ExitModelJournalProjection.ResolveOrigin(selectedSnapshot, decisionOrigins[signal.SignalId])
                : fallbackDecisionOrigin);
            string venueLabel = TerminalPresentation.DisplayVenue(signal.Venue,
                frame.ClosedCandleVenue ?? (_journal.Scope == DesktopScope.Local ? _journal.FourHour?.MarketData : null));
            List<string> lines =
            [
                $"{signal.Direction.ToUpperInvariant()} · {signal.Instrument} · {venueLabel} · {signal.SetupTimeframe} · {signal.Family} · {originLabel}",
                $"Цена сигнала {DisplayText.Number(signal.ReferencePrice.Price)} · Entry {DisplayText.Number(ExitPresentation.CommonEntry(snapshots))} · Initial SL {DisplayText.Number(initialStop)} · TP1 {DisplayText.Number(signal.PriceLevels.TakeProfit1)} · TP2 {DisplayText.Number(signal.PriceLevels.TakeProfit2)}"
            ];
            decimal? target = selectedSnapshot?.Target ?? signal.PriceLevels.TakeProfit1 ?? signal.PriceLevels.TakeProfit2;
            decimal? rrEntry = selectedSnapshot is not null && ExitPresentation.HasModeledEntry(selectedSnapshot)
                ? selectedSnapshot.Entry
                : ExitPresentation.CommonEntry(snapshots);
            decimal? rrStop = selectedSnapshot?.InitialStop ?? initialStop;
            if (rrEntry is { } entry && rrStop is { } initial && target is { } takeProfit)
            {
                decimal risk = Math.Abs(entry - initial), reward = Math.Abs(takeProfit - entry);
                bool directional = signal.Direction.Equals("Long", StringComparison.OrdinalIgnoreCase)
                    ? initial < entry && takeProfit > entry
                    : signal.Direction.Equals("Short", StringComparison.OrdinalIgnoreCase) && initial > entry && takeProfit < entry;
                lines.Add($"R:R geometry {(directional && risk > 0 ? (reward / risk).ToString("0.00", CultureInfo.InvariantCulture) : "Unknown")}");
            }
            else lines.Add("R:R geometry Unknown");
            Dictionary<string, decimal?> previousStops = new(StringComparer.Ordinal);
            foreach (SignalScenarioEvent item in events.Where(e => e.ExitScenario is not null))
            {
                SignalExitScenarioData scenario = item.ExitScenario!;
                if (!previousStops.TryGetValue(scenario.ScenarioId, out decimal? previous) || previous != scenario.CurrentStop)
                    lines.Add($"SL history · {DisplayText.Utc(item.AvailabilityTime.Value)} · {scenario.PolicyKey} · {DisplayText.Number(scenario.CurrentStop)}");
                previousStops[scenario.ScenarioId] = scenario.CurrentStop;
            }
            foreach (SignalExitScenarioData scenario in distinctScenarios)
            {
                string pnlText = ExitPresentation.Realized(scenario)
                    ? $"Realized Net {DisplayText.CompactPercent(scenario.NetBasePercent)}"
                    : scenario.State == SignalExitScenarioState.Active
                        ? $"Mark (нереал.) {DisplayText.CompactPercent(scenario.MarkGrossPercent)}"
                        : "Result n/a";
                lines.Add($"{scenario.PolicyKey} · {pnlText} · Initial SL {DisplayText.Number(scenario.InitialStop)} · Current SL {DisplayText.Number(scenario.CurrentStop)} · TP {DisplayText.Number(scenario.Target)} · MFE {DisplayText.Percent(scenario.MaximumFavorablePercent)} · MAE {DisplayText.Percent(scenario.MaximumAdversePercent)} · {HumanizeReason(scenario.TerminalReason ?? scenario.OutcomeState)}");
            }
            lines.Add("Lifecycle · " + (events.Length == 0 ? "Unknown: нет доступных событий" : string.Join(" → ", events
                .Select(e => $"{DisplayText.Utc(e.AvailabilityTime.Value)} {e.Kind}"
                    + (string.IsNullOrWhiteSpace(e.ReasonCode) ? string.Empty : " · " + e.ReasonCode)))));
            return string.Join(Environment.NewLine, lines);
        }
    }

    public SignalInspectorView SignalInspector
    {
        get
        {
            static SignalInspectorView Empty(string message, string? signalId = null) =>
                new(false, "Инспектор сигнала", "#C8D1DD", signalId ?? string.Empty,
                    DisplayText.Unknown, DisplayText.Unknown, DisplayText.Unknown, DisplayText.Unknown, DisplayText.Unknown,
                    message, [], [], []);
            if (SelectedSignal is not { } row) return Empty("Выберите сигнал в таблице; новые значения не рассчитываются.");
            if (row.IsCandidate) return new(true, $"Кандидат · {row.Symbol} · {row.Variant}", row.DirectionBrush,
                row.SignalId, DisplayText.Unknown, row.Stop, DisplayText.Unknown, DisplayText.Unknown, DisplayText.Unknown,
                row.Reason, [], [], [$"Наблюдение {row.Time} UTC; подтверждённого Signal ID, ордера, fill и позиции нет."]);
            if (row.VariantTrade is { } vt)
                return InspectVariantTrade(row, vt);
            if (row.FourHour is not null)
                return ChartFrame is { FourHour: not null } chart && chart.Selection == Selection
                    && row.Symbol == chart.Selection.Symbol && row.Timeframe == chart.Selection.Timeframe
                    && FourHourJournalProjection.VisibleSignals(chart).FirstOrDefault(s => s.SignalId == row.SignalId) is { } saved
                    ? InspectFourHour(row, saved, chart) : Empty("Нет доступного среза выбранного сигнала 4h.", row.SignalId);
            if (CurrentFrame is not { } frame || frame.Selection.Symbol != row.Symbol || frame.Selection.Timeframe != row.Timeframe)
                return Empty("Journal выбранного потока загружается; пока доступны только сохранённые поля строки.", row.SignalId);
            SignalOnlySignalCard? signal = frame.View.Signals.FirstOrDefault(item => item.SignalId == row.SignalId);
            if (signal is null || frame.CapturedAt is not { } cut
                || !DateTimeOffset.TryParse(signal.DecisionAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset decision)
                || decision > cut) return Empty("Достоверный snapshot выбранного сигнала недоступен на этом cut.", row.SignalId);
            SignalScenarioEvent[] events = frame.Snapshot.ScenarioEvents.Where(e => e.SignalId == row.SignalId
                    && e.EventTime.Value <= cut && e.AvailabilityTime.Value <= cut)
                .OrderBy(e => e.AvailabilityTime.Value).ThenBy(e => e.StableSequence).ToArray();
            SignalExitScenarioData[] snapshots = events.Where(e => e.ExitScenario is not null)
                .Select(e => e.ExitScenario!).Concat(frame.View.ExitScenarios.Select(x => x.Data)
                    .Where(x => x.SignalId == row.SignalId && x.UpdatedAt.Value <= cut && x.AvailabilityTime.Value <= cut))
                .OrderBy(x => x.AvailabilityTime.Value).ThenBy(x => x.StableSequence).ToArray();
            decimal? initialStop = snapshots.FirstOrDefault()?.InitialStop ?? signal.PriceLevels.StopLoss;
            SignalExitScenarioData[] distinctScenarios = snapshots
                .GroupBy(s => s.ScenarioId, StringComparer.Ordinal)
                .Select(group => group.Last())
                .ToArray();
            string? selectedPolicyKey = SelectedInspectorScenario?.Policy
                ?? ExitPresentation.SelectPolicy(distinctScenarios.Select(static s => s.PolicyKey), _preferredPolicy);
            SignalExitScenarioData? selectedSnapshot = selectedPolicyKey is null
                ? null
                : distinctScenarios.FirstOrDefault(s => StringComparer.Ordinal.Equals(s.PolicyKey, selectedPolicyKey));
            var decisionOrigins = ExitModelJournalProjection.DecisionOrigins(frame.View);
            string fallbackDecisionOrigin = decisionOrigins[signal.SignalId].Distinct(StringComparer.Ordinal).ToArray() is [var singleOrigin]
                ? singleOrigin : "Unknown";
            string originLabel = FormatOriginLabel(selectedSnapshot is not null
                ? ExitModelJournalProjection.ResolveOrigin(selectedSnapshot, decisionOrigins[signal.SignalId])
                : fallbackDecisionOrigin);
            decimal? target = selectedSnapshot?.Target ?? signal.PriceLevels.TakeProfit1 ?? signal.PriceLevels.TakeProfit2;
            decimal? rrEntry = selectedSnapshot is not null && ExitPresentation.HasModeledEntry(selectedSnapshot)
                ? selectedSnapshot.Entry
                : ExitPresentation.CommonEntry(snapshots);
            decimal? rrStop = selectedSnapshot?.InitialStop ?? initialStop;
            string riskReward = DisplayText.Unknown;
            if (rrEntry is { } entry && rrStop is { } initial && target is { } takeProfit)
            {
                decimal risk = Math.Abs(entry - initial), reward = Math.Abs(takeProfit - entry);
                bool directional = signal.Direction.Equals("Long", StringComparison.OrdinalIgnoreCase)
                    ? initial < entry && takeProfit > entry
                    : signal.Direction.Equals("Short", StringComparison.OrdinalIgnoreCase) && initial > entry && takeProfit < entry;
                if (directional && risk > 0) riskReward = (reward / risk).ToString("0.00", CultureInfo.InvariantCulture);
            }
            List<string> stopHistory = [];
            Dictionary<string, decimal?> previousStops = new(StringComparer.Ordinal);
            foreach (SignalScenarioEvent item in events.Where(e => e.ExitScenario is not null))
            {
                SignalExitScenarioData scenario = item.ExitScenario!;
                if (!previousStops.TryGetValue(scenario.ScenarioId, out decimal? previous) || previous != scenario.CurrentStop)
                    stopHistory.Add($"{DisplayText.Utc(item.AvailabilityTime.Value)} · {scenario.PolicyKey} → {DisplayText.Price(scenario.CurrentStop)}");
                previousStops[scenario.ScenarioId] = scenario.CurrentStop;
            }
            SignalInspectorScenarioRow[] scenarios = distinctScenarios
                .Select(s => new SignalInspectorScenarioRow(
                    s.PolicyKey,
                    DisplayText.Price(s.InitialStop),
                    DisplayText.Price(s.CurrentStop),
                    DisplayText.Price(s.Target),
                    DisplayText.CompactPercent(s.MaximumFavorablePercent),
                    DisplayText.CompactPercent(s.MaximumAdversePercent),
                    HumanizeReason(s.TerminalReason ?? s.OutcomeState))
                {
                    Entry = DisplayText.Price(ExitPresentation.HasModeledEntry(s) ? s.Entry : null),
                    Exit = DisplayText.Price(ExitPresentation.Exit(s)),
                    State = s.State.ToString(),
                    Gross = DisplayText.CompactPercent(ExitPresentation.Realized(s) ? s.GrossPriceReturnPercent : null),
                    Net = DisplayText.CompactPercent(ExitPresentation.Realized(s) ? s.NetBasePercent : null),
                    R = ExitPresentation.Realized(s) && s.NetBasePercent is { } net && ExitPresentation.Risk(s.Entry, s.InitialStop) is > 0m and { } riskPct
                        ? (net / riskPct).ToString("0.###", CultureInfo.InvariantCulture) : DisplayText.Unknown,
                    Duration = s.DurationHours is { } hours ? hours.ToString("0.#' ч'", CultureInfo.InvariantCulture) : DisplayText.Unknown,
                    Mark = DisplayText.CompactPercent(s.State == SignalExitScenarioState.Active ? s.MarkGrossPercent : null),
                    Levels = ExitPresentation.Levels(s.ReachedPercent, s.UnknownPercent),
                    EntryValue = ExitPresentation.HasModeledEntry(s) ? s.Entry : null,
                    InitialStopValue = s.InitialStop,
                    CurrentStopValue = s.CurrentStop,
                    TargetValue = s.Target,
                    ExitValue = ExitPresentation.Exit(s),
                    NetValue = ExitPresentation.Realized(s) ? s.NetBasePercent : null,
                    EntryUtcValue = s.EnteredAt?.Value,
                    ExitUtcValue = ExitPresentation.Realized(s) ? s.ExitedAt?.Value ?? s.UpdatedAt.Value : null
                })
                .ToArray();
            string[] lifecycle = events.Length == 0
                ? ["Unknown: нет доступных событий"]
                : events.Select(e => $"{DisplayText.Utc(e.AvailabilityTime.Value)} · {e.Kind}"
                    + (string.IsNullOrWhiteSpace(e.ReasonCode) ? string.Empty : " · " + HumanizeReason(e.ReasonCode))).ToArray();
            string headline = $"{signal.Direction.ToUpperInvariant()} · {signal.Instrument} · {signal.SetupTimeframe} · {TerminalPresentation.Family(signal.Family)}";
            return new(true, headline, row.DirectionBrush, signal.SignalId,
                DisplayText.Price(ExitPresentation.CommonEntry(snapshots)),
                DisplayText.Price(initialStop),
                DisplayText.Price(signal.PriceLevels.TakeProfit1),
                DisplayText.Price(signal.PriceLevels.TakeProfit2),
                riskReward, $"{originLabel} · Сигнал {DisplayText.Utc(decision)} UTC · цена {DisplayText.Price(signal.ReferencePrice.Price)} · модельный вход {DisplayText.Utc(snapshots.FirstOrDefault(ExitPresentation.HasModeledEntry)?.EnteredAt?.Value)} UTC · риск {DisplayText.CompactPercent(ExitPresentation.Risk(ExitPresentation.CommonEntry(snapshots), initialStop))}", scenarios, stopHistory, lifecycle);
        }
    }

    private static SignalInspectorView InspectFourHour(SignalRow row, FourHourSignal signal, DesktopFrame chart)
    {
        string origin = FormatOriginLabel(signal.Origin);
        decimal? signalPrice = chart.FourHour?.Candles.FirstOrDefault(x => x.CloseUtc == signal.DecisionUtc
            && x.AvailableUtc <= chart.FourHourCut)?.Close;
        string status = $"{origin} · решение {DisplayText.Utc(signal.DecisionUtc)} UTC · цена сигнала {DisplayText.Price(signalPrice)} · риск {DisplayText.CompactPercent(signal.EntryUtc is null ? null : ExitPresentation.Risk(signal.Limit, signal.InitialStop))} · модель OKX · {row.State} · лимит {DisplayText.Number(signal.Limit)} · динамический выход";
        string[] history = signal.Stops.Select(s => $"{DisplayText.Utc(s.AtUtc)} UTC · SL {DisplayText.Number(s.Price)}").ToArray();
        List<string> lifecycle = [$"{DisplayText.Utc(signal.DecisionUtc)} UTC · решение · начальный SL {DisplayText.Number(signal.InitialStop)}"];
        if (signal.EntryUtc is { } entry)
            lifecycle.Add($"{DisplayText.Utc(entry)} UTC · модельный вход {DisplayText.Number(signal.Limit)}");
        else if (signal.State is "Pending" or "Expired")
            lifecycle.Add($"Срок лимита до {DisplayText.Utc(signal.ExpiresUtc)} UTC");
        lifecycle.AddRange(signal.Stops.Where(s => s.AtUtc > signal.DecisionUtc)
            .Select(s => $"{DisplayText.Utc(s.AtUtc)} UTC · SL {DisplayText.Number(s.Price)}"));
        if (signal.ExitUtc is { } exit)
            lifecycle.Add($"{DisplayText.Utc(exit)} UTC · выход {DisplayText.Number(signal.ExitPrice)} · Realized Net {DisplayText.Percent(signal.NetPercent)}");
        if (signal.Reason is { } reason) lifecycle.Add(HumanizeReason(reason));
        string initial = DisplayText.Price(signal.InitialStop);
        return new(true, $"{signal.Side.ToUpperInvariant()} · {signal.Symbol} · 4h · {signal.Strategy}",
            row.DirectionBrush, signal.SignalId, DisplayText.Price(signal.EntryUtc is null ? null : signal.Limit), initial, "—", "—", "—", status,
            [new SignalInspectorScenarioRow("Динамический SL", initial, DisplayText.Price(signal.CurrentStop), "—", "—", "—", signal.Reason ?? signal.State)
            {
                State = signal.State, Entry = DisplayText.Price(signal.EntryUtc is null ? null : signal.Limit),
                Exit = DisplayText.Price(signal.State == "Closed" ? signal.ExitPrice : null),
                Gross = DisplayText.CompactPercent(signal.State == "Closed" ? signal.GrossPercent : null),
                Net = DisplayText.CompactPercent(signal.State == "Closed" ? signal.NetPercent : null),
                R = signal.State == "Closed" && signal.NetPercent is { } net && ExitPresentation.Risk(signal.Limit, signal.InitialStop) is > 0m and { } risk
                    ? (net / risk).ToString("0.###", CultureInfo.InvariantCulture) : DisplayText.Unknown,
                Duration = signal.EntryUtc is { } en && signal.ExitUtc is { } ex ? (ex - en).TotalHours.ToString("0.#' ч'", CultureInfo.InvariantCulture) : DisplayText.Unknown,
                EntryValue = signal.EntryUtc is null ? null : signal.Limit,
                InitialStopValue = signal.InitialStop,
                CurrentStopValue = signal.CurrentStop,
                ExitValue = signal.State == "Closed" ? signal.ExitPrice : null,
                NetValue = signal.State == "Closed" ? signal.NetPercent : null,
                EntryUtcValue = signal.EntryUtc,
                ExitUtcValue = signal.ExitUtc
            }, .. FourHourJournalProjection.VisibleAlternatives(chart, signal).Select(x =>
            {
                bool closed = x.Status == "Closed" && x.ExitedAt.HasValue;
                return new SignalInspectorScenarioRow(x.Model,
                    DisplayText.Price(x.InitialStop), DisplayText.Price(x.InitialStop), DisplayText.Price(x.Target),
                    DisplayText.CompactPercent(x.MfePercent), DisplayText.CompactPercent(x.MaePercent),
                    $"{HumanizeReason(x.Reason ?? x.Status)} · {FormatOriginLabel(x.Origin)} · история SL не ведётся (фикс. Initial SL)")
                {
                    Entry = DisplayText.Price(x.Entry), Exit = DisplayText.Price(closed ? x.ExitPrice : null), State = x.Status,
                    Mark = DisplayText.CompactPercent(!closed ? x.MtmPercent : null),
                    Gross = DisplayText.CompactPercent(closed ? x.GrossPercent : null),
                    Net = DisplayText.CompactPercent(closed ? x.NetPercent : null),
                    R = closed ? DisplayText.Number(x.NetR) : DisplayText.Unknown,
                    Duration = DisplayText.Number(x.DurationHours) + " ч", Levels = ExitPresentation.Levels(x.ReachedPercent, x.UnknownPercent),
                    EntryValue = x.Entry, InitialStopValue = x.InitialStop, CurrentStopValue = x.InitialStop,
                    TargetValue = x.Target, ExitValue = closed ? x.ExitPrice : null, NetValue = closed ? x.NetPercent : null,
                    EntryUtcValue = x.EnteredAt, ExitUtcValue = closed ? x.ExitedAt : null
                };
            })], history, lifecycle);
    }

    private static SignalInspectorView InspectVariantTrade(SignalRow row, UnifiedVariantTrade trade)
    {
        string origin = FormatOriginLabel(trade.Origin);
        decimal? risk = trade.EntryUtc.HasValue && trade.EntryPrice is > 0m
            ? ExitPresentation.Risk(trade.EntryPrice, trade.InitialStop) : null;
        string riskReward = DisplayText.Unknown;
        if (trade.EntryUtc.HasValue && trade.EntryPrice is > 0m and { } entry
            && trade.InitialStop > 0m && trade.Target is > 0m and { } target)
        {
            decimal riskAbs = Math.Abs(entry - trade.InitialStop), rewardAbs = Math.Abs(target - entry);
            bool directional = trade.Side.Equals("Long", StringComparison.OrdinalIgnoreCase)
                ? trade.InitialStop < entry && target > entry
                : trade.Side.Equals("Short", StringComparison.OrdinalIgnoreCase) && trade.InitialStop > entry && target < entry;
            if (directional && riskAbs > 0) riskReward = (rewardAbs / riskAbs).ToString("0.00", CultureInfo.InvariantCulture);
        }
        string status = $"{origin} · {trade.Variant} · {trade.EntryKind} · {trade.ExitPolicy} · решение {DisplayText.Utc(trade.DecisionUtc)} UTC · риск {DisplayText.CompactPercent(risk)} · {row.State}";
        string[] history = trade.Stops.Select(s => $"{DisplayText.Utc(s.AtUtc)} UTC · SL {DisplayText.Number(s.Price)}").ToArray();
        List<string> lifecycle = [$"{DisplayText.Utc(trade.DecisionUtc)} UTC · решение · начальный SL {DisplayText.Number(trade.InitialStop)}"];
        if (trade.EntryUtc is { } en)
            lifecycle.Add($"{DisplayText.Utc(en)} UTC · модельный вход {DisplayText.Number(trade.EntryPrice)} ({trade.EntryKind})");
        lifecycle.AddRange(trade.Stops.Where(s => s.AtUtc > trade.DecisionUtc)
            .Select(s => $"{DisplayText.Utc(s.AtUtc)} UTC · SL {DisplayText.Number(s.Price)}"));
        if (trade.ExitUtc is { } ex)
            lifecycle.Add($"{DisplayText.Utc(ex)} UTC · выход {DisplayText.Number(trade.ExitPrice)} · Realized Net {DisplayText.Percent(trade.NetPercent)}");
        lifecycle.Add(HumanizeReason(trade.Reason));
        var scenarios = new List<SignalInspectorScenarioRow>
        {
            new(trade.ExitPolicy, DisplayText.Price(trade.InitialStop), DisplayText.Price(trade.CurrentStop),
                DisplayText.Price(trade.Target), DisplayText.CompactPercent(trade.MfePercent),
                DisplayText.CompactPercent(trade.MaePercent), HumanizeReason(trade.Reason))
            {
                State = trade.State,
                Entry = DisplayText.Price(trade.EntryUtc.HasValue ? trade.EntryPrice : null),
                Exit = DisplayText.Price(trade.State == "Closed" ? trade.ExitPrice : null),
                Gross = DisplayText.CompactPercent(trade.State == "Closed" ? trade.GrossPercent : null),
                Net = DisplayText.CompactPercent(trade.State == "Closed" ? trade.NetPercent : null),
                R = trade.State == "Closed" ? DisplayText.Number(trade.NetR) : DisplayText.Unknown,
                Duration = trade.DurationHours is { } h ? h.ToString("0.#' ч'", CultureInfo.InvariantCulture) : DisplayText.Unknown,
                EntryValue = trade.EntryUtc.HasValue ? trade.EntryPrice : null,
                InitialStopValue = trade.InitialStop,
                CurrentStopValue = trade.CurrentStop,
                TargetValue = trade.Target,
                ExitValue = trade.State == "Closed" ? trade.ExitPrice : null,
                NetValue = trade.State == "Closed" ? trade.NetPercent : null,
                EntryUtcValue = trade.EntryUtc,
                ExitUtcValue = trade.ExitUtc
            }
        };
        foreach (FourHourExitAlternative x in trade.ExitAlternatives)
        {
            bool closed = x.Status == "Closed" && x.ExitedAt.HasValue;
            scenarios.Add(new(x.Model, DisplayText.Price(x.InitialStop), DisplayText.Price(x.InitialStop),
                DisplayText.Price(x.Target), DisplayText.CompactPercent(x.MfePercent),
                DisplayText.CompactPercent(x.MaePercent),
                $"{HumanizeReason(x.Reason ?? x.Status)} · {FormatOriginLabel(x.Origin)} · история SL не ведётся (фикс. Initial SL)")
            {
                Entry = DisplayText.Price(x.Entry),
                Exit = DisplayText.Price(closed ? x.ExitPrice : null),
                State = x.Status,
                Mark = DisplayText.CompactPercent(!closed ? x.MtmPercent : null),
                Gross = DisplayText.CompactPercent(closed ? x.GrossPercent : null),
                Net = DisplayText.CompactPercent(closed ? x.NetPercent : null),
                R = closed ? DisplayText.Number(x.NetR) : DisplayText.Unknown,
                Duration = DisplayText.Number(x.DurationHours) + " ч",
                Levels = ExitPresentation.Levels(x.ReachedPercent, x.UnknownPercent),
                EntryValue = x.Entry,
                InitialStopValue = x.InitialStop,
                CurrentStopValue = x.InitialStop,
                TargetValue = x.Target,
                ExitValue = closed ? x.ExitPrice : null,
                NetValue = closed ? x.NetPercent : null,
                EntryUtcValue = x.EnteredAt,
                ExitUtcValue = closed ? x.ExitedAt : null
            });
        }
        return new(true, $"{trade.Side.ToUpperInvariant()} · {trade.Symbol} · {trade.Timeframe} · {trade.Family} · {trade.Variant}",
            row.DirectionBrush, trade.SignalId,
            DisplayText.Price(trade.EntryUtc.HasValue ? trade.EntryPrice : null),
            DisplayText.Price(trade.InitialStop),
            DisplayText.Price(trade.Target),
            "—", riskReward, status, scenarios, history, lifecycle);
    }

    private static string FormatOriginLabel(string? origin) => origin switch
    {
        "Live" => "Live (наблюдение)",
        "History" => "History (реконструкция)",
        "Recovery" => "Recovery (восстановление)",
        "Replay" => "Replay (история)",
        _ => DisplayText.Unknown
    };

    private static string HumanizeReason(string? reason) => string.IsNullOrWhiteSpace(reason)
        ? DisplayText.Unknown
        : string.Equals(reason, "fixed-structural-target-unavailable", StringComparison.OrdinalIgnoreCase)
            ? "Фиксированный структурный TP недоступен (fixed-structural-target-unavailable)"
            : reason.Replace('-', ' ');

    public bool HasAnalyticalWarning => IsLocalFourHour ? CurrentFrame?.FourHour is not { } series || !FourHourReady(series) || IsAnalyticallyLate
        : (!_attachReadOnly && !Status.IsRunning) || SelectedStream?.FaultStage is not null
        || SelectedStream?.ReadError is not null || IsAnalyticallyLate;
    public string AnalyticalWarning => IsLocalFourHour && CurrentFrame?.FourHour is null
        ? _journal.FourHourError ?? "Нет локальных закрытых свечей OKX 4h. Проверьте наблюдатель Prizrak и Retest."
        : CurrentFrame?.FourHour is { } series ? FourHourReady(series) && IsAnalyticallyLate
            ? "Закрытые свечи OKX 4h устарели." : FourHourHealth(series)
        : !_attachReadOnly && !Status.IsRunning
        ? $"Аналитический runtime: {Status.State}. Public WS и актуальная история графика НЕ означают работающие сигналы. Требуется отдельное переключение процесса."
        : SelectedStream?.FaultStage is { } stage ? $"Инструмент в карантине: {stage}. Live-график независим; подтверждённая аналитика остановилась."
        : SelectedStream?.ReadError is { } error ? $"Чтение journal: {error}. Последний срез сохранён, актуальность Unknown."
        : IsAnalyticallyLate ? _attachReadOnly
            ? "Нет закрытой аналитики журнала на ожидаемое время. Статус процесса 1ч не проверен."
            : "Закрытая аналитика отстаёт от ожидаемого закрытия. Live WS — отдельный канал; пропущенные решения не пересчитываются Desktop."
        : string.Empty;
    public string RuntimeColor => _attachReadOnly ? "#8F9DAD"
        : Status.IsRunning && SelectedStream?.FaultStage is null ? "#8EC4AE" : "#E3A28C";
    private DesktopStreamJournal? SelectedStream => _journal.Streams.FirstOrDefault(s => s.Selection == Selection);
    private bool IsAnalyticallyLate => CurrentFrame?.LastClosedAt is not { } last
        || ExpectedClose(_clock.GetUtcNow(), Selection.Interval) - last > TimeSpan.FromSeconds(10);

    private static DateTimeOffset ExpectedClose(DateTimeOffset now, TimeSpan interval) =>
        DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds() / (long)interval.TotalMilliseconds * (long)interval.TotalMilliseconds);

    private void ApplyJournal(DesktopJournalState journal)
    {
        if (journal.Scope != Selection.Scope) return;
        string fingerprint = journal.Scope + string.Join(";", journal.Streams.Select(s =>
            $"{s.Selection}:{s.Snapshot.Checkpoint?.CommitHash}:{s.NativeThrough:O}:{s.FaultStage}:{s.ReadError}"))
            + string.Join(";", journal.Deliveries.Select(d => $"{d.StreamId}:{d.OutboxId}:{d.Status}:{d.AttemptsStarted}")) + journal.DeliveryError;
        DateTimeOffset now = _clock.GetUtcNow();
        DateTimeOffset updated = journal.FourHour?.UpdatedUtc ?? DateTimeOffset.MinValue;
        DateTimeOffset cut = updated < now ? updated : now;
        DateTimeOffset expected = ExpectedClose(now, TimeSpan.FromHours(1));
        bool fourHourChanged = !IsReadOnly && (_journal.FourHour?.UpdatedUtc != journal.FourHour?.UpdatedUtc
            || _journal.FourHour?.State != journal.FourHour?.State || _journal.FourHourError != journal.FourHourError
            || _journal.VariantModels?.TradesSha256 != journal.VariantModels?.TradesSha256
            || journal.FourHour is not null && (_fourHourCut != cut || _expectedSourceHour != expected));
        _fourHourCut = cut;
        _expectedSourceHour = expected;
        _journal = journal;
        RefreshModelStatistics(journal);
        if (_journalFingerprint != fingerprint)
        {
            _hourlyRows = ReadHourlyRows(journal);
            _journalFingerprint = fingerprint;
            Raise(nameof(Events));
        }
        else if (!fourHourChanged)
        {
            UpdateStrategyOverview();
            return;
        }
        IReadOnlyList<FourHourSeries> series = IsReadOnly ? [] : journal.FourHour?.Streams ?? [];
        IEnumerable<SignalRow> variantRows = IsReadOnly || journal.VariantModels is null
            ? []
            : journal.VariantModels.Trades
                .Where(t => t.AvailableUtc <= cut && t.AvailableUtc <= now)
                .Select(VariantRow);
        Signals = _hourlyRows
            .Concat(series.SelectMany(s => FourHourJournalProjection.VisibleSignals(s, cut).Select(signal => FourHourRow(s, signal))))
            .Concat(variantRows)
            .DistinctBy(r => r.SignalId).OrderByDescending(r => r.DecisionAt).ThenBy(r => r.SignalId, StringComparer.Ordinal).ToArray();
        RefreshSignalOptions();
        StreamHealth = journal.Streams.Select(s => new StreamHealthRow(s.Selection.Symbol, s.Selection.Timeframe,
            DisplayText.Utc(s.NativeThrough), DisplayText.Utc(s.Snapshot.Checkpoint?.EventTime.Value),
            DisplayText.Utc(s.View.CurrentMarketState?.Cursor.AsOf.Value),
            s.ReadError ?? (s.FaultStage is { } stage ? "Quarantined: " + stage : "Journal: сохранённый срез")))
            .Concat(series.Select(s => new StreamHealthRow(s.Symbol, "4h", DisplayText.Utc(s.SourceCloseUtc),
                DisplayText.Utc(journal.FourHour?.UpdatedUtc), DisplayText.Utc(s.Candles.Count == 0 ? null : s.Candles[^1].CloseUtc),
                FourHourHealth(s)))).ToArray();
        Performance = StrategyPerformance.Project(journal, Signals);
        UpdateStrategyOverview();
        FilterSignals();
        Raise(nameof(Signals)); Raise(nameof(Performance)); Raise(nameof(StreamHealth));
        if (_candleStore is not null)
        {
            _ = LoadMarketChartAsync();
            if (SelectedSignal is { } activeRow) _ = LoadSignalChartAsync(activeRow);
        }
    }

    private List<SignalRow> ReadHourlyRows(DesktopJournalState journal)
    {
        List<SignalRow> rows = [];
        List<TerminalRow> events = [];
        Dictionary<(string Stream, string Outbox), SignalOutboxDeliverySnapshot> deliveries = journal.Deliveries
            .ToDictionary(d => (d.StreamId, d.OutboxId));
        _entryCount = _acknowledgedEntries = _outboxEvents = _acknowledgedEvents = _integrityIssues = 0;
        string? localMarketVenue = journal.Scope == DesktopScope.Local
            && journal.FourHour?.MarketData?.StartsWith("okx", StringComparison.OrdinalIgnoreCase) == true
            ? DesktopMarket.OkxVenue : null;
        foreach (DesktopStreamJournal stream in journal.Streams)
        {
            DesktopFrame frame = new(stream.Selection, stream.Snapshot.Checkpoint?.CommitHash ?? "unavailable",
                stream.View, stream.Snapshot, [], [], null)
            {
                ClosedCandleVenue = localMarketVenue
            };
            foreach (SignalRow row in TerminalPresentation.Signals(frame))
            {
                SignalJournalOutboxItem[] entries = stream.Snapshot.Outbox.Where(o => o.ScenarioEvent.SignalId == row.SignalId
                    && o.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated).ToArray();
                _entryCount++;
                string delivery = "Unknown";
                if (entries.Length == 1 && deliveries.TryGetValue((stream.Selection.StreamId, entries[0].OutboxId), out var receipt))
                {
                    bool matches = Matches(entries[0], receipt);
                    delivery = matches ? receipt.Status.ToString() : "IdentityConflict";
                    if (!matches) _integrityIssues++;
                    else if (receipt.Status == SignalOutboxDeliveryStatus.Acknowledged) _acknowledgedEntries++;
                }
                else if (entries.Length != 1) _integrityIssues++;
                rows.Add(row with { Delivery = delivery });
            }
            foreach (SignalJournalOutboxItem item in stream.Snapshot.Outbox)
            {
                _outboxEvents++;
                if (deliveries.TryGetValue((stream.Selection.StreamId, item.OutboxId), out var receipt))
                {
                    if (!Matches(item, receipt)) _integrityIssues++;
                    else if (receipt.Status == SignalOutboxDeliveryStatus.Acknowledged) _acknowledgedEvents++;
                }
            }
            events.AddRange(TerminalPresentation.Events(frame));
        }
        _integrityIssues += rows.GroupBy(r => r.SignalId, StringComparer.Ordinal).Sum(group => group.Count() - 1);
        Events = events.OrderByDescending(e => e.ObservedAt).Take(500).ToArray();
        return rows;
    }

    private static bool Matches(SignalJournalOutboxItem item, SignalOutboxDeliverySnapshot receipt) =>
        item.PayloadHash == receipt.PayloadHash && item.ScenarioEvent.SignalId == receipt.SignalId;

    private void FilterSignals()
    {
        bool Includes(SignalRow r) => (SignalSymbol == "Все" || r.Symbol == SignalSymbol)
            && (SignalTimeframe == "Все" || r.Timeframe == SignalTimeframe)
            && (SignalStrategy == "Все" || r.Family == SignalStrategy)
            && (SignalSample == "Все" || r.Sample == SignalSample)
            && (SignalStatus == "Все" || r.StatusKey == SignalStatus)
            && (SignalVariant == "Все" || r.Variant == SignalVariant)
            && (SignalMode == "Все" || r.Mode == SignalMode)
            && (SignalKind == "Все" || r.EntityKind == SignalKind);
        VisibleSignals = Signals.Where(Includes).ToArray();
        IEnumerable<SignalRow> candidateSource = _showCandidates || SignalKind == "Кандидат" ? _candidateRows : [];
        VisibleUnifiedSignals = Signals.Concat(candidateSource).Where(Includes).OrderByDescending(r => r.DecisionAt)
            .ThenBy(r => r.SignalId, StringComparer.Ordinal).ToArray();
        // Avalonia may clear SelectedItem while replacing ItemsSource. Rebind by ID without navigating again.
        SignalRow? selected = SelectedSignal is { } previous ? VisibleUnifiedSignals.FirstOrDefault(s => s.SignalId == previous.SignalId) : null;
        _applyingSignalRows = true;
        try { Raise(nameof(VisibleSignals)); Raise(nameof(VisibleUnifiedSignals)); }
        finally { _applyingSignalRows = false; }
        if (selected is null) SelectedSignal = null;
        else
        {
            _selectedSignal = selected;
            Raise(nameof(SelectedSignal)); Raise(nameof(SignalInspector)); Raise(nameof(SignalInspectorText)); Raise(nameof(SignalLifecycle)); Raise(nameof(SignalInspectorDetailsText));
            ChartRevision++;
        }
        Raise(nameof(SignalSummary));
        RefreshSignalStatistics();
    }

    private void ResetJournalScope()
    {
        _journal = DesktopJournalState.Empty(Selection.Scope); _journalFingerprint = null;
        _candidateRows = []; _lastCandidateRead = DateTimeOffset.MinValue;
        CandidateStatus = "Состояние кандидатов Unknown.";
        _signalVariant = _signalMode = _signalKind = "Все";
        RefreshModelStatistics(_journal);
        _hourlyRows = []; Signals = []; VisibleSignals = []; VisibleUnifiedSignals = []; Events = []; StreamHealth = []; SelectedSignal = null;
        RefreshSignalStatistics();
        Performance = StrategyPerformance.Project(_journal, Signals);
        StrategyOverview = [];
        _signalTimeframe = _signalStatus = _signalStrategy = _signalSample = "Все";
        RefreshSignalOptions();
        UpdateStrategyOverview();
        foreach (string property in new[] { nameof(IsReadOnly), nameof(SignalTimeframes), nameof(SignalStrategies), nameof(SignalStatuses),
            nameof(SignalTimeframe), nameof(SignalStrategy), nameof(SignalStatus), nameof(SignalSample),
            nameof(Performance), nameof(StrategyOverview), nameof(InitialStatisticsTab) }) Raise(property);
        _entryCount = _acknowledgedEntries = _outboxEvents = _acknowledgedEvents = _integrityIssues = 0;
        foreach (string property in new[] { nameof(Signals), nameof(VisibleSignals), nameof(VisibleUnifiedSignals), nameof(CandidateStatus),
            nameof(SignalVariant), nameof(SignalMode), nameof(SignalKind), nameof(Events), nameof(StreamHealth), nameof(SignalSummary) }) Raise(property);
    }

    internal async Task NavigateChartAsync(string symbol, string timeframe)
    {
        if (!Instruments.Any(item => item.Symbol == symbol) || !Timeframes.Contains(timeframe))
            throw new ArgumentException("Unsupported journal stream.");
        _deferSelectionRefresh = true;
        try
        {
            SelectedSymbol = symbol;
            SelectedTimeframe = timeframe;
        }
        finally { _deferSelectionRefresh = false; }
        await RefreshAsync(_lifetime.Token).ConfigureAwait(false);
    }

    private async Task OpenSignalChartAsync()
    {
        if (SelectedSignal is not { } row) return;
        try
        {
            SignalFocusRevision++;
            Raise(nameof(SignalFocusRevision));
            ChartRevision++;
            await NavigateChartAsync(row.Symbol, row.Timeframe);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) { ShowCommandError(exception); }
    }

    public Task ChangeHistoryAsync(int move)
    {
        // The chartless shell never issues public REST/archive history requests.  Keep the
        // old command seam as a deterministic no-op for callers compiled against the prior UI.
        if (move > 0) FollowLatest = true;
        return Task.CompletedTask;
    }

    private static DesktopFrame EmptyFrame(DesktopSelection selection)
    {
        SignalJournalSnapshot snapshot = new(null, null, new([]), new([]), new([]), new([]));
        return new(selection, "no-analytical-journal", SignalOnlyJournalRenderer.CreateView(selection.StreamId, snapshot), snapshot, [], [], null);
    }

    private void CancelHistory()
    {
        ChartFrame = null;
        Raise(nameof(HistoryText));
    }
    private void NotifyHistoryCommands()
    {
        OpenSignalChartCommand.Notify();
    }
}
