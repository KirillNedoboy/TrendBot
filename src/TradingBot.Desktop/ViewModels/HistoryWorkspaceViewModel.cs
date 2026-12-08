using System.Globalization;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure.History;

namespace TradingBot.Desktop.ViewModels;

public enum HistoryReplayState { Off, Paused, Playing, Ended }

/// <summary>Bounded passive viewport. All causal filtering/aggregation remains behind the App query boundary.</summary>
public sealed class HistoryWorkspaceViewModel : ObservableObject, IDisposable
{
    private static readonly string[] LodIntervals = ["1h", "4h", "1d", "1w", "1M"];
    private readonly IHistoryQueryClient client;
    private readonly HistoryLibraryCatalog[] libraries;
    private readonly Dictionary<string, HistoryReadResponse> cache = new(StringComparer.Ordinal);
    private CancellationTokenSource? query;
    private CancellationTokenSource? play;
    private long generation;
    private bool disposed;
    private bool busy;
    private string status = "Выберите локальный immutable каталог";
    private HistoryReadBar[] bars = [];
    private HistoryCoverageIssue[] gaps = [];
    private HistoryTimeRange? visibleRange;
    private HistoryLibraryCatalog library;
    private HistoryLibrarySeries native;
    private string catalogPath;
    private HistoryAvailabilityMode mode;
    private HistoryReplayState replay;
    private DateTimeOffset cut;
    private MarketSeriesKey series;

    public HistoryWorkspaceViewModel(IHistoryQueryClient client, HistoryLibraryCatalog[] libraries)
    {
        ArgumentNullException.ThrowIfNull(client); ArgumentNullException.ThrowIfNull(libraries);
        if (libraries.Length is < 1 or > 5) throw new ArgumentException("History requires one to five approved libraries.", nameof(libraries));
        this.client = client; this.libraries = libraries;
        library = libraries[0]; native = library.Series.First(s => s.Series.Product == HistoryMarketProduct.Spot && s.Series.Interval.Code == "1h");
        series = native.Series; catalogPath = library.ImmutablePath(); cut = native.ClosedThroughUtc;
    }

    public event Action<bool>? ChartChanged;
    public string[] Instruments => libraries.Select(c => c.Series[0].Series.Instrument).ToArray();
    public HistoryReadBar[] Bars => bars;
    public HistoryCoverageIssue[] Gaps => gaps;
    public MarketSeriesKey Series => series;
    public HistoryLibraryCatalog SelectedLibrary => library;
    public HistoryAvailabilityMode AvailabilityMode => mode;
    public DateTimeOffset CutUtc => cut;
    public HistoryTimeRange? VisibleRange => visibleRange;
    public HistoryReplayState ReplayState => replay;
    public string RequestedInterval { get; private set; } = "1h";
    public bool Busy { get => busy; private set { if (Set(ref busy, value)) Raise(nameof(Ready)); } }
    public bool Ready => !Busy;
    public string Status { get => status; private set => Set(ref status, value); }
    public string Heading => $"{series.Instrument} · {(series.Product == HistoryMarketProduct.Spot ? "Спот" : "Бессрочный USD-M")} · {series.Interval.Code}";
    public string ClockText => $"{replay switch { HistoryReplayState.Off => "Рынок", HistoryReplayState.Paused => "Пауза", HistoryReplayState.Playing => "Воспроизведение", _ => "Конец истории" }} · срез {cut:yyyy-MM-dd HH:mm} UTC · {(mode == HistoryAvailabilityMode.Modeled ? "моделируемое время закрытия" : "время получения")}";
    public string CoverageText => $"Источник {native.FirstAvailableOpenUtc:yyyy-MM-dd HH:mm} — {native.ClosedThroughUtc:yyyy-MM-dd HH:mm} UTC\n"
        + $"{native.Coverage} · {native.ActualBars:N0} / {native.ExpectedBars:N0} native {native.Series.Interval.Code}\n"
        + $"Quality receipts: {library.QualityEvidence.Length} · sync {library.UpdatedAt:yyyy-MM-dd HH:mm} UTC\n"
        + $"Immutable catalog {Path.GetFileNameWithoutExtension(catalogPath)[..12]}\n"
        + $"DB {DatabaseMiB} MiB / cap {library.MaximumDatabaseBytes / 1048576:N0} MiB\n"
        + "Нет writer / Signal Engine / приватного API\nПропуски не заменяются свечами; незакрытых баров нет.";
    public string DatasetText { get; private set; } = "";
    public string GapText => gaps.Length == 0 ? "Нет пропусков в прочитанном окне"
        : string.Join("\n", gaps.Take(8).Select(g => $"{g.Range.StartUtc:yyyy-MM-dd HH:mm} — {g.Range.EndExclusiveUtc:yyyy-MM-dd HH:mm} UTC"))
            + (gaps.Length > 8 ? $"\n… ещё {gaps.Length - 8}" : "");
    private string DatabaseMiB
    {
        get
        {
            FileInfo file = new(Path.Combine(library.DataRoot, "market-history.sqlite"));
            return file.Exists ? (file.Length / 1048576d).ToString("N1", CultureInfo.InvariantCulture) : "Unknown";
        }
    }

