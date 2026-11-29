using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public sealed record SignalQualityStudyPolicy(int FormatVersion, string Mode, string StudyVersion,
    MarketRegimePolicy Regime, SignalEconomicsPolicy Economics,
    IReadOnlyDictionary<string, ResearchVenueRules> VenueRules,
    ImmutableValueList<SignalQualityVariant> Variants, int MaximumDecisions, int MaximumReceipts);

public sealed record SignalQualityCell(string Instrument, SetupType Family, string SetupTimeframe,
    string ContextTimeframe, string Variant, MarketRegime Regime, int Opportunities,
    int Ready, int Rejected, int Unknown);

public sealed record SignalQualityStudySummary(string Version, string ConfigurationHash, string PolicyHash,
    string InputReceiptHash, string BaselineJournalHash, int BaselineUniqueSignals, int RepeatedObservations,
    int Decisions, int Ready, int Rejected, int Unknown, bool AutomaticExecutionAllowed,
    string ComparisonState, ImmutableValueList<string> Unknowns,
    ImmutableValueList<string> DecisionHashes, ImmutableValueList<SignalQualityCell> Cells);

/// <summary>Offline sidecar. Reads existing inputs/journals; cannot open a socket or initialize trading state.</summary>
public static class SignalQualityStudyCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        if (args.Length != 8 || args[0] != "signal-only" || args[1] != "quality-study"
            || args[2] != "--config" || args[4] != "--policy" || args[6] != "--output"
            || args.Any(string.IsNullOrWhiteSpace))
        {
            error.WriteLine("Usage: signal-only quality-study --config <baseline-public.json> --policy <quality-policy.json> --output <isolated-directory>");
            return 2;
        }
        try
        {
            SignalOnlyConfiguration configuration = SignalOnlyConfiguration.Load(args[3]);
            SignalQualityStudyPolicy policy = CoreJsonSerializer.Deserialize<SignalQualityStudyPolicy>(File.ReadAllText(args[5]));
            Validate(policy);
            string destination = Path.GetFullPath(args[7]);
            string inputs = Path.GetFullPath(configuration.InputLedgerPath);
            string journalPath = Path.GetFullPath(configuration.SignalJournalPath);
            StringComparison paths = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (destination.Equals(inputs, paths) || destination.Equals(journalPath, paths)
                || File.Exists(destination)) throw new ArgumentException("Output must be a separate directory.");
            using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.OpenReadOnly(inputs);
            using SqliteSignalJournalStore journal = SqliteSignalJournalStore.OpenReadOnly(journalPath);
            using HttpClient http = new(new OfflineHandler());
            BinancePublicRestClient rest = new(http, new BinanceRestOptions(new Uri("https://offline.invalid")), TimeProvider.System);
            string? researchHash = configuration.ResearchStrategies is { } configuredResearch
                ? Hash(CoreJsonSerializer.Serialize(configuredResearch)) : null;
            List<string> decisionHashes = [];
            Dictionary<(string Symbol, SetupType Family, string Setup, string Context, string Variant, MarketRegime Regime),
                (int Ready, int Rejected, int Unknown)> cells = [];
            List<string> receiptHashes = [];
            List<string> baselineHashes = [];
            int baselineCount = 0, repeats = 0, ready = 0, rejected = 0, unknown = 0;
            foreach (string symbol in configuration.Symbols)
            {
                foreach (SignalOnlyTimeframeProfile profile in configuration.ProfilesForSymbol(symbol))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string timeframe = profile.Profile.Setup!.Timeframe!;
                    string profileHash = SignalOnlyInstrumentConsumer.ComputeConfiguredProfileHash(profile.Profile,
                        configuration.MultiLanePolicy, configuration.ResearchStrategies, configuration.PriceLevelsPolicy,
                        configuration.DonchianFlowPolicy);
                    string streamId = SignalOnlyStreamId.For(symbol, timeframe);
                    NativeBarInputLedgerSnapshot intake = ledger.ReadBounded(streamId, policy.MaximumReceipts);
                    SignalJournalSnapshot saved = journal.Read(streamId);
                    NativePublicKlineFeed feed = NativePublicKlineFeed.RestoreFromSnapshot(rest, symbol, profile.Profile, intake);
                    Dictionary<string, NativeBarInputLedgerReceipt> accepted = new(StringComparer.Ordinal);
                    foreach (NativeBarInputLedgerReceipt item in intake.Receipts)
                        if (item.Status == NativeBarInputReceiptStatus.Accepted && item.EventId is { } id) accepted.Add(id, item);
                    receiptHashes.Add(Hash(CoreJsonSerializer.Serialize(intake)));
                    baselineHashes.Add(Hash(CoreJsonSerializer.Serialize(saved)));
                    baselineCount += saved.Signals.Count;
                    repeats += saved.ScenarioEvents.Count(item => item.Kind == SignalScenarioEventKind.Continued);
                    Dictionary<string, List<SignalJournalSignal>> byBar = new(StringComparer.Ordinal);
                    foreach (SignalJournalSignal candidate in saved.Signals)
                    {
                        string eventId = candidate.Signal.ReferencePrice.EventId;
                        if (!byBar.TryGetValue(eventId, out List<SignalJournalSignal>? group)) byBar.Add(eventId, group = []);
                        group.Add(candidate);
                    }
                    MarketRegimeSnapshot localRegime = MarketRegimeSnapshot.Initial(new(symbol), timeframe, policy.Regime);
                    string contextTimeframe = profile.Profile.Context!.Timeframe!;
                    MarketRegimeSnapshot higherRegime = MarketRegimeSnapshot.Initial(new(symbol), contextTimeframe, policy.Regime);
                    HashSet<string> found = new(StringComparer.Ordinal);
                    foreach (NativeBarInputLedgerReceipt receipt in intake.Receipts)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (receipt.TriggerEventId is null) continue;
                        NativePublicKlineEvaluation? evaluation = feed.ReplayDurableReceipt(receipt).Update.Evaluation;
                        if (evaluation is null) continue;
                        PriceContextFeatureResult context = evaluation.LaneA.PriceContext;
                        MarketStructureEvidence local = MarketStructureEvaluator.Evaluate(
                            PriceContextFeatureCalculator.CalculateStructureTimeline(evaluation.Input, context.Cursor, context.Configuration, false));
                        MarketStructureEvidence higher = MarketStructureEvaluator.Evaluate(
                            PriceContextFeatureCalculator.CalculateStructureTimeline(evaluation.Input, context.Cursor, context.Configuration, true));
                        localRegime = Advance(localRegime, local, policy.Regime);
                        higherRegime = Advance(higherRegime, higher, policy.Regime);
                        if (!byBar.TryGetValue(receipt.TriggerEventId, out List<SignalJournalSignal>? candidates)) continue;
                        foreach (SignalJournalSignal candidate in candidates)
                        {
                            ValidateCandidate(candidate, evaluation, accepted, profileHash, profile.Profile.ProfileVersion!);
                            found.Add(candidate.Signal.Identity.SignalId);
                            SignalResearchStrategyCandidate? tracedCandidate = null;
                            ImmutableValueList<SignalIndicatorPoint> trace = configuration.ResearchStrategies is { } research
                                ? SignalResearchStrategyEvaluator.TraceIndicators(context, research, candidate.Signal.Identity.Family, out tracedCandidate) : new([]);
                            SignalSetupDetection? detection = ReconstructDetection(candidate.Signal, evaluation,
                                configuration.ResearchStrategies, researchHash, tracedCandidate);
                            if (configuration.DonchianFlowPolicy is { } donchian)
                                trace = DonchianFlowSignalEvaluator.TraceIndicators(evaluation.Input.SetupBars, context.Cursor, donchian);
                            ResearchVenueRules rules = policy.VenueRules.TryGetValue(symbol, out ResearchVenueRules? declared)
                                ? declared : new("unknown", null);
                            foreach (SignalQualityVariant variant in policy.Variants)
                            {
                                if (!variant.AppliesTo(candidate.Signal.Identity.Family)) continue;
                                if (decisionHashes.Count >= policy.MaximumDecisions)
                                    throw new InvalidOperationException("Declared decision bound exceeded; no complete study can be reported.");
                                SignalQualityDecision decision = SignalQualityEvaluator.Evaluate(variant,
                                    candidate.Signal, candidate.Evidence, local, higher, localRegime, higherRegime,
                                    trace, policy.Economics, rules, evaluation.ReadinessReasons, true, detection);
                                string json = CoreJsonSerializer.Serialize(decision);
                                WriteImmutable(Path.Combine(destination, decision.DecisionId + ".json"), json);
                                WriteImmutable(Path.Combine(destination, decision.DecisionId + ".svg"), SignalDecisionChartRenderer.Render(decision));
                                WriteImmutable(Path.Combine(destination, decision.DecisionId + ".telegram.txt"), SignalQualityNotificationFormatter.Format(decision));
                                decisionHashes.Add(decision.ContentHash);
                                var key = (symbol, candidate.Signal.Identity.Family, timeframe, contextTimeframe, variant.Version, localRegime.Confirmed);
                                cells.TryGetValue(key, out var counts);
                                cells[key] = (counts.Ready + (decision.Evidence.State == TradePlanState.Ready ? 1 : 0),
                                    counts.Rejected + (decision.Evidence.State == TradePlanState.Rejected ? 1 : 0),
                                    counts.Unknown + (decision.Evidence.State == TradePlanState.Unknown ? 1 : 0));
                                if (decision.Evidence.State == TradePlanState.Ready) ready++;
                                else if (decision.Evidence.State == TradePlanState.Rejected) rejected++;
                                else unknown++;
                            }
                        }
                    }
                    if (found.Count != saved.Signals.Count)
                        throw new InvalidDataException("Some baseline decisions cannot be reconstructed from accepted causal receipts.");
                }
            }
            SignalQualityStudySummary summary = new(policy.StudyVersion, Hash(configuration.ToJson()),
                Hash(CoreJsonSerializer.Serialize(policy)), Hash(CoreJsonSerializer.Serialize(receiptHashes)),
                Hash(CoreJsonSerializer.Serialize(baselineHashes)), baselineCount, repeats,
                decisionHashes.Count, ready, rejected, unknown, false, "UNKNOWN",
                new(["candidate-filter-study-not-an-independent-strategy-backtest",
                    "seven-period-frozen-oos-and-cost-fill-portfolio-acceptance-not-established",
                    "no-profitability-or-promotion-claim"]), new(decisionHashes),
                new(cells.OrderBy(item => item.Key.Symbol, StringComparer.Ordinal)
                    .ThenBy(item => item.Key.Family).ThenBy(item => item.Key.Setup, StringComparer.Ordinal)
                    .ThenBy(item => item.Key.Variant, StringComparer.Ordinal).ThenBy(item => item.Key.Regime)
                    .Select(item => new SignalQualityCell(item.Key.Symbol, item.Key.Family, item.Key.Setup,
                        item.Key.Context, item.Key.Variant, item.Key.Regime,
                        item.Value.Ready + item.Value.Rejected + item.Value.Unknown,
                        item.Value.Ready, item.Value.Rejected, item.Value.Unknown))));
            string result = CoreJsonSerializer.Serialize(summary);
            WriteImmutable(Path.Combine(destination, "study.json"), result);
            output.WriteLine(result);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            error.WriteLine("signal-only quality-study: cancelled; only hash-verified individual artifacts may exist, study is incomplete");
            return 1;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or SqliteException or JsonException
            or ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        {
            error.WriteLine($"signal-only quality-study: unavailable ({exception.GetType().Name}); no execution or transport occurred");
            return 1;
        }
    }

    private static MarketRegimeSnapshot Advance(MarketRegimeSnapshot previous,
        MarketStructureEvidence evidence, MarketRegimePolicy policy)
    {
        // A closed HTF bar counts once even if many setup closes observe it with later cursors.
        if (evidence.Timeline.Frames.Count != 0 && previous.SourceEventId == evidence.Timeline.Frames[^1].Bar.Bar.EventId)
            return previous;
        MarketRegimeTransition next = MarketRegimeProjector.Apply(previous, evidence, policy);
        if (next.Status is MarketRegimeTransitionStatus.Conflict or MarketRegimeTransitionStatus.PolicyMismatch)
            throw new InvalidDataException("Regime replay does not match its partition or input.");
        return next.Snapshot;
    }

    private static SignalSetupDetection? ReconstructDetection(SignalRecord baseline, NativePublicKlineEvaluation evaluation,
        SignalResearchStrategyPolicy? research, string? researchHash, SignalResearchStrategyCandidate? tracedCandidate)
    {
        ScreenerBar? detected = null;
        Direction direction = baseline.Identity.Direction;
        if (baseline.Identity.Family == SetupType.BoundaryRejection
            && baseline.Identity.FamilyAlgorithmVersion == BoundaryRejectionSetupResult.CurrentAlgorithmVersion)
        {
            BoundaryRejectionSetupObservation observation = direction == Direction.Long
                ? evaluation.LaneA.BoundaryRejection.Long : evaluation.LaneA.BoundaryRejection.Short;
            if (observation.IsReady && observation.SignalBar?.Bar.EventId == baseline.ReferencePrice.EventId)
                detected = observation.SignalBar;
        }
        else if (baseline.Identity.Family == SetupType.CenterRetest
            && baseline.Identity.FamilyAlgorithmVersion == CenterRetestSetupResult.CurrentAlgorithmVersion)
        {
            CenterRetestSetupObservation observation = direction == Direction.Long
                ? evaluation.LaneA.CenterRetest.Long : evaluation.LaneA.CenterRetest.Short;
            if (observation.IsReady && observation.SignalBar?.Bar.EventId == baseline.ReferencePrice.EventId)
                detected = observation.SignalBar;
        }
        else if (baseline.Identity.Family == SetupType.DonchianFlowBreakout
            && baseline.Identity.FamilyAlgorithmVersion == DonchianFlowSignalPolicy.AlgorithmVersion)
        {
            // The pinned journal confirms this close-only detector; the prior channel anchor is not detection.
            detected = evaluation.Input.SetupBars.FirstOrDefault(bar => bar.Bar.EventId == baseline.ReferencePrice.EventId
                && bar.IsEligible(evaluation.LaneA.PriceContext.Cursor));
        }
        else if (research is not null)
        {
            SignalResearchStrategyCandidate? candidate = tracedCandidate;
            if (baseline.Identity.Family is SetupType.FailedBreakoutReclaim or SetupType.BreakoutRetestContinuation
                or SetupType.VolatilityCompressionExpansion)
                candidate = SignalResearchStrategyEvaluator.Evaluate(evaluation.LaneA.PriceContext, research).Candidates
                    .SingleOrDefault(item => item.Family == baseline.Identity.Family && item.Direction == direction);
            if (candidate is not null && candidate.Direction == direction
                && baseline.Identity.FamilyAlgorithmVersion == $"{candidate.AlgorithmVersion}:{researchHash}"
                && candidate.AnchorBar.Bar.EventId == baseline.Identity.SetupEventId
                && candidate.SignalBar.Bar.EventId == baseline.ReferencePrice.EventId)
                detected = candidate.SetupDetectionBar;
        }
        return detected is null ? null : SignalSetupDetection.Capture(detected);
    }

    private static void ValidateCandidate(SignalJournalSignal candidate, NativePublicKlineEvaluation evaluation,
        Dictionary<string, NativeBarInputLedgerReceipt> accepted, string profileHash, string profileVersion)
    {
        if (candidate.Evidence.Provenance.ProfileConfigurationHash != profileHash
            || candidate.Signal.Identity.ProfileVersion != profileVersion)
            throw new InvalidDataException("The study profile differs from the pinned baseline calculation settings.");
        if (candidate.Evidence.Provenance.DecisionCut != evaluation.LaneA.PriceContext.Cursor
            || candidate.Signal.ReferencePrice.EventId != evaluation.TriggerRevision.Identity.EventId
            || candidate.Signal.ReferencePrice.Price != evaluation.TriggerRevision.CoreBar.Close)
            throw new InvalidDataException("The reconstructed decision cut or reference differs from committed evidence.");
        foreach (SignalInputReference reference in candidate.Evidence.Provenance.InputReferences)
            if (!accepted.TryGetValue(reference.EventId, out NativeBarInputLedgerReceipt? source)
                || source.RevisionHash != reference.PayloadHash || source.IntakeSequence != reference.StableSequence)
                throw new InvalidDataException("A baseline decision refers to different source provenance.");
    }

    private static void Validate(SignalQualityStudyPolicy policy)
    {
        if (policy.FormatVersion != 1 || policy.Mode != "isolated-shadow-research"
            || string.IsNullOrWhiteSpace(policy.StudyVersion) || policy.MaximumDecisions <= 0 || policy.MaximumReceipts <= 0
            || policy.Variants is null || policy.Variants.Count == 0
            || policy.Variants.Any(item => item is null || string.IsNullOrWhiteSpace(item.Version) || !Enum.IsDefined(item.Hypothesis))
            || policy.Variants.Select(item => item.Version).Distinct(StringComparer.Ordinal).Count() != policy.Variants.Count
            || policy.VenueRules is null || policy.Regime is null || policy.Economics is null)
            throw new ArgumentException("Invalid isolated study policy.");
    }

    internal static void WriteImmutable(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        if (File.Exists(path))
        {
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException("An immutable research artifact differs from the replay.");
            return;
        }
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Network access is forbidden in an offline quality study.");
    }
}
