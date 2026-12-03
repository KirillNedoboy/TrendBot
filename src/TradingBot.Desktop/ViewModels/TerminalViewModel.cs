using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;

namespace TradingBot.Desktop.ViewModels;

public sealed class TerminalViewModel : ObservableObject, IAsyncDisposable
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
    private bool _showCompletedScenarios;

    public TerminalViewModel(ISavedStateReader reader, IRuntimeControl runtime,
        Func<Action, Task> dispatch, TimeProvider clock)
    {
        _reader = reader;
        _runtime = runtime;
        _dispatch = dispatch;
        _clock = clock;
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
        FitCommand = new(() => { FitRevision++; FollowLatest = true; return Task.CompletedTask; }, () => CurrentFrame is not null, ShowCommandError);
    }

    public ObservableCollection<InstrumentItem> Instruments { get; }
    public ObservableCollection<LayerOption> Layers { get; }
    public IReadOnlyList<string> Timeframes { get; } = ["30m", "1h"];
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
        set { if (value is not null && Set(ref _selectedInstrument, value)) SelectionChanged(); }
    }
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
        set { if (value is 0 or 1 && Set(ref _selectedScope, value)) SelectionChanged(resetOverview: true); }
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
    public bool FollowLatest { get => _follow; set => Set(ref _follow, value); }
    public int ChartRevision { get => _chartRevision; private set => Set(ref _chartRevision, value); }
    public int FitRevision { get => _fitRevision; private set => Set(ref _fitRevision, value); }
    public SignalRow? SelectedSignal
    {
        get => _selectedSignal;
        set { if (Set(ref _selectedSignal, value)) { Raise(nameof(FocusedSignalId)); ChartRevision++; } }
    }
    public string? FocusedSignalId => SelectedSignal?.SignalId ?? CurrentFrame?.View.Signals.LastOrDefault()?.SignalId;
    public string RuntimeText => Status.Pid is { } pid ? $"{Status.State} · PID {pid}" : Status.State;
    public string ModeNote => IsReadOnly
        ? "Защищённый 48-часовой эксперимент: только чтение. Start/Stop заблокированы."
        : "Отдельная локальная сессия · public Signal-only · Telegram не требуется";
    public string MarketFreshness => CurrentFrame?.LastClosedAt is { } closed
        ? $"{(_clock.GetUtcNow() - closed <= Selection.Interval * 2 ? "Свежие" : "Устаревшие")} закрытые данные · {DisplayText.Utc(closed)} UTC"
        : "Закрытые данные: Unknown";
    public string ConnectionText => CurrentFrame?.LastWebSocketObservation is { } observed
        ? $"WS наблюдался {DisplayText.Utc(observed)} UTC · текущая связь Unknown"
        : "Связь WS: Unknown · read-only snapshot не является heartbeat";
    public string LatestPrice => DisplayText.Number(CurrentFrame?.LastCandle?.Close);
    public string ChartTitle => $"{SelectedSymbol} · {SelectedTimeframe} / HTF {(SelectedTimeframe == "30m" ? "1h" : "4h")}";
    public string SnapshotText => CurrentFrame is { } frame
        ? $"Snapshot {DisplayText.Utc(frame.CapturedAt)} UTC · {frame.Candles.Count} свечей · индикаторы {frame.IndicatorCoverage}/{frame.Candles.Count} · UI проверка {DisplayText.Utc(_lastRefreshAt)} UTC"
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
    public string RowCounts => $"Сигналы {Signals.Count} · сценарии {Exits.Count} · события {Events.Count} (последние 500)";

    public void StartMonitoring()
    {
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
            List<DesktopFrame> overview = [];
            List<string> unavailableInstruments = [];
            try
            {
                frame = await _reader.ReadAsync(selection, cancellationToken).ConfigureAwait(false);
                overview.Add(frame);
                foreach (string symbol in Instruments.Select(static item => item.Symbol).Where(s => s != selection.Symbol))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try { overview.Add(await _reader.ReadAsync(selection with { Symbol = symbol }, cancellationToken).ConfigureAwait(false)); }
                    catch (Exception e) when (IsReadFailure(e)) { unavailableInstruments.Add(symbol); }
                }
            }
            catch (Exception e) when (IsReadFailure(e))
            {
                error = $"Чтение недоступно ({e.GetType().Name}). Последний сохранённый срез не подменяется фиктивными данными.";
            }
            await _dispatch(() =>
            {
                if (version != Interlocked.Read(ref _selectionVersion)) return;
                if (status is not null) { Status = status; _statusScope = selection.Scope; _lastStatusAt = _clock.GetUtcNow(); }
                if (frame is not null) CurrentFrame = frame;
                foreach (DesktopFrame item in overview)
                {
                    InstrumentItem instrument = Instruments.First(i => i.Symbol == item.Selection.Symbol);
                    instrument.Price = DisplayText.Number(item.LastCandle?.Close);
                    instrument.ClosedAt = DisplayText.Utc(item.LastClosedAt) + " UTC";
                }
                foreach (string symbol in unavailableInstruments)
                    Instruments.First(i => i.Symbol == symbol).ClosedAt = "Unknown · чтение недоступно";
                Error = error ?? string.Empty;
                _lastRefreshAt = _clock.GetUtcNow();
                Raise(nameof(HasError));
                NotifySummary();
            }).ConfigureAwait(false);
        }
        finally { _refreshSerial.Release(); }
    }

    private void SelectionChanged(bool resetOverview = false)
    {
        Interlocked.Increment(ref _selectionVersion);
        CurrentFrame = null;
        SelectedSignal = null;
        CursorText = CursorHint;
        if (resetOverview)
        {
            _statusScope = null;
            Status = RuntimeStatus.Unknown;
            foreach (InstrumentItem item in Instruments) { item.Price = DisplayText.Unknown; item.ClosedAt = "нет snapshot"; }
        }
        Error = string.Empty;
        Raise(nameof(HasError));
        NotifySummary();
        if (_monitoring is not null) RefreshCommand.Execute(null);
    }

    private void ApplyPresentation()
    {
        Attempts = CurrentFrame is { } a ? TerminalPresentation.Attempts(a) : [];
        Signals = CurrentFrame is { } s ? TerminalPresentation.Signals(s) : [];
        Exits = CurrentFrame is { } e ? TerminalPresentation.Exits(e) : [];
        FilterExits();
        Statistics = CurrentFrame is { } x ? TerminalPresentation.Statistics(x) : [];
        EntryStatistics = CurrentFrame is { } t ? TerminalPresentation.EntryStatistics(t) : [];
        Events = CurrentFrame is { } j ? TerminalPresentation.Events(j) : [];
        foreach (string property in new[] { nameof(Attempts), nameof(Signals), nameof(Exits), nameof(Statistics), nameof(EntryStatistics), nameof(Events) }) Raise(property);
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
            nameof(ConnectionText), nameof(LatestPrice), nameof(ChartTitle), nameof(SnapshotText), nameof(StructureText), nameof(HtfText),
            nameof(RegimeText), nameof(RegimeReason), nameof(LevelsText), nameof(FeatureText), nameof(AuxiliaryContext), nameof(AdmissionText), nameof(RowCounts), nameof(FocusedSignalId) }) Raise(property);
        NotifyCommands();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        if (_monitoring is not null) await _monitoring.ConfigureAwait(false);
        await _refreshSerial.WaitAsync().ConfigureAwait(false);
        _refreshSerial.Release();
        foreach (LayerOption layer in Layers) layer.PropertyChanged -= LayerChanged;
        if (_reader is IDisposable disposable) disposable.Dispose();
        _refreshSerial.Dispose();
        _lifetime.Dispose();
        GC.SuppressFinalize(this);
    }
}
