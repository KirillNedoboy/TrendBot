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
    private Task? _historyTask;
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
            if (Set(ref _chartFrame, value)) { Raise(nameof(SnapshotText)); Raise(nameof(HistoryText)); NotifyCommands(); }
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

    private Task OpenSignalChartAsync()
    {
        if (SelectedSignal is { } row) { SelectedSymbol = row.Symbol; SelectedTimeframe = row.Timeframe; }
        return Task.CompletedTask;
    }

    private void QueueHistory() => _ = ChangeHistoryAsync(0);

    public Task ChangeHistoryAsync(int move)
    {
        if (_historyTask is { IsCompleted: false }) return Task.CompletedTask;
        _historyTask = LoadHistoryCoreAsync(move);
        return _historyTask;
    }

    private async Task LoadHistoryCoreAsync(int move)
    {
        if (IsHistoryBusy) return;
        DesktopSelection selection = Selection;
        long version = Interlocked.Read(ref _selectionVersion);
        string? commit = CurrentFrame?.CommitHash;
        DesktopFrame source = CurrentFrame ?? EmptyFrame(selection);
        _historyStop?.Dispose();
        _historyStop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        CancellationToken token = _historyStop.Token;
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
                if (version != Interlocked.Read(ref _selectionVersion) || CurrentFrame?.CommitHash != commit) return;
                ChartFrame = frame;
                _historyIssue = frame.History?.Issue ?? string.Empty;
                if (move != 0) FollowLatest = move > 0;
                if (move > 0) FitRevision++;
                Raise(nameof(HistoryText)); NotifyHistoryCommands();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (IsReadFailure(e) || e is HttpRequestException)
        {
            await _dispatch(() =>
            {
                if (version != Interlocked.Read(ref _selectionVersion)) return;
                _historyIssue = $"История: {e.GetType().Name}; последний настоящий график сохранён.";
                Raise(nameof(HistoryText));
            }).ConfigureAwait(false);
        }
        finally { await _dispatch(() => { IsHistoryBusy = false; Raise(nameof(HistoryText)); }).ConfigureAwait(false); }
    }

    private static DesktopFrame EmptyFrame(DesktopSelection selection)
    {
        SignalJournalSnapshot snapshot = new(null, null, new([]), new([]), new([]), new([]));
        return new(selection, "no-analytical-journal", SignalOnlyJournalRenderer.CreateView(selection.StreamId, snapshot), snapshot, [], [], null);
    }

    private void CancelHistory()
    {
        _historyStop?.Cancel(); ChartFrame = null; _historyIssue = string.Empty;
        Raise(nameof(HistoryText));
    }
    private void NotifyHistoryCommands()
    {
        LoadOlderCommand.Notify(); LatestHistoryCommand.Notify(); OpenSignalChartCommand.Notify();
    }
}