    public async Task SelectAsync(string instrument, HistoryMarketProduct product, string interval, HistoryAvailabilityMode availabilityMode,
        CancellationToken token = default)
    {
        DateTimeOffset? anchor = series.Instrument == instrument && series.Product == product ? visibleRange?.EndExclusiveUtc : null;
        DateTimeOffset previousCut = cut;
        HistoryReplayState previousReplay = replay;
        Pause(); CancelQuery(); ClearChart();
        library = libraries.Single(c => c.Series.Any(s => s.Series.Instrument == instrument));
        native = library.Series.Single(s => s.Series.Product == product && s.Series.Interval.Code == (interval == "1d" ? "1d" : "1h"));
        catalogPath = library.ImmutablePath(); mode = availabilityMode; RequestedInterval = interval;
        series = SeriesFor(interval);
        replay = anchor is not null && previousReplay != HistoryReplayState.Off ? HistoryReplayState.Paused : HistoryReplayState.Off;
        cut = series.Interval.Floor(replay == HistoryReplayState.Off ? native.ClosedThroughUtc : previousCut);
        NotifyMetadata();
        if (anchor is { } end && end > native.FirstAvailableOpenUtc)
            await LoadAsync(WindowEnding(series.Interval.Floor(end < cut ? end : cut), 256), cut, prepend: false, reset: true, token);
        else await LatestAsync(token);
    }

    public async Task LatestAsync(CancellationToken token = default)
    {
        Pause(); replay = HistoryReplayState.Off;
        series = SeriesFor(RequestedInterval); SelectNative();
        cut = series.Interval.Floor(native.ClosedThroughUtc);
        await LoadAsync(WindowEnding(cut, 256), cut, prepend: false, reset: true, token);
    }

    public async Task RangeAsync(string preset, CancellationToken token = default)
    {
        Pause(); replay = HistoryReplayState.Off;
        DateTimeOffset end = native.ClosedThroughUtc;
        DateTimeOffset first = native.FirstAvailableOpenUtc;
        DateTimeOffset start = preset switch
        {
            "1M" => end.AddMonths(-1),
            "3M" => end.AddMonths(-3),
            "6M" => end.AddMonths(-6),
            "1Y" => end.AddYears(-1),
            "3Y" => end.AddYears(-3),
            "5Y" => end.AddYears(-5),
            "All" => first,
            _ => throw new ArgumentException("Unknown range.", nameof(preset))
        };
        if (start < first) start = first;
        int requested = Array.IndexOf(LodIntervals, RequestedInterval);
        foreach (string interval in preset == "All" ? LodIntervals.TakeLast(1) : LodIntervals.Skip(requested))
        {
            BarInterval candidate = new(interval);
            DateTimeOffset left = candidate.Floor(start), right = candidate.Floor(end);
            if (left < right && candidate.CountBars(new(left, right)) <= 512 || interval == "1M")
            { series = SeriesFor(interval); break; }
        }
        SelectNative(); cut = series.Interval.Floor(end);
        RequestedInterval = series.Interval.Code;
        DateTimeOffset floor = series.Interval.Floor(start);
        NotifyMetadata();
        await LoadAsync(new(floor, cut), cut, prepend: false, reset: true, token);
    }

    public async Task OlderAsync(CancellationToken token = default)
    {
        if (Busy || visibleRange is null) return;
        DateTimeOffset end = visibleRange.StartUtc;
        DateTimeOffset first = series.Interval.Floor(native.FirstAvailableOpenUtc);
        if (end <= first) { Status = "Достигнута первая доступная дата; более ранние данные не предполагаются."; return; }
        await LoadAsync(WindowEnding(end, 256), cut, prepend: true, reset: false, token);
    }

