using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;

namespace TradingBot.Desktop.ViewModels;

public sealed partial class TerminalViewModel : ObservableObject, IAsyncDisposable
{
    private const string CursorHint = "Наведите курсор на свечу · колесо: масштаб · перетаскивание: панорама";
    private static readonly string[] Symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
    private readonly ISavedStateReader _reader;
    private readonly IRuntimeControl _runtime;
    private readonly Func<Action, Task> _dispatch;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _refreshSerial = new(1, 1);
    private Task? _monitoring;
    private InstrumentItem? _selectedInstrument;
    private string _selectedTimeframe = "30m";
    private int _selectedScope;
    private long _selectionVersion;
    private bool _deferSelectionRefresh;
    private DesktopFrame? _frame;
    private RuntimeStatus _status = RuntimeStatus.Unknown;
    private DesktopScope? _statusScope;
    private DateTimeOffset _lastStatusAt = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastRefreshAt;
    private string _error = string.Empty;
    private string _cursor = CursorHint;
    private bool _busy;
    private bool _follow = true;
    private int _chartRevision;
    private int _fitRevision;
    private SignalRow? _selectedSignal;
    private bool _showCompletedScenarios, _signalOverlayEnabled = true, _isSignalInspectorOpen;
    private string _chartRendererDiagnostics = "Unknown";
    public TerminalViewModel(ISavedStateReader reader, IRuntimeControl runtime,
        Func<Action, Task> dispatch, TimeProvider clock, ILiveMarketFeed liveFeed,
        IDesktopJournalReader journalReader, IDesktopHistoryService history)
    {
        _reader = reader;
        _runtime = runtime;
        _dispatch = dispatch;
        _clock = clock;
        _liveFeed = liveFeed;
        _journalReader = journalReader;
        _history = history;
        ReconnectCommand = new(() =>
        {
            _liveFeed.RequestReconnect();
            ApplyLiveView();
            return Task.CompletedTask;
        }, () => LiveView.State != LiveConnectionState.Blocked, ShowCommandError);
        Instruments = new(Symbols.Select(static s => new InstrumentItem(s)));
        _selectedInstrument = Instruments[0];
        Layers = new([
            new("donchian", "Donchian", "Условие / уровни каналов, рассчитанные runtime"),
            new("structure", "Структура", "Сохранённые локальные уровни; только после availability"),
            new("htf", "HTF", "Сохранённые старшие уровни и причинный контекст"),
            new("kemad", "KEMAD · diag", "Только диагностика; не фильтр допуска"),
            new("pivot", "Pivot ST · exit", "Подтверждённый HL2 Pivot SuperTrend; альтернативный выход"),
            new("levels", "Entry / SL / TP", "Сохранённая геометрия; не ордера или реальные исполнения"),
            new("events", "События", "Причинные входы и выходы из journal; без выдуманной цены исполнения")]);
        foreach (LayerOption layer in Layers) layer.PropertyChanged += LayerChanged;
        RefreshCommand = new(() => RefreshAsync(_lifetime.Token), () => !_busy, ShowCommandError);
        StartCommand = new(() => ChangeRuntimeAsync(start: true), () => CanStart, ShowCommandError);
        StopCommand = new(() => ChangeRuntimeAsync(start: false), () => CanStop, ShowCommandError);
        FitCommand = new(() => { FitRevision++; FollowLatest = true; return Task.CompletedTask; }, () => ChartFrame is not null, ShowCommandError);
        LoadOlderCommand = new(() => ChangeHistoryAsync(-1), () => !IsHistoryBusy && ChartFrame?.History?.CanLoadOlder == true, ShowCommandError);
        LatestHistoryCommand = new(() => ChangeHistoryAsync(1), () => !IsHistoryBusy, ShowCommandError);
        OpenSignalChartCommand = new(OpenSignalChartAsync, () => SelectedSignal is not null, ShowCommandError);
    }

