using System.Net;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Services;

public interface IDesktopHistoryService : IAsyncDisposable
{
    Task<DesktopFrame> ReadAsync(DesktopFrame analyticalFrame, CancellationToken cancellationToken);
    Task<DesktopFrame> LoadOlderAsync(DesktopFrame analyticalFrame, CancellationToken cancellationToken);
    Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame analyticalFrame, CancellationToken cancellationToken);
}

public sealed record DesktopHistoryLimits(int InitialDays = 30, int WarmupBars = 600,
    int MaximumVisibleBars = 10_000, int PageBars = 499, int MaximumRequests = 12,
    TimeSpan? RequestSpacing = null);

/// <summary>Public chart backfill only. Never invokes a strategy, lifecycle, delivery or journal writer.</summary>
public sealed class DesktopHistoryService : IDesktopHistoryService
{
    public const string Venue = "BINANCE:USD-M-PERPETUAL";
    public const string OkxVenue = "OKX:USDT-SWAP";
    private readonly string _repositoryRoot;
    private readonly SqliteDesktopHistoryCache _cache;
    private readonly IBinancePublicRestClient _rest;
    private readonly OkxDesktopKlineClient? _okx;
    private readonly TimeProvider _clock;
    private readonly DesktopHistoryLimits _limits;
    private readonly HttpClient? _ownedHttp;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private DesktopSelection? _selection;
    private long _start, _end;
    private bool _following = true, _canLoadOlder = true, _binanceBlocked;
    private DateTimeOffset _nextRequest;
    private DesktopFrame? _lastFrame;
    private DesktopSelection? _seededSelection;
    private string? _seededCommit;
    private long _lastRevision = -1;
    private long _accessStart;
    private string _activeVenue = Venue;
    private bool _useOkx;
    private PublicSignalProfileConfiguration? _profile;
    private SignalResearchStrategyPolicy? _research;

    public DesktopHistoryService(string repositoryRoot, TimeProvider clock)
    {
        _repositoryRoot = repositoryRoot;
        _clock = clock;
        _limits = new();
        _cache = new(Path.Combine(repositoryRoot, "artifacts", "trendbot-desktop-cache", "market-history.sqlite"));
        _ownedHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _rest = new BinancePublicRestClient(_ownedHttp, new BinanceRestOptions { RequestTimeout = TimeSpan.FromSeconds(10) }, clock);
        _okx = new OkxDesktopKlineClient(_ownedHttp, clock);
    }

    public DesktopHistoryService(string repositoryRoot, SqliteDesktopHistoryCache cache,
        IBinancePublicRestClient rest, TimeProvider clock, DesktopHistoryLimits limits,
        OkxDesktopKlineClient? okx = null)
    {
        if (limits.InitialDays <= 0 || limits.WarmupBars < 120 || limits.MaximumVisibleBars < 500
            || limits.MaximumVisibleBars + limits.WarmupBars > 20_000 || limits.PageBars is < 1 or > 499
            || limits.MaximumRequests is < 1 or > 32 || limits.RequestSpacing < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(limits));
        _repositoryRoot = repositoryRoot; _cache = cache; _rest = rest; _okx = okx; _clock = clock; _limits = limits;
    }

