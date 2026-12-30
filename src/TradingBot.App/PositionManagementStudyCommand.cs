using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>
/// Read-only CLI for Position Management Study v2 on EXISTING live bot signals ONLY.
/// Separates StrictLiveBase (&lt;= 2026-12-30T09:30Z), StrictLiveNew (&gt; 09:30Z),
/// ReclassifiedLive20Coin, HistoryOnLiveBars, Recovery, and BackfillHistory.
/// </summary>
internal static class PositionManagementStudyCommand
{
    internal const string SubcommandName = "position-management-study";
    private const long MinuteMs = 60_000L;
    private static readonly DateTimeOffset BaseCutoffUtc = new(2026, 12, 30, 9, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Unified20StartUtc = new(2026, 12, 27, 11, 15, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions ReportJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly SemaphoreSlim OkxGate = new(1, 1);
    private static DateTimeOffset NextOkx = DateTimeOffset.MinValue;

    internal static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken ct)
    {
        string root = Directory.GetCurrentDirectory();
        string signalJournalPath = Path.Combine(root, @"artifacts\trendbot-desktop-local\artifacts\trendbot-bober-experimental-local\signal-journal.sqlite");
        string fourHourJournalPath = Path.Combine(root, @"artifacts\trendbot-desktop-local\artifacts\trendbot-four-hour-local\four-hour-journal.sqlite");
        string recent1mCacheDir = Path.Combine(root, @"artifacts\studies\okx-market-cache");
        string deepCacheDir = Path.Combine(root, @"artifacts\studies\deep-research-cache");
        string outputDir = Path.Combine(root, @"artifacts\studies\position-management-study");

        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--signal-journal" when i + 1 < args.Length: signalJournalPath = args[++i]; break;
                case "--four-hour-journal" when i + 1 < args.Length: fourHourJournalPath = args[++i]; break;
                case "--recent-cache" when i + 1 < args.Length: recent1mCacheDir = args[++i]; break;
                case "--deep-cache" when i + 1 < args.Length: deepCacheDir = args[++i]; break;
                case "--output" when i + 1 < args.Length: outputDir = args[++i]; break;
                default:
                    error.WriteLine($"Unknown option: {args[i]}");
                    return 2;
            }
        }

