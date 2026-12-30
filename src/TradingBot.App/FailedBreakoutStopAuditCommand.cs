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
/// Read-only stop-loss and entry audit CLI for Donchian failed-breakout-reversal-candidate (1H, OKX).
/// Downloads real public OKX historical 1m candles (official monthly CDN ZIP + REST pagination),
/// funding-rate history, and 1s/trade-tick data for AAVEUSDT control cases, caching locally.
/// Never modifies LIVE strategies, live SQLite journals, running workers, or execution mode.
/// </summary>
internal static class FailedBreakoutStopAuditCommand
{
    internal const string SubcommandName = "failed-breakout-stop-audit";
    private const long Nov2026StartMs = 1793491200000L; // 2026-11-01T00:00:00Z
    private const long Dec2026StartMs = 1796083200000L; // 2026-12-01T00:00:00Z
    private const long NovArchiveEndMs = 1796054340000L; // 2026-11-30T15:59:00Z (UTC+8 monthly boundary)

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly SemaphoreSlim RateGate = new(1, 1);
    private static DateTimeOffset NextAllowedRequest = DateTimeOffset.MinValue;

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? journalPath = null;
        string? nativeBarsPath = null;
        string? cacheDir = null;
        string? outputDir = null;

        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--journal" when i + 1 < args.Length:
                    journalPath = args[++i];
                    break;
                case "--native-bars" when i + 1 < args.Length:
                    nativeBarsPath = args[++i];
                    break;
                case "--cache" when i + 1 < args.Length:
                    cacheDir = args[++i];
                    break;
                case "--output" when i + 1 < args.Length:
                    outputDir = args[++i];
                    break;
                default:
                    error.WriteLine($"Unknown option: {args[i]}");
                    error.WriteLine($"Usage: signal-only {SubcommandName} --journal <four-hour-journal.sqlite> --native-bars <native-bars.sqlite> --cache <dir> --output <dir>");
                    return 2;
            }
        }

        if (string.IsNullOrWhiteSpace(journalPath) || string.IsNullOrWhiteSpace(nativeBarsPath)
            || string.IsNullOrWhiteSpace(cacheDir) || string.IsNullOrWhiteSpace(outputDir))
        {
            error.WriteLine($"Usage: signal-only {SubcommandName} --journal <four-hour-journal.sqlite> --native-bars <native-bars.sqlite> --cache <dir> --output <dir>");
            return 2;
        }

        try
        {
            string fullJournal = Path.GetFullPath(journalPath);
            string fullNative = Path.GetFullPath(nativeBarsPath);
            string fullCache = Path.GetFullPath(cacheDir);
            string fullOutput = Path.GetFullPath(outputDir);
            Directory.CreateDirectory(fullCache);
            Directory.CreateDirectory(fullOutput);

            output.WriteLine("1. Reading live journals strictly read-only...");
            var journalRecords = LoadJournalFailedBreakoutsReadOnly(fullJournal);
            var hourlyBySymbol = AcceptedBreakoutV2StudyCommand.LoadFromNativeBarsReadOnly(fullNative, cancellationToken);
            output.WriteLine($"   Journal records ({FailedBreakoutStopAudit.TargetVariant}): {journalRecords.Count} | Symbols: {hourlyBySymbol.Count}");

            string[] symbols = hourlyBySymbol.Keys.Order(StringComparer.Ordinal).ToArray();
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("TradingBot-StopAudit/1.0");

            output.WriteLine("2. Fetching/loading real OKX historical 1m candles + funding rates for all 20 instruments...");
            var minutesBySymbol = new Dictionary<string, AuditMinuteBar[]>(StringComparer.Ordinal);
            var fundingBySymbol = new Dictionary<string, AuditFundingEvent[]>(StringComparer.Ordinal);

            int done = 0;
            foreach (string symbol in symbols)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string okxInst = ToOkxInstId(symbol);
                string okxFam = ToOkxFamily(symbol);
                var mins = await LoadOrFetchMinuteBarsAsync(http, fullCache, symbol, okxInst, okxFam, nowMs, output, cancellationToken).ConfigureAwait(false);
                var fund = await LoadOrFetchFundingAsync(http, fullCache, symbol, okxInst, cancellationToken).ConfigureAwait(false);
                minutesBySymbol[symbol] = mins;
                fundingBySymbol[symbol] = fund;
                done++;
                output.WriteLine($"   [{done,2}/{symbols.Length}] {symbol,-10} | 1m bars={mins.Length,6} | funding={fund.Length,3}");
            }

            output.WriteLine("3. Fetching OKX 1s candles and trade ticks for AAVEUSDT control cases (2026-12-29 00:55Z..04:10Z)...");
            var (secondByMin, tradesByMin) = await LoadOrFetchAaveControlSubMinuteAsync(http, fullCache, cancellationToken).ConfigureAwait(false);
            output.WriteLine($"   1s minute buckets: {secondByMin.Count} | trade-tick minute buckets: {tradesByMin.Count}");

            output.WriteLine("4. Running deterministic C# stop/entry/direction audit...");
            var auditInput = new FailedBreakoutStopAuditInput(
                hourlyBySymbol, minutesBySymbol, fundingBySymbol, journalRecords, secondByMin, tradesByMin);
            var report = FailedBreakoutStopAudit.RunAudit(auditInput, cancellationToken);

            output.WriteLine("5. Writing CSV, JSON, and interactive HTML visual audit...");
            WriteArtifacts(fullOutput, report);

            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"DONE! Signals reconstructed={report.ReconstructedSignalsCount} (journal matched={report.MatchedJournalCount}/{report.JournalSignalsCount}), stopped={report.StoppedCount}, 1s-tiebreaks={report.ResolvedBy1sCount}, unresolved={report.UnresolvedSameMinuteCount}"));
            output.WriteLine($"Post-stop 72h (complete={report.PostStopSummary.Complete72hFromStop}): returnedToEntry={report.PostStopSummary.ReturnedToEntryCount} ({report.PostStopSummary.ReturnedToEntryPct:0.0}%), reachedOriginalTP={report.PostStopSummary.ReachedOriginalTpCount} ({report.PostStopSummary.ReachedOriginalTpPct:0.0}%), medianBeyondStopR={report.PostStopSummary.MedianBeyondStopR:0.00}R");
            output.WriteLine($"Artifacts written to: {fullOutput}");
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

    private static List<JournalFailedBreakoutRecord> LoadJournalFailedBreakoutsReadOnly(string sqlitePath)
    {
        using var store = SqliteFourHourJournalStore.OpenReadOnly(sqlitePath, timeoutSeconds: 5);
        var snap = store.ReadSnapshot() ?? throw new InvalidDataException("Empty four-hour-journal.sqlite snapshot.");
        if (snap.Variants is null)
            throw new InvalidDataException("Missing unified_variant_trades in four-hour-journal.sqlite.");

        return snap.Variants.Trades
            .Where(static t => t.Variant == FailedBreakoutStopAudit.TargetVariant)
            .Select(static t => new JournalFailedBreakoutRecord(
                t.SignalId, t.Symbol, t.DecisionUtc, t.Side, t.State, t.Reason,
                t.EntryPrice, t.InitialStop, t.Target, t.NetR))
            .OrderBy(static r => r.DecisionUtc)
            .ThenBy(static r => r.Symbol, StringComparer.Ordinal)
            .ToList();
    }

    private static async Task<AuditMinuteBar[]> LoadOrFetchMinuteBarsAsync(
        HttpClient http, string cacheDir, string symbol, string okxInst, string okxFam,
        long nowMs, TextWriter output, CancellationToken ct)
    {
        string cacheFile = Path.Combine(cacheDir, $"{symbol}-1m.csv.gz");
        var byOpen = new SortedDictionary<long, AuditMinuteBar>();

        if (File.Exists(cacheFile))
        {
            await using var fs = File.OpenRead(cacheFile);
            await using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var sr = new StreamReader(gz);
            string? line;
            while ((line = await sr.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string[] p = line.Split(',');
                if (p.Length != 6) continue;
                long ts = long.Parse(p[0], CultureInfo.InvariantCulture);
                byOpen[ts] = new(ts,
                    decimal.Parse(p[1], CultureInfo.InvariantCulture),
                    decimal.Parse(p[2], CultureInfo.InvariantCulture),
                    decimal.Parse(p[3], CultureInfo.InvariantCulture),
                    decimal.Parse(p[4], CultureInfo.InvariantCulture),
                    decimal.Parse(p[5], CultureInfo.InvariantCulture));
            }
            if (byOpen.Count > 75_000)
                return byOpen.Values.ToArray();
        }

        // Step A: Download official OKX monthly 1m candlestick ZIP for 2026-11.
        if (byOpen.Count == 0 || byOpen.Keys.First() > Nov2026StartMs + 3_600_000L)
        {
            string metaUrl = $"https://www.okx.com/api/v5/public/market-data-history?module=2&instType=SWAP&instFamilyList={okxFam}&dateAggrType=monthly&begin={Nov2026StartMs}&end={Dec2026StartMs}";
            string metaJson = await GetStringWithRetryAsync(http, metaUrl, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(metaJson);
            string? zipUrl = null;
            if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.GetArrayLength() > 0
                && dataArr[0].TryGetProperty("details", out var detailsArr) && detailsArr.GetArrayLength() > 0
                && detailsArr[0].TryGetProperty("groupDetails", out var groupArr) && groupArr.GetArrayLength() > 0)
            {
                zipUrl = groupArr[0].GetProperty("url").GetString();
            }
            if (!string.IsNullOrWhiteSpace(zipUrl))
            {
                byte[] zipBytes = await GetBytesWithRetryAsync(http, zipUrl, ct).ConfigureAwait(false);
                foreach (var bar in ParseOkxMonthlyCandlesticksZip(zipBytes))
                    byOpen[bar.OpenMs] = bar;
            }
            else
            {
                output.WriteLine($"   WARN {symbol}: no 2026-11 monthly ZIP URL returned; falling back to REST pagination.");
            }
        }

        // Step B: Paginate REST market/history-candles backwards from nowMs to cover Nov 30 16:00Z .. nowMs.
        long stopBeforeMs = byOpen.Count > 0 && byOpen.Keys.First() <= Nov2026StartMs + 3_600_000L
            ? Math.Max(NovArchiveEndMs - 10 * FailedBreakoutStopAudit.MinuteMs, Nov2026StartMs)
            : Nov2026StartMs - FailedBreakoutStopAudit.HourMs;

        // First fetch latest active/recent minutes via market/candles.
        string latestUrl = $"https://www.okx.com/api/v5/market/candles?instId={okxInst}&bar=1m&limit=300";
        foreach (var bar in ParseOkxCandlesJson(await GetStringWithRetryAsync(http, latestUrl, ct).ConfigureAwait(false), confirmedOnly: true))
            byOpen[bar.OpenMs] = bar;

        long cursor = byOpen.Count > 0 ? byOpen.Keys.Last() + FailedBreakoutStopAudit.MinuteMs : nowMs;
        // Paginate history-candles backwards starting from current/latest cursor.
        cursor = nowMs;
        int safety = 0;
        while (cursor > stopBeforeMs && safety++ < 350)
        {
            string url = $"https://www.okx.com/api/v5/market/history-candles?instId={okxInst}&bar=1m&after={cursor}&limit=300";
            var batch = ParseOkxCandlesJson(await GetStringWithRetryAsync(http, url, ct).ConfigureAwait(false), confirmedOnly: true);
            if (batch.Count == 0)
                break;
            long minTs = long.MaxValue;
            foreach (var b in batch)
            {
                byOpen[b.OpenMs] = b;
                if (b.OpenMs < minTs) minTs = b.OpenMs;
            }
            if (minTs >= cursor) break;
            cursor = minTs;
        }

        var result = byOpen.Values.ToArray();
        await using (var fs = File.Create(cacheFile))
        await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        await using (var sw = new StreamWriter(gz, new UTF8Encoding(false)))
        {
            foreach (var b in result)
                await sw.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
                    $"{b.OpenMs},{b.Open},{b.High},{b.Low},{b.Close},{b.Volume}")).ConfigureAwait(false);
        }
        return result;
    }

    private static async Task<AuditFundingEvent[]> LoadOrFetchFundingAsync(
        HttpClient http, string cacheDir, string symbol, string okxInst, CancellationToken ct)
    {
        string cacheFile = Path.Combine(cacheDir, $"{symbol}-funding.json");
        if (File.Exists(cacheFile))
        {
            var cached = JsonSerializer.Deserialize<AuditFundingEvent[]>(await File.ReadAllTextAsync(cacheFile, ct).ConfigureAwait(false));
            if (cached is { Length: > 0 }) return cached;
        }

        var byTime = new SortedDictionary<long, AuditFundingEvent>();
        long? after = null;
        for (int page = 0; page < 10; page++)
        {
            string url = after.HasValue
                ? $"https://www.okx.com/api/v5/public/funding-rate-history?instId={okxInst}&limit=100&after={after.Value}"
                : $"https://www.okx.com/api/v5/public/funding-rate-history?instId={okxInst}&limit=100";
            string json = await GetStringWithRetryAsync(http, url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.GetArrayLength() == 0)
                break;
            long minTs = long.MaxValue;
            foreach (var el in arr.EnumerateArray())
            {
                long ts = long.Parse(el.GetProperty("fundingTime").GetString()!, CultureInfo.InvariantCulture);
                string rateStr = el.TryGetProperty("realizedRate", out var rr) && !string.IsNullOrEmpty(rr.GetString())
                    ? rr.GetString()!
                    : el.GetProperty("fundingRate").GetString()!;
                decimal rate = decimal.Parse(rateStr, NumberStyles.Float, CultureInfo.InvariantCulture);
                byTime[ts] = new(ts, rate);
                if (ts < minTs) minTs = ts;
            }
            if (minTs <= Nov2026StartMs || (after.HasValue && minTs >= after.Value))
                break;
            after = minTs;
        }

        var result = byTime.Values.ToArray();
        await File.WriteAllTextAsync(cacheFile, JsonSerializer.Serialize(result), new UTF8Encoding(false), ct).ConfigureAwait(false);
        return result;
    }

    private static async Task<(Dictionary<(string Symbol, long MinuteOpenMs), AuditSecondBar[]> Seconds,
        Dictionary<(string Symbol, long MinuteOpenMs), AuditTradeTick[]> Trades)>
        LoadOrFetchAaveControlSubMinuteAsync(HttpClient http, string cacheDir, CancellationToken ct)
    {
        string secCache = Path.Combine(cacheDir, "AAVEUSDT-1s-control.json");
        string trCache = Path.Combine(cacheDir, "AAVEUSDT-trades-control.json");
        long startMs = new DateTimeOffset(2026, 12, 29, 0, 55, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        long endMs = new DateTimeOffset(2026, 12, 29, 4, 15, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        List<AuditSecondBar> secList;
        if (File.Exists(secCache))
        {
            secList = JsonSerializer.Deserialize<List<AuditSecondBar>>(await File.ReadAllTextAsync(secCache, ct).ConfigureAwait(false)) ?? [];
        }
        else
        {
            var secMap = new SortedDictionary<long, AuditSecondBar>();
            long cursor = endMs;
            int safety = 0;
            while (cursor > startMs && safety++ < 60)
            {
                string url = $"https://www.okx.com/api/v5/market/history-candles?instId=AAVE-USDT-SWAP&bar=1s&after={cursor}&limit=300";
                var batch = ParseOkxCandlesJson(await GetStringWithRetryAsync(http, url, ct).ConfigureAwait(false), confirmedOnly: true);
                if (batch.Count == 0) break;
                long minTs = long.MaxValue;
                foreach (var b in batch)
                {
                    if (b.OpenMs >= startMs && b.OpenMs <= endMs)
                        secMap[b.OpenMs] = new(b.OpenMs, b.Open, b.High, b.Low, b.Close);
                    if (b.OpenMs < minTs) minTs = b.OpenMs;
                }
                if (minTs >= cursor) break;
                cursor = minTs;
            }
            secList = secMap.Values.ToList();
            await File.WriteAllTextAsync(secCache, JsonSerializer.Serialize(secList), new UTF8Encoding(false), ct).ConfigureAwait(false);
        }

        List<AuditTradeTick> trList;
        if (File.Exists(trCache))
        {
            trList = JsonSerializer.Deserialize<List<AuditTradeTick>>(await File.ReadAllTextAsync(trCache, ct).ConfigureAwait(false)) ?? [];
        }
        else
        {
            // Fetch targeted trade-tick windows around the exact AAVEUSDT 01:00..04:05 UTC control window (bounded pages).
            var trMap = new SortedDictionary<(long Ts, long Id), AuditTradeTick>();
            long[] probes =
            [
                new DateTimeOffset(2026, 12, 29, 2, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                new DateTimeOffset(2026, 12, 29, 3, 55, 0, TimeSpan.Zero).ToUnixTimeMilliseconds()
            ];
            foreach (long pMs in probes)
            {
                long cursor = pMs;
                for (int page = 0; page < 5; page++)
                {
                    string url = $"https://www.okx.com/api/v5/market/history-trades?instId=AAVE-USDT-SWAP&type=2&after={cursor}&limit=100";
                    string json = await GetStringWithRetryAsync(http, url, ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.GetArrayLength() == 0) break;
                    long minTs = long.MaxValue;
                    foreach (var el in arr.EnumerateArray())
                    {
                        long ts = long.Parse(el.GetProperty("ts").GetString()!, CultureInfo.InvariantCulture);
                        long tid = long.Parse(el.GetProperty("tradeId").GetString()!, CultureInfo.InvariantCulture);
                        decimal px = decimal.Parse(el.GetProperty("px").GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);
                        decimal sz = decimal.Parse(el.GetProperty("sz").GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture);
                        string side = el.GetProperty("side").GetString() ?? "";
                        trMap[(ts, tid)] = new(ts, tid, px, sz, side);
                        if (ts < minTs) minTs = ts;
                    }
                    if (minTs >= cursor) break;
                    cursor = minTs;
                }
            }
            trList = trMap.Values.ToList();
            await File.WriteAllTextAsync(trCache, JsonSerializer.Serialize(trList), new UTF8Encoding(false), ct).ConfigureAwait(false);
        }

        var secDict = secList
            .GroupBy(static s => (s.OpenMs / FailedBreakoutStopAudit.MinuteMs) * FailedBreakoutStopAudit.MinuteMs)
            .ToDictionary(static g => ("AAVEUSDT", g.Key), static g => g.OrderBy(static x => x.OpenMs).ToArray());

        var trDict = trList
            .GroupBy(static t => (t.TsMs / FailedBreakoutStopAudit.MinuteMs) * FailedBreakoutStopAudit.MinuteMs)
            .ToDictionary(static g => ("AAVEUSDT", g.Key), static g => g.OrderBy(static x => x.TsMs).ThenBy(static x => x.TradeId).ToArray());

        return (secDict, trDict);
    }

    internal static List<AuditMinuteBar> ParseOkxMonthlyCandlesticksZip(byte[] zipBytes)
    {
        var list = new List<AuditMinuteBar>(45_000);
        using var ms = new MemoryStream(zipBytes, writable: false);
        using var zf = new ZipArchive(ms, ZipArchiveMode.Read);
        if (zf.Entries.Count == 0)
            throw new InvalidDataException("Empty OKX candlestick ZIP.");
        using var sr = new StreamReader(zf.Entries[0].Open());
        string? line;
        bool header = true;
        while ((line = sr.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (header && line.StartsWith("instrument_name,", StringComparison.Ordinal)) { header = false; continue; }
            header = false;
            string[] p = line.Split(',');
            if (p.Length < 10) continue;
            if (p[9] != "1") continue;
            long openMs = long.Parse(p[8], CultureInfo.InvariantCulture);
            list.Add(new(openMs,
                decimal.Parse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture),
                decimal.Parse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture),
                decimal.Parse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture),
                decimal.Parse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture),
                decimal.Parse(p[5], NumberStyles.Float, CultureInfo.InvariantCulture)));
        }
        return list;
    }

    internal static List<AuditMinuteBar> ParseOkxCandlesJson(string json, bool confirmedOnly)
    {
        var list = new List<AuditMinuteBar>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var arr))
            return list;
        foreach (var el in arr.EnumerateArray())
        {
            if (el.GetArrayLength() < 9) continue;
            if (confirmedOnly && el[8].GetString() != "1") continue;
            long openMs = long.Parse(el[0].GetString()!, CultureInfo.InvariantCulture);
            list.Add(new(openMs,
                decimal.Parse(el[1].GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture),
                decimal.Parse(el[2].GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture),
                decimal.Parse(el[3].GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture),
                decimal.Parse(el[4].GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture),
                decimal.Parse(el[5].GetString()!, NumberStyles.Float, CultureInfo.InvariantCulture)));
        }
        return list;
    }

    private static async Task<string> GetStringWithRetryAsync(HttpClient http, string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            await PaceAsync(ct).ConfigureAwait(false);
            using var resp = await http.GetAsync(new Uri(url), ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400 * (1 << attempt)), ct).ConfigureAwait(false);
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        throw new HttpRequestException($"OKX API failed after retries: {url}");
    }

    private static async Task<byte[]> GetBytesWithRetryAsync(HttpClient http, string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            using var resp = await http.GetAsync(new Uri(url), ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500 * (1 << attempt)), ct).ConfigureAwait(false);
                continue;
            }
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        throw new HttpRequestException($"OKX CDN failed after retries: {url}");
    }

    private static async Task PaceAsync(CancellationToken ct)
    {
        await RateGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (now < NextAllowedRequest)
                await Task.Delay(NextAllowedRequest - now, ct).ConfigureAwait(false);
            NextAllowedRequest = DateTimeOffset.UtcNow.AddMilliseconds(90);
        }
        finally
        {
            RateGate.Release();
        }
    }

    private static string ToOkxInstId(string symbol) => symbol[..^4] + "-USDT-SWAP";
    private static string ToOkxFamily(string symbol) => symbol[..^4] + "-USDT";

    private static void WriteArtifacts(string outDir, FailedBreakoutStopAuditReport report)
    {
        var compactReport = new
        {
            report.AuditVersion,
            report.TargetVariant,
            report.DataStartUtc,
            report.DataEndUtc,
            report.SymbolCount,
            report.JournalSignalsCount,
            report.ReconstructedSignalsCount,
            report.MatchedJournalCount,
            report.StoppedCount,
            report.ResolvedBy1sCount,
            report.UnresolvedSameMinuteCount,
            report.DataIntegrity,
            report.PostStopSummary,
            report.PostStopFromEntry,
            report.PostStopFromStop,
            report.StopVariants,
            report.EntryVariants,
            report.DirectionQuality,
            report.MarketRegimes,
            report.Stability
        };
        File.WriteAllText(Path.Combine(outDir, "report.json"), JsonSerializer.Serialize(compactReport, ReportJson), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "control-aave.json"), JsonSerializer.Serialize(report.ControlCases, ReportJson), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "trades-audit.csv"), BuildTradesCsv(report), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "post-stop-horizons.csv"), BuildPostStopCsv(report), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "stop-variants.csv"), BuildStopVariantsCsv(report), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "entry-variants.csv"), BuildEntryVariantsCsv(report), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "direction-quality.csv"), BuildDirectionCsv(report), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "market-regimes.csv"), BuildRegimesCsv(report), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(outDir, "visual-audit.html"), BuildVisualAuditHtml(report), new UTF8Encoding(false));
    }

    private static string BuildTradesCsv(FailedBreakoutStopAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("signal_id,symbol,side,decision_utc,entry_utc,entry_price,initial_sl,initial_tp,risk_pct,sl_atr,tp_dist_pct,planned_rr,model_state,model_reason,model_exit_utc,model_exit_price,model_gross_pct,model_net_pct,model_net_r,funding_pct,first_sl_touch_utc,first_tp_touch_utc,touch_order,mfe72_pct,mfe72_atr,mfe72_r,mae72_pct,mae72_atr,mae72_r,max_beyond_sl_pct,max_beyond_sl_atr,max_beyond_sl_r,post_sl_min,post_sl_max,t_entry_after_sl_min,t_profit_after_sl_min,t_tp_after_sl_min,reached_tp_72h,hindsight_min_sl_pct,hindsight_min_sl_r,complete_72h_entry,complete_72h_stop,repeat_12h,consec_attempts,btc_trend,btc_vol,own_4h,vol_ratio,bar_size_atr,wick_atr");
        foreach (var t in report.Trades)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{t.SignalId},{t.Symbol},{t.Side},{t.DecisionUtc:O},{t.EntryUtc:O},{t.EntryPrice},{t.InitialStop},{t.InitialTarget},{t.RiskPercent:0.0000},{t.StopDistanceAtr:0.0000},{t.TargetDistPct:0.0000},{t.PlannedRR:0.0000},{t.ModelState},{t.ModelReason},{t.ModelExitUtc?.ToString("O") ?? ""},{t.ModelExitPrice?.ToString(CultureInfo.InvariantCulture) ?? ""},{t.ModelGrossPct?.ToString("0.0000", CultureInfo.InvariantCulture) ?? ""},{t.ModelNetPct?.ToString("0.0000", CultureInfo.InvariantCulture) ?? ""},{t.ModelNetR?.ToString("0.0000", CultureInfo.InvariantCulture) ?? ""},{t.FundingPct:0.0000},{t.FirstSlTouchUtc?.ToString("O") ?? ""},{t.FirstTpTouchUtc?.ToString("O") ?? ""},{t.TouchOrder},{t.Mfe72Pct:0.0000},{t.Mfe72Atr:0.0000},{t.Mfe72R:0.0000},{t.Mae72Pct:0.0000},{t.Mae72Atr:0.0000},{t.Mae72R:0.0000},{t.MaxBeyondStopPct:0.0000},{t.MaxBeyondStopAtr:0.0000},{t.MaxBeyondStopR:0.0000},{t.PostStopMinPrice?.ToString(CultureInfo.InvariantCulture) ?? ""},{t.PostStopMaxPrice?.ToString(CultureInfo.InvariantCulture) ?? ""},{t.TimeToReturnEntryAfterStopMin?.ToString("0.0", CultureInfo.InvariantCulture) ?? ""},{t.TimeToProfitAfterStopMin?.ToString("0.0", CultureInfo.InvariantCulture) ?? ""},{t.TimeToOriginalTpAfterStopMin?.ToString("0.0", CultureInfo.InvariantCulture) ?? ""},{t.ReachedOriginalTpWithin72h},{t.HindsightMinSurvivingStopPct?.ToString("0.0000", CultureInfo.InvariantCulture) ?? ""},{t.HindsightMinSurvivingStopR?.ToString("0.0000", CultureInfo.InvariantCulture) ?? ""},{t.IsComplete72hFromEntry},{t.IsComplete72hFromStop},{t.IsRepeat12h},{t.ConsecutiveBreakAttempts},{t.BtcTrendLabel},{t.BtcVolLabel},{t.Own4hAlignment},{t.VolumeRatio:0.0000},{t.BreakoutBarSizeAtr:0.0000},{t.WickSizeAtr:0.0000}"));
        }
        return sb.ToString();
    }

    private static string BuildPostStopCsv(FailedBreakoutStopAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("clock,horizon_min,eligible,ret_entry,ret_entry_pct,in_profit,in_profit_pct,p05r,p05r_pct,p10r,p10r_pct,p20r,p20r_pct,orig_tp,orig_tp_pct,cont_adv,cont_adv_pct,med_beyond_sl_r,med_t_entry_min");
        foreach (var r in report.PostStopFromEntry.Concat(report.PostStopFromStop))
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.ClockBasis},{r.HorizonMinutes},{r.EligibleCount},{r.ReturnedToEntry},{r.ReturnedToEntryPct:0.00},{r.ReachedNetProfit},{r.ReachedNetProfitPct:0.00},{r.ReachedPlus05R},{r.ReachedPlus05RPct:0.00},{r.ReachedPlus1R},{r.ReachedPlus1RPct:0.00},{r.ReachedPlus2R},{r.ReachedPlus2RPct:0.00},{r.ReachedOriginalTp},{r.ReachedOriginalTpPct:0.00},{r.ContinuedAdverse},{r.ContinuedAdversePct:0.00},{r.MedianBeyondStopRBeforeReversal:0.0000},{r.MedianTimeToEntryMin:0.0}"));
        }
        return sb.ToString();
    }

    private static string BuildStopVariantsCsv(FailedBreakoutStopAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("stop_variant,experiment,saved,worsened,re_stopped,same_closed,same_wr_pct,same_eq_r,same_eq_pf,same_eq_exp_r,same_eq_dd_r,same_eq_comp_pct,same_eq_fund_r,same_eq_cost_r,same_cn_r,same_cn_pf,same_cn_dd_r,same_cn_fund_r,same_avg_dur_h,same_avg_rr,seq_closed,seq_wr_pct,seq_eq_r,seq_eq_pf,seq_eq_dd_r,seq_eq_comp_pct,seq_eq_fund_r,seq_cn_r,seq_cn_pf,seq_cn_dd_r,seq_cn_fund_r");
        foreach (var v in report.StopVariants)
        {
            var s = v.SameSignals; var q = v.SequentialReplay;
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{v.StopVariant},{v.Experiment},{v.Deltas.SavedCount},{v.Deltas.WorsenedCount},{v.Deltas.ReStoppedCount},{s.ClosedTrades},{s.WinRatePct:0.00},{s.EqNetR:0.000},{s.EqProfitFactor:0.000},{s.EqExpectancyR:0.0000},{s.EqMaxDrawdownR:0.00},{s.EqCompoundedReturnPct:0.00},{s.EqNetRWithFunding:0.000},{s.EqCostDragR:0.00},{s.CnNetR:0.000},{s.CnProfitFactor:0.000},{s.CnMaxDrawdownR:0.00},{s.CnNetRWithFunding:0.000},{s.AvgDurationHours:0.00},{s.AvgPlannedRR:0.00},{q.ClosedTrades},{q.WinRatePct:0.00},{q.EqNetR:0.000},{q.EqProfitFactor:0.000},{q.EqMaxDrawdownR:0.00},{q.EqCompoundedReturnPct:0.00},{q.EqNetRWithFunding:0.000},{q.CnNetR:0.000},{q.CnProfitFactor:0.000},{q.CnMaxDrawdownR:0.00},{q.CnNetRWithFunding:0.000}"));
        }
        return sb.ToString();
    }

    private static string BuildEntryVariantsCsv(FailedBreakoutStopAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("label,entry_variant,stop_variant,same_closed,same_skipped,same_skipped_winners,same_avg_shift_pct,same_wr_pct,same_eq_r,same_eq_pf,same_eq_exp_r,same_eq_dd_r,same_eq_comp_pct,same_eq_fund_r,same_cn_r,same_cn_pf,same_avg_rr,seq_closed,seq_wr_pct,seq_eq_r,seq_eq_pf,seq_eq_dd_r,seq_eq_comp_pct,seq_eq_fund_r,seq_cn_r,seq_cn_pf,seq_cn_dd_r,seq_cn_fund_r");
        foreach (var v in report.EntryVariants)
        {
            var s = v.SameSignals; var q = v.SequentialReplay;
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{v.Label},{v.EntryVariant},{v.StopVariant},{s.ClosedTrades},{s.SkippedSignals},{s.SkippedBaselineWinners},{s.AvgEntryShiftPct:0.0000},{s.WinRatePct:0.00},{s.EqNetR:0.000},{s.EqProfitFactor:0.000},{s.EqExpectancyR:0.0000},{s.EqMaxDrawdownR:0.00},{s.EqCompoundedReturnPct:0.00},{s.EqNetRWithFunding:0.000},{s.CnNetR:0.000},{s.CnProfitFactor:0.000},{s.AvgPlannedRR:0.00},{q.ClosedTrades},{q.WinRatePct:0.00},{q.EqNetR:0.000},{q.EqProfitFactor:0.000},{q.EqMaxDrawdownR:0.00},{q.EqCompoundedReturnPct:0.00},{q.EqNetRWithFunding:0.000},{q.CnNetR:0.000},{q.CnProfitFactor:0.000},{q.CnMaxDrawdownR:0.00},{q.CnNetRWithFunding:0.000}"));
        }
        return sb.ToString();
    }

    private static string BuildDirectionCsv(FailedBreakoutStopAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("kind,label,sig_n,sig_fav_pct,sig_mean_pct,sig_med_pct,sig_mean_atr,sig_init_adv_pct,ctrl_n,ctrl_fav_pct,ctrl_mean_pct,edge_pct,boot_p05,boot_p50,boot_p95,boot_prob_pos");
        foreach (var h in report.DirectionQuality.Horizons)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"horizon,{h.HorizonHours}h,{h.SignalCount},{h.SignalFavorablePct:0.00},{h.SignalMeanReturnPct:0.0000},{h.SignalMedianReturnPct:0.0000},{h.SignalMeanReturnAtr:0.0000},{h.SignalMeanInitialAdversePct:0.0000},{h.ControlCount},{h.ControlFavorablePct:0.00},{h.ControlMeanReturnPct:0.0000},{h.SignalFavorablePct - h.ControlFavorablePct:0.00},,,,"));
        foreach (var b in report.DirectionQuality.SymmetricBarriers)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"barrier,{b.BarrierLabel},{b.SignalWins + b.SignalLosses},{b.SignalHitFirstPct:0.00},,,,,{b.ControlWins + b.ControlLosses},{b.ControlHitFirstPct:0.00},,{b.EdgeVsControlPct:0.00},{b.BootP05Pct:0.00},{b.BootP50Pct:0.00},{b.BootP95Pct:0.00},{b.BootProbPositivePct:0.0}"));
        return sb.ToString();
    }

    private static string BuildRegimesCsv(FailedBreakoutStopAuditReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("dimension,bucket,closed,wr_pct,sum_r,avg_r,pf,stopped,stopped_then_tp,stopped_then_tp_pct");
        foreach (var r in report.MarketRegimes)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{r.Dimension},{r.Bucket},{r.ClosedTrades},{r.WinRatePct:0.00},{r.SumR:0.000},{r.AvgR:0.0000},{r.ProfitFactor:0.000},{r.StoppedCount},{r.StoppedThenOriginalTpCount},{r.StoppedThenTpPct:0.00}"));
        return sb.ToString();
    }

    private static string BuildVisualAuditHtml(FailedBreakoutStopAuditReport report)
    {
        var jsonOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        string dataJson = JsonSerializer.Serialize(report.ChartPayloads, jsonOpts);
        string summaryJson = JsonSerializer.Serialize(new
        {
            report.TargetVariant,
            report.ReconstructedSignalsCount,
            report.StoppedCount,
            report.PostStopSummary
        }, jsonOpts);

        return """
<!DOCTYPE html>
<html lang="ru">
<head>
<meta charset="utf-8">
<title>TrendBot Stop Audit — failed-breakout-reversal-candidate (OKX 1H)</title>
<style>
  body { margin:0; font-family:Inter,Segoe UI,system-ui,sans-serif; background:#0b0f14; color:#e6edf3; }
  header { padding:14px 20px; border-bottom:1px solid #212936; display:flex; flex-wrap:wrap; gap:12px; align-items:center; justify-content:space-between; }
  h1 { margin:0; font-size:17px; }
  .sub { font-size:12px; color:#8b98a5; }
  .controls { padding:10px 20px; display:flex; flex-wrap:wrap; gap:10px; background:#101620; border-bottom:1px solid #212936; }
  select, input, button { background:#18202c; color:#e6edf3; border:1px solid #2f3b4d; border-radius:6px; padding:6px 10px; font-size:12px; }
  button:hover { background:#233042; cursor:pointer; }
  button.active { background:#1f6feb; border-color:#388bfd; }
  .layout { display:grid; grid-template-columns:360px 1fr; height:calc(100vh - 110px); }
  .list { overflow-y:auto; border-right:1px solid #212936; }
  .item { padding:9px 14px; border-bottom:1px solid #18202c; cursor:pointer; font-size:12px; }
  .item:hover { background:#141c28; }
  .item.selected { background:#1c2a3f; border-left:3px solid #388bfd; }
  .row { display:flex; justify-content:space-between; margin-bottom:2px; }
  .badge { padding:1px 6px; border-radius:4px; font-size:11px; font-weight:600; }
  .win { background:#123828; color:#4ade80; }
  .loss { background:#3c181d; color:#f87171; }
  .tp-after { background:#3f2d0c; color:#fbbf24; }
  .main { padding:14px 20px; display:flex; flex-direction:column; gap:10px; overflow:auto; }
  .metrics { display:flex; flex-wrap:wrap; gap:12px; font-size:12px; }
  .card { background:#121822; border:1px solid #212936; border-radius:8px; padding:8px 12px; }
  canvas { width:100%; height:520px; background:#0d131c; border:1px solid #212936; border-radius:8px; }
  .legend { font-size:11px; color:#9aa6b2; display:flex; flex-wrap:wrap; gap:14px; }
  .dot { display:inline-block; width:10px; height:3px; vertical-align:middle; margin-right:4px; }
</style>
</head>
<body>
<header>
  <div>
    <h1>Визуальный аудит стоп-лоссов: <code>failed-breakout-reversal-candidate</code> (OKX 1H)</h1>
    <div class="sub" id="summaryBar"></div>
  </div>
  <div>
    <button id="btn1h" class="active">1H контекст (−24ч … +76ч)</button>
    <button id="btn1m">1m зум (вход / стоп / +6ч)</button>
    <button id="btnAave">Контроль AAVE 29.12</button>
  </div>
</header>
<div class="controls">
  <select id="fSym"><option value="">Все монеты</option></select>
  <select id="fSide"><option value="">Long + Short</option><option value="Long">Long</option><option value="Short">Short</option></select>
  <select id="fOut"><option value="">Все исходы</option><option value="stop">Стоп</option><option value="tp">Тейк</option><option value="other">Прочее</option></select>
  <select id="fPost"><option value="">Любое поведение после SL</option><option value="tp">Достиг TP после SL</option><option value="entry">Вернулся к входу</option><option value="no">Не вернулся</option></select>
  <input id="fSearch" placeholder="Поиск даты/символа..." />
  <span class="sub" id="countLabel"></span>
</div>
<div class="layout">
  <div class="list" id="signalList"></div>
  <div class="main">
    <div class="metrics" id="detailCards"></div>
    <canvas id="chart" width="1200" height="520"></canvas>
    <div class="legend">
      <span><i class="dot" style="background:#388bfd"></i>Вход (Entry)</span>
      <span><i class="dot" style="background:#f87171"></i>Исходный SL</span>
      <span><i class="dot" style="background:#4ade80"></i>Исходный TP</span>
      <span><i class="dot" style="background:#fb923c"></i>SL×1.5</span>
      <span><i class="dot" style="background:#c084fc"></i>SL×2.0</span>
      <span><i class="dot" style="background:#22d3ee"></i>Ext+0.5 ATR</span>
      <span>● Жёлтый = касание SL / возврат к входу</span>
      <span>● Зелёный = достижение TP после SL</span>
    </div>
  </div>
</div>
<script>
const SUMMARY = __SUMMARY__;
const TRADES = __TRADES__;
let tfMode = '1h';
let filtered = TRADES;
let selected = TRADES[0];

const fmtT = ms => ms ? new Date(ms).toISOString().replace('T',' ').slice(0,16)+'Z' : '—';
const fmtN = (v,d=4) => (v===null||v===undefined)?'—':Number(v).toFixed(d);

document.getElementById('summaryBar').textContent =
  `Сигналов: ${SUMMARY.reconstructedSignalsCount} | Стопов: ${SUMMARY.stoppedCount} | Полные 72ч после SL: ${SUMMARY.postStopSummary.complete72hFromStop} | Вернулись к входу: ${SUMMARY.postStopSummary.returnedToEntryPct.toFixed(1)}% | Достигли TP после SL: ${SUMMARY.postStopSummary.reachedOriginalTpPct.toFixed(1)}%`;

const syms = [...new Set(TRADES.map(t=>t.symbol))].sort();
const fSym = document.getElementById('fSym');
syms.forEach(s=>{ const o=document.createElement('option'); o.value=s; o.textContent=s; fSym.appendChild(o); });

function applyFilters() {
  const sym = fSym.value, side = document.getElementById('fSide').value;
  const out = document.getElementById('fOut').value, post = document.getElementById('fPost').value;
  const q = document.getElementById('fSearch').value.trim().toLowerCase();
  filtered = TRADES.filter(t => {
    if (sym && t.symbol !== sym) return false;
    if (side && t.side !== side) return false;
    if (out === 'stop' && !t.reason.includes('stop')) return false;
    if (out === 'tp' && !t.reason.includes('target')) return false;
    if (out === 'other' && (t.reason.includes('stop')||t.reason.includes('target'))) return false;
    if (post === 'tp' && !t.reachedTpAfterStop) return false;
    if (post === 'entry' && !t.returnedAfterStop) return false;
    if (post === 'no' && (t.returnedAfterStop || !t.reason.includes('stop'))) return false;
    if (q && !(t.symbol.toLowerCase().includes(q) || fmtT(t.decisionMs).toLowerCase().includes(q))) return false;
    return true;
  });
  document.getElementById('countLabel').textContent = `Показано: ${filtered.length} / ${TRADES.length}`;
  renderList();
  if (filtered.length && !filtered.includes(selected)) { selected = filtered[0]; renderDetail(); }
}

function renderList() {
  const el = document.getElementById('signalList');
  el.innerHTML = '';
  for (const t of filtered.slice(0, 600)) {
    const div = document.createElement('div');
    div.className = 'item' + (t===selected ? ' selected':'');
    const rCls = (t.netR??0) > 0 ? 'win' : 'loss';
    const postBadge = t.reachedTpAfterStop ? '<span class="badge tp-after">TP после SL</span>' : (t.returnedAfterStop ? '<span class="badge">К входу</span>' : '');
    div.innerHTML = `<div class="row"><b>${t.symbol} ${t.side}</b><span class="badge ${rCls}">${t.netR!==null?((t.netR>=0?'+':'')+t.netR.toFixed(2)+'R'):t.state}</span></div>
      <div class="row"><span class="sub">${fmtT(t.decisionMs)}</span>${postBadge}</div>`;
    div.onclick = ()=>{ selected = t; renderList(); renderDetail(); };
    el.appendChild(div);
  }
}

function renderDetail() {
  if (!selected) return;
  const t = selected;
  document.getElementById('detailCards').innerHTML = `
    <div class="card"><b>${t.symbol} ${t.side}</b><br><span class="sub">Сигнал: ${fmtT(t.decisionMs)} | Вход: ${fmtT(t.entryMs)}</span></div>
    <div class="card">Entry: <b>${t.entryPrice}</b> | SL: <b style="color:#f87171">${t.initialStop}</b> | TP: <b style="color:#4ade80">${t.initialTarget}</b></div>
    <div class="card">Исход: <b>${t.reason}</b> | Exit: ${t.exitPrice??'—'} | <b>${t.netR!==null?t.netR.toFixed(2)+'R':'—'}</b></div>
    <div class="card">MFE 72ч: <b style="color:#4ade80">${t.mfe72Pct.toFixed(2)}%</b> | MAE 72ч: <b style="color:#f87171">${t.mae72Pct.toFixed(2)}%</b></div>
    <div class="card">После SL: возврат=${fmtT(t.returnToEntryMs)} | TP=${fmtT(t.postStopTpMs)}</div>`;
  drawChart(t);
}

function drawChart(t) {
  const canvas = document.getElementById('chart');
  const ctx = canvas.getContext('2d');
  const W = canvas.width, H = canvas.height;
  ctx.clearRect(0,0,W,H);
  const candles = tfMode==='1m' && t.minuteCandles.length ? t.minuteCandles : t.hourlyCandles;
  if (!candles || !candles.length) {
    ctx.fillStyle='#8b98a5'; ctx.font='14px sans-serif'; ctx.fillText('Нет свечей для отображения', 40, 60); return;
  }
  const padL=18, padR=78, padT=20, padB=30;
  let minP = Math.min(...candles.map(c=>c[3]), t.initialStop, t.initialTarget, t.stopX15, t.stopX20, t.stopBuf05Atr);
  let maxP = Math.max(...candles.map(c=>c[2]), t.initialStop, t.initialTarget, t.stopX15, t.stopX20, t.stopBuf05Atr);
  const rng = Math.max(1e-9, maxP - minP);
  minP -= rng*0.05; maxP += rng*0.05;
  const y = p => padT + (maxP - p)/(maxP - minP)*(H - padT - padB);
  const xStep = (W - padL - padR) / candles.length;
  const x = idx => padL + (idx + 0.5)*xStep;
  const findIdx = ms => { if(!ms) return -1; let best=-1; for(let i=0;i<candles.length;i++){ if(candles[i][0]<=ms) best=i; } return best; };

  // Grid
  ctx.strokeStyle='#1c2532'; ctx.lineWidth=1; ctx.fillStyle='#7b8794'; ctx.font='11px monospace';
  for(let g=0;g<=6;g++){
    const p = minP + (maxP-minP)*g/6, yy=y(p);
    ctx.beginPath(); ctx.moveTo(padL,yy); ctx.lineTo(W-padR,yy); ctx.stroke();
    ctx.fillText(p.toPrecision(6), W-padR+6, yy+4);
  }

  // Horizontal level lines
  const hline = (p, color, label, dash=[]) => {
    const yy=y(p); ctx.save(); ctx.strokeStyle=color; ctx.lineWidth=1.2; ctx.setLineDash(dash);
    ctx.beginPath(); ctx.moveTo(padL,yy); ctx.lineTo(W-padR,yy); ctx.stroke();
    ctx.fillStyle=color; ctx.font='10px sans-serif'; ctx.fillText(label+' '+p, padL+4, yy-3); ctx.restore();
  };
  hline(t.entryPrice,'#388bfd','Entry');
  hline(t.initialStop,'#f87171','SL');
  hline(t.initialTarget,'#4ade80','TP');
  hline(t.stopX15,'#fb923c','SL×1.5',[5,4]);
  hline(t.stopX20,'#c084fc','SL×2.0',[5,4]);
  hline(t.stopBuf05Atr,'#22d3ee','Ext+0.5ATR',[2,4]);

  // Candles
  const bw = Math.max(1.2, Math.min(8, xStep*0.65));
  for (let i=0;i<candles.length;i++){
    const [ts,o,h,l,c] = candles[i], xx=x(i), up=c>=o;
    ctx.strokeStyle = up ? '#2ea043' : '#f85149';
    ctx.fillStyle = up ? '#2ea043' : '#f85149';
    ctx.beginPath(); ctx.moveTo(xx,y(h)); ctx.lineTo(xx,y(l)); ctx.stroke();
    const y1=y(Math.max(o,c)), y2=y(Math.min(o,c));
    ctx.fillRect(xx-bw/2, y1, bw, Math.max(1, y2-y1));
  }

  // Vertical markers
  const vmark = (ms, color, label) => {
    const idx = findIdx(ms); if (idx<0) return;
    const xx=x(idx); ctx.save(); ctx.strokeStyle=color; ctx.setLineDash([3,3]);
    ctx.beginPath(); ctx.moveTo(xx,padT); ctx.lineTo(xx,H-padB); ctx.stroke();
    ctx.fillStyle=color; ctx.font='10px sans-serif'; ctx.fillText(label, xx+2, padT+12); ctx.restore();
  };
  vmark(t.entryMs,'#388bfd','Вход');
  vmark(t.firstSlTouchMs,'#f87171','SL');
  vmark(t.returnToEntryMs,'#fbbf24','Возвр.');
  vmark(t.postStopTpMs,'#4ade80','TP!');
}

['fSym','fSide','fOut','fPost'].forEach(id=>document.getElementById(id).onchange=applyFilters);
document.getElementById('fSearch').oninput=applyFilters;
document.getElementById('btn1h').onclick=()=>{ tfMode='1h'; document.getElementById('btn1h').classList.add('active'); document.getElementById('btn1m').classList.remove('active'); renderDetail(); };
document.getElementById('btn1m').onclick=()=>{ tfMode='1m'; document.getElementById('btn1m').classList.add('active'); document.getElementById('btn1h').classList.remove('active'); renderDetail(); };
document.getElementById('btnAave').onclick=()=>{ fSym.value='AAVEUSDT'; document.getElementById('fSearch').value='2026-12-29'; applyFilters(); };
applyFilters();
</script>
</body>
</html>
""".Replace("__SUMMARY__", summaryJson, StringComparison.Ordinal)
   .Replace("__TRADES__", dataJson, StringComparison.Ordinal);
    }
}
