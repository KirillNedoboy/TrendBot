using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>Detached public-data research. No credentials, private clients, account state or delivery store.</summary>
public static partial class SignalRetrospectiveCommand
{
    private static readonly string[] NativeTimeframes = ["15m", "30m", "1h", "4h"];
    private static readonly string[] SetupTimeframes = ["15m", "30m", "1h"];
    private static readonly SetupType[] FlowFamilies = [SetupType.FlowAtrRecovery, SetupType.FlowStochasticRecovery, SetupType.FlowRsiRecovery];
    private const string ResearchInputDefinition = "fixed-current-shortlist-conditional;entry-closed-bar;next-open-reference;unknown-costs-not-zero;no-promotion;all-labels-96h-frozen";
    private static readonly string[] EngineFileNames = ["TradingBot.App.dll", "TradingBot.Core.dll", "TradingBot.Backtesting.dll", "TradingBot.Infrastructure.dll"];
    private static string Hash<T>(T input) => Convert.ToHexString(SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(input)))).ToLowerInvariant();

    internal sealed record PreparedCell(SignalResearchPeriod Period, string Symbol, string Timeframe,
        ImmutableValueList<ScreenerBar> Setup, ImmutableValueList<ScreenerBar> Higher,
        ImmutableValueList<ReplayEnvelope> Events, FrozenResearchManifest Manifest, SignalStudyManifest Study,
        ResearchFundingSeries? Funding = null);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (args.Length != 6 || args[0] != "signal-only" || args[1] != "quality-replay" || args[2] is not ("--request" or "--frozen") || args[4] != "--output")
        { error.WriteLine("Usage: signal-only quality-replay (--request <request.json> | --frozen <original-study-directory>) --output <new-isolated-directory>"); return 2; }
        try
        {
            if (args[2] == "--frozen") return await RunFrozenAsync(args[3], args[5], output, cancellationToken).ConfigureAwait(false);
            SignalRetrospectiveRequest request = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(await File.ReadAllTextAsync(args[3], cancellationToken).ConfigureAwait(false));
            SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(request.BaselineConfiguration);
            SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(request.DonchianConfiguration);
            SignalQualityStudyPolicy quality = CoreJsonSerializer.Deserialize<SignalQualityStudyPolicy>(await File.ReadAllTextAsync(request.QualityPolicy, cancellationToken).ConfigureAwait(false));
            Validate(request, baseline, donchian);
            string root = Path.GetFullPath(args[5]);
            if (File.Exists(root) || Directory.Exists(root)) throw new ArgumentException("A new isolated output directory is required.");
            Directory.CreateDirectory(root);
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "request.json"), CoreJsonSerializer.Serialize(request));
            ImmutableValueList<SignalResearchTrial> trials = SignalRetrospectiveProtocol.Trials(baseline.ResearchStrategies!, baseline.PriceLevelsPolicy!, donchian.DonchianFlowPolicy!.BodyFloor);
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "trials.json"), CoreJsonSerializer.Serialize(trials));
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "source-configuration.json"), baseline.ToJson());
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "donchian-configuration.json"), donchian.ToJson());
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "economic-policy.json"), CoreJsonSerializer.Serialize(quality));
            using HttpClient http = new(new SocketsHttpHandler { MaxConnectionsPerServer = 4 }) { Timeout = TimeSpan.FromSeconds(30) };
            List<(SignalResearchPeriod Period, string Symbol, string Timeframe, DateOnly Month)> jobs = [];
            foreach (SignalResearchPeriod period in request.Periods)
                foreach (string symbol in baseline.Symbols)
                    foreach (string tf in NativeTimeframes)
                    {
                        DateOnly first = DateOnly.FromDateTime(period.ValidationStart.AddDays(-request.WarmupDays).UtcDateTime);
                        DateOnly last = DateOnly.FromDateTime(period.OutOfSampleStart.AddHours(request.EntryHours + request.FollowupHours).UtcDateTime);
                        for (DateOnly month = new(first.Year, first.Month, 1); month <= last; month = month.AddMonths(1))
                            jobs.Add((period, symbol, tf, month));
                    }
            Dictionary<(string Symbol, string Tf, DateOnly Month), ArchiveCapture> archives = [];
            var unique = jobs.Select(job => (job.Symbol, Tf: job.Timeframe, job.Month)).Distinct().ToArray();
            await Parallel.ForEachAsync(unique, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                async (job, token) =>
                {
                    ArchiveCapture capture = await BinanceArchiveKlines.CaptureAsync(http, Path.Combine(root, "archives"), job.Symbol, job.Tf, job.Month, token).ConfigureAwait(false);
                    lock (archives)
                    {
                        archives.Add(job, capture);
                        if (archives.Count % 50 == 0) output.WriteLine($"captured {archives.Count}/{unique.Length} official archives");
                    }
                }).ConfigureAwait(false);
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "archive-receipts.json"), CoreJsonSerializer.Serialize(archives.OrderBy(item => item.Key.Symbol, StringComparer.Ordinal)
                .ThenBy(item => item.Key.Tf, StringComparer.Ordinal).ThenBy(item => item.Key.Month).Select(item => item.Value with { Rows = new([]) }).ToArray()));
            Dictionary<string, ResearchFundingSeries> fundingBySymbol = new(StringComparer.Ordinal);
            if (request.NetCostPolicy is { } netCostPolicy)
            {
                string fundingCacheDir = netCostPolicy.ExistingFundingArchiveDirectory ?? Path.Combine(root, "funding-archives");
                var fundingJobs = request.Periods.SelectMany(period => baseline.Symbols.SelectMany(symbol =>
                {
                    DateOnly first = DateOnly.FromDateTime(period.ValidationStart.UtcDateTime);
                    DateOnly last = DateOnly.FromDateTime(period.OutOfSampleStart.AddHours(request.EntryHours + request.FollowupHours).UtcDateTime);
                    List<(string Symbol, DateOnly Month)> months = [];
                    for (DateOnly month = new(first.Year, first.Month, 1); month <= last; month = month.AddMonths(1))
                    {
                        months.Add((symbol, month));
                    }

                    return months;
                })).Distinct().ToArray();
                Dictionary<(string Symbol, DateOnly Month), ArchiveFundingCapture> fundingArchives = [];
                await Parallel.ForEachAsync(fundingJobs, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                    async (job, token) =>
                    {
                        ArchiveFundingCapture capture = await BinanceArchiveFundingRates.CaptureAsync(http, fundingCacheDir, job.Symbol, job.Month, token).ConfigureAwait(false);
                        lock (fundingArchives)
                        {
                            fundingArchives.Add(job, capture);
                        }
                    }).ConfigureAwait(false);
                SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "funding-archive-receipts.json"),
                    CoreJsonSerializer.Serialize(fundingArchives.OrderBy(item => item.Key.Symbol, StringComparer.Ordinal)
                        .ThenBy(item => item.Key.Month).Select(item => item.Value with { Rows = new([]) }).ToArray()));
                foreach (string symbol in baseline.Symbols)
                {
                    var captures = fundingArchives.Where(kv => kv.Key.Symbol == symbol)
                        .Select(kv => (kv.Key.Month, kv.Value));
                    fundingBySymbol[symbol] = BinanceArchiveFundingRates.BuildSeries(symbol, captures);
                }
            }
            string codeHash = Hash(EngineHashes());
            SnapshotEngine(root);
            List<PreparedCell> cells = [];
            List<string> exclusions = [];
            foreach (SignalResearchPeriod period in request.Periods)
                foreach (string symbol in baseline.Symbols)
                    foreach (string timeframe in SetupTimeframes)
                    {
                        string context = PublicSignalTimeframes.ContextForSetup(timeframe)!;
                        DateTimeOffset start = period.ValidationStart.AddDays(-request.WarmupDays);
                        DateTimeOffset end = period.OutOfSampleStart.AddHours(request.EntryHours + request.FollowupHours);
                        ArchiveKline[] selected = jobs.Where(job => job.Period == period && job.Symbol == symbol && (job.Timeframe == timeframe || job.Timeframe == context))
                            .SelectMany(job => archives[(job.Symbol, job.Timeframe, job.Month)].Rows)
                            .Where(row => DateTimeOffset.FromUnixTimeMilliseconds(row.OpenMilliseconds) >= start
                                && DateTimeOffset.FromUnixTimeMilliseconds(row.ExchangeCloseMilliseconds + 1) <= end)
                            .OrderBy(row => row.ExchangeCloseMilliseconds).ThenByDescending(row => Duration(row.Timeframe)).ToArray();
                        string stream = $"retrospective:{period.Name}:{symbol}:{timeframe}";
                        List<ScreenerBar> setup = [], higher = [];
                        List<ReplayEnvelope> events = [];
                        foreach (ArchiveKline row in selected)
                        {
                            UtcTimestamp open = new(DateTimeOffset.FromUnixTimeMilliseconds(row.OpenMilliseconds));
                            UtcTimestamp close = new(DateTimeOffset.FromUnixTimeMilliseconds(row.ExchangeCloseMilliseconds + 1));
                            long sequence = events.Count + 1;
                            Bar bar = new($"archive:{row.Symbol}:{row.Timeframe}:{row.OpenMilliseconds}", new(symbol), close, open, close,
                                new(row.Open), new(row.High), new(row.Low), new(row.Close), new(row.Volume));
                            ScreenerBar input = new("official-binance-archive", bar, row.QuoteVolume, close, close, sequence);
                            (row.Timeframe == timeframe ? setup : higher).Add(input);
                            events.Add(new(stream, new(bar, close, close, sequence, new(DateTimeOffset.FromUnixTimeMilliseconds(row.ExchangeCloseMilliseconds)))));
                        }
                        if (setup.Count == 0 || higher.Count == 0)
                        { exclusions.Add(stream + ":missing-native-archive-not-an-inferred-listing-date"); continue; }
                        string inputHash = Hash(new
                        {
                            request,
                            Baseline = baseline.ToJson(),
                            Donchian = donchian.ToJson(),
                            quality,
                            trials,
                            codeHash
                        });
                        FrozenResearchManifest manifest = FrozenResearchManifest.Create(stream, "official-monthly-checksum-v1",
                            "official-binance-vision-retrospective;actual-retrieval-in-archive-receipts;availability-modeled-at-exclusive-close",
                            [symbol, timeframe, context], ["current-shortlist-conditional-universe-not-historical-exchange-universe"], events,
                            inputHash, [new("protocol", inputHash)], [new("conditional-symbol", symbol)], "no-execution-or-promotion", "OHLC-price-reference-not-fills",
                            ["No observed historical latency/order-book/tick filters/costs/funding/fills.", "All hypotheses frozen; no tuning or profitable threshold is inferred."]);
                        SignalStudyManifest study = FreezeStudy(request, period, stream, manifest, trials, setup, inputHash);
                        string cellPath = Path.Combine(root, "frozen", period.Name, symbol, timeframe);
                        FrozenResearchManifestJournal.WriteOnce(manifest, Path.Combine(cellPath, "replay.json"));
                        SignalQualityStudyCommand.WriteImmutable(Path.Combine(cellPath, "study.json"), study.CanonicalJson);
                        cells.Add(new(period, symbol, timeframe, new(setup), new(higher), new(events), manifest, study,
                            fundingBySymbol.TryGetValue(symbol, out ResearchFundingSeries? symbolFunding) ? symbolFunding : null));
                    }
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "exclusions.json"), CoreJsonSerializer.Serialize(exclusions));
            // All data, exclusions, configurations and trial definitions are on disk before any evaluator runs.
            SignalStudyOutOfSampleViewJournal views = new(Path.Combine(Path.GetDirectoryName(root)!, ".signal-retrospective-oos-views"));
            foreach (PreparedCell cell in cells)
            {
                SignalStudyOutOfSampleViewRecord view = views.MarkViewed(cell.Study, new(DateTimeOffset.UtcNow));
                SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "frozen", cell.Period.Name, cell.Symbol, cell.Timeframe, "oos-view.json"), view.CanonicalJson);
            }
            List<SignalResearchObservation> observations = [];
            HashSet<string> representatives = new(StringComparer.Ordinal);
            foreach (PreparedCell cell in cells)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RunCell(cell, request, baseline, quality, trials, root, observations, representatives, output, cancellationToken);
            }
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "observations.json"), CoreJsonSerializer.Serialize(observations));
            SignalRetrospectiveReport.Write(root, request, observations, exclusions, cells.Count);
            output.WriteLine($"quality-replay complete; cells={cells.Count}; observations={observations.Count}; promotion=UNKNOWN; execution=false");
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { error.WriteLine("quality-replay cancelled; no complete report or execution authority"); return 1; }
        catch (OperationCanceledException)
        { error.WriteLine("quality-replay unavailable (public-archive-time-budget-expired); incomplete study"); return 1; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or HttpRequestException or JsonException or ArgumentException
            or InvalidOperationException or OverflowException or FormatException)
        { error.WriteLine($"quality-replay unavailable ({exception.GetType().Name}): {exception.Message}"); return 1; }
    }

    internal static SignalStudyManifest FreezeStudy(SignalRetrospectiveRequest request, SignalResearchPeriod period,
        string stream, FrozenResearchManifest replay, ImmutableValueList<SignalResearchTrial> trials, List<ScreenerBar> bars, string configurationHash)
    {
        UtcTimestamp validationStart = new(period.ValidationStart), validationEnd = new(period.ValidationStart.AddHours(request.EntryHours));
        UtcTimestamp oosStart = new(period.OutOfSampleStart), oosEnd = new(period.OutOfSampleStart.AddHours(request.EntryHours));
        SignalStudyWalkForwardFold fold = new("fixed-descriptive-fold", new(new(period.ValidationStart.AddDays(-request.WarmupDays)), validationStart), null, new(validationStart, validationEnd));
        SignalStudyLabelDependency[] labels = bars.Where(bar => bar.CloseTime.Value >= validationStart.Value && bar.CloseTime.Value < validationEnd.Value
            || bar.CloseTime.Value >= oosStart.Value && bar.CloseTime.Value < oosEnd.Value).Select(bar =>
            new SignalStudyLabelDependency(bar.Bar.EventId, bar.CloseTime.Value >= oosStart.Value ? null : fold.FoldId,
                bar.CloseTime.Value >= oosStart.Value ? SignalStudySplitRole.OutOfSample : SignalStudySplitRole.Validation,
                bar.CloseTime, new(bar.CloseTime, new(bar.CloseTime.Value.AddHours(request.FollowupHours))), new(bar.CloseTime.Value.AddHours(request.FollowupHours)))).ToArray();
        SignalStudyTemporalSplitPlan split = SignalStudyTemporalSplitPlan.Create([fold], new(oosStart, oosEnd), labels);
        SignalStudyTrialRegistry registry = SignalStudyTrialRegistry.Declared(trials.SelectMany(trial =>
            SignalRetrospectiveProtocol.Exits(bars[0].CloseTime.Value - bars[0].Bar.OpenTime.Value == TimeSpan.FromMinutes(15) ? "15m"
                : bars[0].CloseTime.Value - bars[0].Bar.OpenTime.Value == TimeSpan.FromMinutes(30) ? "30m" : "1h")
                .Select(exit => new SignalStudyTrial(trial.Version + ":" + exit.Version, trial.Version + ":" + exit.Version,
                    Hash(new
                    {
                        trial,
                        exit
                    }), trial.Baseline ? SignalStudyTrialRole.Control : SignalStudyTrialRole.Candidate))));
        string oosHash = Hash(replay.Events.Select(item => item.CausalEvent.Payload)
            .Where(item => item.EventTime.Value >= period.OutOfSampleStart
                && item.EventTime.Value <= period.OutOfSampleStart.AddHours(request.EntryHours + request.FollowupHours)).ToArray());
        SignalStudyHashDeclaration[] inputs = Enum.GetValues<SignalStudyInputKind>().Select(kind => SignalStudyHashDeclaration.Declared(kind,
            kind == SignalStudyInputKind.OutOfSampleDataset ? oosHash : Hash(new
            {
                kind,
                replay.DatasetContentHash,
                configurationHash,
                period,
                Definition = ResearchInputDefinition
            }))).ToArray();
        SignalStudyCriterionDeclaration[] criteria =
        [
            SignalStudyCriterionDeclaration.Declared(SignalStudyCriterionKind.PrimaryEstimand, "Conditional OHLC reference return distribution, not executed PnL; all trials and exclusions reported."),
            SignalStudyCriterionDeclaration.Declared(SignalStudyCriterionKind.NullHypothesis, "No improvement or profitable edge established."),
            SignalStudyCriterionDeclaration.Declared(SignalStudyCriterionKind.PrecisionPolicy, "Descriptive bounded windows only; no IID confidence or significance claim; retain correlation and unknown paths."),
            SignalStudyCriterionDeclaration.Declared(SignalStudyCriterionKind.RejectPolicy, "No promotion/automatic execution regardless observed gross returns; economic thresholds and execution evidence unapproved."),
            SignalStudyCriterionDeclaration.Declared(SignalStudyCriterionKind.MultiplicityPolicy, "Report every registered axis/exit; no winner selection or post-OOS tuning.")
        ];
        return SignalStudyManifest.Create(stream + ":descriptive-only", inputs, criteria, split, registry);
    }

    internal static void Validate(SignalRetrospectiveRequest request, SignalOnlyConfiguration baseline, SignalOnlyConfiguration donchian)
    {
        bool isV1 = request.Version == "signal-retrospective-v1";
        bool isV2 = request.Version == "signal-retrospective-v2";
        if ((!isV1 && !isV2) || (isV1 && request.NetCostPolicy is not null) || (isV2 && request.NetCostPolicy is null)
            || request.WarmupDays is < 7 or > 14 || request.EntryHours is < 1 or > 24
            || request.FollowupHours != 96 || request.MaximumCells is < 1 or > 525 || request.MaximumObservations is < 1 or > 100000
            || request.Periods is null || request.Periods.Count != 7 || request.Periods.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != 7
            || request.Regime is null || request.Regime.LookbackBars is not > 0 || request.Regime.ConfirmationBars is not > 0
            || baseline.ResearchStrategies is null || baseline.PriceLevelsPolicy is null || donchian.DonchianFlowPolicy is null
            || baseline.Symbols.Count > 25 || baseline.Symbols.Count * request.Periods.Count * 3 > request.MaximumCells)
            throw new ArgumentException("Invalid bounded seven-period research declaration.");
        if (request.NetCostPolicy is { } netPolicy)
        {
            if (netPolicy.CostProfile is null || netPolicy.Sizing is null || netPolicy.SymbolFilters is null
                || !Enum.IsDefined(netPolicy.IntrabarCollision))
                throw new ArgumentException("Net-cost v2 request requires explicit cost profile, sizing, collision policy, and symbol filter map.");
            ResearchCostStressEvaluator.ValidateMultipliers(netPolicy.StressMultipliers);
        }
        foreach (SignalResearchPeriod period in request.Periods)
            if (period.Name.Length is < 1 or > 40 || period.Name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')
                || period.ValidationStart.Offset != TimeSpan.Zero || period.OutOfSampleStart.Offset != TimeSpan.Zero
                || period.ValidationStart.AddHours(request.EntryHours + request.FollowupHours) > period.OutOfSampleStart
                || period.OutOfSampleStart - period.ValidationStart > TimeSpan.FromDays(7)
                || period.OutOfSampleStart.AddHours(request.EntryHours + request.FollowupHours) >= DateTimeOffset.UtcNow)
                throw new ArgumentException("Research windows require explicit UTC, causal embargo and completed historical follow-up.");
    }

    private static int Duration(string timeframe) => timeframe switch { "15m" => 15, "30m" => 30, "1h" => 60, "4h" => 240, _ => throw new ArgumentException("Unknown native timeframe.") };
}
