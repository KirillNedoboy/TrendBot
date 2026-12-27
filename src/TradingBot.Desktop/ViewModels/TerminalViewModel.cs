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
    private static IReadOnlyList<string> Symbols => FourHourUniverse.AllSymbols;
    private readonly ISavedStateReader _reader;
    private readonly IRuntimeControl _runtime;
    private readonly bool _attachReadOnly;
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
    private string _chartRendererDiagnostics = "Нативный свечной график · локальный read-only";
    public TerminalViewModel(ISavedStateReader reader, IRuntimeControl runtime,
        Func<Action, Task> dispatch, TimeProvider clock, ILiveMarketFeed liveFeed,
        IDesktopJournalReader journalReader, IDesktopHistoryService history, bool attachReadOnly = false, FinancialChartStateStore? exitPreferences = null,
        IDesktopCandidateReader? candidateReader = null, ILocalCandleStore? candleStore = null)
    {
        _candleStore = candleStore;
        _candidateReader = candidateReader;
        _exitPreferences = exitPreferences;
        ReadExitPreferences();
        _reader = reader;
        _runtime = runtime;
        _attachReadOnly = attachReadOnly;
        _selectedScope = attachReadOnly ? 1 : 0;
        if (attachReadOnly) _selectedTimeframe = "1h";
        _dispatch = dispatch;
        _clock = clock;
        _liveFeed = liveFeed;
        _journalReader = journalReader;
        _history = history;
        ReconnectCommand = new(() =>
        {
            if (!_attachReadOnly) _liveFeed.RequestReconnect();
            ApplyLiveView();
            return Task.CompletedTask;
        }, () => !_attachReadOnly && LiveView.State != LiveConnectionState.Blocked, ShowCommandError);
        var chartSymbols = attachReadOnly ? DesktopMarket.AttachmentSymbols : Symbols;
        Instruments = new(chartSymbols.Select(static s => new InstrumentItem(s)));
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
        FitCommand = new(() => { FitRevision++; FollowLatest = true; return Task.CompletedTask; }, () => false, ShowCommandError);
        LoadOlderCommand = new(() => ChangeHistoryAsync(-1), () => false, ShowCommandError);
        LatestHistoryCommand = new(() => ChangeHistoryAsync(1), () => false, ShowCommandError);
        OpenSignalChartCommand = new(OpenSignalChartAsync, () => SelectedSignal is not null, ShowCommandError);
        InitializeChartCommands();
        RefreshSignalOptions();
    }

    public ObservableCollection<InstrumentItem> Instruments { get; }
    public ObservableCollection<LayerOption> Layers { get; }
    public IReadOnlyList<string> Timeframes { get; } = ["30m", "1h", "4h", "1d"];
    public IReadOnlyList<string> Scopes => ["Эксперимент · только чтение",
        _attachReadOnly ? "Локальный Signal-only · просмотр" : "Локальный Signal-only"];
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
        set
        {
            if (_attachReadOnly && value != 1) return;
            if (value is 0 or 1 && Set(ref _selectedScope, value)) { ResetJournalScope(); SelectionChanged(resetOverview: true); }
        }
    }
    public DesktopSelection Selection => new(SelectedSymbol, SelectedTimeframe, SelectedScope == 0 ? DesktopScope.Experiment : DesktopScope.Local);
    internal bool IsLocalFourHour => FourHourJournalProjection.IsLocal(Selection);
    public bool IsReadOnly => SelectedScope == 0;
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) NotifyCommands(); } }
    public bool CanChangeScope => !_attachReadOnly && !IsBusy;
    internal bool IsReadOnlyAttachment => _attachReadOnly;
    public bool CanStart => !_attachReadOnly && !IsReadOnly && !IsBusy && (Status.CanStart || Status.IsRunning && _journal.FourHourError is not null);
    public bool CanStop => !_attachReadOnly && !IsReadOnly && !IsBusy && Status.IsRunning;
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
            Set(ref _follow, value);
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
            if (_applyingSignalRows || !Set(ref _selectedSignal, value)) return;
            _selectedInspectorScenario = null;
            Raise(nameof(SelectedInspectorScenario));
            Raise(nameof(ExitPolicyChoices)); Raise(nameof(SelectedExitPolicy)); Raise(nameof(SelectedExitSummary)); Raise(nameof(SelectedPolicyTarget)); Raise(nameof(FocusedSignalId)); Raise(nameof(SelectedSignalId)); Raise(nameof(SignalInspectorText)); Raise(nameof(SignalInspector));
            Raise(nameof(SignalLifecycle));
            Raise(nameof(SignalInspectorDetailsText));
            ChartRevision++; OpenSignalChartCommand.Notify();
            if (_candleStore is not null) _ = LoadSignalChartAsync(value);
            if (value is { IsCandidate: false }) _ = OpenSignalChartAsync();
        }
    }
    public string? FocusedSignalId => SelectedSignalId;
    public string? SelectedSignalId => SelectedSignal is { } row && row.Symbol == SelectedSymbol && row.Timeframe == SelectedTimeframe
        ? row.SignalId : null;
    public DateTimeOffset? SelectedSignalChartTime => SelectedSignalId is null || ChartFrame is not { } frame
        ? null : frame.FourHour is null ? SelectedSignal?.DecisionAt
        : frame.Candles.FirstOrDefault(c => c.ClosedAt == SelectedSignal?.DecisionAt)?.OpenAt;
    public int SignalFocusRevision { get; private set; }
    public string AssemblyVersion { get; } = BuildInfo.InformationalVersion;
    private static string Freshness(DataFreshness value) => value switch
    {
        DataFreshness.Fresh => "Fresh",
        DataFreshness.Stale => "Stale",
        _ => "Unknown"
    };
    public string RuntimeText => _attachReadOnly ? "1ч: процесс не проверен · только чтение"
        : Status.State == "Expired" ? "Runtime lease: Expired"
        : Status.Pid is { } pid ? $"{Status.State} · PID {pid}" : Status.State;
    public string ModeNote => IsReadOnly
        ? "Защищённый 48-часовой эксперимент: только чтение. Start/Stop заблокированы."
        : _attachReadOnly ? "Локальные журналы 30м/1ч/4ч: только чтение. Start/Stop заблокированы."
        : "Отдельная локальная сессия · public Signal-only · Telegram не требуется";
    public string MarketFreshness => CurrentFrame?.LastClosedAt is { } closed
        ? $"{(IsAnalyticallyLate ? "Устаревшие" : "Свежие")} закрытые данные · {DisplayText.Utc(closed)} UTC"
        : "Закрытые данные: Unknown";
    public string CompactIntegrityText => _attachReadOnly ? $"Котировки отключены · журнал {HistoryReadiness} · сигналы {SignalReadiness}"
        : IsLocalFourHour ? $"{HistoryReadiness} · сигналы {SignalReadiness} · тикеры списка инструментов Binance"
        : $"WS {LiveView.State} · ticker {Freshness(LiveView.TickerFreshness)} · close {Freshness(LiveView.ClosedCandleFreshness)} · history {HistoryReadiness} · signals {SignalReadiness} · Live ≠ History ≠ Replay";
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
            if (IsLocalFourHour)
                return [
                    Badge($"OKX 4h · журнал {DisplayText.Utc(CurrentFrame?.LastClosedAt)}", IsAnalyticallyLate ? "warn" : "ok"),
                    Badge($"Signals {SignalReadiness}", SignalReadiness == "Fresh" ? "ok" : "warn"),
                    Badge(_attachReadOnly ? "Котировки отключены" : "Тикеры списка · Binance", "muted")
                ];
            historyLabel = CurrentFrame is null ? "Journal Unknown" : "Journal snapshot";
            historyTone = CurrentFrame is null ? "muted" : "ok";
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
                Badge("Нативный график · History/Replay отдельно", "muted")
            ];
        }
    }
    public string HistoryReadiness
    {
        get
        {
            DesktopFrame? frame = CurrentFrame;
            if (frame?.FourHour is not null) return $"OKX · 4h · журнал до {DisplayText.Utc(frame.LastClosedAt)} UTC";
            if (frame is null) return "Journal Unknown";
            string checkpoint = DisplayText.Utc(frame.Snapshot.Checkpoint?.EventTime.Value);
            return $"Journal snapshot · checkpoint {checkpoint} · display history disabled";
        }
    }
    public string SignalReadiness => CurrentFrame?.FourHour is { } series
        ? FourHourReady(series) && !IsAnalyticallyLate ? "Fresh" : "Stale"
        : CurrentFrame is null || SelectedStream is null || SelectedStream.ReadError is not null ? "Unknown"
        : (!_attachReadOnly && !Status.IsRunning) || SelectedStream.FaultStage is not null || IsAnalyticallyLate ? "Stale"
        : _attachReadOnly ? "Unknown" : "Fresh";
    public string ChartRendererDiagnostics
    {
        get => _chartRendererDiagnostics;
        internal set { if (Set(ref _chartRendererDiagnostics, value)) Raise(nameof(TechnicalDiagnosticsText)); }
    }
    public string TechnicalDiagnosticsText => IsLocalFourHour
        ? $"{ConnectionText}\n{SnapshotText}\n{MarketFreshness}\n{ChartRendererDiagnostics}\nAssembly {AssemblyVersion}"
        : $"{ConnectionText}\nTicker {LatestPrice} · {LiveTimingText}\nClosed journal: {MarketFreshness}\n{HistoryReadiness}\nSignal journal: {SignalReadiness} · checkpoint {DisplayText.Utc(CurrentFrame?.Snapshot.Checkpoint?.EventTime.Value)}\n{ChartRendererDiagnostics}\nAssembly {AssemblyVersion}";
    public string ClosedPriceText => IsLocalFourHour ? $"Закрытие {DisplayText.Utc(CurrentFrame?.LastClosedAt)} UTC"
        : "Journal close " + DisplayText.Number(CurrentFrame?.LastCandle?.Close);
    public string ChartTitle => SelectedTimeframe switch
    {
        "30m" => $"{SelectedSymbol} · 30m / HTF 1h",
        "1h" => $"{SelectedSymbol} · 1h / HTF 4h",
        "4h" => $"{SelectedSymbol} · 4h / HTF 1d" + (IsLocalFourHour ? " · OKX" : ""),
        "1d" => $"{SelectedSymbol} · 1d",
        _ => $"{SelectedSymbol} · {SelectedTimeframe}"
    };
    public string SnapshotText => CurrentFrame?.FourHour is { } series
        ? $"OKX · 4h · последнее закрытие {DisplayText.Utc(CurrentFrame.LastClosedAt)} UTC · последний час {DisplayText.Utc(series.SourceCloseUtc)} UTC · {FourHourHealth(series)}"
        : CurrentFrame is { } frame
        ? $"Аналитика journal {DisplayText.Utc(frame.CapturedAt)} UTC · checkpoint {DisplayText.Utc(frame.Snapshot.Checkpoint?.EventTime.Value)} · UI {DisplayText.Utc(_lastRefreshAt)} UTC"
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
    public string RowCounts => $"Все сигналы {Signals.Count} · модельные сценарии {Exits.Count} · общие события {Events.Count} (последние 500)";

    public void StartMonitoring()
    {
        if (!_attachReadOnly)
        {
            _marketMonitoring ??= _liveFeed.RunAsync(_lifetime.Token);
            _liveMonitoring ??= MonitorLiveAsync(_lifetime.Token);
        }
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
            DesktopJournalState? overview = null;
            try { overview = await _journalReader.ReadAsync(selection.Scope, cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (IsReadFailure(e)) { error ??= $"Общий journal: {e.GetType().Name}; предыдущие записи сохранены."; }
            CandidateReadResult? candidates = null;
            DateTimeOffset candidateReadAt = _clock.GetUtcNow();
            if (selection.Scope == DesktopScope.Local && _candidateReader is not null
                && candidateReadAt - _lastCandidateRead >= TimeSpan.FromSeconds(15))
            {
                try { candidates = await _candidateReader.ReadAsync(candidateReadAt, cancellationToken).ConfigureAwait(false); }
                catch (Exception e) when (IsReadFailure(e)) { candidates = new([], $"Кандидаты: Unknown ({e.GetType().Name})."); }
            }
            bool localFourHour = FourHourJournalProjection.IsLocal(selection);
            if (localFourHour)
            {
                if (overview is not null)
                {
                    var now = _clock.GetUtcNow();
                    frame = CurrentFrame is { FourHour: not null } saved && saved.Selection == selection
                        && saved.FourHourCut == overview.FourHour?.UpdatedUtc && saved.FourHourCut <= now
                        && ReferenceEquals(_journal.FourHour, overview.FourHour)
                        ? saved : FourHourJournalProjection.CreateJournalFrame(EmptyFrame(selection), overview, now);
                }
            }
            else if (overview is not null)
            {
                frame = JournalFrame(overview, selection);
            }
            await _dispatch(() =>
            {
                if (version != Interlocked.Read(ref _selectionVersion)) return;
                if (status is not null) { Status = status; _statusScope = selection.Scope; _lastStatusAt = _clock.GetUtcNow(); }
                if (overview is not null) ApplyJournal(overview);
                if (candidates is not null) ApplyCandidates(candidates, candidateReadAt);
                if (overview is not null && !IsUnchangedFrame(CurrentFrame, frame)) CurrentFrame = frame;
                Error = error ?? string.Empty;
                _lastRefreshAt = _clock.GetUtcNow();
                Raise(nameof(HasError));
                ApplyLiveView();
                NotifySummary();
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
        if (_candleStore is not null && !_deferSelectionRefresh) _ = LoadMarketChartAsync();
        if (!_deferSelectionRefresh && _monitoring is not null) RefreshCommand.Execute(null);
    }

    private void ApplyPresentation()
    {
        ChartFrame = CurrentFrame;
        Attempts = CurrentFrame is { } a ? TerminalPresentation.Attempts(a) : [];
        Exits = CurrentFrame is { } e ? TerminalPresentation.Exits(e) : [];
        FilterExits();
        Statistics = CurrentFrame is { } x ? TerminalPresentation.Statistics(x) : [];
        EntryStatistics = CurrentFrame is { } t ? TerminalPresentation.EntryStatistics(t) : [];
        foreach (string property in new[] { nameof(Attempts), nameof(Exits), nameof(Statistics), nameof(EntryStatistics) }) Raise(property);
        ChartRevision++;
        NotifySummary();
    }

    private static DesktopFrame? JournalFrame(DesktopJournalState journal, DesktopSelection selection)
    {
        DesktopStreamJournal? stream = journal.Streams.FirstOrDefault(item => item.Selection == selection);
        if (stream is null) return null;
        return new(selection, stream.Snapshot.Checkpoint?.CommitHash ?? "unavailable",
            stream.View, stream.Snapshot, [], [], null)
        {
            JournalClosedAt = stream.NativeThrough ?? stream.Snapshot.Checkpoint?.EventTime.Value
        };
    }

    private void FilterExits()
    {
        VisibleExits = ShowCompletedScenarios ? Exits : Exits.Where(static row => row.State == "Active").ToArray();
        Raise(nameof(VisibleExits));
    }

    private async Task ChangeRuntimeAsync(bool start)
    {
        if (_attachReadOnly || IsReadOnly) throw new InvalidOperationException("This read-only Desktop attachment cannot control workers.");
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
            nameof(ConnectionText), nameof(LatestPrice), nameof(PriceStateText), nameof(PriceStateBrush), nameof(LiveTimingText), nameof(ChartTitle), nameof(SnapshotText), nameof(AssemblyVersion),
            nameof(StructureText), nameof(HtfText), nameof(RegimeText), nameof(RegimeReason), nameof(LevelsText), nameof(FeatureText),
            nameof(ExitPolicyChoices), nameof(SelectedExitPolicy), nameof(SelectedExitSummary), nameof(SelectedPolicyTarget), nameof(AuxiliaryContext), nameof(AdmissionText), nameof(RowCounts), nameof(FocusedSignalId), nameof(SelectedSignalId), nameof(SignalInspectorText), nameof(SignalInspectorDetailsText), nameof(SignalInspector) }) Raise(property);
        Raise(nameof(ClosedPriceText));
        Raise(nameof(HasAnalyticalWarning)); Raise(nameof(AnalyticalWarning)); Raise(nameof(RuntimeColor)); Raise(nameof(HistoryText));
        NotifyCommands();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_monitoring is not null) await _monitoring.ConfigureAwait(false);
        if (_liveMonitoring is not null) await _liveMonitoring.ConfigureAwait(false);
        if (_marketMonitoring is not null) await _marketMonitoring.ConfigureAwait(false);
        await _history.DisposeAsync().ConfigureAwait(false);
        await _liveFeed.DisposeAsync().ConfigureAwait(false);
        await _refreshSerial.WaitAsync().ConfigureAwait(false);
        _refreshSerial.Release();
        foreach (LayerOption layer in Layers) layer.PropertyChanged -= LayerChanged;
        if (_reader is IDisposable disposable) disposable.Dispose();
        if (_journalReader is IDisposable journalReader) journalReader.Dispose();
        if (_candleStore is IDisposable candleStore) candleStore.Dispose();
        _refreshSerial.Dispose();
        _lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
