using System.Globalization;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public sealed record SignalStatisticsRequest(string Version, string JournalPath, string? DeliveryPath,
    ImmutableValueList<string> Streams, string OutcomeDirectory, UtcTimestamp AsOf, SignalValidationCost? Cost = null,
    ImmutableValueList<string>? QualityDecisionPaths = null);
public sealed record SignalStatisticsRow(string SignalId, string RecordHash, string EvidenceHash, string Instrument,
    string Strategy, string Timeframe, Direction Direction, UtcTimestamp FormedAt, DateTimeOffset? ApiAcknowledgedAt,
    string LifecycleState, string OutcomeState, decimal? ReferenceReturn, decimal? ModeledNetReturnPercent, string? OutcomeHash,
    SignalPriceLevels? OriginalLevels, ImmutableValueList<SignalScenarioEvent> Changes, MarketRegime? Regime,
    string? QualityEvidenceHash, StructuralTradePlan? SavedStructuralPlan);

/// <summary>Projection of the existing journals. It never creates deliveries, observations or a second mutable ledger.</summary>
public static partial class SignalStatisticsCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length != 6 || args[0] != "signal-only" || args[1] != "signal-statistics"
            || args[2] != "--request" || args[4] != "--output")
        { error.WriteLine("Usage: signal-only signal-statistics --request <read-only-journals.json> --output <new-directory>"); return 2; }
        try
        {
            if (new FileInfo(args[3]).Length > 1024 * 1024) throw new InvalidDataException("Request exceeds 1 MiB.");
            SignalStatisticsRequest request = CoreJsonSerializer.Deserialize<SignalStatisticsRequest>(File.ReadAllText(args[3]));
            if (request.Version != "signal-journal-statistics-v1" || request.Streams.Count is < 1 or > 100
                || request.Streams.Distinct(StringComparer.Ordinal).Count() != request.Streams.Count)
                throw new ArgumentException("Explicit bounded journal stream selection required.");
            string root = Path.GetFullPath(args[5]);
            if (File.Exists(root) || Directory.Exists(root)) throw new ArgumentException("A new report directory is required.");
            IReadOnlyList<SignalObservedOutcome> outcomes = SignalOutcomeJournal.ReadAll(request.OutcomeDirectory);
            if (outcomes.Count > 100_000) throw new InvalidDataException("Outcome budget exceeded.");
            Dictionary<string, SignalQualityDecision> quality = ReadQuality(request.QualityDecisionPaths);
            List<SignalStatisticsRow> result = [];
            using SqliteSignalJournalStore journal = SqliteSignalJournalStore.OpenReadOnly(request.JournalPath);
            foreach (string stream in request.Streams)
            {
                SignalJournalSnapshot snapshot = journal.Read(stream);
                ImmutableValueList<SignalOutboxDeliverySnapshot> delivery = request.DeliveryPath is null ? new([])
                    : SqliteSignalOutboxDeliveryStore.ReadReadOnly(request.DeliveryPath, stream);
                result.AddRange(Project(snapshot, delivery, outcomes, request.AsOf.Value, request.Cost, quality));
                if (result.Count > 100_000) throw new InvalidDataException("Signal budget exceeded.");
            }
            Directory.CreateDirectory(root);
            Write("request.json", request);
            Write("signals.json", result);
            Write("report.json", new
            {
                Version = request.Version,
                request.AsOf,
                Signals = result.Count,
                Published = result.Count(row => row.ApiAcknowledgedAt is not null),
                PublicationMeaning = "Telegram-API-acknowledgment-not-human-read-or-observed-fill",
                Groups = Groups(result).ToArray(),
                CostScenario = request.Cost,
                ActualAccountPnl = (decimal?)null,
                RegimeBasis = "only-hash-bound-saved-Core-quality-evidence;absent-is-UNKNOWN",
                LifecycleBasis = "last-committed-scenario-events;not-current-market-freshness-or-user-position-state",
                AutomaticExecutionAllowed = false
            });
            output.WriteLine($"signal-statistics: signals={result.Count}; published={result.Count(row => row.ApiAcknowledgedAt is not null)}; account-PnL=UNKNOWN");
            return 0;
            void Write<T>(string name, T value) => SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, name), CoreJsonSerializer.Serialize(value));
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        { error.WriteLine("signal-statistics: " + exception.Message); return 2; }
    }

    public static ImmutableValueList<SignalStatisticsRow> Project(SignalJournalSnapshot journal,
        IReadOnlyList<SignalOutboxDeliverySnapshot> deliveries, IReadOnlyList<SignalObservedOutcome> outcomes, DateTimeOffset asOf,
        SignalValidationCost? cost = null, IReadOnlyDictionary<string, SignalQualityDecision>? quality = null)
    {
        List<SignalStatisticsRow> result = [];
        foreach (SignalJournalSignal stored in journal.Signals)
        {
            SignalRecord signal = stored.Signal;
            if (signal.DecisionAt.Value > asOf) continue;
            string id = signal.Identity.SignalId;
            SignalScenarioEvent[] events = journal.ScenarioEvents.Where(item => item.SignalId == id && item.AvailabilityTime.Value <= asOf).ToArray();
            HashSet<string> alertOutbox = journal.Outbox.Where(item => item.ScenarioEvent.SignalId == id
                && item.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated).Select(item => item.OutboxId).ToHashSet(StringComparer.Ordinal);
            DateTimeOffset? published = null;
            foreach (SignalOutboxDeliverySnapshot delivery in deliveries.Where(item => alertOutbox.Contains(item.OutboxId)))
            {
                SignalJournalOutboxItem bound = journal.Outbox.Single(item => item.OutboxId == delivery.OutboxId);
                if (delivery.SignalId != id || delivery.SignalRecordHash != signal.RecordHash || delivery.PayloadHash != bound.PayloadHash)
                    throw new InvalidDataException("Delivery does not bind the original committed signal.");
                foreach (SignalDeliveryReceipt receipt in delivery.Receipts)
                    if (receipt.Channel == SignalDeliveryChannel.Telegram && receipt.Status == SignalDeliveryStatus.Acknowledged
                        && receipt.OccurredAt.Value <= asOf && (published is null || receipt.OccurredAt.Value < published))
                        published = receipt.OccurredAt.Value;
            }
            SignalObservedOutcome[] eligible = outcomes.Where(item => item.SignalId == id
                && item.Clock == SignalObservationClock.ChannelPublished && item.Boundary == published && published is not null
                && StringComparer.Ordinal.Equals(item.Channel, "telegram")
                && item.EffectiveEnd <= asOf).ToArray();
            foreach (SignalObservedOutcome outcome in eligible)
                if (outcome.SignalRecordHash != signal.RecordHash || outcome.EvidenceRecordHash != stored.Evidence.RecordHash)
                    throw new InvalidDataException("Outcome differs from committed signal/evidence.");
            if (eligible.Length > 1) throw new InvalidDataException("Select one published outcome policy/horizon; arbitrary last-outcome selection is forbidden.");
            SignalObservedOutcome? observed = eligible.SingleOrDefault();
            SignalQualityDecision? decision = quality?.GetValueOrDefault(id);
            if (decision is not null && (decision.Evidence.Baseline.RecordHash != signal.RecordHash
                || decision.Evidence.BaselineEvidence.RecordHash != stored.Evidence.RecordHash))
                throw new InvalidDataException("Saved quality evidence does not bind the committed signal.");
            SignalScenarioEvent? terminal = events.LastOrDefault(item => item.Kind is SignalScenarioEventKind.Expired or SignalScenarioEventKind.Canceled);
            string lifecycle = terminal?.Kind.ToString() ?? "Active";
            string state = published is null ? "Unpublished" : observed is null ? "Unresolved" : observed.Passage == SignalPassage.Ambiguous
                ? "Ambiguous" : observed.State.ToString() + "/" + observed.Passage;
            result.Add(new(id, signal.RecordHash, stored.Evidence.RecordHash, signal.Identity.InstrumentId.Value,
                signal.Identity.FamilyAlgorithmVersion, signal.Identity.SetupTimeframe, signal.Identity.Direction, signal.DecisionAt,
                published, lifecycle, state,
                observed?.State == SignalObservationState.Complete && observed.Passage is not (SignalPassage.Ambiguous or SignalPassage.Unknown) ? observed.SignedReturn : null,
                cost is null || observed?.State != SignalObservationState.Complete || observed.Passage is SignalPassage.Ambiguous or SignalPassage.Unknown
                    ? null : SignalValidationAnalysis.ModeledNet(signal.Identity.Direction, observed.SignedReturn * 100m, cost),
                observed?.CanonicalHash, signal.PriceLevels, new(events), decision?.Evidence.LocalRegime.Confirmed,
                decision?.ContentHash, decision?.Evidence.Plan));
        }
        return new(result);
    }

    private static IEnumerable<object> Groups(List<SignalStatisticsRow> rows)
    {
        foreach (var scope in new (string Name, Func<SignalStatisticsRow, string> Key)[]
        {
            ("day", row => Clock(row).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("week", row => ISOWeek.GetYear(Clock(row).UtcDateTime) + "-W" + ISOWeek.GetWeekOfYear(Clock(row).UtcDateTime).ToString("D2", CultureInfo.InvariantCulture)),
            ("month", row => Clock(row).ToString("yyyy-MM", CultureInfo.InvariantCulture)),
            ("strategy", row => row.Strategy), ("instrument", row => row.Instrument), ("direction", row => row.Direction.ToString()),
            ("regime", row => row.Regime?.ToString() ?? "UNKNOWN-not-in-baseline-journal")
        })
            foreach (var group in rows.GroupBy(scope.Key).OrderBy(group => group.Key, StringComparer.Ordinal))
                yield return new
                {
                    Scope = scope.Name,
                    Dimension = group.Key,
                    Signals = group.Count(),
                    Published = group.Count(row => row.ApiAcknowledgedAt is not null),
                    States = group.GroupBy(row => row.OutcomeState).ToDictionary(item => item.Key, item => item.Count()),
                    Lifecycle = group.GroupBy(row => row.LifecycleState).ToDictionary(item => item.Key, item => item.Count()),
                    CompleteReferenceOutcomes = group.Count(row => row.ReferenceReturn is not null),
                    MeanReferenceReturn = group.Where(row => row.ReferenceReturn is not null).Select(row => row.ReferenceReturn).DefaultIfEmpty().Average(),
                    MeanModeledNetReturnPercent = group.Where(row => row.ModeledNetReturnPercent is not null).Select(row => row.ModeledNetReturnPercent).DefaultIfEmpty().Average()
                };
        static DateTimeOffset Clock(SignalStatisticsRow row) => row.ApiAcknowledgedAt ?? row.FormedAt.Value;
    }
}
