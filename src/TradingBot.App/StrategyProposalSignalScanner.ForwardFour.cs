using System.Collections.Concurrent;
using System.Text.Json;
using TradingBot.App.MarketData;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // A forward-only record, never an import of REST history. A current tick is acceptable
    // for Retest order rounding only, not for the Prizrak historical pressure calculation.
    internal sealed record ForwardFourRow(DateTimeOffset Close, DateTimeOffset Observed, DateTimeOffset TickObserved, decimal Tick,
        decimal Open, decimal High, decimal Low, decimal Last, decimal BaseVolume, decimal QuoteVolume);

    private sealed record ForwardFourFile(int Version, string Instrument, string Source, ForwardFourRow[] Rows);

    internal static bool AppendForwardFour(List<ForwardFourRow> rows, ForwardFourRow row)
    {
        if (row.Close.Offset != TimeSpan.Zero || row.Observed.Offset != TimeSpan.Zero
            || row.Close.UtcTicks % TimeSpan.FromHours(4).Ticks != 0 || row.Observed < row.Close
            || row.Observed - row.Close >= SourceGrace || row.TickObserved.Offset != TimeSpan.Zero
            || row.TickObserved < row.Close || row.TickObserved > row.Observed || row.Tick <= 0 || row.Low <= 0
            || row.High < Math.Max(row.Open, row.Last) || row.Low > Math.Min(row.Open, row.Last)
            || row.BaseVolume < 0 || row.QuoteVolume < 0)
            throw new InvalidDataException("Invalid prospective 4H observation.");
        if (rows.Count != 0 && row.Close <= rows[^1].Close) return false;
        if (rows.Count != 0 && row.Close != rows[^1].Close.AddHours(4)) rows.Clear();
        rows.Add(row);
        if (rows.Count > 192) rows.RemoveAt(0);
        return true;
    }

    private static FourHourDispatch EvaluateForwardFour(string symbol, List<ForwardFourRow> rows, bool fresh,
        Func<string, DateTimeOffset, DateTimeOffset, DateTimeOffset, decimal?> resolveTick, bool evaluateDecisionTicksV1,
        bool tickObservationSaved = true, bool prioritizeVerified = false)
    {
        var bars = rows.Select((row, i) => ToForwardBar(symbol, row, i + 1)).ToArray();
        var ready = DescribeFourHourReadiness(bars);
        bool retest = ready.Retest == "blocked-instrument-metadata";
        var hits = new List<ProposalHit>();
        string prizrakStatus = ready.Prizrak;
        string eligible = fresh ? "evaluated-fresh-4h-rest-close" : "waiting-for-fresh-4h-close";
        if (retest && fresh) hits.AddRange(Retest(bars, rows[^1].Tick, i => rows[i].Tick));
        if (!tickObservationSaved)
        {
            prizrakStatus = "blocked-tick-evidence-write";
        }
        else if (prizrakStatus == "blocked-instrument-metadata")
        {
            var last = rows[^1];
            try
            {
                decimal? tick = resolveTick(OkxPublicRestClient.ToOkxInstId(symbol), bars[0].Bar.OpenTime.Value,
                    last.Close, last.Observed);
                // Past snapshot mismatches contradict constant coverage. Included terminal metadata
                // can also veto conservatively; equal samples do not themselves establish coverage.
                if (tick is > 0m && rows.All(row => row.Tick == tick.Value))
                {
                    prizrakStatus = eligible;
                    if (fresh) hits.AddRange(Prizrak(bars, tick.Value));
                }
            }
            catch (Exception ex) when (IsInputFailure(ex) || ex is TimeoutException)
            {
                prizrakStatus = "blocked-tick-evidence:" + ex.GetType().Name;
            }
        }
        string? sampledStatus = null;
        if (evaluateDecisionTicksV1 && prioritizeVerified && prizrakStatus == eligible)
        {
            sampledStatus = "superseded-by-verified-prizrak";
        }
        else if (evaluateDecisionTicksV1)
        {
            sampledStatus = tickObservationSaved ? ready.Prizrak : "blocked-tick-evidence-write";
            if (sampledStatus == "blocked-instrument-metadata")
            {
                sampledStatus = eligible;
                if (fresh)
                {
                    var samples = bars.Select((bar, i) => new ResearchPrizrakDecisionTick(bar.SourceId,
                        bar.InstrumentId.Value, rows[i].Close, rows[i].TickObserved, rows[i].Tick)).ToArray();
                    var daily = PrizrakResearch.DailyFromFourHour(bars).Select(bar => new ScreenerBar(bars[^1].SourceId,
                        bar.Bar, bar.QuoteVolume, bar.ReceiveTime, bar.AvailabilityTime, bar.StableSequence)).ToArray();
                    try
                    {
                        var level = ResearchPrizrak.EvaluateDecisionTicksV1(bars, daily, samples, rows[^1].Observed,
                            new(EligibleReturns: ResearchPrizrakReturn.Level));
                        var ema = ResearchPrizrak.EvaluateDecisionTicksV1(bars, daily, samples, rows[^1].Observed,
                            new(EligibleReturns: ResearchPrizrakReturn.Ema));
                        hits.AddRange(ProjectPrizrakHits(bars, level, ema, "Prizrak-DecisionTicks-v1"));
                    }
                    catch (Exception ex) when (IsInputFailure(ex))
                    {
                        sampledStatus = "blocked-decision-tick-input:" + ex.GetType().Name;
                    }
                }
            }
        }
        return new(ready with
        {
            Prizrak = prizrakStatus,
            Retest = retest ? eligible : ready.Retest,
            PrizrakDecisionTicksV1 = sampledStatus
        }, hits);
    }

    private static ScreenerBar ToForwardBar(string symbol, ForwardFourRow row, int sequence)
    {
        var close = new UtcTimestamp(row.Close);
        var received = new UtcTimestamp(row.Observed);
        var bar = new Bar($"okx:4h:{symbol}:{row.Close.ToUnixTimeMilliseconds()}", new(symbol), close,
            new(row.Close.AddHours(-4)), close, new(row.Open), new(row.High), new(row.Low), new(row.Last), new(row.BaseVolume));
        return new($"okx-usdt-swap:{symbol}", bar, row.QuoteVolume, received, received, sequence);
    }

    internal sealed partial class ForwardFourFeed(HttpClient client, TimeProvider clock, string directory, DateTimeOffset started,
        Func<string, DateTimeOffset, DateTimeOffset, DateTimeOffset, decimal?>? verifiedTick = null, bool evaluateDecisionTicksV1 = false,
        bool enableRetestStartupV1 = false, bool enablePrizrakStartupV1 = false, ForwardCutCommit? cutCommit = null)
    {
        private static readonly HashSet<string> CatalogSymbols = ResearchUniverse.Catalog
            .Select(id => id[..^"-USDT-SWAP".Length] + "USDT").ToHashSet(StringComparer.Ordinal);
        private readonly ProposalTickEvidenceStore _tickEvidence = new(directory);
        private decimal? ResolveTick(string id, DateTimeOffset start, DateTimeOffset close, DateTimeOffset asOf)
            => verifiedTick is null ? _tickEvidence.Resolve(id, start, close, asOf) : verifiedTick(id, start, close, asOf);
        private readonly ConcurrentDictionary<string, FourHourDispatch> _cache = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DateTimeOffset> _completed = new(StringComparer.Ordinal);
        internal const int MaximumFileBytes = 96 * 1024;

        private const string StartupFresh = "evaluated-fresh-4h-startup-v1";
        private const string WaitingFirstLive = "waiting-for-first-post-seed-4h-close";
        private const string FreshNative = "evaluated-fresh-4h-rest-close";
        private static readonly TimeSpan FourHours = TimeSpan.FromHours(4);
        private static readonly TimeSpan StartupBudget = TimeSpan.FromSeconds(60);
        private static readonly RetestEntry[] StartupEntries = [RetestEntry.Current, RetestEntry.MarketConfirmation];
        private sealed class StartupTrack(OkxProposalRetestStartupSeed seed)
        {
            public OkxProposalRetestStartupSeed Seed { get; } = seed;
            public List<ScreenerBar> Live { get; } = [];
            public List<decimal> DecisionTicks { get; } = [];
            public List<ResearchPrizrakDecisionTick> Ticks { get; } = [];
            public DateTimeOffset LastClose => Live.Count == 0 ? Seed.Bars[^1].CloseTime.Value : Live[^1].CloseTime.Value;
            public string RetestStatus { get; set; } = WaitingFirstLive;
            public bool RetestTerminal { get; set; }
            public string PrizrakStatus { get; set; } = WaitingFirstLive;
            public bool PrizrakTerminal { get; set; }
        }

        private bool StartupEnabled => enableRetestStartupV1 || enablePrizrakStartupV1;
        private bool SampledEnabled => evaluateDecisionTicksV1 || enablePrizrakStartupV1;

        private readonly ConcurrentDictionary<string, StartupTrack> _startupTracks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _startupFailure = new(StringComparer.Ordinal);
        private int _prefetchStarted;
        private volatile bool _prefetchFinished;

        // A separate single worker with its own bounded transport. It starts between minute 10
        // and minute 40 UTC, outside every ordinary 1H and 4H close's grace. No retry, no daily task.
        // Caller must provide a dedicated client without redirects, cookies, proxy or credentials.
        internal async Task WarmRetestStartupAsync(HttpClient seedClient, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(seedClient);
            if (!StartupEnabled || Interlocked.Exchange(ref _prefetchStarted, 1) != 0)
                return;
            try
            {
                var now = clock.GetUtcNow();
                if (now.Offset != TimeSpan.Zero) return;
                var windowOpen = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero).AddMinutes(10);
                var windowClose = windowOpen.AddMinutes(30);
                if (now >= windowClose)
                {
                    windowOpen = windowOpen.AddHours(1);
                    windowClose = windowClose.AddHours(1);
                }
                if (now < windowOpen)
                    await Task.Delay(windowOpen - now, clock, token).ConfigureAwait(false);
                now = clock.GetUtcNow();
                if (now < windowOpen || now >= windowClose) return;

                using var cap = new CancellationTokenSource(Min(StartupBudget, windowClose - now), clock);
                using var scope = CancellationTokenSource.CreateLinkedTokenSource(token, cap.Token);
                // Start from the deterministic universe order, so partial budget exhaustion
                // results in explicit not-attempted statuses and never random request bursts.
                bool first = true;
                foreach (string id in ResearchUniverse.Catalog)
                {
                    if (!first)
                        await Task.Delay(TimeSpan.FromSeconds(1), clock, scope.Token).ConfigureAwait(false);
                    first = false;
                    now = clock.GetUtcNow();
                    if (now < windowOpen || now >= windowClose) return;
                    scope.Token.ThrowIfCancellationRequested();
                    string symbol = id[..^"-USDT-SWAP".Length] + "USDT";
                    try
                    {
                        if (RestoreStartupOnce(symbol)) continue;
                        var seed = await OkxProposalRetestStartupSeed.FetchAsync(seedClient, clock, id, scope.Token).ConfigureAwait(false);
                        scope.Token.ThrowIfCancellationRequested();
                        if (seed.KnownAt < windowOpen || seed.KnownAt >= windowClose)
                            throw new InvalidDataException("Retest seed outside the startup request window.");
                        PublishSeed(symbol, seed);
                    }
                    catch (Exception ex) when (!scope.IsCancellationRequested && IsStartupFailure(ex))
                    {
                        _startupFailure.TryAdd(symbol, "blocked-startup-seed:" + ex.GetType().Name);
                    }
                }
            }
            catch (OperationCanceledException) { } // The optional warmup has no effects after shutdown.
            finally { _prefetchFinished = true; }
        }

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a <= b ? a : b;

        private static bool IsStartupFailure(Exception ex) => IsInputFailure(ex)
            || ex is HttpRequestException or OperationCanceledException or TimeoutException or FormatException or KeyNotFoundException;

        private void InvalidateStartup(StartupTrack track, string cause, bool prizrak)
        {
            if (prizrak)
            {
                if (!enablePrizrakStartupV1 || track.PrizrakTerminal) return;
                RecordStartupStop(track, cause, prizrak: true);
                track.PrizrakStatus = cause;
                track.PrizrakTerminal = true;
                track.Ticks.Clear();
            }
            else
            {
                if (!enableRetestStartupV1 || track.RetestTerminal) return;
                RecordStartupStop(track, cause, prizrak: false);
                track.RetestStatus = cause;
                track.RetestTerminal = true;
            }

            if ((!enableRetestStartupV1 || track.RetestTerminal) && (!enablePrizrakStartupV1 || track.PrizrakTerminal))
                track.Live.Clear();
        }

        private void InvalidateSharedStartup(StartupTrack track, string cause)
        {
            InvalidateStartup(track, cause, prizrak: false);
            InvalidateStartup(track, cause, prizrak: true);
        }

        private string? StartupStatus(string symbol, DateTimeOffset expected, DateTimeOffset now, bool prizrak,
            bool displayFresh = false, bool retryable = false)
        {
            if (!(prizrak ? enablePrizrakStartupV1 : enableRetestStartupV1)) return null;
            if (!_startupTracks.TryGetValue(symbol, out var track))
                return _startupFailure.TryGetValue(symbol, out var blocked) ? blocked
                    : _prefetchFinished ? "blocked-startup-seed-not-attempted" : "waiting-for-startup-seed";
            if (expected > track.LastClose && (now - expected >= SourceGrace || expected - track.LastClose > FourHours))
                InvalidateSharedStartup(track, "blocked-startup-missed-4h-close");
            string status = prizrak ? track.PrizrakStatus : track.RetestStatus;
            if (retryable && now - expected < SourceGrace && !(prizrak ? track.PrizrakTerminal : track.RetestTerminal))
                return "waiting-startup-live-retry";
            return !displayFresh && status == StartupFresh ? "evaluated-startup-v1-at-last-4h-close" : status;
        }

        private FourHourDispatch EvaluateStartup(string symbol, ForwardFourRow observed, FourHourDispatch native, bool tickObservationSaved)
        {
            if (!StartupEnabled || !_startupTracks.TryGetValue(symbol, out var track))
                return native;
            if (native.Readiness.Retest == FreshNative) InvalidateStartup(track, "superseded-by-native-retest", prizrak: false);
            if (native.Readiness.Prizrak == FreshNative) InvalidateStartup(track, "superseded-by-verified-prizrak", prizrak: true);
            if (native.Readiness.PrizrakDecisionTicksV1 == FreshNative)
                InvalidateStartup(track, "superseded-by-native-decision-ticks-v1", prizrak: true);
            if (!tickObservationSaved) InvalidateStartup(track, "blocked-tick-evidence-write", prizrak: true);
            bool retest = enableRetestStartupV1 && !track.RetestTerminal;
            bool prizrak = enablePrizrakStartupV1 && !track.PrizrakTerminal;
            if (!retest && !prizrak)
                return native;

            var now = clock.GetUtcNow();
            if (observed.Close <= track.Seed.KnownAt || observed.Close - track.LastClose != FourHours
                || now < observed.Observed || now - observed.Close >= SourceGrace || track.Live.Count >= 192)
            {
                InvalidateSharedStartup(track, "blocked-startup-noncontiguous-4h-live");
                return native;
            }

            track.DecisionTicks.Add(observed.Tick);
            track.Live.Add(ToForwardBar(symbol, observed, track.Seed.Bars.Count + track.Live.Count + 1));
            var hits = new List<ProposalHit>();
            if (retest) EvaluateStartupRetest(symbol, observed, track, now, hits);
            if (prizrak) EvaluateStartupPrizrak(symbol, observed, track, hits);
            return native with { Candidates = native.Candidates.Concat(hits).ToArray() };
        }

        private void EvaluateStartupRetest(string symbol, ForwardFourRow observed, StartupTrack track, DateTimeOffset now,
            List<ProposalHit> hits)
        {
            try
            {
                var latest = track.Live[^1];
                var retestHits = new List<ProposalHit>();
                foreach (RetestEntry entry in StartupEntries)
                {
                    RetestStudyFrame frame = ResearchRetest.LatestStartupV1(track.Seed.Contract, track.Seed.Bars,
                        track.Seed.KnownAt, track.Seed.Verify, track.Live, now, entry, i => track.DecisionTicks[i]);
                    if (frame is not { State: "confirmed", SetupIndex: int setup, Order: { } order }) continue;
                    int index = setup - track.Seed.Bars.Count;
                    if (index < 0 || index >= track.Live.Count - 1) continue;
                    bool shortSide = order.Side == Direction.Short;
                    decimal stop = RetestTick(order.InitialStop, observed.Tick, roundUp: shortSide);
                    decimal? reference = order.Price is decimal price ? RetestTick(price, observed.Tick, roundUp: shortSide) : null;
                    decimal geometry = reference ?? latest.Close.Value;
                    if (stop <= 0m || geometry <= 0m || (shortSide ? stop <= geometry : stop >= geometry)) continue;
                    retestHits.Add(new("Retest-Startup-v1", entry == RetestEntry.Current ? "Confirm First / Limit" : "Confirm First / Market Confirmation",
                        symbol, "4H", track.Live[index].CloseTime.Value, latest.CloseTime.Value, latest.ClosedValueAvailableAt.Value,
                        order.Side, reference, stop));
                }
                hits.AddRange(retestHits);
                track.RetestStatus = StartupFresh;
            }
            catch (Exception ex) when (IsStartupFailure(ex))
            {
                InvalidateStartup(track, "blocked-startup-retest:" + ex.GetType().Name, prizrak: false);
            }
        }

        private void EvaluateStartupPrizrak(string symbol, ForwardFourRow observed, StartupTrack track, List<ProposalHit> hits)
        {
            try
            {
                var latest = track.Live[^1];
                track.Ticks.Add(new(latest.SourceId, symbol, observed.Close, observed.TickObserved, observed.Tick));
                var seed = track.Seed;
                ResearchPrizrakResult Evaluate(ResearchPrizrakReturn arm) => ResearchPrizrak.EvaluateStartupV1(seed.Contract,
                    seed.Bars, seed.KnownAt, seed.Verify, track.Live, track.Ticks, observed.Observed, new(EligibleReturns: arm));
                var level = Evaluate(ResearchPrizrakReturn.Level);
                var ema = Evaluate(ResearchPrizrakReturn.Ema);
                var all = seed.Bars.Concat(track.Live).ToArray();
                hits.AddRange(ProjectPrizrakHits(all, level, ema, "Prizrak-Startup-v1")
                    .Where(hit => hit.AnchorUtc > seed.KnownAt && hit.CloseUtc == observed.Close && hit.AvailableUtc == observed.Observed)
                    .ToArray());
                track.PrizrakStatus = StartupFresh;
            }
            catch (Exception ex) when (IsStartupFailure(ex))
            {
                InvalidateStartup(track, "blocked-startup-prizrak:" + ex.GetType().Name, prizrak: true);
            }
        }

        internal async Task<State> PollAsync(State state, CancellationToken token)
        {
            string symbol = state.Symbol;
            var now = clock.GetUtcNow();
            var duration = TimeSpan.FromHours(4);
            var expected = new DateTimeOffset(now.UtcTicks - now.UtcTicks % duration.Ticks, TimeSpan.Zero);
            // 4H has its own exact listing check and confirmed native bar. Do not reset a valid
            // 4H warmup because the independent 1H scan was unavailable on this iteration.
            if (!CatalogSymbols.Contains(symbol)) return state;
            try
            {
                RestoreStartupOnce(symbol);
                if (now - expected < SourceGrace && started < expected
                    && (!_completed.TryGetValue(symbol, out var done) || done != expected))
                {
                    var rows = Load(symbol);
                    if (rows.Count != 0 && rows[^1].Close == expected)
                    {
                        var restored = EvaluateForwardFour(symbol, rows, fresh: false, ResolveTick, SampledEnabled,
                            prioritizeVerified: enablePrizrakStartupV1);
                        _cache[symbol] = restored with
                        {
                            Readiness = restored.Readiness with
                            { Retest = "restored-observation-no-signal-replay" }
                        };
                        _completed[symbol] = expected;
                    }
                    else
                    {
                        string id = OkxPublicRestClient.ToOkxInstId(symbol);
                        var fetched = await FetchAsync(id, expected, token).ConfigureAwait(false);
                        if (fetched is { } observedRow && AppendForwardFour(rows, observedRow.Row))
                        {
                            bool tickObservationSaved = OkxProposalTickMetadata.RecordCurrentPoint(_tickEvidence, observedRow.Point);
                            var result = EvaluateForwardFour(symbol, rows, fresh: true, ResolveTick, SampledEnabled, tickObservationSaved,
                                prioritizeVerified: enablePrizrakStartupV1);
                            var decision = EvaluateStartup(symbol, observedRow.Row, result, tickObservationSaved);
                            if (cutCommit is not null)
                                cutCommit.Commit(symbol, rows, decision.Candidates);
                            else
                                Save(symbol, rows);
                            _cache[symbol] = decision;
                            _completed[symbol] = expected;
                        }
                    }
                }
                if (!_cache.TryGetValue(symbol, out var output))
                {
                    var rows = Load(symbol);
                    output = EvaluateForwardFour(symbol, rows, fresh: false, ResolveTick, SampledEnabled,
                        prioritizeVerified: enablePrizrakStartupV1);
                    _cache[symbol] = output;
                }
                bool current = _completed.TryGetValue(symbol, out var observed) && observed == expected;
                now = clock.GetUtcNow();
                bool displayFresh = current && now - expected < SourceGrace;
                var hits = displayFresh ? output.Candidates : [];
                static string NotFresh(string value) => value == "evaluated-fresh-4h-rest-close"
                    ? "evaluated-at-last-4h-close" : value;
                var readiness = displayFresh ? output.Readiness : output.Readiness with
                {
                    Prizrak = NotFresh(output.Readiness.Prizrak),
                    Retest = NotFresh(output.Readiness.Retest),
                    PrizrakDecisionTicksV1 = output.Readiness.PrizrakDecisionTicksV1 is { } prior ? NotFresh(prior) : null,
                };
                readiness = readiness with
                {
                    RetestStartupV1 = StartupStatus(symbol, expected, now, prizrak: false, displayFresh),
                    PrizrakStartupV1 = StartupStatus(symbol, expected, now, prizrak: true, displayFresh),
                };
                return state with
                {
                    H4 = "see-per-strategy-readiness",
                    FourHour = readiness,
                    Candidates = state.Candidates.Concat(hits).ToArray()
                };
            }
            catch (Exception ex) when (ex is not ForwardCutFailure && !token.IsCancellationRequested && (IsInputFailure(ex)
                || ex is HttpRequestException or OperationCanceledException or TimeoutException or FormatException or KeyNotFoundException))
            {
                string reason = "blocked-forward-4h:" + ex.GetType().Name;
                bool retryable = ex is HttpRequestException or OperationCanceledException or TimeoutException;
                if (!retryable && _startupTracks.TryGetValue(symbol, out var track))
                    InvalidateSharedStartup(track, "blocked-startup-live-read:" + ex.GetType().Name);
                now = clock.GetUtcNow();
                return state with
                {
                    H4 = reason,
                    FourHour = new(0, 0, reason, reason,
                    RetestStartupV1: StartupStatus(symbol, expected, now, prizrak: false, retryable: retryable),
                    PrizrakStartupV1: StartupStatus(symbol, expected, now, prizrak: true, retryable: retryable))
                };
            }
        }

        private string PathFor(string symbol) => Path.Combine(directory, "prospective-4h-" + symbol + ".json");

        private List<ForwardFourRow> Load(string symbol)
        {
            string path = PathFor(symbol);
            if (!File.Exists(path)) return [];
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked store.");
            using var stream = File.OpenRead(path);
            byte[] bytes = new byte[MaximumFileBytes + 1];
            int count = stream.ReadAtLeast(bytes, bytes.Length, false);
            if (count > MaximumFileBytes) throw new InvalidDataException("Forward 4H file bound.");
            return DecodeForwardFour(symbol, bytes.AsSpan(0, count));
        }

        internal static List<ForwardFourRow> DecodeForwardFour(string symbol, ReadOnlySpan<byte> data)
        {
            var stored = JsonSerializer.Deserialize<ForwardFourFile>(data, Json);
            if (stored is not { Version: 1, Source: "okx-public-rest-4H", Rows.Length: <= 192 }
                || stored.Instrument != OkxPublicRestClient.ToOkxInstId(symbol)) throw new InvalidDataException("Forward 4H row bound.");
            List<ForwardFourRow> rows = [];
            foreach (var row in stored.Rows)
            {
                if ((rows.Count > 0 && row.Close != rows[^1].Close.AddHours(4)) || !AppendForwardFour(rows, row))
                    throw new InvalidDataException("Forward 4H continuity.");
            }
            return rows;
        }

        internal static byte[] EncodeForwardFour(string symbol, List<ForwardFourRow> rows) =>
            JsonSerializer.SerializeToUtf8Bytes(new ForwardFourFile(1, OkxPublicRestClient.ToOkxInstId(symbol), "okx-public-rest-4H", rows.ToArray()), Json);

        private void Save(string symbol, List<ForwardFourRow> rows)
        {
            string path = PathFor(symbol), pending = path + ".pending";
            var data = EncodeForwardFour(symbol, rows);
            if (data.Length > MaximumFileBytes) throw new InvalidDataException("Forward 4H file bound.");
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
        }

        private async Task<(ForwardFourRow Row, OkxProposalTickMetadata.Point Point)?> FetchAsync(
            string id, DateTimeOffset target, CancellationToken token)
        {
            var listing = await GetBytesAsync("/api/v5/public/instruments?instType=SWAP&instId=" + id, token).ConfigureAwait(false);
            var metadataObserved = clock.GetUtcNow();
            var point = OkxProposalTickMetadata.ParseSingleContractRest(listing, id, metadataObserved);
            if (point.State != "live" || point.Tick is not { } tick) return null;
            using var candle = await GetAsync("/api/v5/market/candles?bar=4H&limit=3&instId=" + id, token).ConfigureAwait(false);
            var observed = clock.GetUtcNow();
            var data = candle.RootElement.GetProperty("data");
            if (data.GetArrayLength() > 3 || metadataObserved < target || observed - target >= SourceGrace) return null;
            ForwardFourRow? row = null;
            foreach (var item in data.EnumerateArray())
            {
                if (item.GetArrayLength() != 9 || item[8].GetString() is not ("0" or "1"))
                    throw new InvalidDataException("Malformed 4H row.");
                var parsed = OkxPublicRestClient.ParseCandleRow(item, "4h", 14_400_000);
                if (!parsed.IsClosed || parsed.OpenTimeMilliseconds != target.AddHours(-4).ToUnixTimeMilliseconds()) continue;
                if (row is not null) throw new InvalidDataException("Duplicate target close.");
                row = new(target, observed, metadataObserved, tick, parsed.Open, parsed.High, parsed.Low, parsed.Close, parsed.Volume,
                    parsed.QuoteAssetVolume);
            }
            return row is null ? null : (row, point);
        }

        private async Task<byte[]> GetBytesAsync(string route, CancellationToken token)
        {
            using var result = await client.GetAsync(new Uri(OkxPublicRestClient.DefaultBaseUri, route), token).ConfigureAwait(false);
            result.EnsureSuccessStatusCode();
            return await result.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        }

        private async Task<JsonDocument> GetAsync(string route, CancellationToken token)
        {
            var bytes = await GetBytesAsync(route, token).ConfigureAwait(false);
            var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            if (json.RootElement.TryGetProperty("code", out var code) && code.ValueEquals("0")) return json;
            json.Dispose();
            throw new InvalidDataException("Invalid OKX code.");
        }
    }
}

