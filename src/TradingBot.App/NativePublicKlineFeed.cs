using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;
namespace TradingBot.App;

/// <summary>One close-driven evaluation over the immutable causal input cut.</summary>
public sealed record NativePublicKlineEvaluation
{
    public BinanceKlineAcceptedRevision TriggerRevision { get; }

    public long IntakeSequence { get; }

    public PriceContextFeatureInput Input { get; }

    public LaneASignalEvaluationResult LaneA { get; }

    public string? HtfCutEventId { get; }

    public UtcTimestamp? HtfCutTime { get; }

    public ImmutableValueList<string> ReadinessReasons { get; }

    public bool IsReady => ReadinessReasons.Count == 0;

    public NativePublicKlineEvaluation(BinanceKlineAcceptedRevision triggerRevision,
        long intakeSequence, PriceContextFeatureInput input,
        LaneASignalEvaluationResult laneA, string? htfCutEventId,
        UtcTimestamp? htfCutTime, IEnumerable<string> readinessReasons)
    {
        ArgumentNullException.ThrowIfNull(triggerRevision);
        ArgumentOutOfRangeException.ThrowIfNegative(intakeSequence);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(laneA);
        ArgumentNullException.ThrowIfNull(readinessReasons);
        if ((htfCutEventId is null) != (htfCutTime is null))
        {
            throw new ArgumentException("HTF cut identity and time must be present together.");
        }

        TriggerRevision = triggerRevision;
        IntakeSequence = intakeSequence;
        Input = input;
        LaneA = laneA;
        HtfCutEventId = htfCutEventId;
        HtfCutTime = htfCutTime;
        ReadinessReasons = new ImmutableValueList<string>(readinessReasons
            .Where(static reason => !string.IsNullOrWhiteSpace(reason))
            .Distinct(StringComparer.Ordinal).OrderBy(static reason => reason,
                StringComparer.Ordinal));
    }
}

/// <summary>Result for one REST or public WebSocket kline intake.</summary>
public sealed record NativePublicKlineFeedUpdate(
    BinanceKlineIngestionStatus Status,
    BinanceKlineIdentity? Identity,
    NativePublicKlineEvaluation? Evaluation,
    string? DiagnosticCode,
    string? DiagnosticMessage);
public sealed record NativePublicKlineFeedReplay(
    string? Symbol,
    BinanceKline? Kline,
    BinanceKlineSourceKind? SourceKind,
    UtcTimestamp? AvailabilityTime,
    NativePublicKlineFeedUpdate Update);

public sealed record NativePublicKlineFeedInput(
    BinanceStreamEnvelope Envelope,
    NativeBarInputLedgerReceipt Receipt,
    NativePublicKlineFeedUpdate Update);

/// <summary>Per-timeframe bounds for a capture's REST history warmup.</summary>
public sealed record NativePublicKlineRestHistoryBudget
{
    public int MaximumPages { get; }

    public int MaximumRows { get; }

    public NativePublicKlineRestHistoryBudget(int maximumPages, int maximumRows)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumPages);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        MaximumPages = maximumPages;
        MaximumRows = maximumRows;
    }
}

/// <summary>
/// Composes existing public Binance REST/WebSocket clients with the native
/// timeframe ingestion boundary. A new evaluation is produced only for a newly
/// accepted closed setup-timeframe input; later data never mutates a committed evaluation.
/// </summary>
public sealed class NativePublicKlineFeed
{
    private const int RestKlinePageLimit = 1500;
    private static readonly JsonSerializerOptions LedgerJsonOptions = CreateLedgerJsonOptions();

    private sealed record LedgerKlinePayload
    {
        public int FormatVersion { get; }

        public string? Symbol { get; }

        public BinanceKline? Kline { get; }

        public BinanceKlineSourceMetadata? SourceMetadata { get; }

        [JsonConstructor]
        public LedgerKlinePayload(int formatVersion, string? symbol, BinanceKline? kline,
            BinanceKlineSourceMetadata? sourceMetadata)
        {
            FormatVersion = formatVersion;
            Symbol = symbol;
            Kline = kline;
            SourceMetadata = sourceMetadata;
        }
    }

    private readonly string _symbol;
    private readonly string _sourceId;
    private readonly PublicSignalProfileConfiguration _profile;
    private readonly IBinancePublicRestClient _restClient;
    private readonly TimeProvider _timeProvider;
    private readonly SqliteNativeBarInputLedger? _ledger;
    private readonly NativePublicKlineRestHistoryBudget? _setupHistoryBudget;
    private readonly NativePublicKlineRestHistoryBudget? _contextHistoryBudget;
    private readonly bool _setupOnly;
    private readonly Dictionary<string, BinanceKlineAcceptedRevision> _acceptedRevisions =
        new(StringComparer.Ordinal);
    private readonly SortedDictionary<long, ScreenerBar> _setupBars = [];
    private readonly SortedDictionary<long, ScreenerBar> _contextBars = [];
    private readonly List<string> _streamDiagnostics = [];
    private readonly HashSet<string> _unresolvedStreamDiagnostics = new(StringComparer.Ordinal);
    private long _nextIntakeSequence;
    private DateTimeOffset? _lastCommittedSetupEventTime;
    private NativeBarInputLedgerReceipt? _lastIntakeReceipt;
    private Exception? _ledgerFailure;

    private NativePublicKlineFeed(IBinancePublicRestClient restClient, string symbol,
        PublicSignalProfileConfiguration profile, TimeProvider timeProvider,
        SqliteNativeBarInputLedger? ledger,
        NativePublicKlineRestHistoryBudget? setupHistoryBudget,
        NativePublicKlineRestHistoryBudget? contextHistoryBudget, bool setupOnly = false)
    {
        _restClient = restClient;
        _symbol = symbol.ToUpperInvariant();
        _sourceId = SignalOnlyStreamId.For(_symbol, profile.Setup?.Timeframe ?? "15m");
        _profile = profile;
        _timeProvider = timeProvider;
        _ledger = ledger;
        _setupHistoryBudget = setupHistoryBudget;
        _contextHistoryBudget = contextHistoryBudget;
        _setupOnly = setupOnly;
    }

    public string Symbol => _symbol;

    internal string StreamId => _sourceId;

    internal string SetupTimeframe => _profile.Setup?.Timeframe ?? "15m";

    internal string ContextTimeframe => _profile.Context?.Timeframe ?? "1h";
    internal bool SetupOnly => _setupOnly;


    public UtcTimestamp? SetupHistoryStart => ToTimestamp(_profile.Setup?.HistoryStartUtc);

    public UtcTimestamp? ContextHistoryStart => ToTimestamp(_profile.Context?.HistoryStartUtc);

    public IReadOnlyList<ScreenerBar> SetupHistory => _setupBars.Values.ToArray();