    public async Task NavigateAsync(DateTimeOffset at, CancellationToken token = default)
    {
        Pause(); replay = HistoryReplayState.Off;
        cut = series.Interval.Floor(native.ClosedThroughUtc);
        DateTimeOffset first = series.Interval.Floor(native.FirstAvailableOpenUtc);
        DateTimeOffset start = series.Interval.Floor(at.ToUniversalTime());
        if (start < first || start >= cut) throw new ArgumentOutOfRangeException(nameof(at), "Date is outside the available history.");
        DateTimeOffset end = start;
        for (int i = 0; i < 256 && end < cut; i++) end = series.Interval.EndExclusive(end);
        await LoadAsync(new(start, end), cut, prepend: false, reset: true, token);
    }

    public Task FirstAsync(CancellationToken token = default) => NavigateAsync(series.Interval.Floor(native.FirstAvailableOpenUtc), token);

    public async Task NewerAsync(CancellationToken token = default)
    {
        if (Busy || bars.Length == 0) return;
        DateTimeOffset start = bars[^1].EndExclusiveUtc;
        if (start >= cut) { Status = "Достигнут текущий causal cut."; return; }
        DateTimeOffset end = start;
        for (int i = 0; i < 256 && end < cut; i++) end = series.Interval.EndExclusive(end);
        await LoadAsync(new(start, end), cut, prepend: false, reset: true, token);
    }

    public async Task SeekAsync(DateTimeOffset at, CancellationToken token = default)
    {
        Pause(); replay = HistoryReplayState.Paused;
        DateTimeOffset target = series.Interval.Floor(at.ToUniversalTime());
        DateTimeOffset first = series.Interval.Floor(native.FirstAvailableOpenUtc);
        DateTimeOffset last = series.Interval.Floor(native.ClosedThroughUtc);
        if (target <= first || target > last) throw new ArgumentOutOfRangeException(nameof(at), "Cut must be within the available source bounds.");
        await LoadAsync(WindowEnding(target, 256), target, prepend: false, reset: true, token);
    }

    public async Task StepAsync(bool backwards = false, CancellationToken token = default)
    {
        if (replay == HistoryReplayState.Off) replay = HistoryReplayState.Paused;
        DateTimeOffset target = backwards ? series.Interval.Floor(cut.AddTicks(-1)) : series.Interval.EndExclusive(cut);
        DateTimeOffset first = series.Interval.Floor(native.FirstAvailableOpenUtc);
        DateTimeOffset last = series.Interval.Floor(native.ClosedThroughUtc);
        if (target <= first) { Status = "Начало доступной истории."; return; }
        if (target >= last) { target = last; replay = HistoryReplayState.Ended; }
        await LoadAsync(WindowEnding(target, 256), target, prepend: false, reset: true, token);
    }