    public ObservableCollection<InstrumentItem> Instruments { get; }
    public ObservableCollection<LayerOption> Layers { get; }
    public IReadOnlyList<string> Timeframes { get; } = ["30m", "1h", "4h", "1d"];
    public IReadOnlyList<string> Scopes { get; } = ["Эксперимент · только чтение", "Локальный Signal-only"];
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand StartCommand { get; }
    public AsyncCommand StopCommand { get; }
    public AsyncCommand FitCommand { get; }
    public IReadOnlyList<AttemptRow> Attempts { get; private set; } = [];
    public IReadOnlyList<SignalRow> Signals { get; private set; } = [];
    public IReadOnlyList<ExitRow> Exits { get; private set; } = [];
    public IReadOnlyList<ExitRow> VisibleExits { get; private set; } = [];
    public bool ShowCompletedScenarios
    {
        get => _showCompletedScenarios;
        set { if (Set(ref _showCompletedScenarios, value)) FilterExits(); }
    }
    public IReadOnlyList<StatisticRow> Statistics { get; private set; } = [];
    public IReadOnlyList<EntryStatisticRow> EntryStatistics { get; private set; } = [];
    public IReadOnlyList<TerminalRow> Events { get; private set; } = [];

    public InstrumentItem? SelectedInstrument
    {
        get => _selectedInstrument;
        set { if (value is not null && Set(ref _selectedInstrument, value)) { Raise(nameof(SelectedSymbol)); Raise(nameof(IsBitcoinSelected)); SelectionChanged(); } }
    }
    public bool IsBitcoinSelected => SelectedSymbol == "BTCUSDT";
    public string SelectedSymbol
    {
        get => SelectedInstrument?.Symbol ?? "BTCUSDT";
        set => SelectedInstrument = Instruments.First(item => item.Symbol == value);
    }
    public string SelectedTimeframe
    {
        get => _selectedTimeframe;
        set { if (Timeframes.Contains(value) && Set(ref _selectedTimeframe, value)) SelectionChanged(resetOverview: true); }
    }
    public int SelectedScope
    {
        get => _selectedScope;
        set { if (value is 0 or 1 && Set(ref _selectedScope, value)) { ResetJournalScope(); SelectionChanged(resetOverview: true); } }
    }
    public DesktopSelection Selection => new(SelectedSymbol, SelectedTimeframe, SelectedScope == 0 ? DesktopScope.Experiment : DesktopScope.Local);
    public bool IsReadOnly => SelectedScope == 0;
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) NotifyCommands(); } }
    public bool CanChangeScope => !IsBusy;
    public bool CanStart => !IsReadOnly && !IsBusy && Status.CanStart;
    public bool CanStop => !IsReadOnly && !IsBusy && Status.IsRunning;
    public RuntimeStatus Status { get => _status; private set { if (Set(ref _status, value)) NotifySummary(); } }
    public DesktopFrame? CurrentFrame { get => _frame; private set { if (Set(ref _frame, value)) ApplyPresentation(); } }
    public string Error { get => _error; private set => Set(ref _error, value); }
    public bool HasError => Error.Length != 0;
    public string CursorText { get => _cursor; set => Set(ref _cursor, value); }
    public bool FollowLatest
    {
        get => _follow;
        set
        {
            if (Set(ref _follow, value) && value && ChartFrame?.History?.Following == false && !IsHistoryBusy)
                LatestHistoryCommand.Execute(null);
        }
    }
    public int ChartRevision { get => _chartRevision; private set => Set(ref _chartRevision, value); }
    public int FitRevision { get => _fitRevision; private set => Set(ref _fitRevision, value); }
    public bool SignalOverlayEnabled
    {
        get => _signalOverlayEnabled;
        set { if (Set(ref _signalOverlayEnabled, value)) ChartRevision++; }
    }
    public bool IsSignalInspectorOpen
    {
        get => _isSignalInspectorOpen;
        set => Set(ref _isSignalInspectorOpen, value);
    }
    public SignalRow? SelectedSignal
    {
        get => _selectedSignal;
        set
        {
            if (!Set(ref _selectedSignal, value)) return;
            Raise(nameof(FocusedSignalId)); Raise(nameof(SelectedSignalId)); Raise(nameof(SignalInspectorText)); Raise(nameof(SignalInspector));
            ChartRevision++; OpenSignalChartCommand.Notify();
            if (value is not null) _ = OpenSignalChartAsync();
        }
    }
    public string? FocusedSignalId => SelectedSignalId;
    public string? SelectedSignalId => SelectedSignal is { } row && row.Symbol == SelectedSymbol && row.Timeframe == SelectedTimeframe
        ? row.SignalId : null;
    private static string Freshness(DataFreshness value) => value switch
    {
        DataFreshness.Fresh => "Fresh",
        DataFreshness.Stale => "Stale",
        _ => "Unknown"
    };
    public string RuntimeText => Status.State == "Expired" ? "Runtime lease: Expired"
        : Status.Pid is { } pid ? $"{Status.State} · PID {pid}" : Status.State;
    public string ModeNote => IsReadOnly
        ? "Защищённый 48-часовой эксперимент: только чтение. Start/Stop заблокированы."
        : "Отдельная локальная сессия · public Signal-only · Telegram не требуется";
    public string MarketFreshness => CurrentFrame?.LastClosedAt is { } closed
        ? $"{(IsAnalyticallyLate ? "Устаревшие" : "Свежие")} закрытые данные · {DisplayText.Utc(closed)} UTC"
        : "Закрытые данные: Unknown";
    public string CompactIntegrityText => $"WS {LiveView.State} · ticker {Freshness(LiveView.TickerFreshness)} · close {Freshness(LiveView.ClosedCandleFreshness)} · history {HistoryReadiness} · signals {SignalReadiness} · Live ≠ History ≠ Replay";
    public IReadOnlyList<StatusBadge> IntegrityBadges
    {
        get
        {
            static StatusBadge Badge(string text, string tone) => tone switch
            {
                "ok" => new(text, "#83CEB0", "#172A24", "#284B3F"),
                "warn" => new(text, "#E2BD7B", "#2B2418", "#504026"),
                "bad" => new(text, "#E89A9A", "#2F1D20", "#593238"),
                _ => new(text, "#9AA6B5", "#1A2029", "#2D3643")
            };
            string wsTone = LiveView.State switch
            {
                LiveConnectionState.Connected => "ok",
                LiveConnectionState.Connecting or LiveConnectionState.Reconnecting or LiveConnectionState.Stale => "warn",
                LiveConnectionState.Blocked or LiveConnectionState.Faulted or LiveConnectionState.Stopped => "bad",
                _ => "muted"
            };
            string FreshTone(DataFreshness value) => value switch
            {
                DataFreshness.Fresh => "ok",
                DataFreshness.Stale => "warn",
                _ => "muted"
            };
            string historyLabel, historyTone;
            if (ChartFrame?.History is not { } history)
            {
                historyLabel = "History Unknown";
                historyTone = "muted";
            }
            else if (history.MissingBars > 0)
            {
                historyLabel = $"History gaps {history.MissingBars}";
                historyTone = "bad";
            }
            else if (history.Issue is not null)
            {
                historyLabel = "History limited";
                historyTone = "warn";
            }
            else
            {
                historyLabel = $"History {ChartFrame.IndicatorCoverage}/{ChartFrame.Overlays.Count}";
                historyTone = ChartFrame.IndicatorCoverage > 0 ? "ok" : "warn";
            }
            string signalTone = SignalReadiness switch
            {
                "Fresh" => "ok",
                "Stale" => "warn",
                _ => "muted"
            };
            return
            [
                Badge($"WS {LiveView.State}", wsTone),
                Badge($"Ticker {Freshness(LiveView.TickerFreshness)}", FreshTone(LiveView.TickerFreshness)),
                Badge($"Close {Freshness(LiveView.ClosedCandleFreshness)}", FreshTone(LiveView.ClosedCandleFreshness)),
                Badge(historyLabel, historyTone),
                Badge($"Signals {SignalReadiness}", signalTone),
                Badge("Live ≠ History ≠ Replay", "muted")
            ];
        }
    }
    public string HistoryReadiness
    {
        get
        {
            DesktopFrame? frame = ChartFrame;
            if (frame?.History is not { } history) return "Unknown";
            string bars = history.MissingBars > 0 ? $"gaps {history.MissingBars}"
                : history.Issue is null ? "bars complete" : "bars limited";
            string indicators = frame.IndicatorCoverage == 0 ? "indicator values Unknown"
                : $"indicator values {frame.IndicatorCoverage}/{frame.Overlays.Count}";
            return $"{bars} · {indicators} · warmup {history.WarmupBars}";
        }
    }
    public string SignalReadiness => CurrentFrame is null || SelectedStream is null || SelectedStream.ReadError is not null ? "Unknown"
        : !Status.IsRunning || SelectedStream.FaultStage is not null || IsAnalyticallyLate ? "Stale"
        : "Fresh";
    public string ChartRendererDiagnostics
    {
        get => _chartRendererDiagnostics;
        internal set { if (Set(ref _chartRendererDiagnostics, value)) Raise(nameof(TechnicalDiagnosticsText)); }
    }
    public string TechnicalDiagnosticsText => $"{ConnectionText}\nTicker {LatestPrice} · {LiveTimingText}\nClosed journal: {MarketFreshness}\nHistory/indicators: {HistoryReadiness}\nSignal journal: {SignalReadiness} · checkpoint {DisplayText.Utc(CurrentFrame?.Snapshot.Checkpoint?.EventTime.Value)}\nChart renderer: {ChartRendererDiagnostics}";
    public string ClosedPriceText => "Journal close " + DisplayText.Number(CurrentFrame?.LastCandle?.Close);
    public string ChartTitle => SelectedTimeframe switch
    {
        "30m" => $"{SelectedSymbol} · 30m / HTF 1h",
        "1h" => $"{SelectedSymbol} · 1h / HTF 4h",
        "4h" => $"{SelectedSymbol} · 4h / HTF 1d",
        "1d" => $"{SelectedSymbol} · 1d",
        _ => $"{SelectedSymbol} · {SelectedTimeframe}"
    };
    public string SnapshotText => CurrentFrame is { } frame
        ? $"Аналитика journal {DisplayText.Utc(frame.CapturedAt)} UTC · checkpoint {DisplayText.Utc(frame.Snapshot.Checkpoint?.EventTime.Value)} · график {ChartFrame?.Candles.Count ?? 0} свечей · UI {DisplayText.Utc(_lastRefreshAt)} UTC"
        : $"Сохранённый snapshot недоступен. Без фиктивных свечей · UI проверка {DisplayText.Utc(_lastRefreshAt)} UTC";
    public string StructureText => CurrentFrame?.View.CurrentMarketState is { } m ? DisplayText.Direction(m.LocalDirection) : DisplayText.Unknown;
    public string HtfText => CurrentFrame?.View.CurrentMarketState is { } m ? $"{m.HigherTimeframe} · {DisplayText.Direction(m.HigherDirection)}" : DisplayText.Unknown;
    public string RegimeText => CurrentFrame?.View.CurrentMarketState is { } m ? $"{m.LocalRegime.Confirmed} / HTF {m.HigherRegime.Confirmed}" : DisplayText.Unknown;
    public string RegimeReason => CurrentFrame?.View.CurrentMarketState?.LocalRegime.UnknownReason ?? "Нет сохранённого подтверждения режима";
    public string LevelsText => CurrentFrame?.View.CurrentMarketState is { } m
        ? string.Join("\n", m.LocalZones.Where(static z => z.Active).Select(z => $"Local {z.Role}: {DisplayText.Number(z.Anchor)}")
            .Concat(m.HigherZones.Where(static z => z.Active).Select(z => $"HTF {z.Role}: {DisplayText.Number(z.Anchor)}")))
        : DisplayText.Unknown;
    public string FeatureText
    {
        get
        {
            if (CurrentFrame is not { Overlays.Count: > 0 } frame) return DisplayText.Unknown;
            SavedOverlayPoint p = frame.Overlays[^1];
            return $"ATR8 {DisplayText.Number(p.Features?.Atr8)} · MTR8 {DisplayText.Number(p.Features?.Mtr8)}\nATR/MTR {DisplayText.Number(p.Features?.AtrMtr)} · TR/prior MTR {DisplayText.Number(p.Features?.CurrentTrPriorMtr)}\nOBV {DisplayText.Number(p.ExitFeatures?.Obv)} · HMA22 {DisplayText.Number(p.ExitFeatures?.ObvHma22)}\nDI+ {DisplayText.Number(p.ExitFeatures?.PlusDi60)} · DI− {DisplayText.Number(p.ExitFeatures?.MinusDi60)}";
        }
    }
    public string AuxiliaryContext => CurrentFrame?.Snapshot.Diagnostics.LastOrDefault(d => d.EntryEvaluations is not null)
        ?.EntryEvaluations?.FirstOrDefault(e => e.DiagnosticContext is not null)?.DiagnosticContext is { } context
            ? CoreJsonSerializer.Serialize(context) : "Unknown: для этого среза дополнительный контекст не сохранён.";
    public string AdmissionText => Attempts.Count == 0 ? "Оценка текущей свечи не сохранена: Unknown."
        : $"{Attempts.Count} направленных оценок · причины ниже получены из journal, не вычислены UI";
    public string RowCounts => $"Все сигналы {Signals.Count} · сценарии графика {Exits.Count} · общие события {Events.Count} (последние 500)";

    public void StartMonitoring()
    {
        _marketMonitoring ??= _liveFeed.RunAsync(_lifetime.Token);
        _liveMonitoring ??= MonitorLiveAsync(_lifetime.Token);
        _monitoring ??= MonitorAsync(_lifetime.Token);
    }

    private async Task MonitorAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(false);
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(5), _clock);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                await RefreshAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        long version = Interlocked.Read(ref _selectionVersion);
        DesktopSelection selection = Selection;
        await _refreshSerial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RuntimeStatus? status = null;
            if (_statusScope != selection.Scope || _clock.GetUtcNow() - _lastStatusAt >= TimeSpan.FromSeconds(5))
            {
                try { status = await _runtime.StatusAsync(selection.Scope, cancellationToken).ConfigureAwait(false); }
                catch (Exception e) when (IsReadFailure(e)) { status = RuntimeStatus.Unknown; }
            }
            DesktopFrame? frame = null;
            string? error = null;
            try
            {
                frame = await _reader.ReadAsync(selection, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                error = $"Чтение недоступно ({e.GetType().Name}). Последний сохранённый срез не подменяется фиктивными данными.";
            }
            DesktopJournalState? overview = null;
            try { overview = await _journalReader.ReadAsync(selection.Scope, cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (IsReadFailure(e)) { error ??= $"Общий journal: {e.GetType().Name}; предыдущие записи сохранены."; }
            await _dispatch(() =>
            {
                if (version != Interlocked.Read(ref _selectionVersion)) return;
                if (status is not null) { Status = status; _statusScope = selection.Scope; _lastStatusAt = _clock.GetUtcNow(); }
                if (overview is not null) ApplyJournal(overview);
                if (frame is not null) CurrentFrame = frame;
                Error = error ?? string.Empty;
                _lastRefreshAt = _clock.GetUtcNow();
                Raise(nameof(HasError));
                ApplyLiveView();
                NotifySummary();
                QueueHistory();
            }).ConfigureAwait(false);
        }
        finally { _refreshSerial.Release(); }
    }

    private void SelectionChanged(bool resetOverview = false)
    {
        Interlocked.Increment(ref _selectionVersion);
        CancelHistory();
        CurrentFrame = null;
        CursorText = CursorHint;
        if (resetOverview)
        {
            _statusScope = null;
            Status = RuntimeStatus.Unknown;
            foreach (InstrumentItem item in Instruments) { item.Price = DisplayText.Unknown; item.UpdatedAt = "нет live-данных"; }
        }
        Error = string.Empty;
        Raise(nameof(HasError));
        NotifySummary();
        ApplyLiveView();
        if (!_deferSelectionRefresh && _monitoring is not null) RefreshCommand.Execute(null);
    }

    private void ApplyPresentation()
    {
        if (CurrentFrame is { } current)
            ChartFrame = ChartFrame is { History: not null } previous && previous.Selection == current.Selection
                ? current with { Candles = previous.Candles, Overlays = previous.Overlays, History = previous.History }
                : current;
        else ChartFrame = null;
        Attempts = CurrentFrame is { } a ? TerminalPresentation.Attempts(a) : [];
        Exits = CurrentFrame is { } e ? TerminalPresentation.Exits(e) : [];
        FilterExits();
        Statistics = CurrentFrame is { } x ? TerminalPresentation.Statistics(x) : [];
        EntryStatistics = CurrentFrame is { } t ? TerminalPresentation.EntryStatistics(t) : [];
        foreach (string property in new[] { nameof(Attempts), nameof(Exits), nameof(Statistics), nameof(EntryStatistics) }) Raise(property);
        ChartRevision++;
        NotifySummary();
    }

    private void FilterExits()
    {
        VisibleExits = ShowCompletedScenarios ? Exits : Exits.Where(static row => row.State == "Active").ToArray();
        Raise(nameof(VisibleExits));
    }

    private async Task ChangeRuntimeAsync(bool start)
    {
        if (IsReadOnly) throw new InvalidOperationException("The protected experiment cannot be controlled from Desktop.");
        DesktopScope scope = Selection.Scope;
        IsBusy = true;
        Raise(nameof(CanChangeScope));
        try
        {
            Status = start ? await _runtime.StartAsync(scope, _lifetime.Token) : await _runtime.StopAsync(scope, _lifetime.Token);
            _lastStatusAt = DateTimeOffset.MinValue;
            await RefreshAsync(_lifetime.Token);
        }
        finally { IsBusy = false; Raise(nameof(CanChangeScope)); }
    }

    private void LayerChanged(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(LayerOption.Enabled)) ChartRevision++; }
    private void ShowCommandError(Exception exception)
    {
        Error = $"Операция Desktop не завершена ({exception.GetType().Name}). Runtime не завершается принудительно.";
        Raise(nameof(HasError));
    }
    private static bool IsReadFailure(Exception e) => e is IOException or InvalidDataException or SqliteException
        or JsonException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or PlatformNotSupportedException or TimeoutException;

    private void NotifyCommands()
    {
        Raise(nameof(CanStart)); Raise(nameof(CanStop));
        StartCommand.Notify(); StopCommand.Notify(); RefreshCommand.Notify(); FitCommand.Notify();
    }
    private void NotifySummary()
    {
        foreach (string property in new[] { nameof(RuntimeText), nameof(IsReadOnly), nameof(ModeNote), nameof(MarketFreshness),
            nameof(CompactIntegrityText), nameof(IntegrityBadges), nameof(HistoryReadiness), nameof(SignalReadiness), nameof(TechnicalDiagnosticsText),
            nameof(ConnectionText), nameof(LatestPrice), nameof(PriceStateText), nameof(LiveTimingText), nameof(ChartTitle), nameof(SnapshotText),
            nameof(StructureText), nameof(HtfText), nameof(RegimeText), nameof(RegimeReason), nameof(LevelsText), nameof(FeatureText),
            nameof(AuxiliaryContext), nameof(AdmissionText), nameof(RowCounts), nameof(FocusedSignalId), nameof(SelectedSignalId), nameof(SignalInspectorText), nameof(SignalInspector) }) Raise(property);
        Raise(nameof(ClosedPriceText));
        Raise(nameof(HasAnalyticalWarning)); Raise(nameof(AnalyticalWarning)); Raise(nameof(RuntimeColor)); Raise(nameof(HistoryText));
        NotifyCommands();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        _historyStop?.Cancel();
        if (_monitoring is not null) await _monitoring.ConfigureAwait(false);
        if (_liveMonitoring is not null) await _liveMonitoring.ConfigureAwait(false);
        if (_marketMonitoring is not null) await _marketMonitoring.ConfigureAwait(false);
        if (_historyTask is not null) await _historyTask.ConfigureAwait(false);
        await _history.DisposeAsync().ConfigureAwait(false);
        _historyStop?.Dispose();
        await _liveFeed.DisposeAsync().ConfigureAwait(false);
        await _refreshSerial.WaitAsync().ConfigureAwait(false);
        _refreshSerial.Release();
        foreach (LayerOption layer in Layers) layer.PropertyChanged -= LayerChanged;
        if (_reader is IDisposable disposable) disposable.Dispose();
        if (_journalReader is IDisposable journalReader) journalReader.Dispose();
        _refreshSerial.Dispose();
        _lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