    public Task<DesktopFrame> ReadAsync(DesktopFrame analyticalFrame, CancellationToken cancellationToken) => LoadAsync(analyticalFrame, 0, cancellationToken);
    public Task<DesktopFrame> LoadOlderAsync(DesktopFrame analyticalFrame, CancellationToken cancellationToken) => LoadAsync(analyticalFrame, -1, cancellationToken);
    public Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame analyticalFrame, CancellationToken cancellationToken) => LoadAsync(analyticalFrame, 1, cancellationToken);

    private async Task<DesktopFrame> LoadAsync(DesktopFrame analytical, int move, CancellationToken cancellationToken)
    {
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DesktopSelection selection = analytical.Selection;
            long interval = (long)selection.Interval.TotalMilliseconds;
            long latest = _clock.GetUtcNow().ToUnixTimeMilliseconds() / interval * interval - interval;
            if (_selection != selection || move > 0)
            {
                PublicSignalProfileConfiguration profile = SavedStateReader.LoadProfile(_repositoryRoot, selection);
                SignalResearchStrategyPolicy? research = SavedStateReader.LoadResearchPolicy(_repositoryRoot, selection.Scope);
                long accessStart = profile.Setup?.HistoryStartUtc?.ToUnixTimeMilliseconds()
                    ?? throw new InvalidDataException("Approved display-history seed is unavailable.");
                bool useOkx = _okx is not null && IsOkxConfigured(_repositoryRoot, selection.Scope);
                _profile = profile;
                _research = research;
                _accessStart = accessStart;
                _useOkx = useOkx;
                _activeVenue = useOkx ? OkxVenue : Venue;
                _selection = selection;
                _start = Math.Max(_accessStart, latest + interval - (long)TimeSpan.FromDays(_limits.InitialDays).TotalMilliseconds);
                _end = latest; _following = true; _canLoadOlder = true; _lastFrame = null;
            }
            if (move < 0 && _canLoadOlder)
            {
                _start = Math.Max(_accessStart, _start - _limits.PageBars * interval);
                _end = Math.Min(_end, _start + (_limits.MaximumVisibleBars - 1L) * interval);
                _following = false; _lastFrame = null;
            }
            if (_following)
            {
                _end = latest;
                _start = Math.Max(_start, _end - (_limits.MaximumVisibleBars - 1L) * interval);
            }
            long from = Math.Max(_accessStart, _start - _limits.WarmupBars * interval);
            DateTimeOffset now = _clock.GetUtcNow();
            if (_seededSelection != selection || _seededCommit != analytical.CommitHash)
            {
                await Task.Run(() => SeedAccepted(analytical, _activeVenue, now, cancellationToken), cancellationToken).ConfigureAwait(false);
                _seededSelection = selection; _seededCommit = analytical.CommitHash;
            }
            List<DesktopHistoryBar> bars = (await ReadCacheAsync(_activeVenue, selection, from, _end, now, cancellationToken).ConfigureAwait(false)).ToList();
            int requests = 0;
            bool blocked = !_useOkx && _binanceBlocked;
            string? issue = blocked ? "HTTP 451: история заблокирована; обход и автоматический повтор отключены." : null;
            while (!blocked && requests < _limits.MaximumRequests
                && FindGap(bars, from, _end, interval, out long gapStart, out long gapEnd))
            {
                if (_clock.GetUtcNow() < _nextRequest)
                {
                    TimeSpan delay = _nextRequest - _clock.GetUtcNow();
                    if (delay > TimeSpan.FromSeconds(2)) { issue = "REST cooldown: повтор после " + DisplayText.Utc(_nextRequest) + " UTC"; break; }
                    await Task.Delay(delay, _clock, cancellationToken).ConfigureAwait(false);
                }
                gapEnd = Math.Min(gapEnd, gapStart + (_limits.PageBars - 1L) * interval);
                try
                {
                    requests++;
                    IReadOnlyList<BinanceKline> page = _useOkx
                        ? await _okx!.GetKlinesAsync(selection.Symbol, selection.Timeframe,
                            _limits.PageBars, DateTimeOffset.FromUnixTimeMilliseconds(gapStart),
                            DateTimeOffset.FromUnixTimeMilliseconds(gapEnd + interval - 1), cancellationToken).ConfigureAwait(false)
                        : await _rest.GetKlinesAsync(selection.Symbol, selection.Timeframe,
                            _limits.PageBars, DateTimeOffset.FromUnixTimeMilliseconds(gapStart),
                            DateTimeOffset.FromUnixTimeMilliseconds(gapEnd + interval - 1), cancellationToken).ConfigureAwait(false);
                    _nextRequest = _clock.GetUtcNow() + (_limits.RequestSpacing ?? TimeSpan.FromSeconds(1));
                    if (page.Count > _limits.PageBars || page.Any(b => b.Timeframe != selection.Timeframe
                        || b.OpenTimeMilliseconds < gapStart || b.OpenTimeMilliseconds > gapEnd))
                        throw new InvalidDataException("Public history page escaped its requested native range.");
                    DesktopHistoryBar[] closed = page.Where(b => b.IsClosed && b.CloseTimeMilliseconds + 1 <= latest + interval)
                        .Select(b => new DesktopHistoryBar(_activeVenue, selection.Symbol, selection.Timeframe,
                            BinanceKlineIdentity.Create(selection.Symbol, selection.Timeframe, b.OpenTimeMilliseconds).EventId,
                            b.OpenTimeMilliseconds, checked(b.CloseTimeMilliseconds + 1), b.Open, b.High, b.Low, b.Close,
                            b.Volume, b.QuoteAssetVolume, _clock.GetUtcNow())).ToArray();
                    if (closed.Length == 0)
                    {
                        if (move < 0 && gapStart < _start) _canLoadOlder = false;
                        issue = "REST не вернул закрытые свечи для пропуска; интерполяция отключена.";
                        _nextRequest = _clock.GetUtcNow() + TimeSpan.FromMinutes(1);
                        break;
                    }
                    await Task.Run(() => _cache.Put(closed, _clock.GetUtcNow(), cancellationToken), cancellationToken).ConfigureAwait(false);
                    bars = (await ReadCacheAsync(_activeVenue, selection, from, _end, now, cancellationToken).ConfigureAwait(false)).ToList();
                }
                catch (BinanceApiException e)
                {
                    _binanceBlocked = (int)e.StatusCode == 451;
                    blocked = !_useOkx && _binanceBlocked;
                    TimeSpan backoff = e.RetryAfter ?? TimeSpan.FromMinutes(1);
                    _nextRequest = _clock.GetUtcNow() + (backoff > TimeSpan.FromSeconds(1) ? backoff : TimeSpan.FromSeconds(1));
                    issue = blocked ? "HTTP 451: история заблокирована; обход и автоматический повтор отключены."
                        : $"REST HTTP {(int)e.StatusCode}; сохранённый кеш показан без подмены данных.";
                    break;
                }
                catch (Exception e) when (e is HttpRequestException or TimeoutException
                    || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    _nextRequest = _clock.GetUtcNow() + TimeSpan.FromSeconds(30);
                    issue = $"REST {e.GetType().Name}; сохранённый кеш может быть неполным.";
                    break;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            int missing = CountMissing(bars, from, _end, interval);
            if (missing != 0 && issue is null) issue = "Лимит запросов; незаполненных свечей: " + missing;
            if (from > _start - _limits.WarmupBars * interval && issue is null)
                issue = $"Warmup ограничен разрешённым seed {DisplayText.Utc(DateTimeOffset.FromUnixTimeMilliseconds(_accessStart))} UTC; недоступные значения остаются Unknown.";
            long revision = _cache.Revision;
            if (_lastFrame is { } cached && cached.CommitHash == analytical.CommitHash && _lastRevision == revision
                && cached.History?.MissingBars == missing && cached.History?.Issue == issue
                && (cached.Candles.Count == 0 ? (long?)null : cached.Candles[0].OpenAt.ToUnixTimeMilliseconds())
                    == bars.FirstOrDefault(b => b.OpenMilliseconds >= _start)?.OpenMilliseconds
                && cached.LastCandle?.OpenAt.ToUnixTimeMilliseconds() == (bars.Count == 0 ? (long?)null : bars[^1].OpenMilliseconds))
                return cached;
            DesktopFrame frame = await Task.Run(() => Project(analytical, bars, requests, missing, revision, issue), cancellationToken).ConfigureAwait(false);
            _lastFrame = frame; _lastRevision = revision;
            return frame;
        }
        finally { _serial.Release(); }
    }

    private void SeedAccepted(DesktopFrame frame, string venue, DateTimeOffset now, CancellationToken token)
    {
        DesktopHistoryBar[] seed = frame.Candles.Where(c => c.QuoteVolume is not null && c.OpenAt.ToUnixTimeMilliseconds() >= _accessStart).Select(c => new DesktopHistoryBar(
            venue, frame.Selection.Symbol, frame.Selection.Timeframe, c.EventId, c.OpenAt.ToUnixTimeMilliseconds(),
            c.ClosedAt.ToUnixTimeMilliseconds(), c.Open, c.High, c.Low, c.Close, c.Volume, c.QuoteVolume!.Value, c.AvailableAt)).ToArray();
        _cache.Put(seed, now, token);
    }

    private static bool IsOkxConfigured(string repositoryRoot, DesktopScope scope)
    {
        if (scope != DesktopScope.Local) return false;
        string launchPath = Path.Combine(DesktopPaths.StateDirectory(repositoryRoot, scope), "launch.json");
        if (!File.Exists(launchPath)) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(launchPath));
            return document.RootElement.TryGetProperty("marketData", out JsonElement value)
                && string.Equals(value.GetString(), "okx", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private Task<IReadOnlyList<DesktopHistoryBar>> ReadCacheAsync(string venue, DesktopSelection selection, long from, long through,
        DateTimeOffset now, CancellationToken token) => Task.Run(() => _cache.Read(venue, selection.Symbol, selection.Timeframe, from, through, now, token), token);

    private DesktopFrame Project(DesktopFrame original, List<DesktopHistoryBar> history, int requests, int missing, long revision, string? issue)
    {
        DesktopSelection selection = original.Selection;
        long interval = (long)selection.Interval.TotalMilliseconds;
        // Retrospective visualization has modeled close-time availability. Retrieval clocks remain in the cache.
        ScreenerBar[] bars = history.Select(b =>
        {
            UtcTimestamp open = new(DateTimeOffset.FromUnixTimeMilliseconds(b.OpenMilliseconds));
            UtcTimestamp close = new(DateTimeOffset.FromUnixTimeMilliseconds(b.CloseMilliseconds));
            Bar bar = new(b.EventId, new(selection.Symbol), close, open, close,
                new(b.Open), new(b.High), new(b.Low), new(b.Close), new(b.Volume));
            return new ScreenerBar(selection.StreamId, bar, b.QuoteVolume, close, close, b.OpenMilliseconds / interval + 1);
        }).ToArray();
        DesktopCandle[] visible = bars.Where(b => b.Bar.OpenTime.Value.ToUnixTimeMilliseconds() >= _start).Select(b => new DesktopCandle(
            b.Bar.EventId, b.Bar.OpenTime.Value, b.CloseTime.Value, b.Bar.Open.Value, b.Bar.High.Value, b.Bar.Low.Value,
            b.Close.Value, b.Bar.Volume.Value, b.AvailabilityTime.Value, b.StableSequence, b.QuoteVolume)).ToArray();
        ClosedIndicatorHistory calculated;
        if (bars.Length == 0 || selection.Timeframe == "1d")
            calculated = new(new([]), new([]), new([]));
        else if (selection.Timeframe == "4h")
        {
            PriceContextFeatureInput context = new(selection.StreamId, new(selection.Symbol), _profile!.Setup!.Timeframe!,
                new(_profile.Setup.HistoryStartUtc!.Value), [], "4h", bars[0].Bar.OpenTime, bars, []);
            PriceContextStructureTimeline timeline = PriceContextFeatureCalculator.CalculateStructureTimeline(context,
                new(bars[^1].CloseTime, bars[^1].StableSequence), _profile.CreatePriceContextConfiguration(), higherTimeframe: true);
            MarketStructureEvidence htfStructure = MarketStructureEvaluator.Evaluate(timeline);
            calculated = new(new([]), new([]), htfStructure.DonchianTrace, htfStructure);
        }
        else
            calculated = NativeClosedIndicatorHistory.CalculateVisual(new(bars, null), _profile!, new(bars[^1].CloseTime, bars[^1].StableSequence), _research);
        CausalEventCursor originalCut = original.View.CurrentMarketState?.Cursor ?? new(new(DateTimeOffset.MinValue), 0);
        SavedOverlayPoint[] overlays = SavedStateReader.ReadOverlays(original.Snapshot, visible, originalCut, calculated);
        return original with
        {
            Candles = visible,
            Overlays = overlays,
            History = new(_clock.GetUtcNow(), bars.FirstOrDefault()?.Bar.OpenTime.Value ?? _clock.GetUtcNow(),
                bars.Length - visible.Length, missing, requests, _following, _canLoadOlder && _start > _accessStart, revision, issue)
        };
    }

    private static bool FindGap(List<DesktopHistoryBar> bars, long from, long through, long interval, out long start, out long end)
    {
        start = from;
        foreach (DesktopHistoryBar bar in bars)
        {
            if (bar.OpenMilliseconds < start) continue;
            if (bar.OpenMilliseconds > start) { end = bar.OpenMilliseconds - interval; return true; }
            start += interval;
        }
        end = through;
        return start <= through;
    }
    private static int CountMissing(List<DesktopHistoryBar> bars, long from, long through, long interval) =>
        checked((int)Math.Max(0, (through - from) / interval + 1 - bars.Count));

    public ValueTask DisposeAsync()
    {
        _ownedHttp?.Dispose(); _serial.Dispose(); GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
