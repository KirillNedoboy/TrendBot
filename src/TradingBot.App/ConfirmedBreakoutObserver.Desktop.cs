using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

internal static partial class ConfirmedBreakoutObserver
{
    internal const string DesktopDirectory = "artifacts/trendbot-desktop-local/artifacts/trendbot-four-hour-local";

    internal static async Task<int> RunDesktopAsync(string[] args, TextWriter output, TextWriter error,
        string root, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (args is not ["signal-only", "desktop-four-hour", "--observer", "once" or "watch"])
        {
            error.WriteLine("Usage: signal-only desktop-four-hour --observer <once|watch>");
            return 2;
        }

        string directory = Path.Combine(root, DesktopDirectory);
        string path = Path.Combine(directory, "journal.json");
        string heartbeat = Path.Combine(directory, "status.json");
        string stop = Path.Combine(directory, "stop.request");
        bool watch = args[3] == "watch";
        bool Stopping() => cancellationToken.IsCancellationRequested || File.Exists(stop);
        try
        {
            Directory.CreateDirectory(directory);
            using var lease = new FileStream(Path.Combine(directory, "observer.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            DateTimeOffset started = clock.GetUtcNow();
            FourHourBook? book = null;
            string digest = string.Empty;
            if (File.Exists(path))
            {
                byte[] payload = File.ReadAllBytes(path);
                book = JsonSerializer.Deserialize<FourHourBook>(payload, Json) ?? throw new InvalidDataException();
                FourHourBookValidation.Validate(book);
                if (book.UpdatedUtc > started) throw new SourceException("future-journal");
                digest = Convert.ToHexString(SHA256.HashData(payload));
            }

            void Publish(string state, string? issue)
            {
                FourHourHeartbeat status = new(1, Environment.ProcessId, clock.GetUtcNow(), state, "none", digest, issue);
                Replace(heartbeat, JsonSerializer.Serialize(status, Json), retryWindowsSharing: true);
            }

            string variantPath = Path.Combine(directory, UnifiedVariantBook.FileName);
            string sqlitePath = Path.Combine(directory, SqliteFourHourJournalStore.FileName);
            using SqliteFourHourJournalStore sqliteStore = SqliteFourHourJournalStore.OpenWriter(sqlitePath);
            bool hasSqliteMeta = sqliteStore.ReadMetaHashes() is not null;
            UnifiedVariantBook? variantBook = null;
            var variantCache = new Dictionary<string, (long Sequence, IReadOnlyList<UnifiedVariantTrade> Trades)>(StringComparer.Ordinal);
            if (book is not null && hasSqliteMeta)
            {
                try
                {
                    var snap = sqliteStore.ReadSnapshot();
                    if (snap?.Variants is { } loadedVariants && StringComparer.Ordinal.Equals(snap.JournalSha256, digest))
                    {
                        loadedVariants.Validate(book, digest);
                        variantBook = loadedVariants;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or Microsoft.Data.Sqlite.SqliteException)
                {
                    variantBook = null;
                }
            }
            if (variantBook is null && book is not null && File.Exists(variantPath))
            {
                try
                {
                    byte[] variantBytes = File.ReadAllBytes(variantPath);
                    var loadedVariants = JsonSerializer.Deserialize<UnifiedVariantBook>(variantBytes, Json);
                    if (loadedVariants is not null)
                    {
                        loadedVariants.Validate(book, digest);
                        variantBook = loadedVariants;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    variantBook = null;
                }
            }

            bool enableAcceptedBreakoutV2 = !string.Equals(
                Environment.GetEnvironmentVariable(UnifiedVariantModelEngine.AcceptedBreakoutV2DisableEnvVar),
                "1", StringComparison.Ordinal);
            bool first = true;
            while (!Stopping())
            {
                List<FourHourSeries> streams = new(FourHourUniverse.AllSymbols.Count);
                var nextVariantBySymbol = new Dictionary<string, IReadOnlyList<UnifiedVariantTrade>>(StringComparer.Ordinal);
                var changedSymbols = new HashSet<string>(StringComparer.Ordinal);
                string? issue = null;
                try
                {
                    using var ledger = OpenSource(Path.Combine(root, SourceDirectory));
                    foreach (string symbol in FourHourUniverse.AllSymbols)
                    {
                        if (Stopping()) break;
                        var prior = book?.Streams.FirstOrDefault(s => s.Symbol == symbol);
                        try
                        {
                            var refreshed = RefreshFourHour(ledger, symbol, prior, first, started, clock, cancellationToken);
                            streams.Add(refreshed);
                            if (prior is null || refreshed.LastSequence != prior.LastSequence
                                || refreshed.State != prior.State || refreshed.Error != prior.Error)
                            {
                                changedSymbols.Add(symbol);
                            }
                            if (variantCache.TryGetValue(symbol, out var cached) && cached.Sequence == refreshed.LastSequence)
                            {
                                nextVariantBySymbol[symbol] = cached.Trades;
                            }
                            else if (refreshed.LastSequence > 0)
                            {
                                try
                                {
                                    var cursor = prior is null ? null : new Cursor(prior.LastSequence, prior.SourceCloseUtc!.Value,
                                        prior.Candles.Count == 0 ? null : prior.Candles[^1].CloseUtc, null, prior.PrefixHash);
                                    var source = ReadHours(ledger, symbol, clock.GetUtcNow(), cursor, modelCloseOrder: true);
                                    var observed = clock.GetUtcNow();
                                    var calculated = UnifiedVariantModelEngine.Evaluate(symbol, source.Bars, observed, enableAcceptedBreakoutV2, cancellationToken);
                                    var merged = MergeVariantTrades(symbol, calculated, source.AvailableAt, variantBook,
                                        started, observed, source.LiveFourHourCloses);
                                    variantCache[symbol] = (refreshed.LastSequence, merged);
                                    nextVariantBySymbol[symbol] = merged;
                                }
                                catch (Exception ex) when (SourceFailure(ex) || ex is ArgumentException or ArithmeticException)
                                {
                                    if (variantCache.TryGetValue(symbol, out var fallback))
                                        nextVariantBySymbol[symbol] = fallback.Trades;
                                    else if (variantBook is not null)
                                        nextVariantBySymbol[symbol] = variantBook.Trades.Where(t => t.Symbol == symbol).ToArray();
                                }
                            }
                        }
                        catch (Exception ex) when (SourceFailure(ex))
                        {
                            streams.Add(FailedSeries(symbol, prior, Diagnostic(ex)));
                            if (variantCache.TryGetValue(symbol, out var fallback))
                                nextVariantBySymbol[symbol] = fallback.Trades;
                            else if (variantBook is not null)
                                nextVariantBySymbol[symbol] = variantBook.Trades.Where(t => t.Symbol == symbol).ToArray();
                        }
                    }
                }
                catch (Exception ex) when (SourceFailure(ex))
                {
                    issue = Diagnostic(ex);
                    streams.Clear();
                    foreach (string symbol in FourHourUniverse.AllSymbols)
                    {
                        streams.Add(FailedSeries(symbol, book?.Streams.FirstOrDefault(s => s.Symbol == symbol), issue));
                        if (variantCache.TryGetValue(symbol, out var fallback))
                            nextVariantBySymbol[symbol] = fallback.Trades;
                        else if (variantBook is not null)
                            nextVariantBySymbol[symbol] = variantBook.Trades.Where(t => t.Symbol == symbol).ToArray();
                    }
                }

                if (Stopping()) break;
                first = false;
                bool degraded = issue is not null || streams.Exists(s => s.State is "error" or "stale");
                string state = degraded ? "degraded" : "running";
                var allTrades = nextVariantBySymbol.Values
                    .SelectMany(static list => list)
                    .OrderBy(static t => t.DecisionUtc)
                    .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
                    .ThenBy(static t => t.Variant, StringComparer.Ordinal)
                    .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
                    .ToArray();
                bool variantsChanged = variantBook is null
                    || (book is not null
                        && !string.Equals(
                            UnifiedVariantBook.Create(digest, book.UpdatedUtc, allTrades).TradesSha256,
                            variantBook.TradesSha256, StringComparison.Ordinal));
                if (book is null || !streams.SequenceEqual(book.Streams) || variantsChanged || !hasSqliteMeta)
                {
                    var next = new FourHourBook(1, clock.GetUtcNow(), state, "okx", "none", streams);
                    FourHourBookValidation.Validate(next);
                    // A complete book is the transaction. Readers check the heartbeat digest before publishing it.
                    string json = JsonSerializer.Serialize(next, Json);
                    string newDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
                    Replace(path, json, retryWindowsSharing: true);
                    book = next;
                    digest = newDigest;
                    FourHourExitCompanion? nextCompanion = null;
                    try
                    {
                        var companion = FourHourExitCompanion.Create(newDigest, streams.SelectMany(s => s.ExitAlternatives).ToArray());
                        _ = companion.Bind(book, newDigest);
                        nextCompanion = companion;
                        string companionJson = JsonSerializer.Serialize(companion, Json);
                        if (Encoding.UTF8.GetByteCount(companionJson) <= FourHourExitCompanion.MaxBytes)
                            Replace(Path.Combine(directory, FourHourExitCompanion.FileName), companionJson, retryWindowsSharing: true);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                    {
                        error.WriteLine("four-hour-optional-exit-companion-unavailable: " + e.GetType().Name);
                    }
                    UnifiedVariantBook? nextVariants = null;
                    try
                    {
                        var candidateVariants = UnifiedVariantBook.Create(newDigest, next.UpdatedUtc, allTrades);
                        candidateVariants.Validate(next, newDigest);
                        nextVariants = candidateVariants;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                    {
                        error.WriteLine("unified-variant-models-unavailable: " + e.GetType().Name);
                    }
                    try
                    {
                        if (variantsChanged)
                        {
                            if (variantBook is null)
                            {
                                changedSymbols.UnionWith(FourHourUniverse.AllSymbols);
                            }
                            else
                            {
                                var priorBySymbol = variantBook.Trades
                                    .OrderBy(static t => t.DecisionUtc)
                                    .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
                                    .ThenBy(static t => t.Variant, StringComparer.Ordinal)
                                    .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
                                    .ToLookup(static t => t.Symbol, StringComparer.Ordinal);
                                var nextBySymbol = allTrades.ToLookup(static t => t.Symbol, StringComparer.Ordinal);
                                foreach (string symbol in FourHourUniverse.AllSymbols)
                                {
                                    if (changedSymbols.Contains(symbol))
                                        continue;
                                    byte[] priorBytes = JsonSerializer.SerializeToUtf8Bytes(priorBySymbol[symbol].ToArray());
                                    byte[] nextBytes = JsonSerializer.SerializeToUtf8Bytes(nextBySymbol[symbol].ToArray());
                                    if (!priorBytes.AsSpan().SequenceEqual(nextBytes))
                                        changedSymbols.Add(symbol);
                                }
                            }
                        }
                        sqliteStore.SaveIncremental(next, newDigest, changedSymbols, nextCompanion, nextVariants);
                        hasSqliteMeta = true;
                        if (nextVariants is not null) variantBook = nextVariants;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                        or JsonException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        error.WriteLine("four-hour-sqlite-unavailable: " + e.GetType().Name);
                        if (nextVariants is not null)
                        {
                            string variantJson = JsonSerializer.Serialize(nextVariants, Json);
                            if (Encoding.UTF8.GetByteCount(variantJson) <= UnifiedVariantBook.MaxBytes)
                            {
                                Replace(variantPath, variantJson, retryWindowsSharing: true);
                                variantBook = nextVariants;
                            }
                        }
                    }
                }
                Publish(watch ? state : "completed", issue);
                if (!watch)
                {
                    output.WriteLine($"desktop-four-hour {state} streams={streams.Count} signals={streams.Sum(s => s.Signals.Count)}");
                    return degraded ? 1 : 0;
                }
                for (int i = 0; i < 8 && !Stopping(); i++)
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(2), clock, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                }
            }
            Publish("stopped", null);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex) when (SourceFailure(ex))
        {
            error.WriteLine($"desktop-four-hour stopped ({Diagnostic(ex)}). Check the observer lease and local snapshot.");
            return 1;
        }
    }

    private static FourHourSeries FailedSeries(string symbol, FourHourSeries? prior, string reason) =>
        prior is null ? new(symbol, "error", reason, null, "unknown", "unknown", [], [])
            : prior with { State = "error", Error = reason };

    private static FourHourSeries RefreshFourHour(SqliteNativeBarInputLedger ledger, string symbol, FourHourSeries? previous,
        bool first, DateTimeOffset started, TimeProvider clock, CancellationToken cancellationToken)
    {
        var prior = previous is { LastSequence: > 0 } ? previous : null;
        var now = clock.GetUtcNow();
        if (!first && prior is not null && prior.State != "error"
            && ledger.ReadCheckpoint(SignalOnlyStreamId.For(symbol, "1h")).LastIntakeSequence == prior.LastSequence)
        {
            if (prior.SourceCloseUtc > now) throw new SourceException("clock-regressed");
            return now - prior.SourceCloseUtc >= TimeSpan.FromHours(1)
                ? prior with { State = "stale", Error = "hourly-stale" } : prior;
        }
        Cursor? cursor = prior is null ? null : new(prior.LastSequence, prior.SourceCloseUtc!.Value,
            prior.Candles.Count == 0 ? null : prior.Candles[^1].CloseUtc, null, prior.PrefixHash);
        var source = ReadHours(ledger, symbol, now, cursor, modelCloseOrder: true);
        var four = ConfirmedBreakoutStrategy.AggregateFourHour(source.Bars);
        var candles = four.Select(b => new FourHourCandle(b.Bar.OpenTime.Value, b.CloseTime.Value,
            source.AvailableAt[b.CloseTime.Value], b.Bar.Open.Value, b.Bar.High.Value, b.Bar.Low.Value,
            b.Close.Value, b.Bar.Volume.Value)).ToArray();
        if (prior is not null && !candles.Take(prior.Candles.Count).SequenceEqual(prior.Candles))
            throw new SourceException("candle-prefix-changed");
        var evaluated = FourHourSignalEngine.Evaluate(symbol, source.Bars, cancellationToken);
        var observed = clock.GetUtcNow();
        var signals = MergeFourHourSignals(evaluated.Signals, source.AvailableAt, prior, started, observed,
            source.LiveFourHourCloses);
        IReadOnlyList<FourHourExitAlternative> exits;
        try
        {
            exits = FourHourSignalEngine.FilledExits(symbol, signals, source.Bars, observed, cancellationToken);
        }
        catch (Exception e) when (e is ArgumentException or InvalidDataException or ArithmeticException)
        {
            // Empty when evidence is incomplete; never let an additional model suppress legacy signals.
            exits = [];
        }
        DateTimeOffset last = source.Bars[^1].CloseTime.Value;
        bool stale = observed - last >= TimeSpan.FromHours(1);
        bool warmup = evaluated.PrizrakState == "warmup" && evaluated.RetestState == "warmup";
        return new(symbol, stale ? "stale" : warmup ? "warmup" : "ready", stale ? "hourly-stale" : null,
            last, evaluated.PrizrakState, evaluated.RetestState, candles, signals)
        {
            ExitAlternatives = exits,
            LastSequence = source.Sequence,
            PrefixHash = source.PrefixHash
        };
    }

    internal static FourHourSignal[] MergeFourHourSignals(IReadOnlyList<FourHourSignal> calculated,
        IReadOnlyDictionary<DateTimeOffset, DateTimeOffset> availability, FourHourSeries? prior,
        DateTimeOffset started, DateTimeOffset observed, IReadOnlySet<DateTimeOffset> liveFourHourCloses)
    {
        var existing = prior?.Signals.ToDictionary(s => s.SignalId, StringComparer.Ordinal) ?? [];
        var result = new FourHourSignal[calculated.Count];
        for (int i = 0; i < calculated.Count; i++)
        {
            var signal = calculated[i];
            if (!availability.TryGetValue(signal.DecisionUtc, out DateTimeOffset available) || available > observed)
                throw new SourceException("decision-unavailable");
            if (existing.Remove(signal.SignalId, out var old))
            {
                if (signal.Limit != old.Limit || signal.InitialStop != old.InitialStop || signal.Strategy != old.Strategy
                    || signal.DecisionUtc != old.DecisionUtc || signal.Side != old.Side || available != old.AvailableUtc
                    || (old.EntryUtc.HasValue && signal.EntryUtc != old.EntryUtc)
                    || !signal.Stops.Take(old.Stops.Count).SequenceEqual(old.Stops))
                    throw new SourceException("decision-prefix-changed");
                result[i] = signal with { Origin = old.Origin, AvailableUtc = available, ObservedUtc = old.ObservedUtc };
                if (old.State is "Closed" or "Expired" or "Rejected" && result[i] with { Stops = old.Stops } != old)
                    throw new SourceException("terminal-outcome-changed");
            }
            else
            {
                if (prior is not null && signal.DecisionUtc <= prior.SourceCloseUtc)
                    throw new SourceException("unrecorded-decision");
                // A recent decision is not necessarily a live observation: REST catch-up can supply
                // the same close just as quickly. Require positive transport and causal-prefix proof.
                string origin = prior is null ? "History"
                    : signal.DecisionUtc < started || observed >= signal.ExpiresUtc
                        || !liveFourHourCloses.Contains(signal.DecisionUtc) ? "Recovery" : "Live";
                result[i] = signal with { Origin = origin, AvailableUtc = available, ObservedUtc = observed };
            }
        }
        if (existing.Count > 0) throw new SourceException("missing-decision");
        return result;
    }

    private static UnifiedVariantTrade[] MergeVariantTrades(
        string symbol,
        IReadOnlyList<UnifiedVariantTrade> calculated,
        Dictionary<DateTimeOffset, DateTimeOffset> availability,
        UnifiedVariantBook? prior,
        DateTimeOffset started,
        DateTimeOffset observed,
        IReadOnlySet<DateTimeOffset> liveFourHourCloses)
    {
        var existing = prior?.Trades.Where(t => t.Symbol == symbol)
            .ToDictionary(static t => t.SignalId, StringComparer.Ordinal) ?? [];
        var result = new UnifiedVariantTrade[calculated.Count];
        for (int i = 0; i < calculated.Count; i++)
        {
            UnifiedVariantTrade trade = calculated[i];
            DateTimeOffset available = availability.TryGetValue(trade.DecisionUtc, out DateTimeOffset mapped) && mapped <= observed
                ? mapped : trade.AvailableUtc <= observed ? trade.AvailableUtc : observed;
            if (existing.TryGetValue(trade.SignalId, out UnifiedVariantTrade? old))
            {
                string origin = old.Origin;
                result[i] = trade with
                {
                    Origin = origin,
                    AvailableUtc = old.AvailableUtc <= observed ? old.AvailableUtc : available,
                    ObservedUtc = old.ObservedUtc >= old.AvailableUtc && old.ObservedUtc <= observed ? old.ObservedUtc : observed,
                    ExitAlternatives = trade.ExitAlternatives.Select(a => a with { Origin = origin, AvailableAt = observed }).ToArray()
                };
            }
            else
            {
                bool isLive = prior is not null && trade.DecisionUtc >= started && observed < trade.ExpiresUtc
                    && (trade.Timeframe == "1h" || liveFourHourCloses.Contains(trade.DecisionUtc));
                string origin = prior is null ? "History" : isLive ? "Live" : "Recovery";
                result[i] = trade with
                {
                    Origin = origin,
                    AvailableUtc = available,
                    ObservedUtc = observed >= available ? observed : available,
                    ExitAlternatives = trade.ExitAlternatives.Select(a => a with { Origin = origin, AvailableAt = observed >= a.EnteredAt ? observed : a.EnteredAt }).ToArray()
                };
            }
        }
        return result;
    }
}
