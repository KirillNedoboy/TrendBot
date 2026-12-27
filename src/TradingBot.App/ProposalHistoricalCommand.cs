using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

/// <summary>One locally supplied, single-venue comparison. Does not resolve or acquire data.</summary>
internal static class ProposalHistoricalCommand
{
    internal const string Name = "proposal-historical";
    internal sealed record Candle(DateTimeOffset OpenUtc, decimal Open, decimal High, decimal Low,
        decimal Close, decimal BaseVolume, decimal QuoteVolume, DateTimeOffset? AvailableUtc = null);
    internal sealed record Funding(DateTimeOffset AtUtc, DateTimeOffset KnownUtc, decimal Rate, decimal Mark);
    internal sealed record Market(string Instrument, ResearchSymbolFilters? InstrumentRules, DateTimeOffset? RulesKnownUtc,
        Candle[] Hourly, Candle[]? Execution, int ExecutionMinutes, Funding[]? FundingEvents,
        DateTimeOffset? FundingFromUtc, DateTimeOffset? FundingUntilUtc, decimal SpreadBps, decimal SlippageBps,
        PrizrakFixedTickEvidence? FixedTickCoverage = null, Candle[]? NativeFourHour = null,
        bool DeclaredRulesScenario = false, string? MetadataEvidence = null, string? FundingBasis = null);
    internal sealed record Input(string DatasetId, string Venue, string ExposureReceipt, DateTimeOffset FirstDecisionUtc,
        DateTimeOffset LastDecisionUtc, decimal InitialCash, decimal RiskPerTrade, decimal MakerFeeRate, decimal TakerFeeRate,
        Market[] Markets, decimal? MaxNotional = null, bool RollingCompression = false);
    internal sealed record Trade(string Cohort, string Family, string Variant, string Instrument, string Side,
        string Profile, decimal Stress, string Opportunity, DateTimeOffset DecisionUtc, string Disposition, string Reason,
        DateTimeOffset? EnteredAt, DateTimeOffset? ExitedAt, decimal? Qty, decimal? Gross, decimal? Net,
        decimal? NetR, decimal? MaeR, decimal? MfeR, decimal? Fees, decimal? Spread, decimal? Slippage, decimal? Funding,
        string Exit, decimal? EntryPrice, decimal? ExitPrice, string EntryType, decimal ReferenceEntry, decimal InitialStop,
        decimal? Target, decimal? LimitPrice, DateTimeOffset EntryExpiryUtc,
        decimal RiskBudget, decimal? QuantizedStop, decimal? InitialPriceRisk, decimal? BudgetR, int FillCount, int StopAmendmentCount);
    internal sealed record Decision(string Cohort, string Family, string Variant, string Instrument,
        DateTimeOffset CloseUtc, string Stage, string Reason, string? Opportunity, string? Side, bool Repeat, string? Membership);
    private sealed record TradeMark(DateTimeOffset At, decimal Delta);
    private sealed record Ledger(Trade Trade, TradeMark[] Marks);
    internal sealed record Summary(string Cohort, string Family, string Variant, string Instrument, string Side, string Profile,
        decimal Stress, int? SetupsWithDirection, int Candidates, int RepeatCandidates, int EvaluatedIntents, int NoFill, int Filled, int Closed, int KnownNet, int UnknownNet, decimal? FillRate,
        decimal? WinRateKnown, decimal? GrossClosed, decimal? NetKnownClosed, decimal? ProfitFactorKnown, decimal? ExpectancyRKnown,
        decimal? MaximumMarkToMarketDrawdown, decimal? AverageMaeR, decimal? AverageMfeR, decimal? AverageHoldingHours,
        decimal? ExecutionCostsClosed, decimal? FundingKnownClosed, decimal? NetKnownWithoutTop3, string ExitReasons);

    private static readonly JsonSerializerOptions Json = ProposalCompareCommand.Json;
    private static readonly string[] Profiles = ["native", "common-fixed-1R"];
    private static readonly string[] Sides = ["Long", "Short"];
    private static readonly decimal[] StressMultipliers = [1m, 1.5m, 2m];
    private static readonly string[] Limitations = ["local-input-provenance-is-not-authenticated-by-this-command",
        "OHLCV-proxy-no-queue-no-observed-spread", "same-symbol-serial-per-arm-and-profile-not-a-shared-portfolio",
        "unresolved-entries-do-not-create-modeled-reservations",
        "net-unknown-if-funding-coverage-unknown", "common-target-1R-from-planned-entry-not-fill",
        "spread-slippage-bps-converted-at-decision-reference", "declared-metadata-scenarios-are-not-PIT", "research-only-no-runtime-or-orders"];