    public async Task PlayAsync(TimeSpan delay, CancellationToken token = default)
    {
        if (delay < TimeSpan.FromMilliseconds(100) || delay > TimeSpan.FromSeconds(10)) throw new ArgumentOutOfRangeException(nameof(delay));
        Pause(); CancellationTokenSource owned = CancellationTokenSource.CreateLinkedTokenSource(token); play = owned;
        replay = HistoryReplayState.Playing; NotifyMetadata();
        try
        {
            while (replay == HistoryReplayState.Playing && !owned.IsCancellationRequested && ReferenceEquals(play, owned))
            {
                // Pause stops advancement; an already selected frame finishes at its fixed causal cut.
                await StepAsync(token: token);
                if (replay != HistoryReplayState.Playing || owned.IsCancellationRequested || !ReferenceEquals(play, owned)) break;
                await Task.Delay(delay, owned.Token);
            }
        }
        catch (OperationCanceledException) when (owned.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(play, owned))
            {
                play = null;
                if (replay == HistoryReplayState.Playing) replay = HistoryReplayState.Paused;
            }
            owned.Dispose(); NotifyMetadata();
        }
    }

    public void Pause()
    {
        play?.Cancel();
        if (replay == HistoryReplayState.Playing) replay = HistoryReplayState.Paused;
        NotifyMetadata();
    }

    public void Suspend() { Pause(); CancelQuery(); }

    public Task ReloadAsync(CancellationToken token = default) =>
        LoadAsync(visibleRange ?? WindowEnding(cut, 256), cut, prepend: false, reset: true, token);

    public void ReportError(Exception error)
    {
        Pause(); Status = "History недоступна: " + error.GetType().Name + ". Другая БД или источник не используются.";
    }

    private async Task LoadAsync(HistoryTimeRange range, DateTimeOffset asOf, bool prepend, bool reset, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        CancelQuery(); long ownGeneration = generation;
        CancellationTokenSource owned = CancellationTokenSource.CreateLinkedTokenSource(token); query = owned;
        cut = asOf;
        Busy = true; Status = "Чтение immutable dataset…";
        if (!prepend) ClearChart(range);
        NotifyMetadata();
        try
        {
            string expectedCatalog = Path.GetFileNameWithoutExtension(catalogPath);
            HistoryReadRequest request = new("history-read-v1", series, range, asOf, mode, 512, expectedCatalog, null);
            string key = CoreJsonSerializer.Serialize(request);
            if (!cache.TryGetValue(key, out HistoryReadResponse? result))
            {
                result = await client.QueryAsync(catalogPath, request, owned.Token);
                owned.Token.ThrowIfCancellationRequested();
                if (cache.Count == 4) cache.Remove(cache.Keys.First());
                cache[key] = result;
            }
            if (ownGeneration != generation || disposed) return;
            if (result.Bars.Any(b => b.EndExclusiveUtc > asOf || b.AvailableAt > asOf)) throw new InvalidDataException("Future data at replay cut.");
            bars = prepend ? result.Bars.Concat(bars).DistinctBy(b => b.OpenUtc).OrderBy(b => b.OpenUtc).Take(1024).ToArray() : result.Bars;
            HistoryTimeRange loadedRange = prepend && visibleRange is { } old ? new(range.StartUtc, old.EndExclusiveUtc) : range;
            visibleRange = loadedRange;
            gaps = (prepend ? result.Gaps.Concat(gaps) : result.Gaps).Distinct()
                .Where(g => g.Range.Overlaps(loadedRange)).Take(1024).ToArray();
            DatasetText = result.DatasetLabel + "\n" + $"{result.CatalogId[..12]} · {series.Interval.Code} · {bars.Length} visible / максимум 1024\n"
                + string.Join(" · ", result.QualityReasons);
            Status = bars.Length == 0 ? "Unknown — нет доступных свечей на выбранном causal cut." : $"Локальные данные · {bars.Length} свечей · сеть не используется";
            Busy = false;
            Raise(nameof(Bars)); Raise(nameof(DatasetText)); Raise(nameof(GapText)); ChartChanged?.Invoke(reset);
        }
        catch (OperationCanceledException) when (owned.IsCancellationRequested) { }
        finally
        {
            if (ownGeneration == generation) { Busy = false; if (ReferenceEquals(query, owned)) query = null; }
            owned.Dispose();
        }
    }

    private HistoryTimeRange WindowEnding(DateTimeOffset end, int count)
    {
        DateTimeOffset start = end;
        for (int i = 0; i < count; i++) start = series.Interval.Floor(start.AddTicks(-1));
        DateTimeOffset first = series.Interval.Floor(native.FirstAvailableOpenUtc);
        if (start < first) start = first;
        return new(start, end);
    }
    private MarketSeriesKey SeriesFor(string interval) => new("BINANCE", native.Series.Product, native.Series.Instrument,
        new(interval), interval is "1h" or "1d" ? HistorySeriesKind.Native : HistorySeriesKind.Derived, BarInterval.CalendarVersion);
    private void SelectNative() => native = library.Series.Single(s => s.Series.Product == series.Product
        && s.Series.Interval.Code == (series.Interval.Code == "1d" ? "1d" : "1h"));
    private void CancelQuery() { generation++; query?.Cancel(); query = null; Busy = false; }
    private void ClearChart(HistoryTimeRange? range = null) { bars = []; gaps = []; visibleRange = range; Raise(nameof(Bars)); Raise(nameof(GapText)); ChartChanged?.Invoke(true); }
    private void NotifyMetadata() { Raise(nameof(Heading)); Raise(nameof(ClockText)); Raise(nameof(CoverageText)); Raise(nameof(ReplayState)); }
    public void Dispose() { if (disposed) return; disposed = true; Pause(); CancelQuery(); cache.Clear(); GC.SuppressFinalize(this); }
}