        try
        {
            Directory.CreateDirectory(outputDir);
            string localMarketCache = Path.Combine(outputDir, "market-cache");
            Directory.CreateDirectory(localMarketCache);

            output.WriteLine("1. Loading ALL existing signals & outbox evidence (strictly read-only)...");
            var (signals, existingScenarios, originAudit) = LoadAllJournalsReadOnly(signalJournalPath, fourHourJournalPath, ct);
            output.WriteLine($"   Total signals loaded: {signals.Count} (base cutoff {BaseCutoffUtc:yyyy-MM-dd HH:mm}Z)");
            foreach (var grp in signals.GroupBy(s => s.Tier).OrderBy(g => g.Key))
                output.WriteLine($"     Tier {grp.Key,-24}: {grp.Count(),5}");

            string[] symbols = FourHourUniverse.AllSymbols.Order(StringComparer.Ordinal).ToArray();
            long nowClosedMs = ((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / MinuteMs) - 1) * MinuteMs;

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("TradingBot-PositionMgmtStudy/2.0");

            var specs = await FetchOkxSpecsAsync(http, Path.Combine(localMarketCache, "okx-swap-specs.json"), symbols, ct).ConfigureAwait(false);
            output.WriteLine($"2. Extending OKX 1m bars & funding for {symbols.Length} symbols up to {DateTimeOffset.FromUnixTimeMilliseconds(nowClosedMs):MM-dd HH:mm}Z...");
            var minsBySym = new Dictionary<string, PmBar[]>(StringComparer.Ordinal);
            var fundBySym = new Dictionary<string, PmFunding[]>(StringComparer.Ordinal);
            int idx = 0;
            foreach (string sym in symbols)
            {
                ct.ThrowIfCancellationRequested();
                string okxInst = ToOkxInstId(sym);
                var mins = await LoadAndExtend1mAsync(http, recent1mCacheDir, localMarketCache, sym, okxInst, nowClosedMs, ct).ConfigureAwait(false);
                var fund = await LoadAndExtendFundingAsync(http, deepCacheDir, recent1mCacheDir, sym, okxInst, ct).ConfigureAwait(false);
                minsBySym[sym] = mins;
                fundBySym[sym] = fund;
                idx++;
                output.WriteLine($"   [{idx,2}/{symbols.Length}] {sym,-10} 1m={mins.Length,6} (last={DateTimeOffset.FromUnixTimeMilliseconds(mins[^1].OpenMs):MM-dd HH:mm}Z) | fund={fund.Length,4}");
            }

            var secsBySymMin = await LoadTargeted1sAsync(deepCacheDir, localMarketCache, ct).ConfigureAwait(false);
            output.WriteLine($"3. Loaded 1s buckets: {string.Join(", ", secsBySymMin.Select(kv => $"{kv.Key}={kv.Value.Count}"))}");

            output.WriteLine("4. Running PositionManagementStudy v2 engine...");
            var asOfUtc = DateTimeOffset.FromUnixTimeMilliseconds(nowClosedMs);
            var input = new PmStudyInput(signals, existingScenarios, minsBySym, fundBySym, specs, secsBySymMin, BaseCutoffUtc, asOfUtc);
            var result = PositionManagementStudy.Run(input, ct);

            output.WriteLine("5. Writing v2 CSV, JSON, and standalone interactive HTML report...");
            WriteInventoryCsv(Path.Combine(outputDir, "sample-inventory.csv"), signals);
            await WriteJsonAsync(Path.Combine(outputDir, "sample-inventory.json"), BuildInventorySummary(signals, existingScenarios, originAudit), ct).ConfigureAwait(false);
            WriteCompletedHorizonsCsv(Path.Combine(outputDir, "completed-horizons-summary.csv"), result.CompletedHorizons);
            WriteJournalParityCsv(Path.Combine(outputDir, "journal-parity.csv"), result.JournalParity);
            WriteAggCsv(Path.Combine(outputDir, "models-individual.csv"), result.IndividualResults.Where(x => x.Strategy == "ALL").ToArray());
            WriteAggCsv(Path.Combine(outputDir, "models-portfolio.csv"), result.PortfolioResults);
            WriteAggCsv(Path.Combine(outputDir, "unified-manager-results.csv"), result.UnifiedManagerResults);
            WriteAggCsv(Path.Combine(outputDir, "cost-sensitivity.csv"), result.CostSensitivityResults);
            WriteAggCsv(Path.Combine(outputDir, "per-strategy-13-summary.csv"), result.PerStrategy13Results);
            WriteConcentrationCsv(Path.Combine(outputDir, "concentration-audit.csv"), result.ConcentrationResults);
            WriteSymbolAttrCsv(Path.Combine(outputDir, "symbol-attribution.csv"), result.SymbolAttributions);
            await WriteJsonAsync(Path.Combine(outputDir, "control-cases-v2.json"), new
            {
                result.ControlCases,
                result.NearChain,
                result.NearSimulations,
                result.SolAaveSync
            }, ct).ConfigureAwait(false);
            await WriteJsonAsync(Path.Combine(outputDir, "summary-report.json"), new
            {
                result.BaseCutoffUtc,
                result.AsOfUtc,
                TotalSignals = signals.Count,
                ByTier = signals.GroupBy(s => s.Tier.ToString()).ToDictionary(g => g.Key, g => g.Count()),
                Origin118Vs73Audit = originAudit,
                StrictLiveBasePortfolio = result.PortfolioResults.Where(x => x.TierLabel == "StrictLiveBase").ToArray(),
                StrictLiveNewPortfolio = result.PortfolioResults.Where(x => x.TierLabel == "StrictLiveNew").ToArray(),
                StrictLiveAllPortfolio = result.PortfolioResults.Where(x => x.TierLabel == "StrictLiveAll").ToArray(),
                StrictLiveAllIndividual = result.IndividualResults.Where(x => x.TierLabel == "StrictLiveAll" && x.Strategy == "ALL").ToArray(),
                Reclassified20CoinPortfolio = result.PortfolioResults.Where(x => x.TierLabel == "ReclassifiedLive20Coin").ToArray(),
                BackfillHistoryPortfolio = result.PortfolioResults.Where(x => x.TierLabel == "BackfillHistory").ToArray(),
                UnifiedManager = result.UnifiedManagerResults,
                Concentration = result.ConcentrationResults
            }, ct).ConfigureAwait(false);

            string htmlPath = Path.Combine(outputDir, "position-management-visual-audit.html");
            await WriteInteractiveHtmlAsync(htmlPath, result, signals, ct).ConfigureAwait(false);

            output.WriteLine($"DONE! v2 artifacts written to: {outputDir}");
            output.WriteLine($"HTML: {htmlPath} ({new FileInfo(htmlPath).Length:N0} bytes)");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException
            or InvalidDataException or JsonException or SqliteException or ArgumentException)
        {
            error.WriteLine($"{SubcommandName} failed ({ex.GetType().Name}): {ex.Message}");
            return 1;
        }
    }

    private static (List<PmSignal> Signals, List<PmExistingScenario> Scenarios, object OriginAudit) LoadAllJournalsReadOnly(
        string signalJournalPath, string fourHourJournalPath, CancellationToken ct)
    {
        var signals = new List<PmSignal>();
        var scenarios = new List<PmExistingScenario>();
        int outboxMatched = 0;

        var sjCs = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(signalJournalPath), Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();
        var sjMap = new Dictionary<string, (string Symbol, string Strategy, string Family, string Side, DateTimeOffset BarClose, DateTimeOffset Decision, decimal? RefPrice, string Venue, bool InOutbox)>(StringComparer.Ordinal);
        using (var conn = new SqliteConnection(sjCs))
        {
            conn.Open();
            var outboxIds = new HashSet<string>(StringComparer.Ordinal);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT DISTINCT signal_id FROM signal_journal_outbox WHERE signal_id IS NOT NULL";
                using var r = cmd.ExecuteReader();
                while (r.Read()) outboxIds.Add(r.GetString(0));
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT signal_id, signal_json FROM signal_journal_signals";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    string sid = r.GetString(0);
                    using var doc = JsonDocument.Parse(r.GetString(1));
                    var root = doc.RootElement;
                    var idn = root.GetProperty("identity");
                    string sym = idn.GetProperty("instrumentId").GetProperty("value").GetString()!;
                    string fam = idn.GetProperty("family").GetString()!;
                    string side = idn.GetProperty("direction").GetString()!.Equals("long", StringComparison.OrdinalIgnoreCase) ? "Long" : "Short";
                    string venue = idn.GetProperty("venue").GetString() ?? "UNKNOWN";
                    var bc = DateTimeOffset.Parse(root.GetProperty("barInterval").GetProperty("closeTime").GetProperty("value").GetString()!, CultureInfo.InvariantCulture);
                    var dec = DateTimeOffset.Parse(root.GetProperty("decisionAt").GetProperty("value").GetString()!, CultureInfo.InvariantCulture);
                    decimal? refP = TryGetDecimal(root, "referencePrice", "price", "value");
                    bool inOb = outboxIds.Contains(sid);
                    if (inOb) outboxMatched++;
                    string strat = fam switch
                    {
                        "donchianFlowBreakout" => "Original Donchian Flow",
                        "volatilityCompressionExpansion" => "Original Compression",
                        _ => fam
                    };
                    sjMap[sid] = (sym, strat, fam, side, bc, dec, refP, venue, inOb);
                }
            }

            var scBySig = new Dictionary<string, List<PmExistingScenario>>(StringComparer.Ordinal);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT scenario_snapshot_json FROM signal_journal_checkpoints";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    using var doc = JsonDocument.Parse(r.GetString(0));
                    if (!doc.RootElement.TryGetProperty("exitScenarios", out var arr)) continue;
                    foreach (var el in arr.EnumerateArray())
                    {
                        var d = el.TryGetProperty("data", out var inner) ? inner : el;
                        string sid = d.GetProperty("signalId").GetString()!;
                        string pk = d.GetProperty("policyKey").GetString()!;
                        string st = d.GetProperty("state").GetString()!;
                        string reason = (d.TryGetProperty("terminalReason", out var tr) && tr.ValueKind == JsonValueKind.String ? tr.GetString() : null)
                            ?? (d.TryGetProperty("outcomeState", out var os) && os.ValueKind == JsonValueKind.String ? os.GetString() : null) ?? st;
                        decimal? entry = TryGetNum(d, "entry");
                        decimal? initSl = TryGetNum(d, "initialStop");
                        decimal? curSl = TryGetNum(d, "currentStop");
                        decimal? tp = TryGetNum(d, "target");
                        decimal? exP = TryGetNum(d, "exitPrice");
                        decimal? gross = TryGetNum(d, "grossPriceReturnPercent");
                        decimal? net = TryGetNum(d, "netBasePercent");
                        decimal? mfe = TryGetNum(d, "maximumFavorablePercent");
                        decimal? mae = TryGetNum(d, "maximumAdversePercent");
                        decimal? dur = TryGetNum(d, "durationHours");
                        decimal? riskPct = (entry is > 0 && initSl is > 0) ? 100m * Math.Abs(entry.Value - initSl.Value) / entry.Value : null;
                        decimal? netR = (net.HasValue && riskPct is > 0) ? net.Value / riskPct.Value : null;
                        var sc = new PmExistingScenario(sid, "signal_journal", pk, st, reason, entry, initSl, curSl, tp, exP, gross, net, netR, mfe, mae, dur);
                        scenarios.Add(sc);
                        if (!scBySig.TryGetValue(sid, out var list)) scBySig[sid] = list = [];
                        list.Add(sc);
                    }
                }
            }

            var evTimes = new Dictionary<string, (DateTimeOffset? EntryUtc, DateTimeOffset? ExitUtc, List<PmStopStep> Stops)>(StringComparer.Ordinal);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT event_json FROM signal_journal_scenario_events";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    using var doc = JsonDocument.Parse(r.GetString(0));
                    var e = doc.RootElement;
                    if (!e.TryGetProperty("exitScenario", out var ex) || ex.ValueKind != JsonValueKind.Object) continue;
                    if (ex.GetProperty("policyKey").GetString() != "trailing21") continue;
                    string sid = ex.GetProperty("signalId").GetString()!;
                    DateTimeOffset? en = ex.TryGetProperty("enteredAt", out var enEl) && enEl.ValueKind == JsonValueKind.Object
                        ? DateTimeOffset.Parse(enEl.GetProperty("value").GetString()!, CultureInfo.InvariantCulture) : null;
                    string st = ex.GetProperty("state").GetString()!;
                    DateTimeOffset? exUtc = st == "closed"
                        ? DateTimeOffset.Parse(e.GetProperty("eventTime").GetProperty("value").GetString()!, CultureInfo.InvariantCulture) : null;
                    decimal? curSl = TryGetNum(ex, "currentStop");
                    var avUtc = DateTimeOffset.Parse(e.GetProperty("availabilityTime").GetProperty("value").GetString()!, CultureInfo.InvariantCulture);
                    if (!evTimes.TryGetValue(sid, out var tup)) tup = (null, null, []);
                    if (en.HasValue && tup.EntryUtc is null) tup.EntryUtc = en;
                    if (exUtc.HasValue) tup.ExitUtc = exUtc;
                    if (curSl.HasValue && (tup.Stops.Count == 0 || tup.Stops[^1].Price != curSl.Value)) tup.Stops.Add(new PmStopStep(avUtc, curSl.Value));
                    evTimes[sid] = tup;
                }
            }

            foreach (var (sid, info) in sjMap)
            {
                scBySig.TryGetValue(sid, out var scs);
                var primary = scs?.FirstOrDefault(x => x.PolicyKey == "trailing21") ?? scs?.FirstOrDefault(x => x.PolicyKey == "fixed-target") ?? scs?.FirstOrDefault();
                var fixedTpSc = scs?.FirstOrDefault(x => x.PolicyKey == "fixed-target" && x.Target is > 0);
                evTimes.TryGetValue(sid, out var ev);
                double lag = (info.Decision - info.BarClose).TotalSeconds;
                var tier = info.BarClose <= BaseCutoffUtc ? PmSampleTier.StrictLiveBase : PmSampleTier.StrictLiveNew;
                string state = primary?.State switch { "closed" => "Closed", "active" => "Active", "rejected" => "Rejected", _ => "Unknown" };
                signals.Add(new PmSignal(
                    sid, "signal_journal", info.Symbol, info.Strategy, info.Family, "1h", info.Side,
                    tier, "Live(outbox+lag)", $"inOutbox={info.InOutbox}, lag={lag:0.00}s", lag,
                    state, primary?.Reason ?? "no-scenario", primary?.PolicyKey ?? "trailing21",
                    info.BarClose, info.Decision, info.Decision, ev.EntryUtc ?? info.BarClose.AddHours(1), ev.ExitUtc,
                    primary?.EntryPrice ?? info.RefPrice, primary?.InitialStop, primary?.CurrentStop,
                    fixedTpSc?.Target, primary?.ExitPrice, primary?.GrossPercent, primary?.NetPercent, primary?.NetR,
                    primary?.MfePercent, primary?.MaePercent, true, info.InOutbox, info.Venue, ev.Stops ?? []));
            }
        }

        // 2. four-hour-journal.sqlite (strictly read-only)
        int era5Coin = 0, dec27Pre1115 = 0, dec27PostV2 = 0, recl20 = 0;
        using (var fhStore = SqliteFourHourJournalStore.OpenReadOnly(Path.GetFullPath(fourHourJournalPath), timeoutSeconds: 5))
        {
            var snap = fhStore.ReadSnapshot() ?? throw new InvalidDataException("Empty four-hour-journal.sqlite.");
            foreach (var stream in snap.Book.Streams)
            {
                foreach (var s in stream.Signals)
                {
                    var tier = s.Origin switch
                    {
                        "Live" => s.DecisionUtc <= BaseCutoffUtc ? PmSampleTier.StrictLiveBase : PmSampleTier.StrictLiveNew,
                        "Recovery" => PmSampleTier.Recovery,
                        _ => PmSampleTier.BackfillHistory
                    };
                    decimal? riskPct = s.EntryUtc.HasValue && s.Limit > 0 ? 100m * Math.Abs(s.Limit - s.InitialStop) / s.Limit : null;
                    decimal? netR = (s.NetPercent.HasValue && riskPct is > 0) ? s.NetPercent.Value / riskPct.Value : null;
                    signals.Add(new PmSignal(
                        s.SignalId, "four_hour_streams", s.Symbol, s.Strategy, s.Strategy, "4h", s.Side,
                        tier, s.Origin, $"four_hour_streams.Origin={s.Origin}", null,
                        s.State, s.Reason ?? s.State, "adaptive-4h-1d",
                        s.DecisionUtc, s.DecisionUtc, s.DecisionUtc, s.EntryUtc, s.ExitUtc,
                        s.Limit, s.InitialStop, s.CurrentStop, null, s.ExitPrice,
                        s.GrossPercent, s.NetPercent, netR, null, null, true, false, "OKX",
                        s.Stops.Select(x => new PmStopStep(x.AtUtc, x.Price)).ToArray()));
                }
            }

            if (snap.Companion is not null)
                foreach (var alt in snap.Companion.Rows)
                    scenarios.Add(new PmExistingScenario(alt.SignalId, "four_hour_exit_alternatives", alt.Model, alt.Status, alt.Reason ?? alt.Status,
                        alt.Entry, alt.InitialStop, alt.InitialStop, alt.Target, alt.ExitPrice, alt.GrossPercent, alt.NetPercent, alt.NetR, alt.MfePercent, alt.MaePercent, alt.DurationHours));

            if (snap.Variants is not null)
            {
                foreach (var t in snap.Variants.Trades)
                {
                    double lagSec = (t.AvailableUtc - t.DecisionUtc).TotalSeconds;
                    PmSampleTier tier;
                    string proof;
                    if (t.Origin == "Live")
                    {
                        tier = t.DecisionUtc <= BaseCutoffUtc ? PmSampleTier.StrictLiveBase : PmSampleTier.StrictLiveNew;
                        proof = $"uv.Origin=Live, lag={lagSec:0.00}s";
                    }
                    else if (t.Origin == "Recovery")
                    {
                        tier = PmSampleTier.Recovery;
                        proof = $"uv.Origin=Recovery, lag={lagSec:0.00}s";
                    }
                    else if (t.DecisionUtc >= new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero) && lagSec > 0 && lagSec < 120)
                    {
                        if (t.DecisionUtc < new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero))
                        {
                            era5Coin++;
                            tier = PmSampleTier.HistoryOnLiveBars;
                            proof = $"5-coin era (Dec14-26), bar-lag={lagSec:0.00}s, observed={t.ObservedUtc:MM-dd HH:mm}Z";
                        }
                        else if (t.DecisionUtc < Unified20StartUtc)
                        {
                            dec27Pre1115++;
                            tier = PmSampleTier.HistoryOnLiveBars;
                            proof = $"Pre-v3/v4 launch (<11:15Z), bar-lag={lagSec:0.00}s, observed={t.ObservedUtc:MM-dd HH:mm}Z";
                        }
                        else if (t.Variant == "accepted-close-breakout-v2-core-be1.5")
                        {
                            dec27PostV2++;
                            tier = PmSampleTier.HistoryOnLiveBars;
                            proof = $"v2-core-be1.5 added on 28.12 rewrite, bar-lag={lagSec:0.00}s, observed={t.ObservedUtc:MM-dd HH:mm}Z";
                        }
                        else
                        {
                            recl20++;
                            tier = PmSampleTier.ReclassifiedLive20Coin;
                            proof = $"20-coin runtime (>=11:15Z, excl v2), bar-lag={lagSec:0.00}s, observed={t.ObservedUtc:MM-dd HH:mm}Z";
                        }
                    }
                    else
                    {
                        tier = PmSampleTier.BackfillHistory;
                        proof = lagSec == 0 ? "Origin=History, lag=0s" : $"Origin=History, backfill lag={lagSec:0}s";
                    }

                    signals.Add(new PmSignal(
                        t.SignalId, "unified_variant_trades", t.Symbol, t.Variant, t.Family, t.Timeframe, t.Side,
                        tier, t.Origin, proof, lagSec,
                        t.State, t.Reason, t.ExitPolicy,
                        t.DecisionUtc, t.AvailableUtc, t.ObservedUtc, t.EntryUtc, t.ExitUtc,
                        t.EntryPrice, t.InitialStop, t.CurrentStop, t.Target, t.ExitPrice,
                        t.GrossPercent, t.NetPercent, t.NetR, t.MfePercent, t.MaePercent,
                        false, false, "OKX", t.Stops.Select(x => new PmStopStep(x.AtUtc, x.Price)).ToArray()));

                    foreach (var a in t.ExitAlternatives)
                        scenarios.Add(new PmExistingScenario(t.SignalId, "unified_variant_exit_alternatives", a.Model, a.Status, a.Reason ?? a.Status,
                            a.Entry, a.InitialStop, a.InitialStop, a.Target, a.ExitPrice, a.GrossPercent, a.NetPercent, a.NetR, a.MfePercent, a.MaePercent, a.DurationHours));
                }
            }
        }

        var originAudit = new
        {
            signalJournalTotal = sjMap.Count,
            signalJournalConfirmedInOutbox = outboxMatched,
            previousReclassifiedCount = era5Coin + dec27Pre1115 + dec27PostV2 + recl20,
            breakdown = new
            {
                reclassifiedLive20Coin = recl20,
                historyOnLiveBars_5CoinEraDec14To26 = era5Coin,
                historyOnLiveBars_Dec27Pre1115Z = dec27Pre1115,
                historyOnLiveBars_V2CoreBe15Added28Dec = dec27PostV2,
                totalHistoryOnLiveBars = era5Coin + dec27Pre1115 + dec27PostV2
            },
            explanation = "Из 118 записей с lag 0..120с только 45 принадлежат реально работавшим вариантам 20-монетного бота после запуска v3/v4 (27.12 11:15Z, без v2-core-be1.5). Остальные 73 (57 из эпохи 5 монет 14–26.12 + 7 до запуска 27.12 11:15Z + 9 пересчётов v2-core-be1.5, добавленной 28.12 22:13Z) классифицированы как HistoryOnLiveBars — это исторический пересчёт на свечах, которые сами по себе приходили в реальном времени."
        };
        return (signals, scenarios, originAudit);
    }

    private static decimal? TryGetNum(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    private static decimal? TryGetDecimal(JsonElement el, string p1, string p2, string p3)
    {
        if (!el.TryGetProperty(p1, out var a) || a.ValueKind != JsonValueKind.Object) return null;
        if (!a.TryGetProperty(p2, out var b)) return null;
        if (b.ValueKind == JsonValueKind.Number) return b.GetDecimal();
        if (b.ValueKind == JsonValueKind.Object && b.TryGetProperty(p3, out var c) && c.ValueKind == JsonValueKind.Number) return c.GetDecimal();
        return null;
    }

    private static async Task<Dictionary<string, PmInstrumentSpec>> FetchOkxSpecsAsync(HttpClient http, string cachePath, string[] symbols, CancellationToken ct)
    {
        if (File.Exists(cachePath))
        {
            var cached = JsonSerializer.Deserialize<Dictionary<string, PmInstrumentSpec>>(await File.ReadAllTextAsync(cachePath, ct).ConfigureAwait(false), ReportJson);
            if (cached is { Count: > 0 }) return cached;
        }
        var dict = new Dictionary<string, PmInstrumentSpec>(StringComparer.Ordinal);
        string? raw = await FetchOkxGetAsync(http, "https://www.okx.com/api/v5/public/instruments?instType=SWAP", ct).ConfigureAwait(false);
        if (raw is not null)
        {
            using var doc = JsonDocument.Parse(raw);
            var wanted = new HashSet<string>(symbols.Select(ToOkxInstId), StringComparer.Ordinal);
            foreach (var item in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                string instId = item.GetProperty("instId").GetString() ?? "";
                if (!wanted.Contains(instId)) continue;
                string sym = instId.Replace("-USDT-SWAP", "USDT", StringComparison.Ordinal);
                dict[sym] = new PmInstrumentSpec(sym,
                    decimal.Parse(item.GetProperty("tickSz").GetString()!, CultureInfo.InvariantCulture),
                    decimal.Parse(item.GetProperty("lotSz").GetString()!, CultureInfo.InvariantCulture),
                    decimal.Parse(item.GetProperty("ctVal").GetString()!, CultureInfo.InvariantCulture));
            }
        }
        await WriteJsonAsync(cachePath, dict, ct).ConfigureAwait(false);
        return dict;
    }

    private static async Task<PmBar[]> LoadAndExtend1mAsync(HttpClient http, string oldDir, string newDir, string sym, string okxInst, long nowClosedMs, CancellationToken ct)
    {
        var map = new SortedDictionary<long, PmBar>();
        string oldFile = Path.Combine(oldDir, $"{sym}-1m.csv.gz");
        if (File.Exists(oldFile)) await LoadGzipBarsIntoAsync(oldFile, map, ct).ConfigureAwait(false);
        string tailFile = Path.Combine(newDir, $"{sym}-1m-tail.csv.gz");
        if (File.Exists(tailFile)) await LoadGzipBarsIntoAsync(tailFile, map, ct).ConfigureAwait(false);

        long lastMs = map.Count > 0 ? map.Keys.Max() : nowClosedMs - 3L * 24L * 3_600_000L;
        if (lastMs < nowClosedMs - MinuteMs)
        {
            var added = new List<PmBar>();
            long cursor = nowClosedMs + MinuteMs;
            for (int page = 0; page < 20; page++)
            {
                string? raw = await FetchOkxGetAsync(http, $"https://www.okx.com/api/v5/market/candles?instId={okxInst}&bar=1m&limit=100&after={cursor}", ct).ConfigureAwait(false);
                if (raw is null) break;
                using var doc = JsonDocument.Parse(raw);
                if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.GetArrayLength() == 0) break;
                long oldest = long.MaxValue; int kept = 0;
                foreach (var row in arr.EnumerateArray())
                {
                    long ts = long.Parse(row[0].GetString()!, CultureInfo.InvariantCulture);
                    if (ts < oldest) oldest = ts;
                    if (row[8].GetString() != "1" || ts > nowClosedMs) continue;
                    var bar = new PmBar(ts,
                        decimal.Parse(row[1].GetString()!, CultureInfo.InvariantCulture),
                        decimal.Parse(row[2].GetString()!, CultureInfo.InvariantCulture),
                        decimal.Parse(row[3].GetString()!, CultureInfo.InvariantCulture),
                        decimal.Parse(row[4].GetString()!, CultureInfo.InvariantCulture),
                        decimal.Parse(row[5].GetString()!, CultureInfo.InvariantCulture));
                    if (!map.ContainsKey(ts)) { map[ts] = bar; added.Add(bar); kept++; }
                }
                if (oldest <= lastMs || oldest == long.MaxValue || (kept == 0 && oldest <= lastMs)) break;
                cursor = oldest;
            }
            if (added.Count > 0)
            {
                var tm = new SortedDictionary<long, PmBar>();
                if (File.Exists(tailFile)) await LoadGzipBarsIntoAsync(tailFile, tm, ct).ConfigureAwait(false);
                foreach (var b in added) tm[b.OpenMs] = b;
                await SaveGzipBarsAsync(tailFile, tm.Values, ct).ConfigureAwait(false);
            }
        }
        return map.Values.ToArray();
    }

    private static async Task<PmFunding[]> LoadAndExtendFundingAsync(HttpClient http, string deepDir, string oldDir, string sym, string okxInst, CancellationToken ct)
    {
        var map = new SortedDictionary<long, decimal>();
        string arch = Path.Combine(deepDir, $"{sym}-okx-funding-archive-36m.json");
        string src = File.Exists(arch) ? arch : Path.Combine(oldDir, $"{sym}-funding.json");
        if (File.Exists(src))
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(src, ct).ConfigureAwait(false));
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if ((el.TryGetProperty("TimeMs", out var ts) || el.TryGetProperty("timestampMs", out ts) || el.TryGetProperty("timeMs", out ts))
                    && (el.TryGetProperty("Rate", out var rt) || el.TryGetProperty("rate", out rt)))
                    map[ts.GetInt64()] = rt.GetDecimal();
            }
        }
        long maxTs = map.Count > 0 ? map.Keys.Max() : 0;
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - maxTs > 9L * 3_600_000L)
        {
            string? raw = await FetchOkxGetAsync(http, $"https://www.okx.com/api/v5/public/funding-rate-history?instId={okxInst}&limit=10", ct).ConfigureAwait(false);
            if (raw is not null)
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("data", out var arr))
                    foreach (var el in arr.EnumerateArray())
                        map[long.Parse(el.GetProperty("fundingTime").GetString()!, CultureInfo.InvariantCulture)] =
                            decimal.Parse(el.GetProperty("fundingRate").GetString()!, CultureInfo.InvariantCulture);
            }
        }
        return map.Select(kv => new PmFunding(kv.Key, kv.Value)).ToArray();
    }

    private static async Task<Dictionary<string, IReadOnlyDictionary<long, PmSecondBar[]>>> LoadTargeted1sAsync(string deepDir, string localCache, CancellationToken ct)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<long, PmSecondBar[]>>(StringComparer.Ordinal);
        string aave1s = Path.Combine(deepDir, "AAVEUSDT-20261229-1s.json");
        if (File.Exists(aave1s))
        {
            var dict = new Dictionary<long, PmSecondBar[]>();
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(aave1s, ct).ConfigureAwait(false));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!long.TryParse(prop.Name, out long minMs)) continue;
                var list = new List<PmSecondBar>();
                foreach (var el in prop.Value.EnumerateArray())
                    list.Add(new PmSecondBar(
                        (el.TryGetProperty("OpenMs", out var pOm) ? pOm : el.GetProperty("openMs")).GetInt64(),
                        (el.TryGetProperty("Open", out var pO) ? pO : el.GetProperty("open")).GetDecimal(),
                        (el.TryGetProperty("High", out var pH) ? pH : el.GetProperty("high")).GetDecimal(),
                        (el.TryGetProperty("Low", out var pL) ? pL : el.GetProperty("low")).GetDecimal(),
                        (el.TryGetProperty("Close", out var pC) ? pC : el.GetProperty("close")).GetDecimal()));
                dict[minMs] = list.OrderBy(x => x.OpenMs).ToArray();
            }
            if (dict.Count > 0) result["AAVEUSDT"] = dict;
        }
        foreach (string sym in new[] { "SOLUSDT", "AAVEUSDT" })
        {
            string probe = Path.Combine(localCache, $"{sym}-20261227-1s-probe.json");
            if (!File.Exists(probe)) continue;
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(probe, ct).ConfigureAwait(false));
            if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.GetArrayLength() == 0) continue;
            var byMin = new Dictionary<long, List<PmSecondBar>>();
            foreach (var row in arr.EnumerateArray())
            {
                long ts = long.Parse(row[0].GetString()!, CultureInfo.InvariantCulture);
                long minMs = (ts / MinuteMs) * MinuteMs;
                if (!byMin.TryGetValue(minMs, out var l)) byMin[minMs] = l = [];
                l.Add(new PmSecondBar(ts,
                    decimal.Parse(row[1].GetString()!, CultureInfo.InvariantCulture),
                    decimal.Parse(row[2].GetString()!, CultureInfo.InvariantCulture),
                    decimal.Parse(row[3].GetString()!, CultureInfo.InvariantCulture),
                    decimal.Parse(row[4].GetString()!, CultureInfo.InvariantCulture)));
            }
            var merged = result.TryGetValue(sym, out var existing) ? existing.ToDictionary(k => k.Key, v => v.Value) : new Dictionary<long, PmSecondBar[]>();
            foreach (var (k, v) in byMin) merged[k] = v.OrderBy(x => x.OpenMs).ToArray();
            result[sym] = merged;
        }
        return result;
    }

    private static async Task<string?> FetchOkxGetAsync(HttpClient http, string url, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await OkxGate.WaitAsync(ct).ConfigureAwait(false);
            try { var w = NextOkx - DateTimeOffset.UtcNow; if (w > TimeSpan.Zero) await Task.Delay(w, ct).ConfigureAwait(false); NextOkx = DateTimeOffset.UtcNow.AddMilliseconds(80); }
            finally { OkxGate.Release(); }
            try
            {
                using var resp = await http.GetAsync(url, ct).ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(600 * (attempt + 1), ct).ConfigureAwait(false); continue; }
                if (!resp.IsSuccessStatusCode) return null;
                return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt < 2) { await Task.Delay(400 * (attempt + 1), ct).ConfigureAwait(false); }
        }
        return null;
    }

    private static async Task LoadGzipBarsIntoAsync(string path, SortedDictionary<long, PmBar> map, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var sr = new StreamReader(gz);
        string? line;
        while ((line = await sr.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith("open", StringComparison.OrdinalIgnoreCase)) continue;
            string[] p = line.Split(','); if (p.Length < 6) continue;
            long ts = long.Parse(p[0], CultureInfo.InvariantCulture);
            map[ts] = new PmBar(ts, decimal.Parse(p[1], CultureInfo.InvariantCulture), decimal.Parse(p[2], CultureInfo.InvariantCulture), decimal.Parse(p[3], CultureInfo.InvariantCulture), decimal.Parse(p[4], CultureInfo.InvariantCulture), decimal.Parse(p[5], CultureInfo.InvariantCulture));
        }
    }

    private static async Task SaveGzipBarsAsync(string path, IEnumerable<PmBar> bars, CancellationToken ct)
    {
        await using var fs = File.Create(path);
        await using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        await using var sw = new StreamWriter(gz, new UTF8Encoding(false));
        foreach (var b in bars)
            await sw.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{b.OpenMs},{b.Open},{b.High},{b.Low},{b.Close},{b.Volume}")).ConfigureAwait(false);
    }

    private static string ToOkxInstId(string sym) => sym.EndsWith("USDT", StringComparison.Ordinal) ? $"{sym[..^4]}-USDT-SWAP" : sym;
    private static Task WriteJsonAsync(string path, object data, CancellationToken ct) => File.WriteAllTextAsync(path, JsonSerializer.Serialize(data, ReportJson), new UTF8Encoding(false), ct);
    private static string CsvEsc(string? s) => string.IsNullOrEmpty(s) ? "" : (s.Contains(',') || s.Contains('"') || s.Contains('\n') ? $"\"{s.Replace("\"", "\"\"")}\"" : s);

    private static object BuildInventorySummary(List<PmSignal> signals, List<PmExistingScenario> scenarios, object originAudit) => new
    {
        BaseCutoffUtc,
        TotalSignals = signals.Count,
        TotalExistingScenariosNotCountedAsSignals = scenarios.Count,
        Origin118Vs73Audit = originAudit,
        ByTier = signals.GroupBy(s => s.Tier.ToString()).Select(g => new { Tier = g.Key, Count = g.Count(), Closed = g.Count(x => x.State == "Closed"), Active = g.Count(x => x.State == "Active"), Unfilled = g.Count(x => x.State is not ("Closed" or "Active")) }).ToArray()
    };

    private static string ShortId(string id) => id.Length > 12 ? id[..12] : id;

    private static void WriteInventoryCsv(string path, List<PmSignal> signals)
    {
        var sb = new StringBuilder();
        sb.AppendLine("signal_id,source_table,symbol,strategy,tf,side,tier,raw_origin,in_outbox,lag_sec,state,reason,exit_policy,decision_utc,available_utc,observed_utc,entry_utc,exit_utc,entry_price,initial_stop,current_stop,target,exit_price,journal_net_r,origin_proof");
        foreach (var s in signals.OrderBy(x => x.Tier).ThenBy(x => x.DecisionUtc))
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{ShortId(s.SignalId)},{s.SourceTable},{s.Symbol},{CsvEsc(s.Strategy)},{s.Timeframe},{s.Side},{s.Tier},{CsvEsc(s.RawOrigin)},{(s.InOutbox ? 1 : 0)},{s.LagSeconds:0.##},{s.State},{CsvEsc(s.Reason)},{CsvEsc(s.ExitPolicy)},{s.DecisionUtc:O},{s.AvailableUtc:O},{s.ObservedUtc:O},{s.EntryUtc:O},{s.ExitUtc:O},{s.EntryPrice},{s.InitialStop},{s.CurrentStop},{s.Target},{s.ExitPrice},{s.JournalNetR},{CsvEsc(s.OriginProof)}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteCompletedHorizonsCsv(string path, IReadOnlyList<PmCompletedHorizonSummary> list)
    {
        var sb = new StringBuilder();
        sb.AppendLine("anchor,horizon,completed_n,incomplete_n,avg_close_fav_pct,avg_max_fav_pct,avg_max_adv_pct,avg_close_fav_r,avg_max_fav_r,pct_hit_1r,pct_hit_2r,pct_pos_close");
        foreach (var h in list)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{h.Anchor},{h.Label},{h.CompletedCount},{h.IncompleteCount},{h.AvgCloseFavPct},{h.AvgMaxFavPct},{h.AvgMaxAdvPct},{h.AvgCloseFavR},{h.AvgMaxFavR},{h.PctHit1R},{h.PctHit2R},{h.PctPositiveClose}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteJournalParityCsv(string path, IReadOnlyList<PmJournalParityRow> list)
    {
        var sb = new StringBuilder();
        sb.AppendLine("signal_id,symbol,strategy,tier,journal_state,journal_net_r,model_state,model_realized_net_r,model_unrealized_r,diff_r,explanation");
        foreach (var r in list)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{r.SignalId},{r.Symbol},{CsvEsc(r.Strategy)},{r.Tier},{r.JournalState},{r.JournalNetR},{r.ModelState},{r.ModelRealizedNetR},{r.ModelUnrealizedR},{r.DiffR},{CsvEsc(r.Explanation)}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteAggCsv(string path, IReadOnlyList<PmAggregateMetrics> list)
    {
        var sb = new StringBuilder();
        sb.AppendLine("tier,strategy,mode,family,model_id,cost_mult,avail,opened,closed,active,skipped,adds,reentries,wr_pct,pf,gross_r,realized_net_r,unrealized_r,total_equity_r,avg_win_r,avg_loss_r,exp_r,closed_max_dd_r,mtm_max_dd_r,worst_r,max_planned_risk_r,max_cum_risk_r,max_port_risk_r,max_loss_streak,saved_stops,turned_win,turned_be,be_exits,lost_winners,worsened,capture_pct,comm_r,slip_r,funding_r,total_costs_r,delta_realized_r,delta_equity_r");
        foreach (var a in list)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{a.TierLabel},{CsvEsc(a.Strategy)},{a.Mode},{a.Family},{a.ModelId},{a.CostMultiplier},{a.AvailableSignals},{a.Opened},{a.Closed},{a.Active},{a.Skipped},{a.AddsCount},{a.ReEntriesCount},{a.WinRatePct},{a.ProfitFactor},{a.GrossR},{a.RealizedNetR},{a.UnrealizedR},{a.TotalEquityR},{a.AvgWinR},{a.AvgLossR},{a.ExpectancyR},{a.ClosedMaxDdR},{a.MtmMaxDdR},{a.WorstTradeR},{a.MaxPlannedRiskR},{a.MaxCumulativeRiskR},{a.MaxPortfolioRiskR},{a.MaxLossStreak},{a.SavedStops},{a.TurnedLossIntoWin},{a.TurnedLossIntoBe},{a.BeExits},{a.LostWinners},{a.WorsenedLosses},{a.CaptureRatioPct},{a.CommissionsR},{a.SlippageAndSpreadR},{a.FundingR},{a.TotalCostsR},{a.DeltaRealizedVsBaseR},{a.DeltaEquityVsBaseR}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteConcentrationCsv(string path, IReadOnlyList<PmConcentrationRow> list)
    {
        var sb = new StringBuilder();
        sb.AppendLine("tier,mode,model_id,closed_n,total_realized_r,ex_top1_r,ex_top3_r,ex_top5_r,top1_r,top1_info");
        foreach (var c in list)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{c.TierLabel},{c.Mode},{c.ModelId},{c.ClosedCount},{c.TotalRealizedR},{c.ExTop1R},{c.ExTop3R},{c.ExTop5R},{c.Top1SignalR},{CsvEsc(c.Top1SignalInfo)}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteSymbolAttrCsv(string path, IReadOnlyList<PmSymbolAttributionRow> list)
    {
        var sb = new StringBuilder();
        sb.AppendLine("tier,model_id,symbol,closed_n,active_n,realized_net_r,unrealized_r,wr_pct");
        foreach (var s in list)
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{s.TierLabel},{s.ModelId},{s.Symbol},{s.ClosedCount},{s.ActiveCount},{s.RealizedNetR},{s.UnrealizedR},{s.WinRatePct}"));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static async Task WriteInteractiveHtmlAsync(string path, PmFullStudyResult result, List<PmSignal> signals, CancellationToken ct)
    {
        string tradesJson = JsonSerializer.Serialize(result.VisualTrades.Select(t => new
        {
            id = ShortId(t.SignalId),
            sym = t.Symbol,
            strat = t.Strategy,
            side = t.Side,
            tier = t.Tier,
            orig = t.RawOrigin,
            state = t.State,
            anchor = t.AnchorMs,
            entry = t.EntryPrice,
            sl = t.InitialStop,
            tp = t.Target,
            mfeR = t.MfeR,
            maeR = t.MaeR,
            c = t.Candles5m,
            m = t.Models.ToDictionary(kv => kv.Key, kv => new
            {
                rn = kv.Value.RealizedNetR,
                ur = kv.Value.UnrealizedR,
                eq = kv.Value.TotalEquityR,
                gr = kv.Value.GrossR,
                cm = kv.Value.CommissionsR,
                sp = kv.Value.SlippageR,
                fd = kv.Value.FundingR,
                avg = kv.Value.AvgEntry,
                hsl = kv.Value.HardStop,
                fsl = kv.Value.FinalStop,
                beP = kv.Value.TrueBePrice,
                fex = kv.Value.FinalExit,
                st = kv.Value.State,
                rsn = kv.Value.ExitReason,
                mr = kv.Value.MaxCumRiskR,
                sv = kv.Value.SavedStop,
                be = kv.Value.ExitedBe,
                lw = kv.Value.LostWinner,
                ev = kv.Value.Events.Select(e => new { t = e.TimeMs, k = e.Kind, p = e.Price, w = e.Weight, a = e.AvgEntryAfter, s = e.StopAfter, n = e.Note })
            })
        }), CompactJson);

        string html = """
<!DOCTYPE html>
<html lang="ru">
<head>
<meta charset="utf-8" />
<title>TradingBot — Position Management Study v2 (фактические сигналы)</title>
<style>
  body { font-family: system-ui, -apple-system, Segoe UI, sans-serif; background:#0f141b; color:#dbe3ee; margin:0; padding:16px; }
  h1, h2 { margin:6px 0; color:#f1f5f9; }
  .bar { display:flex; flex-wrap:wrap; gap:10px; align-items:center; background:#171f2a; padding:10px 12px; border-radius:8px; margin-bottom:10px; }
  .kpis { display:grid; grid-template-columns: repeat(6, 1fr); gap:8px; margin-bottom:12px; }
  .kpi { background:#171f2a; border-radius:8px; padding:10px; font-size:12px; }
  .kpi b { display:block; font-size:16px; margin-top:4px; }
  select, button { background:#222d3d; color:#e6edf5; border:1px solid #334358; border-radius:6px; padding:5px 9px; cursor:pointer; font-size:12px; }
  button.active { background:#2563eb; border-color:#60a5fa; }
  .grid { display:grid; grid-template-columns: 350px 1fr; gap:12px; }
  .list { background:#171f2a; border-radius:8px; max-height:660px; overflow:auto; padding:6px; }
  .item { padding:8px; border-radius:6px; margin-bottom:4px; cursor:pointer; border:1px solid transparent; font-size:12px; }
  .item:hover { background:#1f2a38; }
  .item.sel { background:#1e3a5f; border-color:#60a5fa; }
  .panel { background:#171f2a; border-radius:8px; padding:12px; }
  canvas { width:100%; height:440px; background:#0b1016; border-radius:6px; display:block; }
  .meta { font-size:12.5px; margin:8px 0; display:flex; flex-wrap:wrap; gap:12px; }
  .badge { padding:2px 6px; border-radius:4px; font-size:11px; font-weight:600; }
  .long { background:#14532d; color:#86efac; } .short { background:#7f1d1d; color:#fca5a5; }
  .pos { color:#4ade80; } .neg { color:#f87171; }
  .models { display:flex; flex-wrap:wrap; gap:5px; margin:8px 0; }
  table { width:100%; border-collapse:collapse; font-size:12px; margin-top:10px; }
  th, td { border-bottom:1px solid #263244; padding:5px 7px; text-align:right; }
  th:first-child, td:first-child { text-align:left; }
</style>
</head>
<body>
<h1>TradingBot — Position Management Study v2 (фактические сигналы)</h1>
<div class="meta">
  <span>Базовый срез: <b>__CUTOFF__</b></span>
  <span>До: <b>__ASOF__</b></span>
  <span>Всего в журналах: <b>__TOTAL__</b></span>
  <span>Интерактивных сделок: <b>__VIS__</b></span>
  <span>Режим: <b>execution=none · read-only</b></span>
</div>

<div class="bar">
  <label>Происхождение: <select id="fTier"><option value="ALL">Все тиры</option><option value="StrictLiveBase">StrictLiveBase (≤09:30Z)</option><option value="StrictLiveNew">StrictLiveNew (&gt;09:30Z)</option><option value="ReclassifiedLive20Coin">ReclassifiedLive20Coin</option><option value="Recovery">Recovery</option></select></label>
  <label>Стратегия: <select id="fStrat"><option value="ALL">Все</option></select></label>
  <label>Монета: <select id="fSym"><option value="ALL">Все</option></select></label>
  <label>Сторона: <select id="fSide"><option value="ALL">Все</option><option value="Long">Long</option><option value="Short">Short</option></select></label>
  <label>Статус: <select id="fState"><option value="ALL">Все</option><option value="Closed">Closed</option><option value="Active">Active</option></select></label>
</div>

<div class="kpis" id="kpis"></div>

<div class="grid">
  <div class="list" id="tradeList"></div>
  <div class="panel">
    <div id="tradeHead" class="meta">Выберите сигнал</div>
    <div class="models" id="modelBtns"></div>
    <canvas id="chart" width="1080" height="440"></canvas>
    <div id="modelInfo" class="meta"></div>
    <table id="evTable"><thead><tr><th>Время UTC</th><th>Событие</th><th>Цена</th><th>Вес</th><th>AvgEntry</th><th>SL</th><th>Детали</th></tr></thead><tbody></tbody></table>
  </div>
</div>

<h2>Динамическое сравнение моделей (пересчитывается по активным фильтрам)</h2>
<table id="cmpTable"><thead><tr><th>Модель</th><th>Закр.</th><th>Акт.</th><th>WR%</th><th>Realized R</th><th>Unrealized R</th><th>Total Eq R</th><th>MaxRisk</th><th>SavedSL</th><th>BE</th><th>LostW</th></tr></thead><tbody></tbody></table>

<script>
const TRADES = __TRADES_JSON__;
const SCALE = 1e6;
let curTrade = TRADES[0] || null;
let curModel = 'M0_baseline';

const fill = (id, vals) => { const el = document.getElementById(id); [...new Set(vals)].sort().forEach(v => { const o = document.createElement('option'); o.value = o.textContent = v; el.appendChild(o); }); };
fill('fStrat', TRADES.map(t => t.strat));
fill('fSym', TRADES.map(t => t.sym));

function filtered() {
  const ft=fTier.value, fs=fStrat.value, fm=fSym.value, fd=fSide.value, fq=fState.value;
  return TRADES.filter(t => (ft==='ALL'||t.tier===ft) && (fs==='ALL'||t.strat===fs) && (fm==='ALL'||t.sym===fm) && (fd==='ALL'||t.side===fd) && (fq==='ALL'||t.state===fq));
}

function renderAll() {
  const list = filtered();
  if (!curTrade || !list.includes(curTrade)) curTrade = list[0] || null;

  // Dynamic KPIs for selected model
  let cl=0, ac=0, w=0, rn=0, ur=0, mr=0;
  list.forEach(t => {
    const mv = t.m[curModel]; if (!mv) return;
    if (mv.st === 'Closed') { cl++; rn += mv.rn; if (mv.rn > 0) w++; }
    else if (mv.st === 'Active') { ac++; rn += mv.rn; ur += mv.ur; }
    if (mv.mr > mr) mr = mv.mr;
  });
  kpis.innerHTML = [
    ['Фильтр сделок', list.length],
    ['Модель', curModel],
    ['Закрыто / Активно', `${cl} / ${ac}`],
    ['Realized Net R', `<span class="${rn>=0?'pos':'neg'}">${rn>=0?'+':''}${rn.toFixed(2)}R</span>`],
    ['Unrealized R', `<span class="${ur>=0?'pos':'neg'}">${ur>=0?'+':''}${ur.toFixed(2)}R</span>`],
    ['WR% (Closed) / MaxRisk', `${cl>0?(100*w/cl).toFixed(1):'0.0'}% / ${mr.toFixed(2)}R`]
  ].map(x => `<div class="kpi">${x[0]}<b>${x[1]}</b></div>`).join('');

  // Trade list
  tradeList.innerHTML = '';
  list.forEach(t => {
    const mv = t.m[curModel] || { rn:0, ur:0, st:t.state };
    const d = document.createElement('div');
    d.className = 'item' + (curTrade===t ? ' sel' : '');
    const cls = t.side === 'Long' ? 'long' : 'short';
    const rTxt = mv.st==='Closed' ? `${mv.rn>=0?'+':''}${mv.rn.toFixed(2)}R` : `MTM ${mv.ur>=0?'+':''}${mv.ur.toFixed(2)}R`;
    d.innerHTML = `<span class="badge ${cls}">${t.side}</span> <b>${t.sym}</b> · ${t.tier}<br/>${t.strat}<br/>${new Date(t.anchor).toISOString().slice(0,16).replace('T',' ')}Z · <b>${rTxt}</b> · MFE ${t.mfeR.toFixed(2)}R`;
    d.onclick = () => { curTrade = t; renderAll(); };
    tradeList.appendChild(d);
  });

  // Dynamic model comparison table
  const mkeys = TRADES.length ? Object.keys(TRADES[0].m) : [];
  cmpTable.querySelector('tbody').innerHTML = mkeys.map(k => {
    let c=0, a=0, wi=0, r=0, u=0, mx=0, sv=0, be=0, lw=0;
    list.forEach(t => {
      const mv = t.m[k]; if (!mv) return;
      if (mv.st==='Closed') { c++; r+=mv.rn; if (mv.rn>0) wi++; } else if (mv.st==='Active') { a++; r+=mv.rn; u+=mv.ur; }
      if (mv.mr>mx) mx=mv.mr; if (mv.sv) sv++; if (mv.be) be++; if (mv.lw) lw++;
    });
    return `<tr><td>${k}</td><td>${c}</td><td>${a}</td><td>${c>0?(100*wi/c).toFixed(1):'0.0'}</td><td class="${r>=0?'pos':'neg'}">${r.toFixed(2)}</td><td class="${u>=0?'pos':'neg'}">${u.toFixed(2)}</td><td>${(r+u).toFixed(2)}</td><td>${mx.toFixed(2)}</td><td>${sv}</td><td>${be}</td><td>${lw}</td></tr>`;
  }).join('');

  if (!curTrade) return;
  renderTrade(curTrade);
}

function renderTrade(t) {
  tradeHead.innerHTML = `<b>${t.sym}</b> · <span class="badge ${t.side==='Long'?'long':'short'}">${t.side}</span> · ${t.strat} · ${t.tier} (${t.orig}) · Entry <b>${t.entry}</b> · InitSL <b>${t.sl}</b> · TP <b>${t.tp??'—'}</b> · MFE <b>${t.mfeR.toFixed(2)}R</b> / MAE <b>${t.maeR.toFixed(2)}R</b>`;
  modelBtns.innerHTML = '';
  Object.keys(t.m).forEach(k => {
    const mv = t.m[k]; const b = document.createElement('button');
    b.className = k === curModel ? 'active' : '';
    const v = mv.st==='Closed' ? mv.rn : mv.ur;
    b.textContent = `${k} (${mv.st==='Closed'?'':'MTM '}${v>=0?'+':''}${v.toFixed(2)}R)`;
    b.onclick = () => { curModel = k; renderAll(); };
    modelBtns.appendChild(b);
  });
  const mv = t.m[curModel]; if (!mv) return;
  modelInfo.innerHTML = `Модель <b>${curModel}</b> [${mv.st}] · Realized <b class="${mv.rn>=0?'pos':'neg'}">${mv.rn.toFixed(3)}R</b> · Unrealized <b>${mv.ur.toFixed(3)}R</b> · Comm -${mv.cm.toFixed(3)}R · Slip -${mv.sp.toFixed(3)}R · Fund ${mv.fd.toFixed(3)}R · Avg <b>${mv.avg}</b> · HardSL <b>${mv.hsl}</b> · FinalSL <b>${mv.fsl}</b> · MaxRisk <b>${mv.mr.toFixed(2)}R</b> (${mv.rsn})`;
  evTable.querySelector('tbody').innerHTML = mv.ev.map(e => `<tr><td>${new Date(e.t).toISOString().slice(0,19).replace('T',' ')}</td><td>${e.k}</td><td>${e.p}</td><td>${e.w}</td><td>${e.a}</td><td>${e.s}</td><td>${e.n}</td></tr>`).join('');
  drawChart(t, mv);
}

function drawChart(t, mv) {
  const ctx = chart.getContext('2d'), W = chart.width, H = chart.height, P = {l:10,r:74,t:16,b:24};
  ctx.clearRect(0,0,W,H);
  const cs = t.c; if (!cs || !cs.length) return;
  let lo=Infinity, hi=-Infinity;
  cs.forEach(b => { lo=Math.min(lo,b[3]/SCALE); hi=Math.max(hi,b[2]/SCALE); });
  [t.entry, t.sl, t.tp, mv.avg, mv.hsl, mv.fsl, mv.beP, mv.fex].forEach(p => { if (p!=null && p>0) { lo=Math.min(lo,p); hi=Math.max(hi,p); }});
  const pad=(hi-lo)*0.06 || 1; lo-=pad; hi+=pad;
  const xAt = i => P.l + (i/Math.max(1,cs.length-1))*(W-P.l-P.r);
  const yAt = p => P.t + (1-(p-lo)/(hi-lo))*(H-P.t-P.b);
  const xTs = ts => { let bi=0, bd=Infinity; for(let i=0;i<cs.length;i++){ const d=Math.abs(cs[i][0]-ts); if(d<bd){bd=d;bi=i;} } return xAt(bi); };
  ctx.strokeStyle='#1e293b'; ctx.fillStyle='#94a3b8'; ctx.font='11px monospace';
  for(let i=0;i<=5;i++){ const p=lo+(hi-lo)*i/5, y=yAt(p); ctx.beginPath(); ctx.moveTo(P.l,y); ctx.lineTo(W-P.r,y); ctx.stroke(); ctx.fillText(p.toPrecision(5), W-P.r+6, y+4); }
  const cw = Math.max(1.5, (W-P.l-P.r)/cs.length*0.7);
  cs.forEach((b,i) => { const o=b[1]/SCALE, h=b[2]/SCALE, l=b[3]/SCALE, c=b[4]/SCALE, x=xAt(i); ctx.strokeStyle=ctx.fillStyle=c>=o?'#22c55e':'#ef4444'; ctx.beginPath(); ctx.moveTo(x,yAt(h)); ctx.lineTo(x,yAt(l)); ctx.stroke(); ctx.fillRect(x-cw/2, Math.min(yAt(o),yAt(c)), cw, Math.max(1,Math.abs(yAt(o)-yAt(c)))); });
  const hl = (p,col,dash,lbl) => { if(p==null||p<=0) return; const y=yAt(p); ctx.save(); ctx.strokeStyle=col; ctx.setLineDash(dash); ctx.lineWidth=1.2; ctx.beginPath(); ctx.moveTo(P.l,y); ctx.lineTo(W-P.r,y); ctx.stroke(); ctx.fillStyle=col; ctx.fillText(lbl+' '+p, P.l+6, y-3); ctx.restore(); };
  hl(t.entry,'#60a5fa',[4,4],'Entry'); hl(mv.avg,'#facc15',[2,2],'Avg'); hl(t.sl,'#f87171',[6,4],'InitSL');
  hl(mv.hsl,'#dc2626',[2,2],'HardSL'); hl(mv.fsl,'#fb923c',[],'FinalSL'); hl(mv.beP,'#22d3ee',[3,3],'TrueBE'); hl(t.tp,'#4ade80',[6,4],'OrigTP');
  mv.ev.forEach(e => { const x=xTs(e.t), y=yAt(e.p); ctx.beginPath(); ctx.arc(x,y,5,0,Math.PI*2); ctx.fillStyle=e.k==='Entry'?'#3b82f6':e.k==='Add'?'#facc15':e.k==='PartialTp'?'#4ade80':e.k==='BeStop'?'#22d3ee':e.k==='ReEntry'?'#a78bfa':'#f87171'; ctx.fill(); ctx.strokeStyle='#fff'; ctx.stroke(); });
}

['fTier','fStrat','fSym','fSide','fState'].forEach(id => document.getElementById(id).onchange = renderAll);
renderAll();
</script>
</body>
</html>
"""
            .Replace("__CUTOFF__", $"{result.BaseCutoffUtc:yyyy-MM-dd HH:mm} UTC", StringComparison.Ordinal)
            .Replace("__ASOF__", $"{result.AsOfUtc:yyyy-MM-dd HH:mm} UTC", StringComparison.Ordinal)
            .Replace("__TOTAL__", signals.Count.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("__VIS__", result.VisualTrades.Count.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("__TRADES_JSON__", tradesJson, StringComparison.Ordinal);

        await File.WriteAllTextAsync(path, html, new UTF8Encoding(false), ct).ConfigureAwait(false);
    }
}