    public IReadOnlyList<ScreenerBar> ContextHistory => _contextBars.Values.ToArray();

    public NativePublicKlineEvaluation? LastEvaluation { get; private set; }

    internal NativePublicKlineEvaluation? CaptureCurrentMarketState()
    {
        ScreenerBar? latest = _setupBars.Values.LastOrDefault();
        return latest is null ? null
            : Evaluate(_acceptedRevisions[latest.Bar.EventId], _nextIntakeSequence,
                new UtcTimestamp(_timeProvider.GetUtcNow()));
    }

    public ImmutableValueList<string> StreamDiagnostics => new(_streamDiagnostics);

    internal bool RequiresStreamRecovery =>
        _unresolvedStreamDiagnostics.Contains("websocket-gap")
        || _unresolvedStreamDiagnostics.Contains("websocket-disconnect")
        || _unresolvedStreamDiagnostics.Contains("websocket-reconnect")
        || _unresolvedStreamDiagnostics.Contains("websocket-stale");

    public int SetupRestPagesRequested { get; private set; }

    public int ContextRestPagesRequested { get; private set; }

    /// <summary>Loads the exact declared REST history before live input is read.</summary>
    public static Task<NativePublicKlineFeed> WarmupAsync(
        IBinancePublicRestClient restClient, string symbol,
        PublicSignalProfileConfiguration profile, TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default) =>
        WarmupAsyncCore(restClient, symbol, profile, timeProvider, null, null, null,
            false, cancellationToken);

    public static Task<NativePublicKlineFeed> WarmupAsync(
        IBinancePublicRestClient restClient, string symbol,
        PublicSignalProfileConfiguration profile, SqliteNativeBarInputLedger ledger,
        TimeProvider? timeProvider = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return WarmupAsyncCore(restClient, symbol, profile, timeProvider, ledger, null,
            null, false, cancellationToken);
    }

    internal static Task<NativePublicKlineFeed> WarmupSetupOnlyAsync(
        IBinancePublicRestClient restClient, string symbol,
        PublicSignalProfileConfiguration profile, SqliteNativeBarInputLedger ledger,
        TimeProvider? timeProvider = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return WarmupAsyncCore(restClient, symbol, profile, timeProvider, ledger, null,
            null, true, cancellationToken);
    }

    /// <summary>Loads history while enforcing per-timeframe REST page and row budgets.</summary>
    public static Task<NativePublicKlineFeed> WarmupBoundedAsync(
        IBinancePublicRestClient restClient, string symbol,
        PublicSignalProfileConfiguration profile, SqliteNativeBarInputLedger ledger,
        NativePublicKlineRestHistoryBudget setupHistoryBudget,
        NativePublicKlineRestHistoryBudget contextHistoryBudget,
        TimeProvider? timeProvider = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(setupHistoryBudget);
        ArgumentNullException.ThrowIfNull(contextHistoryBudget);
        return WarmupAsyncCore(restClient, symbol, profile, timeProvider, ledger,
            setupHistoryBudget, contextHistoryBudget, false, cancellationToken);
    }
    /// <summary>Restores durable input without issuing REST history requests.</summary>
    public static NativePublicKlineFeed RestoreFromLedger(
        IBinancePublicRestClient restClient, string symbol,
        PublicSignalProfileConfiguration profile, SqliteNativeBarInputLedger ledger,
        TimeProvider? timeProvider = null) =>
        RestoreFromLedgerCore(restClient, symbol, profile, ledger, timeProvider, false);

    internal static NativePublicKlineFeed RestoreSetupOnlyFromLedger(
        IBinancePublicRestClient restClient, string symbol,
        PublicSignalProfileConfiguration profile, SqliteNativeBarInputLedger ledger,
        TimeProvider? timeProvider = null) =>
        RestoreFromLedgerCore(restClient, symbol, profile, ledger, timeProvider, true);

    internal static NativePublicKlineFeed RestoreFromSnapshot(IBinancePublicRestClient restClient,
        string symbol, PublicSignalProfileConfiguration profile, NativeBarInputLedgerSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        NativePublicKlineFeed feed = new(restClient, symbol, profile, TimeProvider.System, null, null, null, false);
        feed.RestoreSnapshot(snapshot);
        return feed;
    }

