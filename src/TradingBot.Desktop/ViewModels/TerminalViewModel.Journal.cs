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
    private DesktopFrame? _chartFrame;
    private CancellationTokenSource? _historyStop;
    private Task? _historyTask, _currentHistoryTask;
    private long _historyRequest;
    private bool _historyBusy;
    private string _historyIssue = string.Empty;
    private string _signalSymbol = "Все", _signalTimeframe = "Все", _signalStrategy = "Все", _signalStatus = "Все";
    private int _acknowledgedEntries, _entryCount, _acknowledgedEvents, _outboxEvents, _integrityIssues;

    public AsyncCommand LoadOlderCommand { get; }
    public AsyncCommand LatestHistoryCommand { get; }
    public AsyncCommand OpenSignalChartCommand { get; }
    public IReadOnlyList<string> SignalSymbols { get; } = ["Все", "BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
    public IReadOnlyList<string> SignalTimeframes { get; } = ["Все", "30m", "1h"];
    public IReadOnlyList<string> SignalStrategies { get; } = ["Все", "Donchian", "Failed Breakout Reclaim"];
    public IReadOnlyList<string> SignalStatuses { get; } = ["Все", "Active", "Completed", "Unknown"];
    public string SignalSymbol { get => _signalSymbol; set { if (Set(ref _signalSymbol, value)) FilterSignals(); } }
    public string SignalTimeframe { get => _signalTimeframe; set { if (Set(ref _signalTimeframe, value)) FilterSignals(); } }
    public string SignalStrategy { get => _signalStrategy; set { if (Set(ref _signalStrategy, value)) FilterSignals(); } }
    public string SignalStatus { get => _signalStatus; set { if (Set(ref _signalStatus, value)) FilterSignals(); } }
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
                Raise(nameof(HistoryReadiness)); Raise(nameof(TechnicalDiagnosticsText)); Raise(nameof(SignalInspectorText)); Raise(nameof(SignalInspector));
                NotifyCommands();
            }
        }
    }
    public bool IsHistoryBusy
    {
        get => _historyBusy;
        private set { if (Set(ref _historyBusy, value)) { NotifyHistoryCommands(); Raise(nameof(HistoryText)); } }
    }
    public string HistoryText => IsHistoryBusy ? "История: загрузка public REST / локальный кеш…"
        : ChartFrame?.History is { } history
            ? $"График: {ChartFrame.Candles.Count} свечей · close {DisplayText.Utc(ChartFrame.LastClosedAt)} UTC · warmup {history.WarmupBars} · пропуски {history.MissingBars} · seed {DisplayText.Utc(history.SeedAt)} UTC · визуализация, не PIT"
                + (_historyIssue.Length == 0 ? "" : " · " + _historyIssue)
            : _historyIssue.Length != 0 ? _historyIssue : "История графика: только сохранённые данные";
    public string SignalSummary => $"Все инструменты: {Signals.Count} Signal ID · показано {VisibleSignals.Count} · входы Telegram Ack {_acknowledgedEntries}/{_entryCount} · события Ack {_acknowledgedEvents}/{_outboxEvents}"
        + (_integrityIssues == 0 ? "" : $" · несогласованных связей: {_integrityIssues}")
        + (_journal.DeliveryError is null ? "" : " · Telegram receipt: Unknown");
    public string SignalInspectorText
    {
        get
        {
            if (SelectedSignal is not { } row) return "Выберите сигнал в таблице; новые значения не рассчитываются.";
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
                .Select(e => e.ExitScenario!).ToArray();
            decimal? initialStop = snapshots.FirstOrDefault()?.InitialStop ?? signal.PriceLevels.StopLoss;
            List<string> lines =
            [
                $"{signal.Direction.ToUpperInvariant()} · {signal.Instrument} · {signal.Venue} · {signal.SetupTimeframe} · {signal.Family}",
                $"Entry {DisplayText.Number(signal.ReferencePrice.Price)} · Initial SL {DisplayText.Number(initialStop)} · TP1 {DisplayText.Number(signal.PriceLevels.TakeProfit1)} · TP2 {DisplayText.Number(signal.PriceLevels.TakeProfit2)}"
            ];
            decimal? target = signal.PriceLevels.TakeProfit1 ?? signal.PriceLevels.TakeProfit2;
            if (signal.ReferencePrice.Price is { } entry && initialStop is { } initial && target is { } takeProfit)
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
            foreach (SignalExitScenarioData scenario in snapshots.GroupBy(s => s.ScenarioId, StringComparer.Ordinal).Select(group => group.Last()))
                lines.Add($"{scenario.PolicyKey} · Initial SL {DisplayText.Number(scenario.InitialStop)} · Current SL {DisplayText.Number(scenario.CurrentStop)} · TP {DisplayText.Number(scenario.Target)} · MFE {DisplayText.Percent(scenario.MaximumFavorablePercent)} · MAE {DisplayText.Percent(scenario.MaximumAdversePercent)} · {scenario.TerminalReason ?? scenario.OutcomeState}");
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
                .Select(e => e.ExitScenario!).ToArray();
            decimal? initialStop = snapshots.FirstOrDefault()?.InitialStop ?? signal.PriceLevels.StopLoss;
            decimal? target = signal.PriceLevels.TakeProfit1 ?? signal.PriceLevels.TakeProfit2;
            string riskReward = DisplayText.Unknown;
            if (signal.ReferencePrice.Price is { } entry && initialStop is { } initial && target is { } takeProfit)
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
            SignalInspectorScenarioRow[] scenarios = snapshots
                .GroupBy(s => s.ScenarioId, StringComparer.Ordinal)
                .Select(group => group.Last())
                .Select(s => new SignalInspectorScenarioRow(
                    s.PolicyKey,
                    DisplayText.Price(s.InitialStop),
                    DisplayText.Price(s.CurrentStop),
                    DisplayText.Price(s.Target),
                    DisplayText.CompactPercent(s.MaximumFavorablePercent),
                    DisplayText.CompactPercent(s.MaximumAdversePercent),
                    HumanizeReason(s.TerminalReason ?? s.OutcomeState)))
                .ToArray();
            string[] lifecycle = events.Length == 0
                ? ["Unknown: нет доступных событий"]
                : events.Select(e => $"{DisplayText.Utc(e.AvailabilityTime.Value)} · {e.Kind}"
                    + (string.IsNullOrWhiteSpace(e.ReasonCode) ? string.Empty : " · " + HumanizeReason(e.ReasonCode))).ToArray();
            string headline = $"{signal.Direction.ToUpperInvariant()} · {signal.Instrument} · {signal.SetupTimeframe} · {TerminalPresentation.Family(signal.Family)}";
            return new(true, headline, row.DirectionBrush, signal.SignalId,
                DisplayText.Price(signal.ReferencePrice.Price),
                DisplayText.Price(initialStop),
                DisplayText.Price(signal.PriceLevels.TakeProfit1),
                DisplayText.Price(signal.PriceLevels.TakeProfit2),
                riskReward, string.Empty, scenarios, stopHistory, lifecycle);
        }
    }

    private static string HumanizeReason(string? reason) => string.IsNullOrWhiteSpace(reason)
        ? DisplayText.Unknown
        : reason.Replace('-', ' ');

    public bool HasAnalyticalWarning => !Status.IsRunning || SelectedStream?.FaultStage is not null
        || SelectedStream?.ReadError is not null || IsAnalyticallyLate;
    public string AnalyticalWarning => !Status.IsRunning
        ? $"Аналитический runtime: {Status.State}. Public WS и актуальная история графика НЕ означают работающие сигналы. Требуется отдельное переключение процесса."
        : SelectedStream?.FaultStage is { } stage ? $"Инструмент в карантине: {stage}. Live-график независим; подтверждённая аналитика остановилась."
        : SelectedStream?.ReadError is { } error ? $"Чтение journal: {error}. Последний срез сохранён, актуальность Unknown."
        : IsAnalyticallyLate ? "Закрытая аналитика отстаёт от ожидаемого закрытия. Live WS — отдельный канал; пропущенные решения не пересчитываются Desktop."
        : string.Empty;
    public string RuntimeColor => Status.IsRunning && SelectedStream?.FaultStage is null ? "#8EC4AE" : "#E3A28C";
    private DesktopStreamJournal? SelectedStream => _journal.Streams.FirstOrDefault(s => s.Selection == Selection);
    private bool IsAnalyticallyLate => CurrentFrame?.LastClosedAt is not { } last
        || ExpectedClose(_clock.GetUtcNow(), Selection.Interval) - last > TimeSpan.FromSeconds(10);

    private static DateTimeOffset ExpectedClose(DateTimeOffset now, TimeSpan interval) =>
        DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds() / (long)interval.TotalMilliseconds * (long)interval.TotalMilliseconds);

    private void ApplyJournal(DesktopJournalState journal)
    {
        string fingerprint = journal.Scope + string.Join(";", journal.Streams.Select(s =>
            $"{s.Selection}:{s.Snapshot.Checkpoint?.CommitHash}:{s.NativeThrough:O}:{s.FaultStage}:{s.ReadError}"))
            + string.Join(";", journal.Deliveries.Select(d => $"{d.StreamId}:{d.OutboxId}:{d.Status}:{d.AttemptsStarted}")) + journal.DeliveryError;
        _journal = journal;
        if (_journalFingerprint == fingerprint) return;
        _journalFingerprint = fingerprint;
        List<SignalRow> rows = [];
        List<TerminalRow> events = [];
        Dictionary<(string Stream, string Outbox), SignalOutboxDeliverySnapshot> deliveries = journal.Deliveries
            .ToDictionary(d => (d.StreamId, d.OutboxId));
        _entryCount = _acknowledgedEntries = _outboxEvents = _acknowledgedEvents = _integrityIssues = 0;
        foreach (DesktopStreamJournal stream in journal.Streams)
        {
            DesktopFrame frame = new(stream.Selection, stream.Snapshot.Checkpoint?.CommitHash ?? "unavailable",
                stream.View, stream.Snapshot, [], [], null);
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
        Signals = rows.DistinctBy(r => r.SignalId).OrderByDescending(r => r.DecisionAt).ThenBy(r => r.SignalId, StringComparer.Ordinal).ToArray();
        Events = events.OrderByDescending(e => e.ObservedAt).Take(500).ToArray();
        StreamHealth = journal.Streams.Select(s => new StreamHealthRow(s.Selection.Symbol, s.Selection.Timeframe,
            DisplayText.Utc(s.NativeThrough), DisplayText.Utc(s.Snapshot.Checkpoint?.EventTime.Value),
            DisplayText.Utc(s.View.CurrentMarketState?.Cursor.AsOf.Value),
            s.ReadError ?? (s.FaultStage is { } stage ? "Quarantined: " + stage : "Journal: сохранённый срез"))).ToArray();
        FilterSignals();
        Raise(nameof(Signals)); Raise(nameof(Events)); Raise(nameof(StreamHealth)); Raise(nameof(SignalSummary));
    }

    private static bool Matches(SignalJournalOutboxItem item, SignalOutboxDeliverySnapshot receipt) =>
        item.PayloadHash == receipt.PayloadHash && item.ScenarioEvent.SignalId == receipt.SignalId;

    private void FilterSignals()
    {
        VisibleSignals = Signals.Where(r => (SignalSymbol == "Все" || r.Symbol == SignalSymbol)
            && (SignalTimeframe == "Все" || r.Timeframe == SignalTimeframe)
            && (SignalStrategy == "Все" || r.Family == SignalStrategy)
            && (SignalStatus == "Все" || r.StatusKey == SignalStatus)).ToArray();
        Raise(nameof(VisibleSignals)); Raise(nameof(SignalSummary));
    }

    private void ResetJournalScope()
    {
        _journal = DesktopJournalState.Empty(Selection.Scope); _journalFingerprint = null;
        Signals = []; VisibleSignals = []; Events = []; StreamHealth = []; SelectedSignal = null;
        _entryCount = _acknowledgedEntries = _outboxEvents = _acknowledgedEvents = _integrityIssues = 0;
        foreach (string property in new[] { nameof(Signals), nameof(VisibleSignals), nameof(Events), nameof(StreamHealth), nameof(SignalSummary) }) Raise(property);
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
        await (_currentHistoryTask ?? Task.CompletedTask).ConfigureAwait(false);
    }

    private async Task OpenSignalChartAsync()
    {
        if (SelectedSignal is not { } row) return;
        try
        {
            if (SelectedSignal?.SignalId != row.SignalId) return;
            await NavigateChartAsync(row.Symbol, row.Timeframe).ConfigureAwait(false);
            if (SelectedSignal?.SignalId != row.SignalId || Selection.Symbol != row.Symbol || Selection.Timeframe != row.Timeframe) return;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception) { ShowCommandError(exception); }
    }

    private void QueueHistory() => _ = ChangeHistoryAsync(0);

    public Task ChangeHistoryAsync(int move)
    {
        Task? previousTask = _historyTask;
        CancellationTokenSource? previousStop = _historyStop;
        CancellationTokenSource requestStop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _historyStop = requestStop;
        long request = Interlocked.Increment(ref _historyRequest);
        previousStop?.Cancel();
        Task current = LoadHistoryCoreAsync(move, requestStop, request);
        _currentHistoryTask = current;
        _historyTask = previousTask is { IsCompleted: false } ? Task.WhenAll(previousTask, current) : current;
        return current;
    }

    private async Task LoadHistoryCoreAsync(int move, CancellationTokenSource requestStop, long request)
    {
        DesktopSelection selection = Selection;
        long version = Interlocked.Read(ref _selectionVersion);
        string? commit = CurrentFrame?.CommitHash;
        DesktopFrame source = CurrentFrame ?? EmptyFrame(selection);
        CancellationToken token = requestStop.Token;
        IsHistoryBusy = true; _historyIssue = string.Empty;
        try
        {
            DesktopFrame frame = move switch
            {
                < 0 => await _history.LoadOlderAsync(source, token).ConfigureAwait(false),
                > 0 => await _history.ReturnToLatestAsync(source, token).ConfigureAwait(false),
                _ => await _history.ReadAsync(source, token).ConfigureAwait(false)
            };
            await _dispatch(() =>
            {
                if (request != Interlocked.Read(ref _historyRequest)
                    || version != Interlocked.Read(ref _selectionVersion) || CurrentFrame?.CommitHash != commit) return;
                ChartFrame = frame;
                _historyIssue = frame.History?.Issue ?? string.Empty;
                if (move != 0) FollowLatest = move > 0;
                if (move > 0) FitRevision++;
                Raise(nameof(HistoryText)); NotifyHistoryCommands();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (IsReadFailure(e) || e is HttpRequestException or InvalidOperationException)
        {
            await _dispatch(() =>
            {
                if (request != Interlocked.Read(ref _historyRequest) || version != Interlocked.Read(ref _selectionVersion)) return;
                _historyIssue = $"История: {e.GetType().Name}; последний настоящий график сохранён.";
                Raise(nameof(HistoryText));
            }).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await _dispatch(() =>
                {
                    if (ReferenceEquals(_historyStop, requestStop)) _historyStop = null;
                    if (request == Interlocked.Read(ref _historyRequest)) { IsHistoryBusy = false; Raise(nameof(HistoryText)); }
                }).ConfigureAwait(false);
            }
            finally { requestStop.Dispose(); }
        }
    }

    private static DesktopFrame EmptyFrame(DesktopSelection selection)
    {
        SignalJournalSnapshot snapshot = new(null, null, new([]), new([]), new([]), new([]));
        return new(selection, "no-analytical-journal", SignalOnlyJournalRenderer.CreateView(selection.StreamId, snapshot), snapshot, [], [], null);
    }

    private void CancelHistory()
    {
        Interlocked.Increment(ref _historyRequest);
        _historyStop?.Cancel(); ChartFrame = null; _historyIssue = string.Empty;
        Raise(nameof(HistoryText));
    }
    private void NotifyHistoryCommands()
    {
        LoadOlderCommand.Notify(); LatestHistoryCommand.Notify(); OpenSignalChartCommand.Notify();
    }
}
