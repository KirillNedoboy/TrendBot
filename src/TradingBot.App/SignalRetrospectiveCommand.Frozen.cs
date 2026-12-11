using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public static partial class SignalRetrospectiveCommand
{
    private static async Task<int> RunFrozenAsync(string sourceDirectory, string outputDirectory, TextWriter output,
        CancellationToken cancellationToken)
    {
        string source = Path.GetFullPath(sourceDirectory), root = Path.GetFullPath(outputDirectory);
        if (!Directory.Exists(source) || File.Exists(root) || Directory.Exists(root))
            throw new ArgumentException("A complete frozen source and new separate computation directory are required.");
        SignalRetrospectiveRequest declared = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(File.ReadAllText(Path.Combine(source, "request.json")));
        SignalRetrospectiveRequest runtime = declared with
        {
            BaselineConfiguration = Path.Combine(source, "source-configuration.json"),
            DonchianConfiguration = Path.Combine(source, "donchian-configuration.json"),
            QualityPolicy = Path.Combine(source, "economic-policy.json")
        };
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(runtime.BaselineConfiguration);
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(runtime.DonchianConfiguration);
        SignalQualityStudyPolicy quality = CoreJsonSerializer.Deserialize<SignalQualityStudyPolicy>(File.ReadAllText(runtime.QualityPolicy));
        ImmutableValueList<SignalResearchTrial> trials = CoreJsonSerializer.Deserialize<ImmutableValueList<SignalResearchTrial>>(File.ReadAllText(Path.Combine(source, "trials.json")));
        ImmutableValueList<string> exclusions = CoreJsonSerializer.Deserialize<ImmutableValueList<string>>(File.ReadAllText(Path.Combine(source, "exclusions.json")));
        Validate(declared, baseline, donchian);
        SignalStudyOutOfSampleViewJournal views = new(Path.Combine(Path.GetDirectoryName(source)!, ".signal-retrospective-oos-views"));
        ImmutableValueList<string> symbols = declared.AblationMatrix?.Symbols ?? baseline.Symbols;
        string[] setupTimeframes = declared.AblationMatrix is not null ? AblationSetupTimeframes : SetupTimeframes;
        List<(SignalResearchPeriod Period, string Symbol, string Timeframe, string Directory, SignalStudyManifest Study)> catalog = [];
        foreach (SignalResearchPeriod period in declared.Periods)
            foreach (string symbol in symbols)
                foreach (string timeframe in setupTimeframes)
                {
                    string directory = Path.Combine(source, "frozen", period.Name, symbol, timeframe);
                    string stream = $"retrospective:{period.Name}:{symbol}:{timeframe}";
                    if (!File.Exists(Path.Combine(directory, "replay.json")))
                    {
                        if (!exclusions.Contains(stream + ":missing-native-archive-not-an-inferred-listing-date"))
                            throw new InvalidDataException("Missing frozen cell without its original exclusion.");
                        continue;
                    }
                    SignalStudyManifest study = SignalStudyManifest.Deserialize(File.ReadAllText(Path.Combine(directory, "study.json")));
                    if (study.StudyId != stream + ":descriptive-only" || views.GetState(study) != SignalStudyOutOfSampleViewState.ViewedByThisStudy)
                        throw new InvalidDataException("Resume requires the original study identity and existing first OOS view; it cannot register a fresh view.");
                    if (declared.AblationMatrix is { } frozenMatrix)
                    {
                        foreach (ResearchAblationHypothesis hypothesis in frozenMatrix.Hypotheses)
                        {
                            SignalResearchTrial trial = trials.Single(item => StringComparer.Ordinal.Equals(item.Version, hypothesis.HypothesisId));
                            ResearchHoldingPolicy exit = SignalRetrospectiveAblation.HoldingPolicyFor(hypothesis);
                            if (!study.TrialRegistry.Trials.Any(registered => registered.TrialId == trial.Version + ":" + exit.Version
                                && registered.InputHash == Hash(new { trial, exit })))
                                throw new InvalidDataException("Frozen ablation hypothesis/exit policy mismatch; computational resume cannot tune hypotheses.");
                        }
                    }
                    else
                    {
                        foreach (SignalResearchTrial trial in trials)
                            foreach (ResearchHoldingPolicy exit in SignalRetrospectiveProtocol.Exits(timeframe))
                                if (!study.TrialRegistry.Trials.Any(registered => registered.TrialId == trial.Version + ":" + exit.Version
                                    && registered.InputHash == Hash(new { trial, exit })))
                                    throw new InvalidDataException("Frozen entry/exit policy mismatch; computational resume cannot tune hypotheses.");
                    }
                    catalog.Add((period, symbol, timeframe, directory, study));
                }
        if (catalog.Count + exclusions.Count != declared.Periods.Count * symbols.Count * setupTimeframes.Length)
            throw new InvalidDataException("Frozen cell coverage changed.");
        string originalCodeHash = Hash(EngineFileNames.Select(name => Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(source, "engine-binaries", name)))).ToLowerInvariant()).ToArray());
        string originalInputHash = Hash(new
        {
            request = declared,
            Baseline = baseline.ToJson(),
            Donchian = donchian.ToJson(),
            quality,
            trials,
            codeHash = originalCodeHash
        });
        Directory.CreateDirectory(root);
        foreach (string name in new[] { "request.json", "trials.json", "source-configuration.json", "donchian-configuration.json", "economic-policy.json", "exclusions.json", "archive-receipts.json" })
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, name), File.ReadAllText(Path.Combine(source, name)));
        string fundingReceiptsSource = Path.Combine(source, "funding-archive-receipts.json");
        if (File.Exists(fundingReceiptsSource))
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "funding-archive-receipts.json"), File.ReadAllText(fundingReceiptsSource));
        string ablationManifestSource = Path.Combine(source, "ablation-manifest.json");
        if (File.Exists(ablationManifestSource))
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "ablation-manifest.json"), File.ReadAllText(ablationManifestSource));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "computation-amendment.json"), CoreJsonSerializer.Serialize(new
        {
            Version = "same-frozen-study-computation-v2",
            OriginalDirectory = Path.GetRelativePath(Path.GetDirectoryName(root)!, source),
            OriginalStudyIdentities = catalog.Select(cell => cell.Study.Identity).ToArray(),
            EngineHashes = EngineHashes(),
            HypothesisOrThresholdChanges = false,
            FreshOutOfSampleClaim = false,
            Reason = "Exact causal ATR/prefix caching, used-input regime fingerprints, bounded saved visible evidence; original views retained. No promotion claim."
        }));
        SnapshotEngine(root);
        using HttpClient offline = new(new FrozenArchiveOnlyHandler());
        Dictionary<(string Timeframe, DateOnly Month), ImmutableValueList<ArchiveKline>> quoteCache = [];
        string? cachedSymbol = null;
        List<SignalResearchObservation> observations = [];
        HashSet<string> representatives = new(StringComparer.Ordinal);
        foreach (var item in catalog)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cachedSymbol != item.Symbol) { quoteCache.Clear(); cachedSymbol = item.Symbol; }
            FrozenResearchManifest manifest = FrozenResearchManifestJournal.Read(Path.Combine(item.Directory, "replay.json"));
            string expectedStream = $"retrospective:{item.Period.Name}:{item.Symbol}:{item.Timeframe}";
            if (manifest.StreamId != expectedStream) throw new InvalidDataException("Frozen replay partition mismatch.");
            if (manifest.ConfigurationId != originalInputHash
                || item.Study.InputHashes.Single(input => input.Kind == SignalStudyInputKind.Dataset).ContentHash != Hash(new
                {
                    kind = SignalStudyInputKind.Dataset,
                    manifest.DatasetContentHash,
                    configurationHash = originalInputHash,
                    period = item.Period,
                    Definition = ResearchInputDefinition
                })
                || item.Study.OutOfSampleDatasetHash != Hash(manifest.Events.Select(envelope => envelope.CausalEvent.Payload)
                    .Where(payload => payload.EventTime.Value >= item.Period.OutOfSampleStart
                        && payload.EventTime.Value <= item.Period.OutOfSampleStart.AddHours(declared.EntryHours + declared.FollowupHours)).ToArray()))
                throw new InvalidDataException("Frozen configuration, dataset or OOS binding changed; resume cannot replace a study.");
            string context = PublicSignalTimeframes.ContextForSetup(item.Timeframe)!;
            Dictionary<string, ArchiveKline> rows = new(StringComparer.Ordinal);
            DateOnly first = DateOnly.FromDateTime(item.Period.ValidationStart.AddDays(-declared.WarmupDays).UtcDateTime);
            DateOnly last = DateOnly.FromDateTime(item.Period.OutOfSampleStart.AddHours(declared.EntryHours + declared.FollowupHours).UtcDateTime);
            foreach (string timeframe in new[] { item.Timeframe, context })
                for (DateOnly month = new(first.Year, first.Month, 1); month <= last; month = month.AddMonths(1))
                {
                    if (!quoteCache.TryGetValue((timeframe, month), out ImmutableValueList<ArchiveKline>? cached))
                    {
                        ArchiveCapture archive = await BinanceArchiveKlines.CaptureAsync(offline, Path.Combine(source, "archives"), item.Symbol, timeframe, month, cancellationToken).ConfigureAwait(false);
                        cached = archive.Rows;
                        quoteCache.Add((timeframe, month), cached);
                    }
                    foreach (ArchiveKline row in cached) rows.Add($"archive:{row.Symbol}:{row.Timeframe}:{row.OpenMilliseconds}", row);
                }
            List<ScreenerBar> setup = [], higher = [];
            InstrumentId instrument = new(item.Symbol);
            foreach (ReplayEnvelope envelope in manifest.Events)
            {
                CausalMarketEvent causal = envelope.CausalEvent;
                if (causal.Payload is not Bar bar || !rows.TryGetValue(bar.EventId, out ArchiveKline? row)
                    || bar.InstrumentId != instrument || bar.Open.Value != row.Open || bar.High.Value != row.High
                    || bar.Low.Value != row.Low || bar.Close.Value != row.Close || bar.Volume.Value != row.Volume
                    || bar.OpenTime.Value.ToUnixTimeMilliseconds() != row.OpenMilliseconds
                    || bar.CloseTime.Value.ToUnixTimeMilliseconds() != row.ExchangeCloseMilliseconds + 1)
                    throw new InvalidDataException("Frozen event no longer matches the checksum-verified original native archive.");
                ScreenerBar input = new("official-binance-archive", bar, row.QuoteVolume, causal.ReceiveTime, causal.AvailabilityTime, causal.StableSequence);
                (row.Timeframe == item.Timeframe ? setup : higher).Add(input);
            }
            ResearchFundingSeries? fundingSeries = null;
            if (declared.NetCostPolicy is { } frozenNetPolicy)
            {
                string fundingCacheDir = frozenNetPolicy.ExistingFundingArchiveDirectory ?? Path.Combine(source, "funding-archives");
                DateOnly fStart = DateOnly.FromDateTime((declared.AblationMatrix is not null
                    ? item.Period.ValidationStart.AddDays(-1)
                    : item.Period.ValidationStart).UtcDateTime);
                DateOnly fEnd = DateOnly.FromDateTime(item.Period.OutOfSampleStart.AddHours(declared.EntryHours + declared.FollowupHours).UtcDateTime);
                List<(DateOnly Month, ArchiveFundingCapture Capture)> fundingCaptures = [];
                for (DateOnly month = new(fStart.Year, fStart.Month, 1); month <= fEnd; month = month.AddMonths(1))
                {
                    ArchiveFundingCapture capture = await BinanceArchiveFundingRates.CaptureAsync(offline, fundingCacheDir, item.Symbol, month, cancellationToken).ConfigureAwait(false);
                    fundingCaptures.Add((month, capture));
                }

                fundingSeries = BinanceArchiveFundingRates.BuildSeries(item.Symbol, fundingCaptures);
            }
            PreparedCell cell = new(item.Period, item.Symbol, item.Timeframe, new(setup), new(higher), new(manifest.Events), manifest, item.Study, fundingSeries);
            string destination = Path.Combine(root, "frozen", item.Period.Name, item.Symbol, item.Timeframe);
            FrozenResearchManifestJournal.WriteOnce(manifest, Path.Combine(destination, "replay.json"));
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(destination, "study.json"), item.Study.CanonicalJson);
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(destination, "oos-view.json"), File.ReadAllText(
                Path.Combine(Path.GetDirectoryName(source)!, ".signal-retrospective-oos-views", item.Study.OutOfSampleDatasetHash + ".json")));
            RunCell(cell, runtime, baseline, quality, trials, root, observations, representatives, output, cancellationToken);
        }
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "observations.json"), CoreJsonSerializer.Serialize(observations));
        if (runtime.AblationMatrix is { } runtimeMatrix)
        {
            AblationMatrixReport ablationReport = SignalRetrospectiveAblation.BuildReport(runtimeMatrix, observations, catalog.Count, exclusions.Count);
            SignalRetrospectiveAblation.WriteReport(root, ablationReport);
            output.WriteLine($"quality-replay ablation complete; manifestSha256={ablationReport.ComputedManifestSha256}; mTotal={ablationReport.TotalTrials}; cells={catalog.Count}; observations={observations.Count}; same-frozen-study=true; promotion=UNKNOWN; execution=false");
        }
        else
        {
            SignalRetrospectiveReport.Write(root, runtime, observations, exclusions, catalog.Count);
            output.WriteLine($"quality-replay complete; cells={catalog.Count}; observations={observations.Count}; same-frozen-study=true; promotion=UNKNOWN; execution=false");
        }
        return 0;
    }

    private static void RunCell(PreparedCell cell, SignalRetrospectiveRequest request, SignalOnlyConfiguration baseline,
        SignalQualityStudyPolicy quality, ImmutableValueList<SignalResearchTrial> trials, string root, List<SignalResearchObservation> observations,
        HashSet<string> representatives, TextWriter output, CancellationToken cancellationToken)
    {
        int first = observations.Count;
        if (request.AblationMatrix is { } matrix)
        {
            SignalRetrospectiveAblation.ReplayCell(cell, request, baseline, matrix, observations, cancellationToken);
        }
        else
        {
            ReplayCell(cell, request, baseline, quality, trials, root, observations, cancellationToken, representatives);
        }
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "cell-observations", cell.Period.Name, cell.Symbol, cell.Timeframe + ".json"),
            CoreJsonSerializer.Serialize(observations.Skip(first).ToArray()));
        output.WriteLine($"replayed {cell.Period.Name} {cell.Symbol} {cell.Timeframe}; observations={observations.Count}");
    }

    private static string[] EngineHashes() => new[]
    {
        typeof(SignalRetrospectiveCommand).Assembly.Location,
        typeof(RevisedSignalSetupEvaluator).Assembly.Location,
        typeof(FrozenResearchManifest).Assembly.Location,
        typeof(BinanceArchiveKlines).Assembly.Location
    }.Select(path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant()).ToArray();

    private static void SnapshotEngine(string root)
    {
        string directory = Path.Combine(root, "engine-binaries");
        Directory.CreateDirectory(directory);
        foreach (string path in new[] { typeof(SignalRetrospectiveCommand).Assembly.Location, typeof(RevisedSignalSetupEvaluator).Assembly.Location,
            typeof(FrozenResearchManifest).Assembly.Location, typeof(BinanceArchiveKlines).Assembly.Location })
            File.Copy(path, Path.Combine(directory, Path.GetFileName(path)), overwrite: false);
    }

    private sealed class FrozenArchiveOnlyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidDataException("Frozen resume cannot fetch, replace or invent missing archive inputs.");
    }
}