    private static NativePublicKlineFeed RestoreFromLedgerCore(
        IBinancePublicRestClient restClient, string symbol,
        PublicSignalProfileConfiguration profile, SqliteNativeBarInputLedger ledger,
        TimeProvider? timeProvider, bool setupOnly)
    {
        ArgumentNullException.ThrowIfNull(restClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(ledger);

        NativePublicKlineFeed feed = new(restClient, symbol, profile,
            timeProvider ?? TimeProvider.System, ledger, null, null, setupOnly);
        feed.RestoreLedger();
        return feed;
    }


    private static async Task<NativePublicKlineFeed> WarmupAsyncCore(
        IBinancePublicRestClient restClient, string symbol,
        PublicSignalProfileConfiguration profile, TimeProvider? timeProvider,
        SqliteNativeBarInputLedger? ledger,
        NativePublicKlineRestHistoryBudget? setupHistoryBudget,
        NativePublicKlineRestHistoryBudget? contextHistoryBudget,
        bool setupOnly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(restClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(profile);
        TimeProvider clock = timeProvider ?? TimeProvider.System;
        NativePublicKlineFeed feed = new(restClient, symbol, profile, clock, ledger,
            setupHistoryBudget, contextHistoryBudget, setupOnly);
        feed.RestoreLedger();
        DateTimeOffset requestedAt = clock.GetUtcNow();
        await feed.LoadHistoryAsync(profile.Setup, feed.SetupTimeframe, requestedAt,
            feed._setupHistoryBudget, cancellationToken).ConfigureAwait(false);
        if (!setupOnly)
        {
            await feed.LoadHistoryAsync(profile.Context, feed.ContextTimeframe, requestedAt,
                feed._contextHistoryBudget, cancellationToken).ConfigureAwait(false);
        }
        return feed;
    }

    /// <summary>Backfills missing native bars without re-evaluating past inputs.</summary>
    public Task BackfillAsync(CancellationToken cancellationToken = default) =>
        BackfillAsync(scheduledOkx: false, cancellationToken);

    // Only the 1h OKX consumer may call this; context keeps the identical venue and native TF.
    internal bool NeedsScheduledOkxBackfill => _restClient is OkxPublicRestClient && SetupTimeframe == "1h"
        && (RequiresStreamRecovery || !HasCompleteHistory(_timeProvider.GetUtcNow() - OkxClosedBarRecovery.CloseGrace));

    internal async Task BackfillAsync(bool scheduledOkx, CancellationToken cancellationToken)
    {
        if (scheduledOkx && (_restClient is not OkxPublicRestClient || SetupTimeframe != "1h"))
            throw new InvalidOperationException("Scheduled closed-bar recovery requires the existing OKX hourly source.");
        ThrowIfLedgerFailed();
        DateTimeOffset requestedAt = _timeProvider.GetUtcNow();
        DateTimeOffset cut = scheduledOkx ? requestedAt - OkxClosedBarRecovery.CloseGrace : requestedAt;
        await LoadHistoryAsync(_profile.Setup, SetupTimeframe, cut,
            _setupHistoryBudget, scheduledOkx, cancellationToken).ConfigureAwait(false);
        if (!_setupOnly)
        {
            await LoadHistoryAsync(_profile.Context, ContextTimeframe, cut,
                _contextHistoryBudget, scheduledOkx, cancellationToken).ConfigureAwait(false);
        }
        if (HasCompleteHistory(requestedAt))
        {
            _unresolvedStreamDiagnostics.Remove("websocket-gap");
            _unresolvedStreamDiagnostics.Remove("websocket-disconnect");
            _unresolvedStreamDiagnostics.Remove("websocket-reconnect");
            _unresolvedStreamDiagnostics.Remove("websocket-stale");
        }
    }

    internal bool HasCompleteHistoryNow() => HasCompleteHistory(_timeProvider.GetUtcNow());

    private bool HasCompleteHistory(DateTimeOffset now) => HasCompleteCoverage(_profile.Setup, SetupTimeframe, now)
        && (_setupOnly || HasCompleteCoverage(_profile.Context, ContextTimeframe, now));

    private void RestoreLedger()
    {
        if (_ledger is null)
        {
            return;
        }

        RestoreSnapshot(_ledger.Read(_sourceId));
    }

    private void RestoreSnapshot(NativeBarInputLedgerSnapshot snapshot)
    {
        foreach (NativeBarInputLedgerReceipt receipt in snapshot.Receipts)
        {
            LedgerKlinePayload payload = DeserializeLedgerPayload(receipt.PayloadJson);
            if (payload.FormatVersion != 1)
            {
                throw new InvalidDataException("The native kline ledger payload version is unsupported.");
            }

            if (payload.Kline is null || payload.SourceMetadata is null
                || payload.Symbol is null)
            {
                if (receipt.Status is NativeBarInputReceiptStatus.Accepted
                    or NativeBarInputReceiptStatus.Duplicate
                    or NativeBarInputReceiptStatus.Correction)
                {
                    throw new InvalidDataException(
                        "A durable native kline receipt is missing its wire input.");
                }

                if (receipt.Status == NativeBarInputReceiptStatus.Invalid
                    && receipt.DiagnosticCode is not ("bar-not-closed" or "not-kline-event"))
                {
                    AddStreamDiagnostic("native-bar-invalid-input");
                }

                continue;
            }

            BinanceKlineIngestionResult ingestion = Ingest(payload.Symbol, payload.Kline,
                payload.SourceMetadata);
            if (ToLedgerStatus(ingestion.Status) != receipt.Status
                || !StringComparer.Ordinal.Equals(ingestion.Identity.EventId, receipt.EventId)
                || !StringComparer.Ordinal.Equals(ingestion.RevisionHash, receipt.RevisionHash))
            {
                throw new InvalidDataException(
                    "The durable native kline receipt does not match re-evaluated input.");
            }

            if (receipt.Status == NativeBarInputReceiptStatus.Correction)
            {
                AddStreamDiagnostic("native-bar-correction");
            }
            else if (receipt.Status == NativeBarInputReceiptStatus.Invalid
                && receipt.DiagnosticCode is not ("bar-not-closed" or "not-kline-event"))
            {
                AddStreamDiagnostic("native-bar-invalid-input");
            }
        }

        _nextIntakeSequence = snapshot.Checkpoint.LastIntakeSequence;
        _lastCommittedSetupEventTime = snapshot.Checkpoint.LastTriggerEventTime?.Value;
    }

    private static LedgerKlinePayload DeserializeLedgerPayload(string payloadJson)
    {
        try
        {
            return JsonSerializer.Deserialize<LedgerKlinePayload>(payloadJson,
                LedgerJsonOptions) ?? throw new JsonException("The native kline ledger payload is null.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The native kline ledger payload is invalid.", exception);
        }
    }

    /// <summary>Accepts one public WebSocket envelope without timer-driven work.</summary>
    public NativePublicKlineFeedUpdate Accept(BinanceStreamEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ThrowIfLedgerFailed();
        long sequence = ReserveIntakeSequence();
        if (envelope.Payload is not BinanceKlineEvent klineEvent)
        {
            NativePublicKlineFeedUpdate invalid = Invalid(null, "not-kline-event",
                "Only public kline events are accepted.");
            RecordReceipt(sequence, null, null, null, null, invalid.DiagnosticCode,
                invalid.DiagnosticMessage, null);
            return invalid;
        }

        BinanceKline kline = klineEvent.Kline;
        BinanceKlineSourceMetadata source = new(BinanceKlineSourceKind.WebSocket,
            $"{klineEvent.StreamName}:{envelope.SessionId}",
            klineEvent.EventTimeMilliseconds, envelope.ReceiveTime,
            envelope.AvailabilityTime, sequence);
        string expectedStream = kline.Timeframe == SetupTimeframe
            || kline.Timeframe == ContextTimeframe
                ? BinanceSubscription.Kline(_symbol, kline.Timeframe).StreamName
                : string.Empty;
        if (!StringComparer.Ordinal.Equals(klineEvent.Symbol, _symbol)
            || string.IsNullOrEmpty(expectedStream)
            || !StringComparer.Ordinal.Equals(klineEvent.StreamName, expectedStream))
        {
            NativePublicKlineFeedUpdate invalid = Invalid(null, "unexpected-kline-stream",
                "The envelope does not match this symbol's configured native subscriptions.");
            RecordReceipt(sequence, null, null, null, null,
                invalid.DiagnosticCode, invalid.DiagnosticMessage, null);
            AddStreamDiagnostic("native-bar-invalid-input");
            return invalid;
        }

        BinanceKlineIngestionResult ingestion = Ingest(klineEvent.Symbol, kline, source);
        NativePublicKlineEvaluation? evaluation = null;
        string? diagnosticCode = ingestion.Diagnostic?.Code;
        string? diagnosticMessage = ingestion.Diagnostic?.Message;
        if (ingestion.Status == BinanceKlineIngestionStatus.Accepted
            && ingestion.AcceptedRevision is { } revision
            && StringComparer.Ordinal.Equals(kline.Timeframe, SetupTimeframe))
        {
            if (_lastCommittedSetupEventTime is { } committed
                && revision.CoreBar.EventTime.Value <= committed)
            {
                diagnosticCode = "late-primary-input";
                diagnosticMessage = "The accepted setup input is older than an already committed evaluation.";
            }
            else if (SetupHistoryStart is null || ContextHistoryStart is null)
            {
                diagnosticCode = "history-start-unknown";
                diagnosticMessage = "Both native timeframe history starts must be declared before evaluation.";
            }
            else
            {
                evaluation = Evaluate(revision, sequence);
            }
        }

        RecordReceipt(sequence, ingestion, klineEvent.Symbol, kline, source,
            diagnosticCode, diagnosticMessage, evaluation?.TriggerRevision.CoreBar.EventTime);
        RecordIngestionDiagnostic(ingestion);
        if (evaluation is not null)
        {
            LastEvaluation = evaluation;
            _lastCommittedSetupEventTime = evaluation.TriggerRevision.CoreBar.EventTime.Value;
        }

        return new NativePublicKlineFeedUpdate(ingestion.Status, ingestion.Identity,
            evaluation, diagnosticCode, diagnosticMessage);
    }
    /// <summary>Accepts an envelope and returns its exact durable intake receipt.</summary>
    public NativePublicKlineFeedInput AcceptWithReceipt(
        BinanceStreamEnvelope envelope)
    {
        _lastIntakeReceipt = null;
        NativePublicKlineFeedUpdate update = Accept(envelope);
        NativeBarInputLedgerReceipt receipt = _lastIntakeReceipt
            ?? throw new InvalidOperationException(
                "The native public feed did not persist its intake receipt.");
        return new NativePublicKlineFeedInput(envelope, receipt, update);
    }

    /// <summary>Re-evaluates one persisted trigger at its original causal sequence.</summary>
    public NativePublicKlineFeedReplay ReplayDurableReceipt(
        NativeBarInputLedgerReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        LedgerKlinePayload payload = DeserializeLedgerPayload(receipt.PayloadJson);
        if (payload.Kline is null || payload.Symbol is null
            || payload.SourceMetadata is null)
        {
            return new NativePublicKlineFeedReplay(null, null, null, null,
                new NativePublicKlineFeedUpdate(ToIngestionStatus(receipt.Status),
                    null, null, receipt.DiagnosticCode, receipt.DiagnosticMessage));
        }

        BinanceKlineIdentity identity = BinanceKlineIdentity.Create(payload.Symbol,
            payload.Kline.Timeframe, payload.Kline.OpenTimeMilliseconds);
        if (!StringComparer.Ordinal.Equals(receipt.EventId, identity.EventId))
        {
            throw new InvalidDataException(
                "The durable public kline receipt has a mismatched event identity.");
        }

        NativePublicKlineEvaluation? evaluation = null;
        if (receipt.TriggerEventId is not null)
        {
            if (!StringComparer.Ordinal.Equals(receipt.TriggerEventId, identity.EventId)
                || receipt.TriggerEventTime is null
                || !_acceptedRevisions.TryGetValue(identity.EventId,
                    out BinanceKlineAcceptedRevision? revision)
                || !StringComparer.Ordinal.Equals(revision.RevisionHash,
                    receipt.RevisionHash))
            {
                throw new InvalidDataException(
                    "The durable public trigger does not match its restored revision.");
            }

            evaluation = Evaluate(revision, receipt.IntakeSequence);
            if (evaluation.TriggerRevision.CoreBar.EventTime != receipt.TriggerEventTime)
            {
                throw new InvalidDataException(
                    "The restored public trigger changed its causal event time.");
            }
        }

        return new NativePublicKlineFeedReplay(payload.Symbol, payload.Kline,
            payload.SourceMetadata.Kind, payload.SourceMetadata.AvailabilityTime,
            new NativePublicKlineFeedUpdate(ToIngestionStatus(receipt.Status),
                identity, evaluation, receipt.DiagnosticCode, receipt.DiagnosticMessage));
    }

    /// <summary>Recovery diagnostics use saved availability and closed-bar cuts, never pretend historical REST is live/PIT.</summary>
    internal NativePublicKlineFeedReplay ReplayHistoricalReceipt(NativeBarInputLedgerReceipt receipt)
    {
        NativePublicKlineFeedReplay replay = ReplayDurableReceipt(receipt);
        if (replay.SourceKind != BinanceKlineSourceKind.Rest || replay.Kline is not { IsClosed: true } kline
            || kline.Timeframe != SetupTimeframe || receipt.Status != NativeBarInputReceiptStatus.Accepted
            || receipt.EventId is null || !_acceptedRevisions.TryGetValue(receipt.EventId, out BinanceKlineAcceptedRevision? revision))
            return replay;
        return replay with
        {
            Update = replay.Update with
            {
                Evaluation = Evaluate(revision, _nextIntakeSequence, new UtcTimestamp(_timeProvider.GetUtcNow()))
            }
        };
    }


    /// <summary>
    /// Reads both native public streams through the existing reconnecting Binance
    /// client and yields every intake result. Open klines are rejected by the
    /// same timeframe-aware ingestion boundary as direct callers.
    /// </summary>
    public async IAsyncEnumerable<NativePublicKlineFeedUpdate> ReadAsync(
        BinanceMarketWebSocketClient marketClient,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (BinanceStreamEnvelope envelope in ReadEnvelopesAsync(marketClient,
            cancellationToken).ConfigureAwait(false))
        {
            yield return Accept(envelope);
        }
    }

    /// <summary>
    /// Reads the same native public subscriptions as <see cref="ReadAsync"/> but
    /// returns the original envelope so a serial consumer can persist its causal
    /// identity beside the feed evaluation.
    /// </summary>
    public async IAsyncEnumerable<BinanceStreamEnvelope> ReadEnvelopesAsync(
        BinanceMarketWebSocketClient marketClient,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(marketClient);
        marketClient.Diagnostic += OnStreamDiagnostic;
        try
        {
            BinanceSubscription[] subscriptions = _setupOnly
                ? [BinanceSubscription.Kline(_symbol, SetupTimeframe)]
                : [BinanceSubscription.Kline(_symbol, SetupTimeframe),
                    BinanceSubscription.Kline(_symbol, ContextTimeframe)];
            await foreach (BinanceStreamEnvelope envelope in marketClient
                .ReadAsync(subscriptions, cancellationToken).ConfigureAwait(false))
            {
                yield return envelope;
            }
        }
        finally
        {
            marketClient.Diagnostic -= OnStreamDiagnostic;
        }
    }

    private Task LoadHistoryAsync(PublicSignalTimeframeConfiguration? timeframe,
        string expectedTimeframe, DateTimeOffset requestedAt,
        NativePublicKlineRestHistoryBudget? budget, CancellationToken cancellationToken) =>
        LoadHistoryAsync(timeframe, expectedTimeframe, requestedAt, budget, singleScheduledPage: false, cancellationToken);

    private async Task LoadHistoryAsync(PublicSignalTimeframeConfiguration? timeframe,
        string expectedTimeframe, DateTimeOffset requestedAt,
        NativePublicKlineRestHistoryBudget? budget, bool singleScheduledPage, CancellationToken cancellationToken)
    {
        if (timeframe?.HistoryStartUtc is not { } historyStart
            || timeframe.Timeframe is not { } declaredTimeframe
            || !StringComparer.Ordinal.Equals(declaredTimeframe, expectedTimeframe)
            || timeframe.Source != PublicSignalDataSource.BinanceUsdMNativeKlines)
        {
            return;
        }

        ThrowIfLedgerFailed();
        long interval = IntervalMilliseconds(expectedTimeframe);
        long startMilliseconds = historyStart.ToUnixTimeMilliseconds();
        if (startMilliseconds < 0 || startMilliseconds % interval != 0)
        {
            AddStreamDiagnostic($"history-start-off-utc-grid:{Role(expectedTimeframe)}");
            return;
        }

        long latestClosedOpen = LatestClosedOpen(requestedAt, interval);
        long? missingOpen = FindFirstMissingOpen(HistoryFor(expectedTimeframe).Keys,
            startMilliseconds, latestClosedOpen, interval);
        if (missingOpen is null)
        {
            return;
        }

        // Keep the historical stream/event identity, but record the actual REST venue for new receipts.
        string restSource = _restClient is OkxPublicRestClient ? "okx-usdt-swap-rest" : "binance-usdm-rest";
        DateTimeOffset pageStart = DateTimeOffset.FromUnixTimeMilliseconds(missingOpen.Value);
        int pagesRequested = 0;
        int rowsRequested = 0;
        long requestedAtMilliseconds = requestedAt.ToUnixTimeMilliseconds();
        while (pageStart < requestedAt)
        {
            int pageLimit = singleScheduledPage ? OkxClosedBarRecovery.MaximumPageRows : RestKlinePageLimit;
            if (budget is not null)
            {
                if (pagesRequested >= budget.MaximumPages)
                {
                    throw new InvalidOperationException(
                        $"The {expectedTimeframe} REST page budget was exhausted before history was complete.");
                }

                int remainingRows = budget.MaximumRows - rowsRequested;
                if (remainingRows <= 0)
                {
                    throw new InvalidOperationException(
                        $"The {expectedTimeframe} REST row budget was exhausted before history was complete.");
                }

                pageLimit = Math.Min(pageLimit, remainingRows);
            }

            DateTimeOffset pageThrough = singleScheduledPage
                ? DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(requestedAtMilliseconds,
                    checked(pageStart.ToUnixTimeMilliseconds() + pageLimit * interval - 1)))
                : requestedAt;
            IReadOnlyList<BinanceKline> page;
            for (int attempt = 0; ; attempt++)
            {
                if (expectedTimeframe == SetupTimeframe)
                {
                    SetupRestPagesRequested = checked(SetupRestPagesRequested + 1);
                }
                else
                {
                    ContextRestPagesRequested = checked(ContextRestPagesRequested + 1);
                }

                try
                {
                    page = singleScheduledPage
                        ? await ((OkxPublicRestClient)_restClient).GetScheduledClosedKlinesAsync(_symbol,
                            expectedTimeframe, pageLimit, pageStart, pageThrough, cancellationToken).ConfigureAwait(false)
                        : await _restClient.GetKlinesAsync(_symbol, expectedTimeframe, pageLimit,
                            pageStart, pageThrough, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (OperationCanceledException) when (!singleScheduledPage && budget is null
                    && !cancellationToken.IsCancellationRequested && attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromSeconds(attempt + 1), cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            if (budget is not null)
            {
                pagesRequested = checked(pagesRequested + 1);
                if (page.Count > pageLimit)
                {
                    throw new InvalidDataException(
                        $"The {expectedTimeframe} REST response exceeded its requested row limit.");
                }

                rowsRequested = checked(rowsRequested + page.Count);
                if (page.Any(kline => kline.OpenTimeMilliseconds < startMilliseconds
                    || kline.OpenTimeMilliseconds > requestedAtMilliseconds))
                {
                    throw new InvalidDataException(
                        $"The {expectedTimeframe} REST response escaped its declared time window.");
                }
            }

            if (page.Count == 0)
            {
                break;
            }

            if (singleScheduledPage && (page.Count > pageLimit
                || page.Select(static kline => kline.OpenTimeMilliseconds).Distinct().Count() != page.Count
                || page.Any(kline => kline.Timeframe != expectedTimeframe
                    || kline.OpenTimeMilliseconds < pageStart.ToUnixTimeMilliseconds()
                    || kline.OpenTimeMilliseconds > pageThrough.ToUnixTimeMilliseconds()
                    || kline.OpenTimeMilliseconds % interval != 0
                    || kline.CloseTimeMilliseconds != checked(kline.OpenTimeMilliseconds + interval - 1))))
                throw new InvalidDataException("Scheduled OKX recovery escaped its native range.");

            DateTimeOffset receivedAt = _timeProvider.GetUtcNow();
            long nextOpen = pageStart.ToUnixTimeMilliseconds();
            foreach (BinanceKline kline in page.OrderBy(static item =>
                         item.OpenTimeMilliseconds))
            {
                if (singleScheduledPage)
                {
                    // Recover only the missing prefix. Never reach across a hole, replace a
                    // committed WS bar, or report an unconfirmed/next-boundary bar as recovered.
                    while (nextOpen < kline.OpenTimeMilliseconds && HistoryFor(expectedTimeframe).ContainsKey(nextOpen))
                        nextOpen = checked(nextOpen + interval);
                    if (kline.OpenTimeMilliseconds != nextOpen || !kline.IsClosed
                        || kline.CloseTimeMilliseconds >= requestedAtMilliseconds) break;
                    nextOpen = checked(nextOpen + interval);
                    if (HistoryFor(expectedTimeframe).ContainsKey(kline.OpenTimeMilliseconds)) continue;
                }
                else if (!kline.IsClosed || kline.CloseTimeMilliseconds > requestedAtMilliseconds) continue;

                long sequence = ReserveIntakeSequence();
                UtcTimestamp observedAt = new(receivedAt);
                BinanceKlineSourceMetadata source = new(BinanceKlineSourceKind.Rest,
                    $"{restSource}:{_symbol}:{expectedTimeframe}", null,
                    observedAt, observedAt, sequence);
                BinanceKlineIngestionResult ingestion = Ingest(_symbol, kline, source);
                RecordReceipt(sequence, ingestion, _symbol, kline, source,
                    ingestion.Diagnostic?.Code, ingestion.Diagnostic?.Message, null);
                RecordIngestionDiagnostic(ingestion);
            }

            if (singleScheduledPage) return;

            long lastOpen = page.Max(static item => item.OpenTimeMilliseconds);
            long nextStart = checked(lastOpen + interval);
            if (nextStart <= pageStart.ToUnixTimeMilliseconds())
            {
                break;
            }
            pageStart = DateTimeOffset.FromUnixTimeMilliseconds(nextStart);
        }
    }

    private SortedDictionary<long, ScreenerBar> HistoryFor(string timeframe) =>
        timeframe == SetupTimeframe ? _setupBars
            : timeframe == ContextTimeframe ? _contextBars
            : throw new ArgumentOutOfRangeException(nameof(timeframe), timeframe, null);

    private bool HasCompleteCoverage(PublicSignalTimeframeConfiguration? timeframe,
        string expectedTimeframe, DateTimeOffset requestedAt)
    {
        if (timeframe?.HistoryStartUtc is not { } historyStart
            || !StringComparer.Ordinal.Equals(timeframe.Timeframe, expectedTimeframe)
            || timeframe.Source != PublicSignalDataSource.BinanceUsdMNativeKlines)
        {
            return false;
        }

        long interval = IntervalMilliseconds(expectedTimeframe);
        long startMilliseconds = historyStart.ToUnixTimeMilliseconds();
        return startMilliseconds >= 0 && startMilliseconds % interval == 0
            && FindFirstMissingOpen(HistoryFor(expectedTimeframe).Keys, startMilliseconds,
                LatestClosedOpen(requestedAt, interval), interval) is null;
    }

    private static long LatestClosedOpen(DateTimeOffset requestedAt, long interval)
    {
        long inclusiveCloseCutoff = requestedAt.ToUnixTimeMilliseconds() - (interval - 1);
        return inclusiveCloseCutoff < 0
            ? -1 : inclusiveCloseCutoff / interval * interval;
    }

    private static long? FindFirstMissingOpen(IEnumerable<long> openTimes,
        long startMilliseconds, long latestClosedOpen, long interval)
    {
        if (latestClosedOpen < startMilliseconds)
        {
            return null;
        }

        long expectedOpen = startMilliseconds;
        foreach (long openTime in openTimes)
        {
            if (openTime < expectedOpen)
            {
                continue;
            }

            if (openTime > latestClosedOpen)
            {
                break;
            }

            if (openTime != expectedOpen)
            {
                return expectedOpen;
            }

            expectedOpen = checked(expectedOpen + interval);
            if (expectedOpen > latestClosedOpen)
            {
                return null;
            }
        }

        return expectedOpen <= latestClosedOpen ? expectedOpen : null;
    }

    private BinanceKlineIngestionResult Ingest(string symbol, BinanceKline kline,
        BinanceKlineSourceMetadata source)
    {
        BinanceKlineIdentity identity = BinanceKlineIdentity.Create(symbol, kline.Timeframe,
            kline.OpenTimeMilliseconds);
        _acceptedRevisions.TryGetValue(identity.EventId, out BinanceKlineAcceptedRevision? prior);
        BinanceKlineIngestionResult result = BinanceKlineIngestionBoundary.Evaluate(symbol,
            kline, source, prior);
        if (result.Status == BinanceKlineIngestionStatus.Accepted
            && result.AcceptedRevision is { } accepted && result.CoreBar is { } coreBar)
        {
            _acceptedRevisions[identity.EventId] = accepted;
            ScreenerBar bar = new(_sourceId, coreBar, kline.QuoteAssetVolume,
                source.ReceiveTime ?? source.AvailabilityTime!, source.AvailabilityTime
                    ?? source.ReceiveTime!, source.StableSequence ?? 0);
            SortedDictionary<long, ScreenerBar> history = HistoryFor(kline.Timeframe);
            history.Add(kline.OpenTimeMilliseconds, bar);
        }
        else if (result.Status == BinanceKlineIngestionStatus.Duplicate
            && result.AcceptedRevision is { } duplicate)
        {
            _acceptedRevisions[identity.EventId] = duplicate;
        }

        return result;
    }

    private NativePublicKlineEvaluation Evaluate(BinanceKlineAcceptedRevision trigger,
        long sequence, UtcTimestamp? analyticalObservationAt = null)
    {
        PublicSignalTimeframeConfiguration? setup = _profile.Setup;
        PublicSignalTimeframeConfiguration? context = _profile.Context;
        PublicSignalIndicatorConfiguration? indicators = _profile.Indicators;
        UtcTimestamp setupStart = SetupHistoryStart
            ?? throw new InvalidOperationException("Setup history start was not validated.");
        UtcTimestamp contextStart = ContextHistoryStart
            ?? throw new InvalidOperationException("Context history start was not validated.");
        UtcTimestamp triggerEventTime = trigger.CoreBar.EventTime;
        UtcTimestamp triggerAvailability = trigger.SourceMetadata
            .Where(static item => item.AvailabilityTime is not null)
            .Select(static item => item.AvailabilityTime!)
            .DefaultIfEmpty(new UtcTimestamp(_timeProvider.GetUtcNow()))
            .MaxBy(static item => item.Value)!;
        if (analyticalObservationAt is { } observation
            && observation.Value > triggerAvailability.Value)
            triggerAvailability = observation;
        UtcTimestamp asOf = triggerAvailability.Value >= triggerEventTime.Value
            ? triggerAvailability : triggerEventTime;
        CausalEventCursor cursor = new(asOf, sequence);
        ScreenerBar[] setupBars = EligibleBars(_setupBars.Values, triggerEventTime,
            triggerAvailability, sequence);
        ScreenerBar[] contextBars = EligibleBars(_contextBars.Values, triggerEventTime,
            triggerAvailability, sequence);
        PriceContextFeatureInput input = new(_sourceId,
            new InstrumentId(_symbol), SetupTimeframe, setupStart, setupBars, ContextTimeframe, contextStart,
            contextBars, Array.Empty<PriceVolumeObservation>());
        PriceContextFeatureConfiguration priceConfiguration = _profile.CreatePriceContextConfiguration();
        FeatureQualityPolicy qualityPolicy = new(null,
            ConservativeTtl(setup), ConservativeTtl(context), null);
        LaneASignalEvaluationResult laneA = LaneASignalEvaluator.Evaluate(input, cursor,
            new LaneASignalEvaluationConfiguration(priceConfiguration, qualityPolicy,
                indicators?.BoundaryMinimumChannelWidth));
        List<string> reasons = BuildReadinessReasons(setup, context, indicators,
            trigger.CoreBar, asOf, setupBars, contextBars,
            _unresolvedStreamDiagnostics);
        ScreenerBar? htfCut = contextBars.Length == 0 ? null : contextBars[^1];
        return new NativePublicKlineEvaluation(trigger, sequence, input, laneA,
            htfCut?.Bar.EventId, htfCut?.Bar.CloseTime, reasons);
    }

    private List<string> BuildReadinessReasons(
        PublicSignalTimeframeConfiguration? setup,
        PublicSignalTimeframeConfiguration? context,
        PublicSignalIndicatorConfiguration? indicators,
        Bar trigger,
        UtcTimestamp freshnessCut,
        ScreenerBar[] setupBars,
        ScreenerBar[] contextBars,
        IEnumerable<string> streamDiagnostics)
    {
        List<string> reasons = [.. _profile.UnknownReasons];
        AddSourceReason(setup, "setup", SetupTimeframe, reasons);
        if (!_setupOnly)
        {
            AddSourceReason(context, "context", ContextTimeframe, reasons);
        }
        AddUnitReasons(indicators, reasons);
        AddMinimumCountReason(setupBars.Length, setup?.SeedHistoryBars,
            "seed-history-incomplete:setup", reasons);
        AddMinimumCountReason(setupBars.Length, setup?.WarmupBars,
            "warmup-incomplete:setup", reasons);
        if (!_setupOnly)
        {
            AddMinimumCountReason(contextBars.Length, context?.SeedHistoryBars,
                "seed-history-incomplete:context", reasons);
            AddMinimumCountReason(contextBars.Length, context?.WarmupBars,
                "warmup-incomplete:context", reasons);
        }
        CheckSetupCoverage(setup, trigger, setupBars, reasons);
        if (!_setupOnly)
        {
            CheckLeadingContextCoverage(context, contextBars, reasons);
        }
        ScreenerBar? latestSetup = setupBars.Length == 0 ? null : setupBars[^1];
        CheckFreshness(latestSetup, setup, "setup", freshnessCut, reasons);
        if (!_setupOnly)
        {
            ScreenerBar? latestContext = contextBars.Length == 0 ? null : contextBars[^1];
            if (latestContext is null)
            {
                reasons.Add("context-closed-bar-missing");
            }
            else
            {
                CheckFreshness(latestContext, context, "context", freshnessCut, reasons);
            }
        }

        foreach (string diagnostic in streamDiagnostics)
        {
            reasons.Add(diagnostic);
        }

        return reasons;
    }

    private static ScreenerBar[] EligibleBars(IEnumerable<ScreenerBar> bars,
        UtcTimestamp triggerEventTime, UtcTimestamp triggerAvailability, long sequence) =>
        bars.Where(bar => bar.EventTime.Value <= triggerEventTime.Value
                && bar.Bar.CloseTime.Value <= triggerEventTime.Value
                && bar.AvailabilityTime.Value <= triggerAvailability.Value
                && bar.StableSequence <= sequence)
            .ToArray();


    private static TimeSpan? ConservativeTtl(PublicSignalTimeframeConfiguration? timeframe)
    {
        if (timeframe?.MaximumMarketDataAge is not { } marketAge
            || timeframe.MaximumAvailabilityAge is not { } availabilityAge)
        {
            return null;
        }

        return marketAge <= availabilityAge ? marketAge : availabilityAge;
    }


    private static void AddSourceReason(PublicSignalTimeframeConfiguration? timeframe,
        string role, string expectedTimeframe, List<string> reasons)
    {
        if (timeframe?.Timeframe is not { } actual
            || !StringComparer.Ordinal.Equals(actual, expectedTimeframe)
            || timeframe.Source != PublicSignalDataSource.BinanceUsdMNativeKlines)
        {
            reasons.Add($"public-native-source-unsupported:{role}");
        }
    }

    private static void AddUnitReasons(PublicSignalIndicatorConfiguration? indicators,
        List<string> reasons)
    {
        if (indicators is null)
        {
            return;
        }

        if (!PriceContextFeatureCalculator.IsSupportedAlgorithmVersion(indicators.PriceContextVersion))
        {
            reasons.Add("price-context-version-unsupported");
        }

        if (!StringComparer.Ordinal.Equals(indicators.FeatureQualityVersion,
                FeatureQualityEvaluation.CurrentAlgorithmVersion))
        {
            reasons.Add("feature-quality-version-unsupported");
        }

        if (indicators.AtrValueUnit != PublicSignalValueUnit.Price
            || indicators.ChannelCenterValueUnit != PublicSignalValueUnit.Price
            || indicators.ChannelWidthValueUnit != PublicSignalValueUnit.Price
            || indicators.HtfMovingAverageValueUnit != PublicSignalValueUnit.Price
            || indicators.BoundaryMinimumChannelWidthUnit != PublicSignalValueUnit.Price)
        {
            reasons.Add("price-context-value-unit-unsupported");
        }

        if (indicators.ChannelWidthMultiplierUnit != PublicSignalMultiplierUnit.Dimensionless
            || indicators.LevelBufferMultiplierUnit != PublicSignalMultiplierUnit.Dimensionless)
        {
            reasons.Add("price-context-multiplier-unit-unsupported");
        }
    }

    private static void AddMinimumCountReason(int actual, int? minimum, string reason,
        List<string> reasons)
    {
        if (minimum is not { } required || actual < required)
        {
            reasons.Add(reason);
        }
    }

    private static void CheckSetupCoverage(PublicSignalTimeframeConfiguration? setup,
        Bar trigger, ScreenerBar[] bars, List<string> reasons)
    {
        if (setup?.HistoryStartUtc is not { } start)
        {
            reasons.Add("setup-history-start-unknown");
            return;
        }
        if (setup.Timeframe is not { } setupTimeframe)
        {
            reasons.Add("setup-timeframe-unknown");
            return;
        }


        long startMilliseconds = start.ToUnixTimeMilliseconds();
        long interval = IntervalMilliseconds(setupTimeframe);
        long triggerOpen = trigger.OpenTime.Value.ToUnixTimeMilliseconds();
        if (startMilliseconds < 0 || startMilliseconds % interval != 0
            || triggerOpen < startMilliseconds
            || (triggerOpen - startMilliseconds) % interval != 0)
        {
            reasons.Add("setup-history-grid-invalid");
            return;
        }

        long expectedCount = (triggerOpen - startMilliseconds) / interval + 1;
        int actualCount = 0;
        foreach (ScreenerBar bar in bars)
        {
            long openMilliseconds = bar.Bar.OpenTime.Value.ToUnixTimeMilliseconds();
            if (openMilliseconds >= startMilliseconds && openMilliseconds <= triggerOpen)
            {
                actualCount++;
            }
        }

        if (actualCount != expectedCount)
        {
            reasons.Add("history-gap:setup");
        }
    }

    private static void CheckLeadingContextCoverage(
        PublicSignalTimeframeConfiguration? context, ScreenerBar[] bars,
        List<string> reasons)
    {
        if (context?.HistoryStartUtc is not { } start)
        {
            reasons.Add("context-history-start-unknown");
            return;
        }
        if (context.Timeframe is not { } contextTimeframe)
        {
            reasons.Add("context-timeframe-unknown");
            return;
        }


        long startMilliseconds = start.ToUnixTimeMilliseconds();
        long interval = IntervalMilliseconds(contextTimeframe);
        if (startMilliseconds < 0 || startMilliseconds % interval != 0
            || (bars.Length > 0
                && bars[0].Bar.OpenTime.Value.ToUnixTimeMilliseconds() != startMilliseconds))
        {
            reasons.Add("history-gap:context");
        }

        for (int index = 1; index < bars.Length; index++)
        {
            long gap = bars[index].Bar.OpenTime.Value.ToUnixTimeMilliseconds()
                - bars[index - 1].Bar.OpenTime.Value.ToUnixTimeMilliseconds();
            if (gap > interval)
            {
                reasons.Add("history-gap:context");
                break;
            }
        }
    }

    private static void CheckFreshness(ScreenerBar? latest,
        PublicSignalTimeframeConfiguration? timeframe, string role,
        UtcTimestamp asOf, List<string> reasons)
    {
        if (latest is null)
        {
            return;
        }

        CheckAge(asOf.Value - latest.Bar.CloseTime.Value,
            timeframe?.MaximumMarketDataAge, $"market-data-stale:{role}", reasons);
        CheckAge(asOf.Value - latest.AvailabilityTime.Value,
            timeframe?.MaximumAvailabilityAge, $"availability-stale:{role}", reasons);
    }

    private static void CheckAge(TimeSpan age, TimeSpan? maximum, string reason,
        List<string> reasons)
    {
        if (age < TimeSpan.Zero)
        {
            reasons.Add($"age-invalid:{reason}");
        }
        else if (maximum is not { } limit || age > limit)
        {
            reasons.Add(reason);
        }
    }

    private void RecordReceipt(long sequence, BinanceKlineIngestionResult? ingestion,
        string? symbol, BinanceKline? kline, BinanceKlineSourceMetadata? source,
        string? diagnosticCode, string? diagnosticMessage, UtcTimestamp? triggerEventTime)
    {
        if (_ledger is null)
        {
            _nextIntakeSequence = sequence;
            return;
        }

        try
        {
            string payloadJson = JsonSerializer.Serialize(new LedgerKlinePayload(1, symbol,
                kline, source), LedgerJsonOptions);
            string? triggerEventId = triggerEventTime is null
                ? null : ingestion?.Identity.EventId;
            NativeBarInputLedgerReceipt receipt = new(sequence,
                ingestion?.Identity.EventId, ingestion?.RevisionHash,
                ingestion is null ? NativeBarInputReceiptStatus.Invalid
                    : ToLedgerStatus(ingestion.Status),
                payloadJson, diagnosticCode, diagnosticMessage, triggerEventId,
                triggerEventTime);
            _ledger.Append(_sourceId, receipt);
            _lastIntakeReceipt = receipt;
            _nextIntakeSequence = sequence;
        }
        catch (Exception exception)
        {
            _ledgerFailure = exception;
            throw;
        }
    }

    private void RecordIngestionDiagnostic(BinanceKlineIngestionResult ingestion)
    {
        if (ingestion.Status == BinanceKlineIngestionStatus.RevisionConflict)
        {
            AddStreamDiagnostic("native-bar-correction");
        }
        else if (ingestion.Status == BinanceKlineIngestionStatus.Invalid
            && ingestion.Diagnostic?.Code is not ("bar-not-closed" or "not-kline-event"))
        {
            AddStreamDiagnostic("native-bar-invalid-input");
        }
    }

    private void AddStreamDiagnostic(string diagnostic)
    {
        _streamDiagnostics.Add(diagnostic);
        _unresolvedStreamDiagnostics.Add(diagnostic);
    }

    private void ThrowIfLedgerFailed()
    {
        if (_ledgerFailure is { } failure)
        {
            throw new InvalidOperationException(
                "The native public feed cannot continue after a durable ledger failure.",
                failure);
        }
    }

    private static NativeBarInputReceiptStatus ToLedgerStatus(
        BinanceKlineIngestionStatus status) => status switch
        {
            BinanceKlineIngestionStatus.Accepted => NativeBarInputReceiptStatus.Accepted,
            BinanceKlineIngestionStatus.Duplicate => NativeBarInputReceiptStatus.Duplicate,
            BinanceKlineIngestionStatus.RevisionConflict => NativeBarInputReceiptStatus.Correction,
            BinanceKlineIngestionStatus.Invalid => NativeBarInputReceiptStatus.Invalid,
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
        };

    private static BinanceKlineIngestionStatus ToIngestionStatus(
        NativeBarInputReceiptStatus status) => status switch
        {
            NativeBarInputReceiptStatus.Accepted => BinanceKlineIngestionStatus.Accepted,
            NativeBarInputReceiptStatus.Duplicate => BinanceKlineIngestionStatus.Duplicate,
            NativeBarInputReceiptStatus.Correction => BinanceKlineIngestionStatus.RevisionConflict,
            NativeBarInputReceiptStatus.Invalid => BinanceKlineIngestionStatus.Invalid,
            _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
        };

    private static JsonSerializerOptions CreateLedgerJsonOptions()
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web)
        {
            NumberHandling = JsonNumberHandling.Strict,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase,
            allowIntegerValues: false));
        return options;
    }

    internal void OnStreamDiagnostic(BinanceStreamDiagnostic diagnostic)
    {
        if (diagnostic.Kind is BinanceStreamDiagnosticKind.IdentityConflict
            or BinanceStreamDiagnosticKind.Late
            or BinanceStreamDiagnosticKind.Stale
            or BinanceStreamDiagnosticKind.Disconnect
            or BinanceStreamDiagnosticKind.Gap
            or BinanceStreamDiagnosticKind.ParseError
            or BinanceStreamDiagnosticKind.FrameTooLarge
            or BinanceStreamDiagnosticKind.Reconnect
            or BinanceStreamDiagnosticKind.BufferOverflow)
        {
            AddStreamDiagnostic($"websocket-{diagnostic.Kind.ToString().ToLowerInvariant()}");
        }
    }

    private static NativePublicKlineFeedUpdate Invalid(BinanceKlineIdentity? identity,
        string code, string message) => new(BinanceKlineIngestionStatus.Invalid,
        identity, null, code, message);

    private static long IntervalMilliseconds(string timeframe) =>
        PublicSignalTimeframes.TryGetDurationMilliseconds(timeframe, out long interval)
            ? interval
            : throw new ArgumentOutOfRangeException(nameof(timeframe), timeframe, null);

    private long ReserveIntakeSequence() => checked(_nextIntakeSequence + 1);

    private string Role(string timeframe) => timeframe == SetupTimeframe ? "setup"
        : timeframe == ContextTimeframe ? "context" : "unknown";

    private static UtcTimestamp? ToTimestamp(DateTimeOffset? value) => value is { } time
        ? new UtcTimestamp(time)
        : null;
}
