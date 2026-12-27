using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>Local observer of the existing public OKX ledger; no transport, execution or notifier.</summary>
internal static partial class StrategyProposalSignalScanner
{
    internal const string CommandName = "strategy-proposal-observer";
    internal const string OutputDirectory = "artifacts/strategy-proposal-observer-v1";
    private const string DecisionTicksWatch = "twenty-forward-watch-decision-ticks-v1";
    private const string RetestStartupWatch = "twenty-forward-watch-decision-ticks-v1-retest-seed";
    private const string SharedStartupWatch = "twenty-forward-watch-startup-v1";
    private const int MaximumReceipts = 12_000;
    private static readonly TimeSpan SourceGrace = TimeSpan.FromMinutes(5);
    private static readonly string[] Symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal sealed record ProposalHit(string Strategy, string Variant, string Symbol, string Timeframe,
        DateTimeOffset AnchorUtc, DateTimeOffset CloseUtc, DateTimeOffset AvailableUtc, Direction Side,
        decimal? Reference, decimal? Stop)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PrizrakRetestEvidence? PrizrakEvidence { get; init; }
    }
    internal sealed record PrizrakRetestEvidence(decimal Level, decimal Ema34Center,
        DateTimeOffset RetestCloseUtc, DateTimeOffset RetestAvailableUtc);
    private sealed record Payload(int FormatVersion, string Symbol, BinanceKline Kline, BinanceKlineSourceMetadata SourceMetadata);
    private sealed record Hour(Bar Bar, decimal QuoteVolume, DateTimeOffset Receive, DateTimeOffset Available, bool LiveTrigger);
    internal sealed record Series(long Sequence, IReadOnlyList<ScreenerBar> Bars, bool CanEmit);
    internal sealed record State(string Symbol, DateTimeOffset? Latest1H, int Verified1H, int Verified4H,
        string Donchian1H, string Compression1H, string H4, IReadOnlyList<ProposalHit> Candidates,
        FourHourReadiness? FourHour = null, string? Source = null, DateTimeOffset? Evaluated1H = null, DateTimeOffset? Observed1H = null);
    private sealed record Snapshot(int Version, string Feed, string Mode, DateTimeOffset StartedUtc,
        DateTimeOffset CheckedUtc, string State, IReadOnlyList<State> Symbols,
        IReadOnlyList<UniverseReadiness> UniverseAtStartup, int PersistedCandidates, IReadOnlyList<UniverseReadiness> CurrentUniverse);

    public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default) =>
        RunAtRootAsync(args, output, error, Directory.GetCurrentDirectory(), TimeProvider.System, null, cancellationToken);

    internal static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        IVerifiedObserverInputs? verifiedInputs, CancellationToken cancellationToken = default) =>
        RunAtRootAsync(args, output, error, Directory.GetCurrentDirectory(), TimeProvider.System, verifiedInputs, cancellationToken);

    internal static Task<int> RunAtRootAsync(string[] args, TextWriter output, TextWriter error,
        string root, TimeProvider timeProvider, IVerifiedObserverInputs? verifiedInputs,
        CancellationToken cancellationToken = default) =>
        RunAtRootAsync(args, output, error, root, timeProvider, verifiedInputs, null, cancellationToken);

    internal static async Task<int> RunAtRootAsync(string[] args, TextWriter output, TextWriter error,
        string root, TimeProvider timeProvider, IVerifiedObserverInputs? verifiedInputs,
        ObserverTransportOverrides? transportOverrides, CancellationToken cancellationToken = default)
    {
        if (args is [CommandName, "doge-1h-check" or "doge-1h-live-close"])
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 256 * 1024 };
            var okx = new OkxPublicRestClient(client, timeProvider: timeProvider);
            return args[1] == "doge-1h-check"
                ? await RunDogeOneHourCheckAsync(okx, timeProvider, output, error, cancellationToken).ConfigureAwait(false)
                : await RunDogeLiveCloseAsync(okx, timeProvider, output, error, cancellationToken).ConfigureAwait(false);
        }

        bool sharedStartup = args is [CommandName, SharedStartupWatch];
        bool retestStartup = sharedStartup || args is [CommandName, RetestStartupWatch];
        bool decisionTicksV1 = args is [CommandName, DecisionTicksWatch or RetestStartupWatch];
        bool forward = retestStartup || decisionTicksV1 || args is [CommandName, "twenty-forward-watch"];
        bool expand = forward || args is [CommandName, "twenty-once" or "twenty-watch"];
        if (!expand && args is not [CommandName, "once" or "watch"])
        {
            error.WriteLine($"Usage: {CommandName} <once|watch|twenty-once|twenty-watch|twenty-forward-watch|{DecisionTicksWatch}|{RetestStartupWatch}|{SharedStartupWatch}|doge-1h-check|doge-1h-live-close>");
            return 2;
        }

        string source = Path.Combine(root, ConfirmedBreakoutObserver.SourceDirectory);
        string directory = Path.Combine(root, OutputDirectory);
        string statusPath = Path.Combine(directory, "status.json");
        bool watch = forward || args[1] is "watch" or "twenty-watch";
        using var publicHttp = expand ? NewObserverHttp(transportOverrides?.Public) : null;
        var extraFeed = publicHttp is null ? null : new TwentyFeed(new OkxPublicRestClient(publicHttp, timeProvider: timeProvider), timeProvider);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void Stop(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; shutdown.Cancel(); }
        bool StopRequested() => shutdown.IsCancellationRequested || watch && File.Exists(Path.Combine(directory, "stop.request"));

        if (watch) Console.CancelKeyPress += Stop;
        try
        {
            if (watch) Directory.CreateDirectory(directory);
            using var lease = watch ? new FileStream(Path.Combine(directory, "observer.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None) : null;
            var cache = new Dictionary<string, Series>(StringComparer.Ordinal);
            DateTimeOffset started = timeProvider.GetUtcNow();
            Dictionary<string, long> startup = new(StringComparer.Ordinal);
            using var ledger = OpenSource(source);
            var enrolledAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            long Cursor(string symbol) => ledger.ReadCheckpoint(SignalOnlyStreamId.For(symbol, "1h")).LastIntakeSequence;
            CandidateJournal? journal = watch ? CandidateJournal.Open(directory) : null;
            var cutCommit = forward && journal is not null ? new ForwardCutCommit(directory, journal) : null;
            cutCommit?.Recover();
            var forwardFeed = forward && publicHttp is not null
                ? new ForwardFourFeed(publicHttp, timeProvider, directory, started, evaluateDecisionTicksV1: decisionTicksV1,
                    enableRetestStartupV1: retestStartup, enablePrizrakStartupV1: sharedStartup, cutCommit: cutCommit)
                : null;
            var universe = BuildCurrentUniverse(Symbols, Cursor, verifiedInputs, started);
            var currentUniverse = universe;
            bool first = true;
            // This explicitly selected preload owns a separate public client and always ends before releasing the observer lease.
            await using var startupSeed = retestStartup && forwardFeed is not null && !StopRequested()
                ? new RetestStartupWarmup(forwardFeed, error, transportOverrides?.RetestStartup, shutdown.Token) : null;
            do
            {
                if (StopRequested())
                    break;
                DateTimeOffset now = timeProvider.GetUtcNow();
                if (!first) currentUniverse = BuildCurrentUniverse(Symbols, Cursor, verifiedInputs, now);
                first = false;
                List<State> states = [];
                // Existing control order is part of deterministic candidate journal output.
                foreach (var row in currentUniverse.OrderBy(row =>
                {
                    int index = Array.IndexOf(Symbols, row.Symbol);
                    return index >= 0 ? index : Symbols.Length;
                }))
                {
                    if (!row.Enrolled || (expand && !Symbols.Contains(row.Symbol, StringComparer.Ordinal)))
                    {
                        startup.Remove(row.Symbol);
                        enrolledAt.Remove(row.Symbol);
                        cache.Remove(row.Symbol);
                        continue;
                    }

                    // Newly enrolled or re-enrolled candidates may warm up, never emit past signals.
                    if (startup.TryAdd(row.Symbol, row.Local1HIntakeSequence)) enrolledAt[row.Symbol] = now;
                    bool extra = !Symbols.Contains(row.Symbol, StringComparer.Ordinal);
                    states.Add(Scan(ledger, row.Symbol, now, enrolledAt[row.Symbol], startup[row.Symbol], cache,
                        verifiedInputs is null || sharedStartup ? null : verifiedInputs.ReadTick,
                        extra && verifiedInputs is not null ? asOf => verifiedInputs.IsQualified(row.InstrumentId, asOf) : null, expand));
                }
                if (extraFeed is not null)
                {
                    var extra = await extraFeed.PollAsync(shutdown.Token).ConfigureAwait(false);
                    states.AddRange(extra.Select(x => x.Scan));
                    currentUniverse = currentUniverse.Select(row => extra.FirstOrDefault(x => x.Readiness.InstrumentId == row.InstrumentId)?.Readiness ?? row).ToArray();
                    now = timeProvider.GetUtcNow();
                }
                if (forwardFeed is not null)
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                    budget.CancelAfter(TimeSpan.FromSeconds(25));
                    var next = states.ToArray();
                    try
                    {
                        await Parallel.ForEachAsync(Enumerable.Range(0, next.Length),
                            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = budget.Token },
                            async (index, token) => next[index] = await forwardFeed.PollAsync(next[index], token).ConfigureAwait(false))
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!shutdown.IsCancellationRequested) { }
                    states = next.ToList();
                    now = timeProvider.GetUtcNow();
                }
                if (journal is not null) journal.Record(states.SelectMany(s => s.Candidates));
                var state = new Snapshot(2, "OKX USDT-SWAP", "local-candidates-no-orders", started, now,
                    watch ? "running" : "snapshot", states, universe, journal?.Count ?? 0, currentUniverse);
                if (watch) Publish(statusPath, state);
                else output.WriteLine(JsonSerializer.Serialize(state, Json));
                if (!watch)
                {
                    if (expand)
                    {
                        var hour = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);
                        return states.Count == 20 && states.Select(s => s.Symbol).Distinct(StringComparer.Ordinal).Count() == 20
                            && currentUniverse.All(x => x.Enrolled) && states.All(s => s.Evaluated1H == hour) ? 0 : 1;
                    }
                    return states.Any(s => s.Latest1H is null || s.Donchian1H == "stale") ? 1 : 0;
                }
                try { await Task.Delay(TimeSpan.FromSeconds(15), timeProvider, shutdown.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
            } while (watch);
            if (startupSeed is not null) await startupSeed.StopAsync().ConfigureAwait(false);
            if (watch) Publish(statusPath, new(2, "OKX USDT-SWAP", "local-candidates-no-orders", started,
                timeProvider.GetUtcNow(), "stopped", [], universe, journal?.Count ?? 0, currentUniverse));
            return 0;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception e) when (IsInputFailure(e))
        {
            error.WriteLine($"Observer stopped: {e.GetType().Name}");
            return 1;
        }
        finally
        {
            if (watch) Console.CancelKeyPress -= Stop;
        }
    }

    // Not reachable from command arguments; lets composition tests use no sockets.
    internal sealed record ObserverTransportOverrides(Func<HttpMessageHandler> Public, Func<HttpMessageHandler> RetestStartup);

    private static HttpClient NewObserverHttp(Func<HttpMessageHandler>? transport) =>
        new(transport?.Invoke() ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            UseDefaultCredentials = false,
            PreAuthenticate = false,
        })
        { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 256 * 1024 };

    private sealed class RetestStartupWarmup : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancel;
        private readonly HttpClient _http;
        private readonly Task _load;
        private readonly TextWriter _error;
        private bool _stopped;

        internal RetestStartupWarmup(ForwardFourFeed feed, TextWriter error,
            Func<HttpMessageHandler>? transport, CancellationToken shutdown)
        {
            _http = NewObserverHttp(transport);
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            _error = error;
            _load = feed.WarmRetestStartupAsync(_http, _cancel.Token);
        }

        internal async ValueTask StopAsync()
        {
            if (_stopped) return;
            _stopped = true;
            await _cancel.CancelAsync().ConfigureAwait(false);
            try
            {
                await _load.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cancel.IsCancellationRequested) { }
            catch (Exception e) when (IsInputFailure(e) || e is HttpRequestException)
            {
                _error.WriteLine($"Retest startup preload stopped: {e.GetType().Name}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (_cancel)
            using (_http)
                await StopAsync().ConfigureAwait(false);
        }
    }

    private static SqliteNativeBarInputLedger OpenSource(string source)
    {
        using var launch = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "launch.json")),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        bool Matches(string name, string expected) =>
            launch.RootElement.TryGetProperty(name, out var value) && value.ValueEquals(expected);
        if (!Matches("marketData", "okx") || !Matches("execution", "none")
            || !Matches("kind", "desktop-isolated-public-signal-only-launch"))
            throw new InvalidDataException("Unexpected source profile.");
        return SqliteNativeBarInputLedger.OpenReadOnly(Path.Combine(source, "native-bars.sqlite"),
            commandTimeoutSeconds: 1);
    }

    private static State Scan(SqliteNativeBarInputLedger ledger, string symbol, DateTimeOffset now,
        DateTimeOffset started, long initialSequence, Dictionary<string, Series> cache,
        Func<string, DateTimeOffset, DateTimeOffset, DateTimeOffset, decimal?>? verifiedTick = null,
        Func<DateTimeOffset, bool>? isQualifiedAtDecision = null, bool checkBaseline = false)
    {
        try
        {
            string stream = SignalOnlyStreamId.For(symbol, "1h");
            long sequence = ledger.ReadCheckpoint(stream).LastIntakeSequence;
            if (sequence < initialSequence || cache.TryGetValue(symbol, out var previous) && sequence < previous.Sequence)
                return new(symbol, null, 0, 0, "source-rewound", "blocked", "blocked", []);
            if (!cache.TryGetValue(symbol, out var series) || series.Sequence != sequence)
            {
                var snapshot = ledger.ReadBounded(stream, MaximumReceipts);
                series = Read(snapshot, symbol, now, started, initialSequence);
                cache[symbol] = series;
            }

            var bars = series.Bars;
            if (bars.Count == 0) return new(symbol, null, 0, 0, "no-proven-okx-data", "blocked", "blocked", []);
            ScreenerBar latest = bars[^1];
            var four = AggregateFourHour(bars);
            DateTimeOffset close = latest.CloseTime.Value;
            bool stale = now - close >= TimeSpan.FromHours(1) + SourceGrace || latest.ClosedValueAvailableAt.Value > now;
            bool freshTrigger = !stale && series.CanEmit && now - close < TimeSpan.FromHours(1)
                && (isQualifiedAtDecision?.Invoke(latest.ClosedValueAvailableAt.Value) ?? true);
            var dispatch = DispatchVerifiedFourHour(four, close, freshTrigger, now, verifiedTick);
            bool evaluate = freshTrigger || (checkBaseline && !stale && bars.Count >= 94);
            var checkedHits = evaluate ? Evaluate1H(bars).ToArray() : [];
            var candidates = freshTrigger ? checkedHits.Concat(dispatch.Candidates).ToArray() : [];
            return new(symbol, close, bars.Count, four.Count,
                stale ? "stale" : bars.Count < 56 ? "warmup" : "ready",
                stale ? "stale" : bars.Count < 94 ? "warmup" : "watching-with-htf-gate",
                dispatch.Readiness.Prizrak == dispatch.Readiness.Retest ? dispatch.Readiness.Prizrak : "see-per-strategy-readiness",
                candidates, dispatch.Readiness, "okx-local-verified-ledger", evaluate && bars.Count >= 94 ? close : null, latest.ClosedValueAvailableAt.Value);
        }
        catch (Exception e) when (IsInputFailure(e))
        {
            return new(symbol, null, 0, 0, $"source-rejected:{e.GetType().Name}", "blocked", "blocked", []);
        }
    }

    internal static IEnumerable<ProposalHit> Evaluate1H(IReadOnlyList<ScreenerBar> bars)
    {
        // Donchian is ready earlier; a pending Compression warmup cannot disable Donchian.
        foreach (var hit in Donchian(bars)) yield return hit;
        if (bars.Count >= 94)
            foreach (var hit in Compression(bars)) yield return hit;
    }

    internal static IReadOnlyList<ProposalHit> Evaluate4H(IReadOnlyList<ScreenerBar> bars, decimal verifiedTickSize)
        => Prizrak(bars, verifiedTickSize).Concat(Retest(bars, verifiedTickSize)).ToArray();

    internal static Series Read(NativeBarInputLedgerSnapshot snapshot, string symbol, DateTimeOffset now,
        DateTimeOffset started, long initialSequence)
    {
        SortedDictionary<DateTimeOffset, Hour> hours = new();
        string exactRest = $"okx-usdt-swap-rest:{symbol}:1h";
        string ws = $"{BinanceSubscription.Kline(symbol, "1h").StreamName}:okx-business-{symbol}-";
        foreach (var receipt in snapshot.Receipts)
        {
            if (receipt.Status == NativeBarInputReceiptStatus.Duplicate) continue;
            if (receipt.Status != NativeBarInputReceiptStatus.Accepted)
                throw new InvalidDataException("Non-canonical native bar status.");
            var payload = JsonSerializer.Deserialize<Payload>(receipt.PayloadJson, Json);
            if (payload is not { FormatVersion: 1 } || payload.Symbol != symbol
                || payload.Kline.Timeframe is not ("1h" or "4h"))
                throw new InvalidDataException("Native bar routing identity mismatch.");
            if (payload.Kline.Timeframe == "4h") continue;
            var metadata = payload.SourceMetadata;
            bool streaming = metadata.Kind == BinanceKlineSourceKind.WebSocket
                && metadata.SourceId.StartsWith(ws, StringComparison.Ordinal)
                && int.TryParse(metadata.SourceId.AsSpan(ws.Length), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int generation) && generation > 0;
            if (!streaming && !(metadata.Kind == BinanceKlineSourceKind.Rest
                && StringComparer.Ordinal.Equals(metadata.SourceId, exactRest))) continue;
            var result = BinanceKlineIngestionBoundary.Evaluate(symbol, payload.Kline, metadata);
            if (result.CoreBar is not { } bar || result.Identity.EventId != receipt.EventId
                || result.RevisionHash != receipt.RevisionHash || metadata.StableSequence != receipt.IntakeSequence
                || metadata.AvailabilityTime is not { } available || metadata.ReceiveTime is not { } receive)
                throw new InvalidDataException("Native bar payload does not match receipt.");
            DateTimeOffset close = bar.CloseTime.Value;
            if (close > now || available.Value > now)
                throw new InvalidDataException("Native close is not yet available.");
            bool trigger = streaming && receipt.TriggerEventId == receipt.EventId
                && receipt.TriggerEventTime?.Value == close
                && metadata.ExchangeEventTimeMilliseconds == payload.Kline.CloseTimeMilliseconds
                && available.Value >= close - TimeSpan.FromSeconds(1)
                && available.Value - close < SourceGrace
                && receipt.IntakeSequence > initialSequence && close > started;
            if (!hours.TryAdd(close, new(bar, payload.Kline.QuoteAssetVolume, receive.Value, available.Value, trigger)))
                throw new InvalidDataException("Multiple accepted inputs for one hour.");
        }

        List<ScreenerBar> bars = [];
        DateTimeOffset prefixAvailability = DateTimeOffset.MinValue;
        bool canEmit = false;
        foreach (var hour in hours.Values)
        {
            if (bars.Count > 0 && bars[^1].CloseTime != hour.Bar.OpenTime)
            {
                bars.Clear();
                prefixAvailability = DateTimeOffset.MinValue;
            }
            prefixAvailability = Max(prefixAvailability, Max(hour.Available, hour.Bar.CloseTime.Value));
            bars.Add(new($"okx-usdt-swap:{symbol}", hour.Bar, hour.QuoteVolume,
                new(hour.Receive), new(prefixAvailability), bars.Count + 1));
            canEmit = hour.LiveTrigger && prefixAvailability <= Max(hour.Available, hour.Bar.CloseTime.Value);
        }
        return new(snapshot.Checkpoint.LastIntakeSequence, bars, canEmit);
    }

    private static List<ScreenerBar> AggregateFourHour(IReadOnlyList<ScreenerBar> hourly)
    {
        List<ScreenerBar> result = [];
        for (int i = 3; i < hourly.Count; i++)
        {
            ScreenerBar last = hourly[i], first = hourly[i - 3];
            if (last.CloseTime.Value.UtcDateTime.Hour % 4 != 0
                || last.CloseTime.Value - first.Bar.OpenTime.Value != TimeSpan.FromHours(4)) continue;
            decimal high = first.Bar.High.Value, low = first.Bar.Low.Value, qty = 0, quote = 0;
            for (int j = i - 3; j <= i; j++)
            {
                high = Math.Max(high, hourly[j].Bar.High.Value);
                low = Math.Min(low, hourly[j].Bar.Low.Value);
                qty += hourly[j].Bar.Volume.Value;
                quote += hourly[j].QuoteVolume;
            }
            Bar bar = new($"okx-proposal:4h:{first.Bar.EventId}", last.InstrumentId, last.CloseTime, first.Bar.OpenTime,
                last.CloseTime, first.Bar.Open, new(high), new(low), last.Close, new(qty));
            result.Add(new(last.SourceId, bar, quote, last.ReceiveTime, last.ClosedValueAvailableAt, last.StableSequence));
        }
        return result;
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    private static bool IsInputFailure(Exception e) => e is IOException or UnauthorizedAccessException or SqliteException
        or InvalidDataException or JsonException or ArgumentException or InvalidOperationException or ArithmeticException;

    private static void Publish(string statusPath, Snapshot snapshot)
    {
        string temp = statusPath + ".pending";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(snapshot, Json));
        File.Move(temp, statusPath, overwrite: true);
    }
}
