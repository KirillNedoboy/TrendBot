using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>
/// Read-only CLI for the 36-month multi-exchange deep research study on
/// Donchian failed-breakout-reversal-candidate (1H). Downloads and caches public
/// OKX 36m 1H/funding + 7m OOS 15m + updated AAVEUSDT 2026-12-29 1m/1s and
/// Binance 36m 1H/funding (kept strictly separate). Never touches LIVE state.
/// </summary>
internal static class FailedBreakoutDeepResearchCommand
{
    internal const string SubcommandName = "failed-breakout-deep-research";
    private const long Start36mMs = 1704067200000L; // 2024-01-01T00:00:00Z
    private const long OosStartMs = 1775001600000L; // 2026-04-01T00:00:00Z
    private const long RecentStartMs = 1793491200000L; // 2026-11-01T00:00:00Z
    private const long AaveDayStartMs = 1798502400000L; // 2026-12-29T00:00:00Z
    private const long AaveDayEndMs = 1798581600000L; // 2026-12-29T22:00:00Z
    private const long MinuteMs = 60_000L;
    private const long HourMs = 3_600_000L;

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly SemaphoreSlim OkxGate = new(1, 1);
    private static readonly SemaphoreSlim BinGate = new(1, 1);
    private static DateTimeOffset NextOkx = DateTimeOffset.MinValue;
    private static DateTimeOffset NextBin = DateTimeOffset.MinValue;

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        string? nativeBarsPath = null;
        string? recent1mCacheDir = null;
        string? cacheDir = null;
        string? outputDir = null;
        string? liveJournalPath = null;

        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--native-bars" when i + 1 < args.Length: nativeBarsPath = args[++i]; break;
                case "--recent-cache" when i + 1 < args.Length: recent1mCacheDir = args[++i]; break;
                case "--cache" when i + 1 < args.Length: cacheDir = args[++i]; break;
                case "--output" when i + 1 < args.Length: outputDir = args[++i]; break;
                case "--live-journal" when i + 1 < args.Length: liveJournalPath = args[++i]; break;
                default:
                    error.WriteLine($"Unknown option: {args[i]}");
                    error.WriteLine($"Usage: signal-only {SubcommandName} --native-bars <sqlite> --recent-cache <dir> --cache <dir> --output <dir> [--live-journal <sqlite>]");
                    return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(nativeBarsPath) || string.IsNullOrWhiteSpace(recent1mCacheDir)
            || string.IsNullOrWhiteSpace(cacheDir) || string.IsNullOrWhiteSpace(outputDir))
        {
            error.WriteLine($"Usage: signal-only {SubcommandName} --native-bars <sqlite> --recent-cache <dir> --cache <dir> --output <dir>");
            return 2;
        }

        try
        {
            string fullNative = Path.GetFullPath(nativeBarsPath);
            string fullRecentCache = Path.GetFullPath(recent1mCacheDir);
            string fullCache = Path.GetFullPath(cacheDir);
            string fullOutput = Path.GetFullPath(outputDir);
            Directory.CreateDirectory(fullCache);
            Directory.CreateDirectory(fullOutput);

            string[] symbols = FourHourUniverse.AllSymbols.Order(StringComparer.Ordinal).ToArray();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("TradingBot-DeepResearch/1.0");

            output.WriteLine("1. Loading Recent 58d OKX native 1H + cached 1m/funding...");
            var recentHourly = AcceptedBreakoutV2StudyCommand.LoadFromNativeBarsReadOnly(fullNative, ct);
            var recentMins = new Dictionary<string, DeepBar[]>(StringComparer.Ordinal);
            var recentFund = new Dictionary<string, DeepFunding[]>(StringComparer.Ordinal);
            foreach (string sym in symbols)
            {
                recentMins[sym] = await LoadGzipDeepBarsAsync(Path.Combine(fullRecentCache, $"{sym}-1m.csv.gz"), ct).ConfigureAwait(false);
                recentFund[sym] = await LoadOldFundingJsonAsync(Path.Combine(fullRecentCache, $"{sym}-funding.json"), ct).ConfigureAwait(false);
            }

            output.WriteLine("2. Fetching updated AAVEUSDT 2026-12-29 (00:00Z..22:00Z) 1m & targeted 1s candles from OKX...");
            var (aaveExtra1m, aaveSecMap) = await FetchUpdatedAaveAsync(http, fullCache, ct).ConfigureAwait(false);
            // Merge updated AAVE 1m bars into recentMins["AAVEUSDT"] (in-memory only, never mutating old cache!).
            recentMins["AAVEUSDT"] = MergeBars(recentMins["AAVEUSDT"], aaveExtra1m);
            // Also extend recentHourly["AAVEUSDT"] if extra complete hours exist beyond native-bars snapshot.
            recentHourly["AAVEUSDT"] = ExtendHourlyWith1m(recentHourly["AAVEUSDT"], recentMins["AAVEUSDT"], "AAVEUSDT");
            output.WriteLine($"   AAVEUSDT merged 1m bars={recentMins["AAVEUSDT"].Length}, 1s minute buckets={aaveSecMap.Count}");

            output.WriteLine("3. Downloading/loading OKX 36-month 1H + funding + OOS 15m for all 20 instruments...");
            var okxHourly = new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal);
            var okxFunding = new Dictionary<string, DeepFunding[]>(StringComparer.Ordinal);
            var okx15m = new Dictionary<string, DeepBar[]>(StringComparer.Ordinal);
            int idx = 0;
            foreach (string sym in symbols)
            {
                ct.ThrowIfCancellationRequested();
                string okxInst = ToOkxInstId(sym);
                var hBars = await LoadOrFetchOkxCandlesAsync(http, Path.Combine(fullCache, $"{sym}-okx-1h.csv.gz"), okxInst, "1H", Start36mMs, nowMs, ct).ConfigureAwait(false);
                var fArr = await LoadOrFetchOkxFundingArchive36mAsync(http, Path.Combine(fullCache, $"{sym}-okx-funding-archive-36m.json"), sym, okxInst, Start36mMs, ct).ConfigureAwait(false);
                var s15 = await LoadOrFetchOkxCandlesAsync(http, Path.Combine(fullCache, $"{sym}-okx-15m-oos.csv.gz"), okxInst, "15m", OosStartMs, RecentStartMs, ct).ConfigureAwait(false);
                okxHourly[sym] = ToScreenerBars(sym, "okx", hBars, HourMs);
                okxFunding[sym] = fArr;
                okx15m[sym] = s15;
                idx++;
                output.WriteLine($"   [OKX {idx,2}/{symbols.Length}] {sym,-10} 1H={hBars.Length,6} | 15mOOS={s15.Length,6} | fund={fArr.Length,4}");
            }

            output.WriteLine("4. Downloading/loading Binance 36-month USD-M 1H + funding (separate cross-exchange sample)...");
            var binHourly = new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal);
            var binFunding = new Dictionary<string, DeepFunding[]>(StringComparer.Ordinal);
            idx = 0;
            foreach (string sym in symbols)
            {
                ct.ThrowIfCancellationRequested();
                var bBars = await LoadOrFetchBinance1hAsync(http, Path.Combine(fullCache, $"{sym}-binance-1h.csv.gz"), sym, Start36mMs, nowMs, ct).ConfigureAwait(false);
                var bFund = await LoadOrFetchBinanceFundingAsync(http, Path.Combine(fullCache, $"{sym}-binance-funding-36m.json"), sym, Start36mMs, nowMs, ct).ConfigureAwait(false);
                binHourly[sym] = ToScreenerBars(sym, "binance", bBars, HourMs);
                binFunding[sym] = bFund;
                idx++;
                output.WriteLine($"   [BIN {idx,2}/{symbols.Length}] {sym,-10} 1H={bBars.Length,6} | fund={bFund.Length,4}");
            }

            output.WriteLine("5. Running deterministic FailedBreakoutDeepResearch + FailedBreakoutSelfAudit engines...");
            var okx36mDs = new DeepExchangeDataset("OKX-36m", okxHourly, okxFunding, okx15m);
            var recDs = new DeepExchangeDataset("OKX-Recent58d", recentHourly, recentFund, null, recentMins);
            var binDs = new DeepExchangeDataset("Binance-36m", binHourly, binFunding);
            var report = FailedBreakoutDeepResearch.RunFullStudy(okx36mDs, recDs, binDs, aaveSecMap, ct);
            var selfAudit = FailedBreakoutSelfAudit.RunSelfAudit(okx36mDs, recDs, binDs, report, ct);

            output.WriteLine("5b. Running isolated Ambiguous recovery verification on read-only copy of live DB...");
            if (!string.IsNullOrWhiteSpace(liveJournalPath) && File.Exists(liveJournalPath))
            {
                var isoReport = RunIsolatedAmbiguousVerification(
                    Path.GetFullPath(liveJournalPath), recentHourly, Path.Combine(fullOutput, "isolated-ambiguous-test"), ct);
                await File.WriteAllTextAsync(Path.Combine(fullOutput, "ambiguous-isolated-verification.json"),
                    JsonSerializer.Serialize(isoReport, ReportJson), new UTF8Encoding(false), ct).ConfigureAwait(false);
                output.WriteLine($"   Isolated Ambiguous check: dupes={isoReport.DuplicateSignalIds}, liveLost={isoReport.LiveOriginsLost}, recoveryMarkedLive={isoReport.RecoverySignalsMarkedLive}, newTrx={isoReport.NewlyUnblockedTrxSignals.Count}, shaStable={isoReport.RestartShaStable}");
            }

            output.WriteLine("6. Writing CSV, JSON, and standalone interactive HTML report...");
            await File.WriteAllTextAsync(Path.Combine(fullOutput, "report.json"),
                JsonSerializer.Serialize(report, ReportJson), new UTF8Encoding(false), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(fullOutput, "reaudit-section2.json"),
                JsonSerializer.Serialize(report.Section2ReAudit, ReportJson), new UTF8Encoding(false), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(fullOutput, "control-aave-updated.json"),
                JsonSerializer.Serialize(report.AaveControlUpdated, ReportJson), new UTF8Encoding(false), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(fullOutput, "robustness.json"),
                JsonSerializer.Serialize(report.Robustness, ReportJson), new UTF8Encoding(false), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(fullOutput, "split-reconciliation.json"),
                JsonSerializer.Serialize(selfAudit.SplitReconciliation, ReportJson), new UTF8Encoding(false), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(fullOutput, "aave-deduplicated.json"),
                JsonSerializer.Serialize(selfAudit.AaveDeduplicated, ReportJson), new UTF8Encoding(false), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(fullOutput, "empirical-slippage.json"),
                JsonSerializer.Serialize(selfAudit.EmpiricalSlippage, ReportJson), new UTF8Encoding(false), ct).ConfigureAwait(false);

            WriteSweepCsv(Path.Combine(fullOutput, "natural-sl-sweep.csv"), report.NaturalSlSweep);
            WriteFactorsCsv(Path.Combine(fullOutput, "candle-factors.csv"), report.CandleFactors);
            WriteContextCsv(Path.Combine(fullOutput, "market-context.csv"), report.MarketContext);
            WriteSubHourCsv(Path.Combine(fullOutput, "subhour-entries.csv"), report.SubHourEntries);
            WriteRepeatCsv(Path.Combine(fullOutput, "repeat-controls.csv"), report.RepeatControls);
            WriteExperimentsCsv(Path.Combine(fullOutput, "priority-experiments.csv"), report.PriorityExperiments);
            WriteCostRealismCsv(Path.Combine(fullOutput, "cost-realism.csv"), selfAudit.CostScenarios);
            WriteDirHorizonsCsv(Path.Combine(fullOutput, "direction-36m-horizons.csv"), selfAudit.Direction36mHorizons);
            WriteDirBarriersCsv(Path.Combine(fullOutput, "direction-36m-barriers.csv"), selfAudit.Direction36mBarriers);
            WriteFundingCoverageCsv(Path.Combine(fullOutput, "okx-funding-coverage.csv"), selfAudit.FundingCoverage);

            // Standalone interactive HTML with Equity/DD curves, Natural SL sweep, Direction Edge, Cost Realism, AAVE 24h chart.
            var aave24h = recentMins["AAVEUSDT"].Where(static b => b.OpenMs >= AaveDayStartMs && b.OpenMs <= AaveDayEndMs).ToArray();
            var aave24h5m = FailedBreakoutDeepResearch.AggregateBars(aave24h, 5 * MinuteMs);
            WriteInteractiveHtml(Path.Combine(fullOutput, "deep-research-visual-audit.html"), report, selfAudit, aave24h5m);

            output.WriteLine($"DONE! Artifacts written to: {fullOutput}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException
            or InvalidDataException or JsonException or ArgumentException or InvalidOperationException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            error.WriteLine($"{SubcommandName} failed ({ex.GetType().Name}): {ex.Message}");
            return 1;
        }
    }

    private static async Task<(DeepBar[] Extra1m, Dictionary<(string Symbol, long MinuteOpenMs), AuditSecondBar[]> SecMap)> FetchUpdatedAaveAsync(
        HttpClient http, string cacheDir, CancellationToken ct)
    {
        string c1m = Path.Combine(cacheDir, "AAVEUSDT-20261229-1m.csv.gz");
        string c1s = Path.Combine(cacheDir, "AAVEUSDT-20261229-1s.json");
        DeepBar[] extra1m;
        if (File.Exists(c1m))
        {
            extra1m = await LoadGzipDeepBarsAsync(c1m, ct).ConfigureAwait(false);
        }
        else
        {
            extra1m = await PaginateOkxHistoryAsync(http, "AAVE-USDT-SWAP", "1m", AaveDayStartMs, AaveDayEndMs, ct).ConfigureAwait(false);
            await SaveGzipDeepBarsAsync(c1m, extra1m, ct).ConfigureAwait(false);
        }

        Dictionary<(string, long), AuditSecondBar[]> secMap = new();
        if (File.Exists(c1s))
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, AuditSecondBar[]>>(await File.ReadAllTextAsync(c1s, ct).ConfigureAwait(false)) ?? [];
            foreach (var kv in raw)
                secMap[("AAVEUSDT", long.Parse(kv.Key, CultureInfo.InvariantCulture))] = kv.Value;
        }
        else
        {
            long[] windows =
            [
                new DateTimeOffset(2026, 12, 29, 1, 15, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                new DateTimeOffset(2026, 12, 29, 3, 13, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                new DateTimeOffset(2026, 12, 29, 15, 20, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                new DateTimeOffset(2026, 12, 29, 17, 44, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()
            ];
            var dump = new Dictionary<string, AuditSecondBar[]>();
            foreach (long winStart in windows)
            {
                long winEnd = winStart + 4 * MinuteMs;
                long cursor = winEnd;
                var all = new SortedDictionary<long, AuditSecondBar>();
                for (int p = 0; p < 3 && cursor > winStart; p++)
                {
                    string url = $"https://www.okx.com/api/v5/market/history-candles?instId=AAVE-USDT-SWAP&bar=1s&after={cursor}&limit=300";
                    string json = await GetOkxAsync(http, url, ct).ConfigureAwait(false);
                    var batch = ParseOkx1sJson(json);
                    if (batch.Count == 0) break;
                    long minTs = long.MaxValue;
                    foreach (var s in batch) { all[s.OpenMs] = s; if (s.OpenMs < minTs) minTs = s.OpenMs; }
                    if (minTs >= cursor) break;
                    cursor = minTs;
                }
                foreach (var g in all.Values.GroupBy(static s => (s.OpenMs / MinuteMs) * MinuteMs))
                {
                    var arr = g.OrderBy(static x => x.OpenMs).ToArray();
                    secMap[("AAVEUSDT", g.Key)] = arr;
                    dump[g.Key.ToString(CultureInfo.InvariantCulture)] = arr;
                }
            }
            await File.WriteAllTextAsync(c1s, JsonSerializer.Serialize(dump), ct).ConfigureAwait(false);
        }
        return (extra1m, secMap);
    }

    private static async Task<DeepBar[]> LoadOrFetchOkxCandlesAsync(
        HttpClient http, string cachePath, string instId, string bar, long startMs, long endMs, CancellationToken ct)
    {
        if (File.Exists(cachePath))
        {
            var cached = await LoadGzipDeepBarsAsync(cachePath, ct).ConfigureAwait(false);
            if (cached.Length > 100) return cached;
        }
        var bars = await PaginateOkxHistoryAsync(http, instId, bar, startMs, endMs, ct).ConfigureAwait(false);
        await SaveGzipDeepBarsAsync(cachePath, bars, ct).ConfigureAwait(false);
        return bars;
    }

    private static async Task<DeepBar[]> PaginateOkxHistoryAsync(
        HttpClient http, string instId, string bar, long startMs, long endMs, CancellationToken ct)
    {
        var byOpen = new SortedDictionary<long, DeepBar>();
        long cursor = endMs;
        int safety = 0;
        while (cursor > startMs && safety++ < 250)
        {
            string url = $"https://www.okx.com/api/v5/market/history-candles?instId={instId}&bar={bar}&after={cursor}&limit=300";
            string json = await GetOkxAsync(http, url, ct).ConfigureAwait(false);
            var batch = ParseOkxDeepBars(json);
            if (batch.Count == 0) break;
            long minTs = long.MaxValue;
            foreach (var b in batch)
            {
                if (b.OpenMs >= startMs && b.OpenMs <= endMs)
                    byOpen[b.OpenMs] = b;
                if (b.OpenMs < minTs) minTs = b.OpenMs;
            }
            if (minTs >= cursor) break;
            cursor = minTs;
        }
        return byOpen.Values.ToArray();
    }

    internal static DeepFunding[] ParseOkxFundingArchiveCsv(string csv)
    {
        var map = new SortedDictionary<long, DeepFunding>();
        foreach (string line in csv.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("instrument_name", StringComparison.OrdinalIgnoreCase)) continue;
            string[] p = line.Split(',');
            if (p.Length < 3) continue;
            if (decimal.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out decimal rate)
                && long.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long ts))
            {
                map[ts] = new(ts, rate);
            }
        }
        return map.Values.ToArray();
    }

    private static async Task<DeepFunding[]> LoadOrFetchOkxFundingArchive36mAsync(
        HttpClient http, string cachePath, string symbol, string instId, long startMs, CancellationToken ct)
    {
        if (File.Exists(cachePath))
        {
            var cached = JsonSerializer.Deserialize<DeepFunding[]>(await File.ReadAllTextAsync(cachePath, ct).ConfigureAwait(false));
            if (cached is { Length: > 2500 }) return cached;
        }
        string fam = $"{symbol[..^4]}-USDT";
        var map = new SortedDictionary<long, DeepFunding>();
        DateTimeOffset chunkStart = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset archiveEnd = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        // 1. Official OKX module=3 monthly funding archive ZIPs (3-month chunks: 2024-01..2026-11).
        while (chunkStart < archiveEnd)
        {
            DateTimeOffset chunkEnd = chunkStart.AddMonths(3);
            if (chunkEnd > archiveEnd) chunkEnd = archiveEnd;
            long bMs = chunkStart.ToUnixTimeMilliseconds();
            long eMs = chunkEnd.ToUnixTimeMilliseconds();
            string metaUrl = $"https://www.okx.com/api/v5/public/market-data-history?module=3&instType=SWAP&instFamilyList={fam}&dateAggrType=monthly&begin={bMs}&end={eMs}";
            string metaJson = await GetOkxAsync(http, metaUrl, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(metaJson);
            if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.GetArrayLength() > 0
                && dataArr[0].TryGetProperty("details", out var detailsArr) && detailsArr.GetArrayLength() > 0
                && detailsArr[0].TryGetProperty("groupDetails", out var groupArr))
            {
                foreach (var g in groupArr.EnumerateArray())
                {
                    if (!g.TryGetProperty("url", out var urlEl)) continue;
                    string? zipUrl = urlEl.GetString();
                    if (string.IsNullOrWhiteSpace(zipUrl)) continue;
                    byte[] zBytes = await GetBytesOkxAsync(http, zipUrl, ct).ConfigureAwait(false);
                    using var ms = new MemoryStream(zBytes);
                    using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
                    foreach (var entry in zip.Entries)
                    {
                        using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
                        foreach (var f in ParseOkxFundingArchiveCsv(await sr.ReadToEndAsync(ct).ConfigureAwait(false)))
                        {
                            if (f.TimeMs >= startMs)
                                map[f.TimeMs] = f;
                        }
                    }
                }
            }
            chunkStart = chunkEnd;
        }

        // 2. Append latest month (2026-12..now) from official REST funding-rate-history.
        long cursor = 0;
        long decStartMs = archiveEnd.ToUnixTimeMilliseconds();
        for (int p = 0; p < 5; p++)
        {
            string url = cursor > 0
                ? $"https://www.okx.com/api/v5/public/funding-rate-history?instId={instId}&after={cursor}&limit=100"
                : $"https://www.okx.com/api/v5/public/funding-rate-history?instId={instId}&limit=100";
            string json = await GetOkxAsync(http, url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.GetArrayLength() == 0) break;
            long minTs = long.MaxValue;
            foreach (var el in data.EnumerateArray())
            {
                long ts = long.Parse(el.GetProperty("fundingTime").GetString()!, CultureInfo.InvariantCulture);
                decimal rate = decimal.Parse(el.GetProperty("fundingRate").GetString()!, CultureInfo.InvariantCulture);
                if (ts >= startMs) map[ts] = new(ts, rate);
                if (ts < minTs) minTs = ts;
            }
            if (minTs <= decStartMs || (cursor > 0 && minTs >= cursor)) break;
            cursor = minTs;
        }

        var arr = map.Values.ToArray();
        await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(arr), ct).ConfigureAwait(false);
        return arr;
    }

    private static async Task<byte[]> GetBytesOkxAsync(HttpClient http, string url, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            await OkxGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var wait = NextOkx - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                NextOkx = DateTimeOffset.UtcNow.AddMilliseconds(115);
            }
            finally { OkxGate.Release(); }
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500)
            {
                await Task.Delay(500 * attempt, ct).ConfigureAwait(false);
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        throw new HttpRequestException($"OKX ZIP GET failed after retries: {url}");
    }

    private sealed record IsolatedAmbiguousReport(
        int PreFixTotalTrades, int PostFixTotalTrades,
        int DuplicateSignalIds, int LiveOriginsBefore, int LiveOriginsLost,
        int RecoverySignalsMarkedLive, bool AmbiguousTrxKeptNullOutcome,
        bool RestartShaStable, string PostFixSha256, string ReloadSha256,
        List<string> PreFixVsPostFixByVariantSymbol,
        List<string> NewlyUnblockedTrxSignals);

    private static IsolatedAmbiguousReport RunIsolatedAmbiguousVerification(
        string liveJournalPath,
        Dictionary<string, IReadOnlyList<ScreenerBar>> recentHourly,
        string isolatedDir,
        CancellationToken ct)
    {
        Directory.CreateDirectory(isolatedDir);
        string copyDb = Path.Combine(isolatedDir, "four-hour-journal-copy.sqlite");
        if (File.Exists(copyDb)) File.Delete(copyDb);

        FourHourSqliteSnapshot snap;
        using (var liveRo = SqliteFourHourJournalStore.OpenReadOnly(liveJournalPath, timeoutSeconds: 5))
        {
            snap = liveRo.ReadSnapshot() ?? throw new InvalidDataException("Empty live four-hour-journal.sqlite snapshot.");
        }
        var priorBook = snap.Book;
        var priorVar = snap.Variants ?? throw new InvalidDataException("Missing unified_variant_trades in live DB.");
        var priorById = priorVar.Trades.ToDictionary(static t => t.SignalId, StringComparer.Ordinal);
        int liveBefore = priorVar.Trades.Count(static t => t.Origin == "Live");
        DateTimeOffset observed = priorBook.UpdatedUtc;
        DateTimeOffset started = observed; // simulate restart right after snapshot timestamp

        var mergedAll = new List<UnifiedVariantTrade>();
        var changedSymbols = new HashSet<string>(StringComparer.Ordinal);
        foreach (string symbol in FourHourUniverse.AllSymbols)
        {
            if (!recentHourly.TryGetValue(symbol, out var bars) || bars.Count == 0)
            {
                mergedAll.AddRange(priorVar.Trades.Where(t => t.Symbol == symbol));
                continue;
            }
            // Use only closed bars strictly <= priorBook.UpdatedUtc for apples-to-apples parity!
            var capped = bars.Where(b => b.CloseTime.Value <= observed).ToArray();
            var calc = UnifiedVariantModelEngine.Evaluate(symbol, capped, observed, enableAcceptedBreakoutV2: true, ct);
            var existingSym = priorVar.Trades.Where(t => t.Symbol == symbol).ToDictionary(static t => t.SignalId, StringComparer.Ordinal);
            foreach (var tr in calc)
            {
                if (existingSym.TryGetValue(tr.SignalId, out var old))
                {
                    mergedAll.Add(tr with
                    {
                        Origin = old.Origin,
                        AvailableUtc = old.AvailableUtc <= observed ? old.AvailableUtc : tr.AvailableUtc,
                        ObservedUtc = old.ObservedUtc >= old.AvailableUtc && old.ObservedUtc <= observed ? old.ObservedUtc : observed,
                        ExitAlternatives = tr.ExitAlternatives.Select(a => a with { Origin = old.Origin, AvailableAt = observed }).ToArray()
                    });
                }
                else
                {
                    // Exact ConfirmedBreakoutObserver rule: past bars (< started) MUST become "Recovery", NEVER "Live".
                    bool isLive = tr.DecisionUtc >= started && observed < tr.ExpiresUtc;
                    string origin = isLive ? "Live" : "Recovery";
                    mergedAll.Add(tr with
                    {
                        Origin = origin,
                        AvailableUtc = tr.AvailableUtc <= observed ? tr.AvailableUtc : observed,
                        ObservedUtc = observed,
                        ExitAlternatives = tr.ExitAlternatives.Select(a => a with { Origin = origin, AvailableAt = observed }).ToArray()
                    });
                }
            }
        }

        var ordered = mergedAll
            .OrderBy(static t => t.DecisionUtc)
            .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
            .ThenBy(static t => t.Variant, StringComparer.Ordinal)
            .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
            .ToArray();
        // Exact per-symbol UTF-8 byte diff matching ConfirmedBreakoutObserver.Desktop.cs:230-245.
        var priorBySymbol = priorVar.Trades
            .OrderBy(static t => t.DecisionUtc)
            .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
            .ThenBy(static t => t.Variant, StringComparer.Ordinal)
            .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
            .ToLookup(static t => t.Symbol, StringComparer.Ordinal);
        var nextBySymbol = ordered.ToLookup(static t => t.Symbol, StringComparer.Ordinal);
        foreach (string symbol in FourHourUniverse.AllSymbols)
        {
            byte[] priorBytes = JsonSerializer.SerializeToUtf8Bytes(priorBySymbol[symbol].ToArray());
            byte[] nextBytes = JsonSerializer.SerializeToUtf8Bytes(nextBySymbol[symbol].ToArray());
            if (!priorBytes.AsSpan().SequenceEqual(nextBytes))
                changedSymbols.Add(symbol);
        }
        var nextVariants = UnifiedVariantBook.Create(snap.JournalSha256, observed, ordered);
        nextVariants.Validate(priorBook, snap.JournalSha256);

        // Save into brand-new isolated SQLite DB via SaveIncremental, close, reopen & verify SHA parity.
        using (var isoStore = SqliteFourHourJournalStore.OpenWriter(copyDb))
        {
            isoStore.SaveIncremental(priorBook, snap.JournalSha256, new HashSet<string>(FourHourUniverse.AllSymbols, StringComparer.Ordinal), snap.Companion, priorVar);
            isoStore.SaveIncremental(priorBook, snap.JournalSha256, changedSymbols, snap.Companion, nextVariants);
        }
        FourHourSqliteSnapshot reloaded;
        using (var isoRo = SqliteFourHourJournalStore.OpenReadOnly(copyDb, timeoutSeconds: 5))
        {
            reloaded = isoRo.ReadSnapshot() ?? throw new InvalidDataException("Failed to reload isolated SQLite copy.");
        }
        reloaded.Variants!.Validate(reloaded.Book, reloaded.JournalSha256);

        int dupes = ordered.Length - ordered.Select(static t => t.SignalId).Distinct(StringComparer.Ordinal).Count();
        int liveLost = priorVar.Trades.Where(static t => t.Origin == "Live")
            .Count(old => !ordered.Any(n => n.SignalId == old.SignalId && n.Origin == "Live"));
        int recMarkedLive = ordered.Where(n => !priorById.ContainsKey(n.SignalId) && n.DecisionUtc < started)
            .Count(static n => n.Origin == "Live");

        var trxAmb = ordered.FirstOrDefault(static t => t.Symbol == "TRXUSDT" && t.Variant == "failed-breakout-reversal-candidate"
            && t.DecisionUtc == new DateTimeOffset(2026, 11, 23, 18, 0, 0, TimeSpan.Zero));
        bool ambNullOk = trxAmb is { State: "Ambiguous", ExitUtc: null, ExitPrice: null, GrossPercent: null, NetPercent: null };

        var diffs = new List<string>();
        var allKeys = priorVar.Trades.Concat(ordered).Select(static t => (t.Variant, t.Symbol)).Distinct().OrderBy(static k => k.Variant).ThenBy(static k => k.Symbol);
        foreach (var k in allKeys)
        {
            int c0 = priorVar.Trades.Count(t => t.Variant == k.Variant && t.Symbol == k.Symbol);
            int c1 = ordered.Count(t => t.Variant == k.Variant && t.Symbol == k.Symbol);
            if (c0 != c1) diffs.Add($"{k.Variant}|{k.Symbol}: {c0} -> {c1} (+{c1 - c0})");
        }
        var newTrx = ordered
            .Where(n => n.Symbol == "TRXUSDT" && n.Variant == "failed-breakout-reversal-candidate" && !priorById.ContainsKey(n.SignalId))
            .Select(static n => $"{n.DecisionUtc:O}|{n.Side}|{n.Origin}|{n.State}|{n.Reason}|{n.EntryPrice}|{n.InitialStop}|{n.Target}")
            .ToList();

        return new(priorVar.Trades.Count, ordered.Length, dupes, liveBefore, liveLost, recMarkedLive,
            ambNullOk, string.Equals(nextVariants.TradesSha256, reloaded.Variants.TradesSha256, StringComparison.Ordinal),
            nextVariants.TradesSha256, reloaded.Variants.TradesSha256, diffs, newTrx);
    }

    private static async Task<DeepBar[]> LoadOrFetchBinance1hAsync(
        HttpClient http, string cachePath, string symbol, long startMs, long endMs, CancellationToken ct)
    {
        if (File.Exists(cachePath))
        {
            var cached = await LoadGzipDeepBarsAsync(cachePath, ct).ConfigureAwait(false);
            if (cached.Length > 100) return cached;
        }
        var map = new SortedDictionary<long, DeepBar>();
        long cursor = startMs;
        for (int p = 0; p < 30 && cursor < endMs; p++)
        {
            string url = $"https://fapi.binance.com/fapi/v1/klines?symbol={symbol}&interval=1h&startTime={cursor}&endTime={endMs}&limit=1500";
            string json = await GetBinAsync(http, url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) break;
            long maxTs = cursor;
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                long openMs = row[0].GetInt64();
                long closeMs = row[6].GetInt64();
                if (closeMs >= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) continue;
                map[openMs] = new(openMs,
                    decimal.Parse(row[1].GetString()!, CultureInfo.InvariantCulture),
                    decimal.Parse(row[2].GetString()!, CultureInfo.InvariantCulture),
                    decimal.Parse(row[3].GetString()!, CultureInfo.InvariantCulture),
                    decimal.Parse(row[4].GetString()!, CultureInfo.InvariantCulture),
                    decimal.Parse(row[5].GetString()!, CultureInfo.InvariantCulture));
                if (openMs > maxTs) maxTs = openMs;
            }
            if (maxTs <= cursor) break;
            cursor = maxTs + HourMs;
        }
        var arr = map.Values.ToArray();
        await SaveGzipDeepBarsAsync(cachePath, arr, ct).ConfigureAwait(false);
        return arr;
    }

    private static async Task<DeepFunding[]> LoadOrFetchBinanceFundingAsync(
        HttpClient http, string cachePath, string symbol, long startMs, long endMs, CancellationToken ct)
    {
        if (File.Exists(cachePath))
        {
            var cached = JsonSerializer.Deserialize<DeepFunding[]>(await File.ReadAllTextAsync(cachePath, ct).ConfigureAwait(false));
            if (cached is { Length: > 50 }) return cached;
        }
        var map = new SortedDictionary<long, DeepFunding>();
        long cursor = startMs;
        for (int p = 0; p < 8 && cursor < endMs; p++)
        {
            string url = $"https://fapi.binance.com/fapi/v1/fundingRate?symbol={symbol}&startTime={cursor}&endTime={endMs}&limit=1000";
            string json = await GetBinAsync(http, url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) break;
            long maxTs = cursor;
            foreach (var row in doc.RootElement.EnumerateArray())
            {
                long ts = row.GetProperty("fundingTime").GetInt64();
                decimal rate = decimal.Parse(row.GetProperty("fundingRate").GetString()!, CultureInfo.InvariantCulture);
                map[ts] = new(ts, rate);
                if (ts > maxTs) maxTs = ts;
            }
            if (maxTs <= cursor) break;
            cursor = maxTs + 1;
        }
        var arr = map.Values.ToArray();
        await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(arr), ct).ConfigureAwait(false);
        return arr;
    }

    private static async Task<string> GetOkxAsync(HttpClient http, string url, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            await OkxGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var wait = NextOkx - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                NextOkx = DateTimeOffset.UtcNow.AddMilliseconds(115);
            }
            finally { OkxGate.Release(); }
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500)
            {
                await Task.Delay(500 * attempt, ct).ConfigureAwait(false);
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        throw new HttpRequestException($"OKX GET failed after retries: {url}");
    }

    private static async Task<string> GetBinAsync(HttpClient http, string url, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            await BinGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var wait = NextBin - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
                NextBin = DateTimeOffset.UtcNow.AddMilliseconds(260);
            }
            finally { BinGate.Release(); }
            using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode == 418 || (int)resp.StatusCode >= 500)
            {
                await Task.Delay(1000 * attempt, ct).ConfigureAwait(false);
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        throw new HttpRequestException($"Binance GET failed after retries: {url}");
    }

    private static List<DeepBar> ParseOkxDeepBars(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<DeepBar>(300);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return list;
        foreach (var el in data.EnumerateArray())
        {
            if (el.GetArrayLength() >= 9 && el[8].GetString() != "1") continue;
            list.Add(new(
                long.Parse(el[0].GetString()!, CultureInfo.InvariantCulture),
                decimal.Parse(el[1].GetString()!, CultureInfo.InvariantCulture),
                decimal.Parse(el[2].GetString()!, CultureInfo.InvariantCulture),
                decimal.Parse(el[3].GetString()!, CultureInfo.InvariantCulture),
                decimal.Parse(el[4].GetString()!, CultureInfo.InvariantCulture),
                decimal.Parse(el[5].GetString()!, CultureInfo.InvariantCulture)));
        }
        return list;
    }

    private static List<AuditSecondBar> ParseOkx1sJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<AuditSecondBar>(300);
        if (!doc.RootElement.TryGetProperty("data", out var data)) return list;
        foreach (var el in data.EnumerateArray())
        {
            list.Add(new(
                long.Parse(el[0].GetString()!, CultureInfo.InvariantCulture),
                decimal.Parse(el[1].GetString()!, CultureInfo.InvariantCulture),
                decimal.Parse(el[2].GetString()!, CultureInfo.InvariantCulture),
                decimal.Parse(el[3].GetString()!, CultureInfo.InvariantCulture),
                decimal.Parse(el[4].GetString()!, CultureInfo.InvariantCulture)));
        }
        return list;
    }

    private static ScreenerBar[] ToScreenerBars(string symbol, string exchange, DeepBar[] bars, long stepMs)
    {
        var arr = new ScreenerBar[bars.Length];
        for (int i = 0; i < bars.Length; i++)
        {
            var d = bars[i];
            var open = DateTimeOffset.FromUnixTimeMilliseconds(d.OpenMs);
            var close = DateTimeOffset.FromUnixTimeMilliseconds(d.OpenMs + stepMs);
            var bar = new Bar($"bar:{exchange}:{symbol}:{d.OpenMs}", new(symbol), new(close), new(open), new(close),
                new(d.Open), new(d.High), new(d.Low), new(d.Close), new(d.Volume));
            arr[i] = new($"{exchange}:{symbol}:1h", bar, d.Volume * d.Close, new(close), new(close), i + 1L);
        }
        return arr;
    }

    private static IReadOnlyList<ScreenerBar> ExtendHourlyWith1m(IReadOnlyList<ScreenerBar> existing, DeepBar[] mins, string symbol)
    {
        if (existing.Count == 0 || mins.Length == 0) return existing;
        var list = existing.ToList();
        long lastCloseMs = list[^1].CloseTime.Value.ToUnixTimeMilliseconds();
        long seq = list[^1].StableSequence;
        var agg1h = FailedBreakoutDeepResearch.AggregateBars(mins.Where(m => m.OpenMs >= lastCloseMs).ToArray(), HourMs);
        foreach (var h in agg1h)
        {
            if (mins.Count(m => m.OpenMs >= h.OpenMs && m.OpenMs < h.OpenMs + HourMs) < 60) continue;
            var open = DateTimeOffset.FromUnixTimeMilliseconds(h.OpenMs);
            var close = DateTimeOffset.FromUnixTimeMilliseconds(h.OpenMs + HourMs);
            var bar = new Bar($"bar:okx:{symbol}:{h.OpenMs}", new(symbol), new(close), new(open), new(close),
                new(h.Open), new(h.High), new(h.Low), new(h.Close), new(h.Volume));
            list.Add(new($"okx:{symbol}:1h", bar, h.Volume * h.Close, new(close), new(close), ++seq));
        }
        return list;
    }

    private static DeepBar[] MergeBars(DeepBar[] a, DeepBar[] b)
    {
        var map = new SortedDictionary<long, DeepBar>();
        foreach (var x in a) map[x.OpenMs] = x;
        foreach (var x in b) map[x.OpenMs] = x;
        return map.Values.ToArray();
    }

    private static async Task<DeepBar[]> LoadGzipDeepBarsAsync(string path, CancellationToken ct)
    {
        var list = new List<DeepBar>();
        if (!File.Exists(path)) return [];
        await using var fs = File.OpenRead(path);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var sr = new StreamReader(gz);
        string? line;
        while ((line = await sr.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var p = line.Split(',');
            if (p.Length != 6) continue;
            list.Add(new(
                long.Parse(p[0], CultureInfo.InvariantCulture),
                decimal.Parse(p[1], CultureInfo.InvariantCulture),
                decimal.Parse(p[2], CultureInfo.InvariantCulture),
                decimal.Parse(p[3], CultureInfo.InvariantCulture),
                decimal.Parse(p[4], CultureInfo.InvariantCulture),
                decimal.Parse(p[5], CultureInfo.InvariantCulture)));
        }
        return list.ToArray();
    }

    private static async Task SaveGzipDeepBarsAsync(string path, DeepBar[] bars, CancellationToken ct)
    {
        await using var fs = File.Create(path);
        await using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        await using var sw = new StreamWriter(gz, new UTF8Encoding(false));
        foreach (var b in bars)
            await sw.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                $"{b.OpenMs},{b.Open},{b.High},{b.Low},{b.Close},{b.Volume}")).ConfigureAwait(false);
    }

    private static async Task<DeepFunding[]> LoadOldFundingJsonAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return [];
        var old = JsonSerializer.Deserialize<AuditFundingEvent[]>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false)) ?? [];
        return old.Select(static x => new DeepFunding(x.FundingTimeMs, x.Rate)).ToArray();
    }

    private static string ToOkxInstId(string symbol) => $"{symbol[..^4]}-USDT-SWAP";

    private static void WriteSweepCsv(string path, List<NaturalSlSweepRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("dataset,split,min_sl_atr,closed,trades_per_month,wr_pct,gross_r,cost_drag_r,funding_r,eq_net_r,eq_net_fund_r,eq_pf,eq_exp_r,eq_dd_r,max_loss_streak,eq_comp_pct,avg_dur_h,max_conc,cn_net_r,cn_pf,cap4r_net_r,boot_p05,boot_p50,boot_p95,boot_prob_pos");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Dataset},{r.Split},{r.MinSlAtr:0.00},{r.Closed},{r.TradesPerMonth:0.0},{r.WinRatePct:0.00},{r.GrossR:0.000},{r.CostDragR:0.000},{r.FundingR:0.000},{r.EqNetR:0.000},{r.EqNetRWithFunding:0.000},{r.EqProfitFactor:0.000},{r.EqExpectancyR:0.0000},{r.EqMaxDdR:0.00},{r.MaxLossStreak},{r.EqCompoundedPct:0.00},{r.AvgDurationHours:0.00},{r.MaxConcurrent},{r.CnNetR:0.000},{r.CnProfitFactor:0.000},{r.Capped4rNetR:0.000},{r.BootP05R:0.00},{r.BootP50R:0.00},{r.BootP95R:0.00},{r.BootProbPosPct:0.0}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteFactorsCsv(string path, List<FactorBucketRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("factor,split,bucket,closed,wr_pct,eq_net_r,eq_exp_r,eq_pf");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Factor},{r.Split},{r.Bucket},{r.Closed},{r.WinRatePct:0.00},{r.EqNetR:0.000},{r.EqExpectancyR:0.0000},{r.EqProfitFactor:0.000}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteContextCsv(string path, List<ContextBreakdownRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("dimension,side,bucket,closed,wr_pct,eq_net_r,eq_exp_r,eq_pf,cn_net_r");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Dimension},{r.Side},{r.Bucket},{r.Closed},{r.WinRatePct:0.00},{r.EqNetR:0.000},{r.EqExpectancyR:0.0000},{r.EqProfitFactor:0.000},{r.CnNetR:0.000}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteSubHourCsv(string path, List<SubHourEntryRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("dataset,mode,filled,skipped,skipped_winners,avg_lag_min,avg_shift_pct,avg_sl_delta_pct,avg_rr_delta,wr_pct,eq_net_r,eq_exp_r,eq_pf,cn_net_r");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Dataset},{r.Mode},{r.Filled},{r.Skipped},{r.SkippedBaselineWinners},{r.AvgLagMin:0.0},{r.AvgEntryShiftPct:0.000},{r.AvgSlChangePct:0.0},{r.AvgRrChange:0.00},{r.WinRatePct:0.00},{r.EqNetR:0.000},{r.EqExpectancyR:0.0000},{r.EqProfitFactor:0.000},{r.CnNetR:0.000}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteRepeatCsv(string path, List<RepeatControlRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("policy,closed,wr_pct,eq_net_r,eq_pf,eq_exp_r,eq_dd_r,max_loss_streak,cn_net_r");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Policy},{r.Closed},{r.WinRatePct:0.00},{r.EqNetR:0.000},{r.EqProfitFactor:0.000},{r.EqExpectancyR:0.0000},{r.EqMaxDdR:0.00},{r.MaxLossStreak},{r.CnNetR:0.000}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteExperimentsCsv(string path, List<ExperimentComparisonRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("exp,dataset,split,closed,trades_per_month,wr_pct,gross_r,cost_drag_r,funding_r,eq_net_r,eq_net_fund_r,eq_pf,eq_exp_r,eq_dd_r,max_loss_streak,eq_comp_pct,avg_dur_h,max_conc,max_exp_r,cn_net_r,cn_pf,cn_dd_r,cap4r_net_r,cap4r_pf,cap4r_dd_r,exp_matched_r,boot_p05,boot_p50,boot_p95,boot_prob_pos");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.ExperimentId},{r.Dataset},{r.Split},{r.Closed},{r.TradesPerMonth:0.0},{r.WinRatePct:0.00},{r.GrossR:0.000},{r.CostDragR:0.000},{r.FundingR:0.000},{r.EqNetR:0.000},{r.EqNetRWithFunding:0.000},{r.EqProfitFactor:0.000},{r.EqExpectancyR:0.0000},{r.EqMaxDdR:0.00},{r.MaxLossStreak},{r.EqCompoundedPct:0.00},{r.AvgDurationHours:0.00},{r.MaxConcurrent},{r.MaxExposureR:0.00},{r.CnNetR:0.000},{r.CnProfitFactor:0.000},{r.CnMaxDdR:0.00},{r.Capped4rNetR:0.000},{r.Capped4rProfitFactor:0.000},{r.Capped4rMaxDdR:0.00},{r.ExposureMatchedNetR:0.000},{r.BootP05R:0.00},{r.BootP50R:0.00},{r.BootP95R:0.00},{r.BootProbPosPct:0.0}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteCostRealismCsv(string path, List<CostScenarioRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("dataset,min_sl_atr,scenario,closed,wr_pct,gross_r,entry_fee_r,exit_fee_r,spread_slip_r,rounding_r,funding_r,net_no_fund_r,net_with_fund_r,pf");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Dataset},{r.MinSlAtr:0.00},{r.Scenario},{r.Closed},{r.WinRatePct:0.00},{r.GrossR:0.000},{r.EntryFeeR:0.000},{r.ExitFeeR:0.000},{r.SpreadSlipR:0.000},{r.RoundingR:0.000},{r.FundingR:0.000},{r.NetRNoFunding:0.000},{r.NetRWithFunding:0.000},{r.ProfitFactor:0.000}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteDirHorizonsCsv(string path, List<Direction36mHorizonRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("dataset,sample,horizon_h,sig_n,sig_fav_pct,sig_mean_pct,sig_med_pct,sig_mean_atr,sig_mfe_pct,sig_mae_pct,sig_init_adv_pct,med_h_to_fav,ctrl_n,ctrl_fav_pct,ctrl_mean_pct,edge_fav_pct,weekly_t_stat,ci95_lo,ci95_hi");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Dataset},{r.Sample},{r.HorizonHours},{r.SigCount},{r.SigFavPct:0.00},{r.SigMeanPct:0.0000},{r.SigMedPct:0.0000},{r.SigMeanAtr:0.0000},{r.SigMfePct:0.000},{r.SigMaePct:0.000},{r.SigInitAdvPct:0.000},{r.MedHoursToFirstFav:0.0},{r.CtrlCount},{r.CtrlFavPct:0.00},{r.CtrlMeanPct:0.0000},{r.EdgeFavPct:0.00},{r.WeeklyTStat:0.00},{r.EdgeMeanCi95Lo:0.0000},{r.EdgeMeanCi95Hi:0.0000}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteDirBarriersCsv(string path, List<Direction36mBarrierRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("dataset,sample,barrier,sig_win,sig_loss,sig_amb,sig_none,resolved_subbar,sig_win_pct,ctrl_win,ctrl_loss,ctrl_amb,ctrl_win_pct,edge_pct,boot_p025,boot_p50,boot_p975,boot_prob_pos");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Dataset},{r.Sample},{r.Barrier},{r.SigWin},{r.SigLoss},{r.SigAmb},{r.SigNone},{r.ResolvedBySubBar},{r.SigWinPct:0.00},{r.CtrlWin},{r.CtrlLoss},{r.CtrlAmb},{r.CtrlWinPct:0.00},{r.EdgePct:0.00},{r.BootP025Pct:0.00},{r.BootP50Pct:0.00},{r.BootP975Pct:0.00},{r.BootProbPosPct:0.0}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteFundingCoverageCsv(string path, List<ExchangeFundingCoverageRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("dataset,symbol,expected_8h,actual_events,missing_events,coverage_pct,first_utc,last_utc");
        foreach (var r in rows)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Dataset},{r.Symbol},{r.Expected8hEvents},{r.ActualEvents},{r.MissingEvents},{r.CoveragePct:0.00},{r.FirstUtc:O},{r.LastUtc:O}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteInteractiveHtml(string path, DeepResearchReport report, SelfAuditBundle selfAudit, DeepBar[] aave5m)
    {
        string payload = JsonSerializer.Serialize(new
        {
            report.EquityCurves,
            report.NaturalSlSweep,
            report.PriorityExperiments,
            report.AaveControlUpdated,
            selfAudit.Direction36mHorizons,
            selfAudit.Direction36mBarriers,
            selfAudit.CostScenarios,
            aave5m
        }, ReportJson);

        string html = """
<!doctype html>
<html lang="ru">
<head>
<meta charset="utf-8"/>
<title>Failed-Breakout 36m Deep Research Audit</title>
<style>
  body{font-family:system-ui,-apple-system,sans-serif;background:#0f172a;color:#e2e8f0;margin:0;padding:18px}
  h1,h2{margin:8px 0 12px;font-weight:600}
  .grid{display:grid;grid-template-columns:1fr 1fr;gap:16px;margin-bottom:18px}
  .card{background:#1e293b;border:1px solid #334155;border-radius:10px;padding:14px}
  canvas{width:100%;height:320px;background:#0b1220;border-radius:6px;display:block}
  table{width:100%;border-collapse:collapse;font-size:12px}
  th,td{padding:5px 7px;border-bottom:1px solid #334155;text-align:right}
  th:first-child,td:first-child,th:nth-child(2),td:nth-child(2),th:nth-child(3),td:nth-child(3){text-align:left}
  select,button{background:#0b1220;color:#e2e8f0;border:1px solid #475569;border-radius:6px;padding:5px 9px;margin-right:8px}
  .pos{color:#34d399}.neg{color:#f87171}
</style>
</head>
<body>
<h1>Donchian failed-breakout-reversal-candidate — 36m Deep Research Audit</h1>
<div style="margin-bottom:12px">
  Эксперимент: <select id="expSel"></select>
  Датасет таблицы: <select id="dsSel"><option>OKX-36m</option><option>Binance-36m</option><option>OKX-Recent58d</option></select>
  Срез: <select id="spSel"><option>Full</option><option>Discovery</option><option>Validation</option><option>OOS</option><option>Recent</option></select>
</div>
<div class="grid">
  <div class="card"><h2>Equity Curve (OKX 36m: EQ R vs Cluster 1/N R)</h2><canvas id="eqCv" width="900" height="320"></canvas></div>
  <div class="card"><h2>Drawdown Curve (OKX 36m, R)</h2><canvas id="ddCv" width="900" height="320"></canvas></div>
</div>
<div class="grid">
  <div class="card"><h2>Natural SL Threshold Sweep (PF & Net R)</h2><canvas id="slCv" width="900" height="320"></canvas></div>
  <div class="card"><h2>AAVEUSDT 2026-12-29 (5m, 00:00Z..22:00Z)</h2><canvas id="aaveCv" width="900" height="320"></canvas></div>
</div>
<div class="grid">
  <div class="card"><h2>Direction Edge 1h..72h vs 5× Random (OKX vs Binance, Baseline)</h2><canvas id="dirCv" width="900" height="320"></canvas></div>
  <div class="card"><h2>Symmetric Barriers Edge % vs 5× Random (OKX & Binance)</h2><canvas id="barCv" width="900" height="320"></canvas></div>
</div>
<div class="card"><h2>Сравнение экспериментов A–K</h2><div style="overflow:auto"><table id="expTbl"></table></div></div>
<script id="data" type="application/json">__PAYLOAD__</script>
<script>
const D = JSON.parse(document.getElementById('data').textContent);
const expSel = document.getElementById('expSel');
D.equityCurves.forEach(c => { const o = document.createElement('option'); o.value = c.experimentId; o.textContent = 'Exp ' + c.experimentId; expSel.appendChild(o); });
expSel.value = 'B';

function lineChart(id, seriesList, yZero=true){
  const cv = document.getElementById(id), ctx = cv.getContext('2d'), w=cv.width, h=cv.height;
  ctx.clearRect(0,0,w,h);
  let all = seriesList.flatMap(s => s.pts.map(p => p.y));
  if (!all.length) return;
  if (yZero) all.push(0);
  const mn = Math.min(...all), mx = Math.max(...all), span = (mx - mn) || 1;
  const pad=42, mapY = y => h-pad - (y-mn)/span*(h-2*pad);
  ctx.strokeStyle='#334155'; ctx.lineWidth=1;
  if (yZero){ const zy=mapY(0); ctx.beginPath(); ctx.moveTo(pad,zy); ctx.lineTo(w-12,zy); ctx.stroke(); }
  ctx.fillStyle='#94a3b8'; ctx.font='11px monospace';
  ctx.fillText(mx.toFixed(1), 4, pad+4); ctx.fillText(mn.toFixed(1), 4, h-pad);
  seriesList.forEach((s,si)=>{
    ctx.strokeStyle=s.color; ctx.lineWidth=2; ctx.beginPath();
    s.pts.forEach((p,i)=>{ const x=pad + i/Math.max(1,s.pts.length-1)*(w-pad-14), y=mapY(p.y); i?ctx.lineTo(x,y):ctx.moveTo(x,y); });
    ctx.stroke();
    ctx.fillStyle=s.color; ctx.fillText(s.label, pad+10+si*160, 18);
  });
}

function drawAll(){
  const curve = D.equityCurves.find(c => c.experimentId === expSel.value);
  if (curve){
    lineChart('eqCv', [
      {label:'EQ Net R', color:'#38bdf8', pts: curve.points.map(p=>({y:p.eqR}))},
      {label:'Cluster 1/N R', color:'#fbbf24', pts: curve.points.map(p=>({y:p.cnR}))}
    ]);
    lineChart('ddCv', [{label:'Drawdown R', color:'#f87171', pts: curve.points.map(p=>({y:p.drawdownR}))}]);
  }
  const okxFull = D.naturalSlSweep.filter(r=>r.dataset==='OKX-36m'&&r.split==='Full');
  const okxOos  = D.naturalSlSweep.filter(r=>r.dataset==='OKX-36m'&&r.split==='OOS');
  const binFull = D.naturalSlSweep.filter(r=>r.dataset==='Binance-36m'&&r.split==='Full');
  lineChart('slCv', [
    {label:'OKX 36m Full R', color:'#38bdf8', pts: okxFull.map(p=>({y:p.eqNetR}))},
    {label:'OKX OOS R', color:'#34d399', pts: okxOos.map(p=>({y:p.eqNetR}))},
    {label:'Binance 36m R', color:'#f59e0b', pts: binFull.map(p=>({y:p.eqNetR}))}
  ]);
  const okxDir = (D.direction36mHorizons||[]).filter(r=>r.dataset==='OKX-36m'&&r.sample==='Baseline');
  const binDir = (D.direction36mHorizons||[]).filter(r=>r.dataset==='Binance-36m'&&r.sample==='Baseline');
  lineChart('dirCv', [
    {label:'OKX EdgeFav%', color:'#38bdf8', pts: okxDir.map(p=>({y:p.edgeFavPct}))},
    {label:'BIN EdgeFav%', color:'#fbbf24', pts: binDir.map(p=>({y:p.edgeFavPct}))}
  ]);
  const okxBar = (D.direction36mBarriers||[]).filter(r=>r.dataset==='OKX-36m'&&r.sample==='Baseline');
  const binBar = (D.direction36mBarriers||[]).filter(r=>r.dataset==='Binance-36m'&&r.sample==='Baseline');
  lineChart('barCv', [
    {label:'OKX BarrierEdge%', color:'#34d399', pts: okxBar.map(p=>({y:p.edgePct}))},
    {label:'BIN BarrierEdge%', color:'#f87171', pts: binBar.map(p=>({y:p.edgePct}))}
  ]);
  drawAave();
  renderTable();
}

function drawAave(){
  const cv = document.getElementById('aaveCv'), ctx = cv.getContext('2d'), w=cv.width, h=cv.height;
  ctx.clearRect(0,0,w,h);
  const bars = D.aave5m || []; if (!bars.length) return;
  const mn = Math.min(...bars.map(b=>b.low), 90.5), mx = Math.max(...bars.map(b=>b.high), 99.6), span = mx-mn;
  const pad=42, mapY = y => h-pad - (y-mn)/span*(h-2*pad), mapX = i => pad + i/Math.max(1,bars.length-1)*(w-pad-14);
  bars.forEach((b,i)=>{
    const x=mapX(i), col = b.close>=b.open?'#22c55e':'#ef4444';
    ctx.strokeStyle=col; ctx.beginPath(); ctx.moveTo(x,mapY(b.high)); ctx.lineTo(x,mapY(b.low)); ctx.stroke();
  });
  const hLine=(y,col,lbl)=>{ ctx.strokeStyle=col; ctx.setLineDash([4,3]); ctx.beginPath(); ctx.moveTo(pad,mapY(y)); ctx.lineTo(w-12,mapY(y)); ctx.stroke(); ctx.setLineDash([]); ctx.fillStyle=col; ctx.font='10px monospace'; ctx.fillText(lbl, pad+4, mapY(y)-3); };
  hLine(99.34,'#e871f8','Peak 99.34'); hLine(97.83,'#f87171','SL2 97.83'); hLine(97.57,'#fb923c','SL1 97.57');
  hLine(94.17,'#34d399','TP2 94.17'); hLine(93.90,'#10b981','TP1 93.90'); hLine(90.93,'#38bdf8','Low 90.93');
}

function renderTable(){
  const ds=document.getElementById('dsSel').value, sp=document.getElementById('spSel').value;
  const rows = D.priorityExperiments.filter(r=>r.dataset===ds && r.split===sp);
  let html='<tr><th>Exp</th><th>DS</th><th>Split</th><th>N</th><th>/mo</th><th>WR%</th><th>EQ R</th><th>PF</th><th>DD R</th><th>CN R</th><th>CN PF</th><th>Cap4R</th><th>Boot p05..p95</th></tr>';
  rows.forEach(r=>{
    const cls=r.eqNetR>=0?'pos':'neg';
    html += `<tr><td>${r.experimentId}</td><td>${r.dataset}</td><td>${r.split}</td><td>${r.closed}</td><td>${r.tradesPerMonth.toFixed(1)}</td><td>${r.winRatePct.toFixed(1)}%</td><td class="${cls}">${r.eqNetR.toFixed(2)}</td><td>${r.eqProfitFactor.toFixed(3)}</td><td>${r.eqMaxDdR.toFixed(1)}</td><td class="${r.cnNetR>=0?'pos':'neg'}">${r.cnNetR.toFixed(2)}</td><td>${r.cnProfitFactor.toFixed(3)}</td><td>${r.capped4rNetR.toFixed(2)}</td><td>${r.bootP05R.toFixed(1)}..${r.bootP95R.toFixed(1)}</td></tr>`;
  });
  document.getElementById('expTbl').innerHTML=html;
}

expSel.onchange = drawAll;
document.getElementById('dsSel').onchange = renderTable;
document.getElementById('spSel').onchange = renderTable;
drawAll();
</script>
</body>
</html>
""".Replace("__PAYLOAD__", payload, StringComparison.Ordinal);

        File.WriteAllText(path, html, new UTF8Encoding(false));
    }
}