    internal static int Run(string[] args, Stream stdin, TextWriter output, TextWriter error)
    {
        if (args is not [Name, var dir]) { error.WriteLine("Usage: proposal-historical <new-output-directory> < reviewed-input.json"); return 2; }
        try
        {
            const int maxBytes = 64 * 1024 * 1024;
            using var bytes = new MemoryStream();
            byte[] buffer = new byte[65_536];
            for (int n; (n = stdin.Read(buffer, 0, buffer.Length)) > 0;)
            {
                if (bytes.Length + n > maxBytes) throw new InvalidDataException("Input exceeds 64 MiB.");
                bytes.Write(buffer, 0, n);
            }
            var input = JsonSerializer.Deserialize<Input>(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length)), Json)
                ?? throw new InvalidDataException("Input is required.");
            var (decisions, trades, summary) = Evaluate(input);
            string path = Path.GetFullPath(dir);
            if (Directory.Exists(path) || File.Exists(path)) throw new IOException("Output must be a new directory.");
            string parent = Path.GetDirectoryName(path) ?? throw new IOException("No output parent.");
            for (var current = new DirectoryInfo(parent); current is not null; current = current.Parent)
                if (!current.Exists || (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Output must have an existing, non-reparse parent.");
            Directory.CreateDirectory(path);
            WriteCsv(Path.Combine(path, "decisions.csv"), decisions);
            WriteCsv(Path.Combine(path, "model-trades.csv"), trades);
            WriteCsv(Path.Combine(path, "summary.csv"), summary);
            WriteJson(Path.Combine(path, "run.json"), new
            {
                schema = 1,
                engine = ModeledEconomicReplayContract.CurrentModelVersion,
                input.Venue,
                input.DatasetId,
                input.ExposureReceipt,
                input.FirstDecisionUtc,
                input.LastDecisionUtc,
                input.InitialCash,
                input.RiskPerTrade,
                input.RollingCompression,
                input.MakerFeeRate,
                input.TakerFeeRate,
                maxNotional = input.MaxNotional ?? input.InitialCash,
                inputSha256 = Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length)))),
                markets = input.Markets.Select(m => new
                {
                    universeKey = m.Instrument,
                    instrument = VenueInstrument(input.Venue, m.Instrument),
                    m.RulesKnownUtc,
                    m.InstrumentRules,
                    m.ExecutionMinutes,
                    m.FundingFromUtc,
                    m.FundingUntilUtc,
                    m.SpreadBps,
                    m.SlippageBps,
                    m.DeclaredRulesScenario,
                    m.MetadataEvidence,
                    m.FundingBasis,
                    hourlyRows = m.Hourly.Length,
                    nativeFourHourRows = m.NativeFourHour?.Length,
                    executionRows = m.Execution?.Length ?? m.Hourly.Length
                }),
                counts = new { decisions = decisions.Count, trades = trades.Count, summary = summary.Count },
                knownLimitations = Limitations
            });
            output.WriteLine($"Historical proposal run: {decisions.Count} decisions, {trades.Count} candidate dispositions, {summary.Count} summary rows.");
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or JsonException or OverflowException or InvalidOperationException)
        {
            error.WriteLine($"Historical proposal input rejected: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    internal static (List<Decision> Decisions, List<Trade> Trades, List<Summary> Summary) Evaluate(Input input)
    {
        if (input.Venue is not ("okx-usdt-swap" or "binance-usdm" or "synthetic")
            || string.IsNullOrWhiteSpace(input.DatasetId) || string.IsNullOrWhiteSpace(input.ExposureReceipt)
            || !Utc(input.FirstDecisionUtc) || !Utc(input.LastDecisionUtc) || input.LastDecisionUtc < input.FirstDecisionUtc
            || input.LastDecisionUtc == DateTimeOffset.MaxValue
            || input.RollingCompression && input.LastDecisionUtc - input.FirstDecisionUtc >= TimeSpan.FromDays(1)
            || input.InitialCash <= 0 || input.RiskPerTrade <= 0 || input.RiskPerTrade > input.InitialCash
            || input.MaxNotional <= 0 || input.MakerFeeRate < 0 || input.TakerFeeRate < 0 || input.Markets.Length is < 1 or > 20
            || input.Markets.Select(m => m.Instrument).Distinct(StringComparer.Ordinal).Count() != input.Markets.Length)
            throw new InvalidDataException("A single venue, reviewed exposure receipt, bounded universe and risk are required.");

        List<Decision> decisions = [];
        List<Ledger> rows = [];
        List<(string Cohort, string Family, string Variant, string Instrument, string Side, string Profile, decimal Stress)> empty = [];
        foreach (var market in input.Markets)
        {
            var catalog = ResearchUniverse.Catalog;
            if (!catalog.Contains(market.Instrument, StringComparer.Ordinal) || market.Hourly.Length is < 1 or > 60_000
                || market.ExecutionMinutes is not (1 or 5 or 15 or 60)
                || market.Execution is null && market.ExecutionMinutes != 60
                || market.Execution?.Length > 250_000 || market.NativeFourHour?.Length > 15_000 || market.FundingEvents?.Length > 25_000
                || market.SpreadBps < 0 || market.SlippageBps < 0
                || market.RulesKnownUtc is { } known && !Utc(known)
                || market.DeclaredRulesScenario && (market.RulesKnownUtc is not null || market.InstrumentRules is null
                    || string.IsNullOrWhiteSpace(market.MetadataEvidence))
                || market.FundingFromUtc is not null && string.IsNullOrWhiteSpace(market.FundingBasis)
                || (market.FundingFromUtc is null) != (market.FundingUntilUtc is null)
                || market.FundingFromUtc is { } fundingStart && (!Utc(fundingStart) || !Utc(market.FundingUntilUtc!.Value)
                    || fundingStart >= market.FundingUntilUtc.Value))
                throw new InvalidDataException("Invalid market identity, costs, funding coverage or row bounds.");
            string cohort = catalog.Take(5).Contains(market.Instrument, StringComparer.Ordinal) ? "original-5" : "additional-15";
            string code = Code(market.Instrument);
            string venueInstrument = VenueInstrument(input.Venue, market.Instrument);
            var instrument = new InstrumentId(code);
            var hourly = market.Hourly.Select((bar, index) => ToScreener(bar, instrument, input.Venue, index, TimeSpan.FromHours(1))).ToArray();
            var nativeFour = market.NativeFourHour?.Select((bar, index) => ToScreener(bar, instrument, input.Venue, index, TimeSpan.FromHours(4))).ToArray();
            var execution = (market.Execution ?? market.Hourly).Select((bar, i) =>
                ToEconomic(bar, instrument, TimeSpan.FromMinutes(market.ExecutionMinutes), i)).ToArray();
            RequireNonOverlapping(execution);
            var settlements = market.FundingEvents ?? [];
            if (settlements.DistinctBy(f => f.AtUtc).Count() != settlements.Length)
                throw new InvalidDataException("Duplicate or conflicting funding settlement.");
            var funding = settlements.Select((f, index) =>
            {
                if (!Utc(f.AtUtc) || !Utc(f.KnownUtc) || f.KnownUtc < f.AtUtc)
                    throw new InvalidDataException("Invalid funding times.");
                return new EconomicFundingObservation($"funding-{index}", instrument, new(f.AtUtc), new(f.KnownUtc),
                    execution.LongLength + index + 1, f.Rate, new(f.Mark));
            }).ToArray();
            var filters = market.DeclaredRulesScenario || (market.RulesKnownUtc is { } fKnown && fKnown <= input.FirstDecisionUtc
                && !string.IsNullOrWhiteSpace(market.MetadataEvidence)) ? market.InstrumentRules : null;
            var cuts = StrategyProposalSignalScanner.HistoricalCuts(hourly, input.FirstDecisionUtc, input.LastDecisionUtc.AddTicks(1),
                filters, market.FixedTickCoverage, declaredFilterScenario: market.DeclaredRulesScenario, nativeFourHour: nativeFour,
                rollingCompression: input.RollingCompression).ToArray();
            foreach (var cut in cuts)
                decisions.Add(new(cohort, cut.Family, cut.Variant, venueInstrument, cut.CloseUtc, cut.Stage, cut.Reason,
                    cut.OpportunityId ?? cut.Order?.OpportunityId, cut.Side?.ToString() ?? cut.Order?.Direction.ToString(), cut.IsRepeat, cut.Membership));
            var selected = cuts.Where(c => c.Order is not null).GroupBy(c => (c.Family, c.Variant));
            foreach (var arm in selected)
            {
                var distinct = arm.OrderBy(c => c.Order!.DecisionTime.Value).ThenBy(c => c.Order!.OpportunityId, StringComparer.Ordinal)
                    .DistinctBy(c => (c.Order!.DecisionTime.Value, c.Order!.OpportunityId, c.Order!.Direction)).ToArray();
                foreach (string profile in Profiles)
                    foreach (decimal stress in StressMultipliers)
                    {
                        DateTimeOffset occupiedUntil = DateTimeOffset.MinValue;
                        foreach (var cut in distinct)
                        {
                            var order = cut.Order!;
                            if (order.Instrument != instrument) throw new InvalidDataException("Detector instrument mismatch.");
                            ProposalHistoricalResult? result = null;
                            string? skipped = null;
                            if (filters is null) skipped = "point-in-time-ordered-instrument-rules-unavailable";
                            else if (profile == "native" && cut.Reason.Contains("common-exit-only", StringComparison.Ordinal))
                                skipped = "native-exit-not-bound";
                            else if (order.DecisionTime.Value <= occupiedUntil) skipped = "same-arm-symbol-already-occupied";
                            else
                            {
                                if (profile != "native")
                                {
                                    decimal dist = Math.Abs(order.ReferenceEntry - order.Stop);
                                    decimal target = order.ReferenceEntry + (order.Direction == Direction.Long ? dist : -dist);
                                    if (dist <= 0 || target <= 0) skipped = "invalid-common-exit-geometry";
                                    else order = order with
                                    {
                                        Exit = EconomicExitManagement.Fixed,
                                        Target = target,
                                        AdaptiveFrames = null,
                                        PartialFraction = null,
                                        MaximumHold = TimeSpan.FromDays(14)
                                    };
                                }
                                if (skipped is null)
                                {
                                    var policy = new EconomicReplayPolicy(input.DatasetId, profile, "proposal-historical-v1",
                                        new(input.InitialCash, "USDT"), new(input.MaxNotional ?? input.InitialCash, "USDT"), 1,
                                        new(input.InitialCash, "USDT"), new(input.InitialCash, "USDT"),
                                        new(new(filters!.TickSize), new(filters.StepSize), new(filters.MinQuantity),
                                            new(filters.MinNotional, "USDT")),
                                        new("bps-on-decision-reference", EconomicSpreadSource.ScenarioAssumption,
                                            market.SpreadBps * order.ReferenceEntry * stress / 10_000m,
                                            market.SlippageBps * order.ReferenceEntry * stress / 10_000m,
                                            input.MakerFeeRate, input.TakerFeeRate),
                                        new(EconomicFundingMode.RequireObserved,
                                            market.FundingFromUtc is { } from ? new(from) : null,
                                            market.FundingUntilUtc is { } to ? new(to) : null),
                                        EconomicSameTimestampOrdering.ExitsBeforeEntries);
                                    result = ProposalHistoricalEconomics.Evaluate(order, execution, policy, input.RiskPerTrade, funding);
                                    if (result.Position?.EnteredAt is not null)
                                        occupiedUntil = result.Position.ExitedAt?.Value ?? DateTimeOffset.MaxValue;
                                    else if (result.Disposition == "NoFill")
                                        occupiedUntil = order.DecisionTime.Value + order.EntryTtl;
                                    // An unresolved entry is not a modeled position or a proved reservation.
                                    // Its Unknown remains visible; do not suppress otherwise observable later events.
                                }
                            }
                            var p = result?.Position;
                            var fills = p?.Fills;
                            decimal? stop = p?.EnteredAt is not null && filters is not null
                                ? filters.ConservativePrice(order.Direction, ResearchFillRole.Stop, order.Stop) : null;
                            decimal? entryPrice = fills?.FirstOrDefault(f => f.Role == EconomicFillRole.Entry)?.ExecutionPrice.Value;
                            decimal? priceRisk = entryPrice.HasValue && stop.HasValue && p is not null
                                ? Math.Abs(entryPrice.Value - stop.Value) * p.ModeledQuantity.Value : null;
                            var trade = new Trade(cohort, cut.Family, cut.Variant, venueInstrument, order.Direction.ToString(),
                                profile, stress, order.OpportunityId, order.DecisionTime.Value,
                                result?.Disposition ?? (skipped == "same-arm-symbol-already-occupied" ? "Suppressed" : "Unavailable"),
                                result?.Reason ?? skipped ?? "unspecified", p?.EnteredAt?.Value, p?.ExitedAt?.Value, p?.ModeledQuantity.Value,
                                p?.GrossPnl, p?.ExitedAt is not null ? p.ModeledNet.Amount : null, result?.NetR, result?.MaeR, result?.MfeR,
                                p?.Costs.Fees, p?.Costs.Spread, p?.Costs.AdverseSlippage,
                                p?.ExitedAt is not null && p.ModeledNet.Amount is not null ? p.Costs.Funding : null,
                                p?.ExitedAt is not null ? result?.Reason ?? "closed" : "",
                                entryPrice,
                                fills?.LastOrDefault(f => f.Role != EconomicFillRole.Entry)?.ExecutionPrice.Value,
                                order.LimitPrice.HasValue ? "Limit" : "Market", order.ReferenceEntry, order.Stop, order.Target,
                                order.LimitPrice, order.DecisionTime.Value + order.EntryTtl, input.RiskPerTrade, stop, result?.InitialPriceRisk ?? priceRisk, result?.BudgetR,
                                fills?.Count ?? 0, p?.StopAmendments.Count ?? 0);
                            rows.Add(new(trade, result?.Marks.Select(m => new TradeMark(m.At.Value, m.Equity.Amount - input.InitialCash)).ToArray() ?? []));
                        }
                    }
            }

            foreach (var arm in cuts.Where(c => c.Family != "Data").GroupBy(c => (c.Family, c.Variant)))
                foreach (string side in arm.Any(c => c.Stage == "Setup" && c.Side is null) ? Sides.Append("Unassigned") : Sides)
                    foreach (string profile in Profiles)
                        foreach (decimal stress in StressMultipliers)
                            empty.Add((cohort, arm.Key.Family, arm.Key.Variant, venueInstrument, side, profile, stress));
        }
        var groups = rows.ToLookup(r => (r.Trade.Cohort, r.Trade.Family, r.Trade.Variant, r.Trade.Instrument,
            r.Trade.Side, r.Trade.Profile, r.Trade.Stress));
        var decisionGroups = decisions.ToLookup(d => (d.Cohort, d.Family, d.Variant, d.Instrument, d.Side));
        List<Summary> summaries = [];
        foreach (var key in empty.Distinct())
        {
            Ledger[] entries = groups[key].ToArray();
            Trade[] trades = entries.Select(e => e.Trade).ToArray();
            Trade[] filled = trades.Where(t => t.EnteredAt.HasValue).ToArray();
            Trade[] closed = filled.Where(t => t.Disposition == "Closed").ToArray();
            Trade[] known = closed.Where(t => t.Net.HasValue).ToArray();
            int eligible = trades.Count(t => t.Disposition is "NoFill" || t.EnteredAt is not null);
            var armDecisions = decisionGroups[(key.Cohort, key.Family, key.Variant, key.Instrument, key.Side == "Unassigned" ? null : key.Side)];
            int? setupCount = key.Variant == "T019-Retest" ? null : armDecisions.Where(d => d.Stage == "Setup")
                .DistinctBy(d => d.Opportunity ?? d.CloseUtc.ToString("O", CultureInfo.InvariantCulture)).Count();
            int candidates = armDecisions.Count(d => d.Stage == "Candidate");
            decimal loss = -known.Where(t => t.Net < 0).Sum(t => t.Net!.Value);
            decimal? total = known.Length == 0 ? null : known.Sum(t => t.Net!.Value);
            decimal top = known.OrderByDescending(t => t.Net).Take(3).Sum(t => t.Net!.Value);
            summaries.Add(new(key.Cohort, key.Family, key.Variant, key.Instrument, key.Side, key.Profile, key.Stress,
                setupCount, candidates, armDecisions.Count(d => d.Stage == "Candidate" && d.Repeat), eligible, trades.Count(t => t.Disposition == "NoFill"), filled.Length, closed.Length, known.Length, closed.Length - known.Length,
                Rate(filled.Length, eligible), Rate(known.Count(t => t.Net > 0), known.Length),
                closed.Length == 0 ? null : closed.Sum(t => t.Gross), total,
                loss > 0 ? known.Where(t => t.Net > 0).Sum(t => t.Net!.Value) / loss : null,
                Average(known.Select(t => t.NetR)), Drawdown(entries), Average(closed.Select(t => t.MaeR)),
                Average(closed.Select(t => t.MfeR)), Average(closed.Select(t => (decimal?)(t.ExitedAt!.Value - t.EnteredAt!.Value).TotalHours)),
                closed.Length == 0 ? null : closed.Sum(t => t.Fees + t.Spread + t.Slippage),
                known.Length == 0 ? null : known.Sum(t => t.Funding), total - top,
                string.Join(";", closed.GroupBy(t => t.Exit).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}"))));
        }
        return (decisions, rows.Select(r => r.Trade).ToList(), summaries);
    }

    private static decimal? Drawdown(Ledger[] entries)
    {
        if (entries.Length == 0 || entries.Any(e => e.Trade.EnteredAt is not null && e.Trade.Net is null))
            return null;
        decimal peak = 0, equity = 0, drawdown = 0;
        bool observed = false;
        foreach (var entry in entries.Where(e => e.Trade.Net.HasValue).OrderBy(e => e.Trade.EnteredAt))
        {
            decimal initial = equity;
            foreach (var mark in entry.Marks.OrderBy(m => m.At))
            {
                if (mark.At < entry.Trade.EnteredAt) continue;
                equity = initial + mark.Delta;
                peak = Math.Max(peak, equity); drawdown = Math.Max(drawdown, peak - equity);
                observed = true;
            }
            equity = initial + entry.Trade.Net!.Value;
            peak = Math.Max(peak, equity); drawdown = Math.Max(drawdown, peak - equity);
        }
        return observed ? drawdown : null;
    }

    private static decimal? Rate(int numerator, int denominator) => denominator == 0 ? null : (decimal)numerator / denominator;
    private static decimal? Average(IEnumerable<decimal?> values) => values.Average();

    private static ScreenerBar ToScreener(Candle c, InstrumentId i, string source, int n, TimeSpan interval)
    {
        var e = ToEconomic(c, i, interval, n);
        return new(source, new(e.ObservationId, i, e.EventTime, e.OpenTime, e.EventTime,
            e.Open, e.High, e.Low, e.Close, new(c.BaseVolume)), c.QuoteVolume, e.AvailableAt, e.AvailableAt, n + 1L);
    }

    private static EconomicBarObservation ToEconomic(Candle c, InstrumentId i, TimeSpan interval, int n)
    {
        var close = c.OpenUtc + interval;
        var available = c.AvailableUtc ?? close;
        if (!Utc(c.OpenUtc) || !Utc(available) || c.OpenUtc.UtcTicks % interval.Ticks != 0 || available < close
            || c.BaseVolume < 0 || c.QuoteVolume < 0)
            throw new InvalidDataException("Only UTC-aligned closed OHLCV with causal availability is accepted.");
        return new($"bar-{n + 1}", i, new(c.OpenUtc), new(close), new(available), n + 1L,
            new(c.Open), new(c.High), new(c.Low), new(c.Close));
    }

    private static void RequireNonOverlapping(EconomicBarObservation[] rows)
    {
        for (int i = 1; i < rows.Length; i++)
            if (rows[i].OpenTime.Value < rows[i - 1].EventTime.Value || rows[i].AvailableAt.Value < rows[i - 1].AvailableAt.Value)
                throw new InvalidDataException("Execution rows must be ordered and non-overlapping.");
    }

    private static string Code(string key) => key[..key.IndexOf('-', StringComparison.Ordinal)] + "USDT";
    private static string VenueInstrument(string venue, string key) => venue == "binance-usdm" ? Code(key) : key;

    private static bool Utc(DateTimeOffset dt) => dt.Offset == TimeSpan.Zero;

    private static void WriteJson<T>(string path, T row)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(output, row, Json);
    }

    private static void WriteCsv<T>(string path, IEnumerable<T> rows)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var output = new StreamWriter(file, new UTF8Encoding(false));
        var properties = typeof(T).GetProperties();
        output.WriteLine(string.Join(",", properties.Select(p => p.Name)));
        foreach (var row in rows)
            output.WriteLine(string.Join(",", properties.Select(p => Csv(p.GetValue(row)))));
    }

    private static string Csv(object? value)
    {
        string text = value switch
        {
            null => "",
            DateTimeOffset t => t.ToString("O", CultureInfo.InvariantCulture),
            IFormattable v => v.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? ""
        };
        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
