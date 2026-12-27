using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>One serial public-input consumer for one instrument.</summary>
public sealed partial class SignalOnlyInstrumentConsumer : IDisposable
{
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly string _streamId;
    private readonly NativePublicKlineFeed _feed;
    private readonly SqliteNativeBarInputLedger _inputLedger;
    private readonly SqliteSignalJournalStore _signalJournal;
    private readonly PublicSignalProfileConfiguration _profile;
    private readonly string _profileHash;
    private readonly ISignalMultiLaneSource? _multiLane;
    private readonly SignalResearchStrategyPolicy? _researchStrategies;
    private readonly SignalPriceLevelPolicy? _priceLevelsPolicy;
    private readonly DonchianFlowSignalPolicy? _donchianFlowPolicy;
    private readonly string? _researchStrategyHash;
    private readonly SignalScenarioProjectionEngine _scenarioEngine;
    private readonly Dictionary<string, string> _revisionHashes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _committedInputEventIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DonchianExitLevels> _donchianExitLevels = new(StringComparer.Ordinal);
    private readonly string? _experimentalExitSetVersion;
    private readonly string? _chartDirectory;
    private readonly Func<DateTimeOffset, decimal?>? _filledExitTickAt;
    private readonly Dictionary<string, SignalJournalSignal> _signalsById = new(StringComparer.Ordinal);
    private string? _experimentalCurrentSourceEventId;
    private BoberResearchPoint? _experimentalCurrentFeatures;
    private BoberExitResearchPoint? _experimentalCurrentExitFeatures;
    private SignalJournalMarketState? _experimentalCurrentMarketState;
    private ImmutableValueList<BoberResearchPoint>? _experimentalFeatures;
    private ImmutableValueList<BoberExitResearchPoint>? _experimentalExitFeatures;
    private SignalJournalCurrentState _currentState;
    private SignalScenarioProjectionSnapshot _scenarioSnapshot;
    private DateTimeOffset _nextRecoveryAt = DateTimeOffset.MinValue;
    private readonly Channel<BinanceStreamDiagnostic> _scheduledOkxDiagnostics = Channel.CreateBounded<BinanceStreamDiagnostic>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly SignalMilestoneSubscription _targetNotifications = SignalMilestoneSubscription.Current;
    private bool _receivedInput;
    private bool _historyBackfillPending = true;

    public string Symbol { get; }

    public SignalOnlyInstrumentConsumer(string symbol,
        PublicSignalProfileConfiguration profile, SignalScenarioPolicySet scenarioPolicies,
        NativePublicKlineFeed feed, SqliteNativeBarInputLedger inputLedger,
        SqliteSignalJournalStore signalJournal)
        : this(symbol, profile, scenarioPolicies, feed, inputLedger, signalJournal, null)
    {
    }

    internal SignalOnlyInstrumentConsumer(string symbol,
        PublicSignalProfileConfiguration profile, SignalScenarioPolicySet scenarioPolicies,
        NativePublicKlineFeed feed, SqliteNativeBarInputLedger inputLedger,
        SqliteSignalJournalStore signalJournal, ISignalMultiLaneSource? multiLane,
        SignalResearchStrategyPolicy? researchStrategies = null,
        SignalPriceLevelPolicy? priceLevelsPolicy = null,
        DonchianFlowSignalPolicy? donchianFlowPolicy = null,
        string? experimentalExitSetVersion = null, string? chartDirectory = null,
        Func<DateTimeOffset, decimal?>? filledExitTickAt = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(scenarioPolicies);
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(inputLedger);
        ArgumentNullException.ThrowIfNull(signalJournal);
        if (!profile.IsReady || !scenarioPolicies.IsReady)
        {
            throw new ArgumentException(
                "The signal-only consumer requires ready public and scenario configuration.");
        }

        Symbol = symbol.ToUpperInvariant();
        if (!StringComparer.Ordinal.Equals(Symbol, feed.Symbol))
        {
            throw new ArgumentException(
                "The native feed symbol does not match this serial consumer.", nameof(feed));
        }

        _streamId = feed.StreamId;
        _feed = feed;
        _inputLedger = inputLedger;
        _signalJournal = signalJournal;
        _profile = profile;
        _multiLane = multiLane;
        _researchStrategies = researchStrategies;
        _donchianFlowPolicy = donchianFlowPolicy;
        _priceLevelsPolicy = priceLevelsPolicy;
        _scenarioEngine = new SignalScenarioProjectionEngine(scenarioPolicies);
        _experimentalExitSetVersion = experimentalExitSetVersion;
        _filledExitTickAt = filledExitTickAt;
        _chartDirectory = chartDirectory is null ? null : Path.GetFullPath(chartDirectory);
        if (_experimentalExitSetVersion is not null && _chartDirectory is null)
            throw new ArgumentException("Experimental exit scenarios require an isolated chart directory.", nameof(chartDirectory));
        _researchStrategyHash = researchStrategies is null ? null
            : Hash(CoreJsonSerializer.Serialize(researchStrategies));
        _profileHash = ComputeConfiguredProfileHash(profile, multiLane?.Policy, researchStrategies,
            priceLevelsPolicy, donchianFlowPolicy, experimentalExitSetVersion);
        SignalJournalSnapshot journalSnapshot = signalJournal.Read(_streamId);
        _currentState = new SignalJournalCurrentState(journalSnapshot.Checkpoint,
            journalSnapshot.ScenarioSnapshot);
        if ((_currentState.Checkpoint is null) != (_currentState.ScenarioSnapshot is null))
        {
            throw new InvalidDataException(
                "The signal journal cursor and scenario snapshot are inconsistent.");
        }

        _scenarioSnapshot = _currentState.ScenarioSnapshot
            ?? _scenarioEngine.CreateInitialSnapshot();
        if (!StringComparer.Ordinal.Equals(
                CoreJsonSerializer.Serialize(_scenarioSnapshot.Policies),
                CoreJsonSerializer.Serialize(scenarioPolicies)))
        {
            throw new InvalidOperationException(
                "The configured scenario policies differ from the durable checkpoint.");
        }
        foreach (SignalJournalSignal item in journalSnapshot.Signals)
        {
            _signalsById.Add(item.Signal.Identity.SignalId, item);
        }
        if (_donchianFlowPolicy is not null)
        {
            string? legacyProfileHash = ComputeLegacyFiveToTwentyProfileHash(profile, multiLane?.Policy,
                researchStrategies, priceLevelsPolicy, donchianFlowPolicy, experimentalExitSetVersion);
            foreach (SignalJournalSignal item in journalSnapshot.Signals)
            {
                string signalProfileHash = item.Evidence.Provenance.ProfileConfigurationHash;
                if (!StringComparer.Ordinal.Equals(signalProfileHash, _profileHash)
                    && (legacyProfileHash is null
                        || !StringComparer.Ordinal.Equals(signalProfileHash, legacyProfileHash)))
                {
                    throw new InvalidDataException("The Donchian journal has a different profile.");
                }
                if (item.Signal.Identity.Family == SetupType.DonchianFlowBreakout)
                {
                    if (_researchStrategies is null
                        && _scenarioSnapshot.Episodes.Any(episode =>
                            episode.State == SignalScenarioEpisodeState.Active
                            && episode.Identity.SignalId == item.Signal.Identity.SignalId))
                    {
                        _donchianExitLevels[item.Signal.Identity.SignalId] =
                            ReadDonchianExitLevels(item.Evidence);
                    }
                }
                else if (_researchStrategies is null)
                {
                    throw new InvalidDataException("The isolated Donchian journal has a different family.");
                }
            }
        }

        foreach (SignalJournalDiagnostic diagnostic in journalSnapshot.Diagnostics)
        {
            _committedInputEventIds.Add(diagnostic.InputEventId);
        }

        foreach (SignalScenarioProcessedInput processed in _scenarioSnapshot.ProcessedInputs)
        {
            _committedInputEventIds.Add(processed.EventId);
        }

        if (_currentState.Checkpoint is { } checkpoint)
        {
            _committedInputEventIds.Add(checkpoint.InputEventId);
        }

        RecoverPendingInputs(inputLedger.Read(_streamId));
    }

    /// <summary>Consumes one public envelope without concurrent state mutation.</summary>
    public async Task<NativePublicKlineFeedUpdate> ProcessAsync(
        BinanceStreamEnvelope envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DrainScheduledOkxDiagnostics();
            _processingStage = "native-intake";
            _processingInputEventId = null;
            _processingIntakeSequence = null;
            _processingSignalId = null;
            NativePublicKlineFeedInput input = _feed.AcceptWithReceipt(envelope);
            if (envelope.Payload is BinanceKlineEvent klineEvent)
            {
                ProcessDurableInput(input.Receipt, input.Update, klineEvent.Symbol,
                    klineEvent.Kline, BinanceKlineSourceKind.WebSocket,
                    envelope.AvailabilityTime);
            }

            return input.Update;
        }
        catch (Exception exception)
        {
            SignalOnlyRuntimeDiagnostics.Attach(exception, ProcessingContext);
            throw;
        }
        finally
        {
            _serial.Release();
        }
    }

    internal Task BackfillAsync(CancellationToken cancellationToken) =>
        BackfillAsync(scheduledOkx: false, cancellationToken);

    internal void QueueScheduledOkxDiagnostic(BinanceStreamDiagnostic diagnostic) =>
        _scheduledOkxDiagnostics.Writer.TryWrite(diagnostic);

    private void DrainScheduledOkxDiagnostics()
    {
        while (_scheduledOkxDiagnostics.Reader.TryRead(out BinanceStreamDiagnostic? diagnostic))
            _feed.OnStreamDiagnostic(diagnostic);
    }

    internal async Task BackfillAsync(bool scheduledOkx, CancellationToken cancellationToken)
    {
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DrainScheduledOkxDiagnostics();
            if (scheduledOkx && !_feed.NeedsScheduledOkxBackfill) return;
            _processingStage = scheduledOkx ? "scheduled-okx-history-backfill" : "history-backfill";
            long priorSequence = _inputLedger.ReadCheckpoint(_streamId).LastIntakeSequence;
            try { await _feed.BackfillAsync(scheduledOkx, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (scheduledOkx && !cancellationToken.IsCancellationRequested
                && error is HttpRequestException or OperationCanceledException)
            {
                // A setup page may already be durable when the context request fails.
                // Observe the accepted prefix as recovery now, never as a new alert.
                ProjectBackfill(priorSequence, scheduledOkx);
                throw;
            }
            ProjectBackfill(priorSequence, scheduledOkx);
        }
        finally
        {
            _serial.Release();
        }
    }

    private void ProjectBackfill(long priorSequence, bool scheduledOkx)
    {
        if (scheduledOkx && _inputLedger.ReadCheckpoint(_streamId).LastIntakeSequence == priorSequence) return;
        NativeBarInputLedgerSnapshot snapshot = _inputLedger.Read(_streamId);
        foreach (NativeBarInputLedgerReceipt receipt in snapshot.Receipts)
            RememberRevision(receipt);
        if (_experimentalExitSetVersion is not null)
        {
            foreach (NativeBarInputLedgerReceipt receipt in snapshot.Receipts
                .Where(item => item.IntakeSequence > priorSequence && item.Status == NativeBarInputReceiptStatus.Accepted))
            {
                NativePublicKlineFeedReplay replay = _feed.ReplayHistoricalReceipt(receipt);
                if (replay.Kline is { IsClosed: true } recovered && recovered.Timeframe == _feed.SetupTimeframe)
                    ProcessDurableInput(receipt, replay.Update, replay.Symbol, recovered,
                        replay.SourceKind, replay.AvailabilityTime!, isRecovery: true);
            }
        }
        CaptureExperimentalMarketState();
    }

    internal async Task CaptureExperimentalMarketStateAsync(CancellationToken cancellationToken)
    {
        if (_experimentalExitSetVersion is null) return;
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { CaptureExperimentalMarketState(); }
        finally { _serial.Release(); }
    }

    private void CaptureExperimentalMarketState()
    {
        if (_experimentalExitSetVersion is null
            || _feed.CaptureCurrentMarketState() is not { } evaluation) return;
        string sourceEventId = evaluation.TriggerRevision.CoreBar.EventId;
        NativeBarInputLedgerReceipt receipt = _inputLedger.Read(_streamId).Receipts
            .First(item => item.EventId == sourceEventId
                && item.Status == NativeBarInputReceiptStatus.Accepted);
        ProcessExperimentalInput(evaluation, sourceEventId, ReceiptHash(receipt),
            evaluation.TriggerRevision.CoreBar.EventTime,
            evaluation.LaneA.PriceContext.Cursor.AsOf, evaluation.IntakeSequence, isRecovery: true);
    }

    /// <summary>Reads both public timeframes and awaits each write in instrument order.</summary>
    public Task RunAsync(BinanceMarketWebSocketClient marketClient,
        CancellationToken cancellationToken = default) =>
        RunAsync(marketClient, null, null, cancellationToken);

    internal async Task RunAsync(BinanceMarketWebSocketClient marketClient,
        Func<NativePublicKlineFeedUpdate, Task>? onClose, Func<Task>? onFirstInput,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(marketClient);
        await foreach (BinanceStreamEnvelope envelope in _feed
            .ReadEnvelopesAsync(marketClient, cancellationToken).ConfigureAwait(false))
        {
            await ProcessStreamEnvelopeAsync(envelope, onClose, onFirstInput,
                cancellationToken).ConfigureAwait(false);
        }
    }

    internal Task ProcessStreamEnvelopeAsync(BinanceStreamEnvelope envelope,
        Func<NativePublicKlineFeedUpdate, Task>? onClose, Func<Task>? onFirstInput,
        CancellationToken cancellationToken) =>
        ProcessStreamEnvelopeAsync(envelope, onClose, onFirstInput, scheduledOkx: false, cancellationToken);

    internal async Task ProcessStreamEnvelopeAsync(BinanceStreamEnvelope envelope,
        Func<NativePublicKlineFeedUpdate, Task>? onClose, Func<Task>? onFirstInput,
        bool scheduledOkx, CancellationToken cancellationToken)
    {
        if (envelope.Payload is BinanceKlineEvent item
            && StringComparer.Ordinal.Equals(item.Symbol, Symbol)
            && (item.Kline.Timeframe == _feed.SetupTimeframe
                || item.Kline.Timeframe == _feed.ContextTimeframe))
        {
            if (!_receivedInput)
            {
                _receivedInput = true;
                if (onFirstInput is not null)
                {
                    await onFirstInput().ConfigureAwait(false);
                }
            }
            if (!item.Kline.IsClosed)
            {
                if (!scheduledOkx && (_historyBackfillPending || _feed.RequiresStreamRecovery)
                    && DateTimeOffset.UtcNow >= _nextRecoveryAt)
                {
                    await BackfillAsync(cancellationToken).ConfigureAwait(false);
                    _historyBackfillPending = !_feed.HasCompleteHistoryNow();
                    _nextRecoveryAt = _historyBackfillPending || _feed.RequiresStreamRecovery
                        ? DateTimeOffset.UtcNow.AddSeconds(30) : DateTimeOffset.MinValue;
                }
                return;
            }

            DateTimeOffset close = DateTimeOffset.FromUnixTimeMilliseconds(
                checked(item.Kline.CloseTimeMilliseconds + 1));
            TimeSpan delay = close - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.FromSeconds(30))
            {
                throw new InvalidDataException("A public kline closed too far in the future.");
            }
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        NativePublicKlineFeedUpdate update = await ProcessAsync(envelope,
            cancellationToken).ConfigureAwait(false);
        if (update.Evaluation?.ReadinessReasons.Any(static reason =>
                reason is "history-gap:setup" or "history-gap:context") == true)
        {
            _historyBackfillPending = true;
        }
        if (onClose is not null)
        {
            await onClose(update).ConfigureAwait(false);
        }
    }

    internal SignalMarketContext? CaptureLiveMarketContext(NativePublicKlineFeedUpdate update)
    {
        _processingStage = "capture-live-market-context";
        if (update.Evaluation is not { } evaluation
            || _multiLane is not ISignalMarketContextSource source
            || _profile.Indicators?.BoundaryMinimumChannelWidth is not { } binSize)
        {
            return null;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset earliest = evaluation.LaneA.SetupObservations.Cursor.AsOf.Value;
        UtcTimestamp asOf = new(now > earliest ? now : earliest);
        return SignalMarketContextCapture.FromLive(evaluation, source, binSize, asOf);
    }

    public void Dispose() => _serial.Dispose();

    private void RecoverPendingInputs(NativeBarInputLedgerSnapshot inputSnapshot)
    {
        foreach (NativeBarInputLedgerReceipt receipt in inputSnapshot.Receipts)
        {
            if (receipt.Status is NativeBarInputReceiptStatus.Accepted
                or NativeBarInputReceiptStatus.Duplicate)
            {
                RememberRevision(receipt);
            }
        }

        long firstSequence = FindRecoverySequence(inputSnapshot.Receipts,
            _currentState.Checkpoint);
        foreach (NativeBarInputLedgerReceipt receipt in inputSnapshot.Receipts
            .Where(receipt => receipt.IntakeSequence >= firstSequence))
        {
            NativePublicKlineFeedReplay replay = _experimentalExitSetVersion is null
                ? _feed.ReplayDurableReceipt(receipt) : _feed.ReplayHistoricalReceipt(receipt);
            if (replay.SourceKind == BinanceKlineSourceKind.Rest
                && receipt.IntakeSequence == firstSequence
                && _currentState.Checkpoint?.InputEventId.StartsWith("experimental-state:", StringComparison.Ordinal) == true)
                continue; // An already captured REST warmup cut is not a newly missed live close.
            if (replay.SourceKind != BinanceKlineSourceKind.WebSocket
                    && !(_experimentalExitSetVersion is not null && _currentState.Checkpoint is not null
                        && replay.SourceKind == BinanceKlineSourceKind.Rest)
                || !StringComparer.Ordinal.Equals(replay.Symbol, Symbol)
                || replay.Kline is not { IsClosed: true }
                || replay.Kline.Timeframe != _feed.SetupTimeframe
                || receipt.Status is not (NativeBarInputReceiptStatus.Accepted
                    or NativeBarInputReceiptStatus.Invalid))
            {
                continue;
            }

            UtcTimestamp availabilityTime = replay.AvailabilityTime
                ?? throw new InvalidDataException(
                    "A durable public input is missing availability time.");
            ProcessDurableInput(receipt, replay.Update, replay.Symbol,
                replay.Kline, replay.SourceKind, availabilityTime, isRecovery: true);
        }
    }

    private static long FindRecoverySequence(
        IReadOnlyList<NativeBarInputLedgerReceipt> receipts,
        SignalJournalCheckpoint? checkpoint)
    {
        if (checkpoint is null)
        {
            return receipts.Count == 0 ? 1 : receipts[0].IntakeSequence;
        }

        string sourceEventId = SourceEventId(checkpoint.InputEventId);
        NativeBarInputLedgerReceipt? committedReceipt = receipts.FirstOrDefault(receipt =>
            StringComparer.Ordinal.Equals(receipt.EventId, sourceEventId)
            && StringComparer.Ordinal.Equals(ReceiptHash(receipt), checkpoint.InputHash));
        return committedReceipt?.IntakeSequence ?? throw new InvalidDataException(
            "The signal journal checkpoint does not match a durable public input.");
    }

    private void ProcessDurableInput(NativeBarInputLedgerReceipt receipt,
        NativePublicKlineFeedUpdate update, string? symbol, BinanceKline kline,
        BinanceKlineSourceKind? sourceKind, UtcTimestamp availabilityTime,
        bool isRecovery = false)
    {
        if (sourceKind != BinanceKlineSourceKind.WebSocket
                && !(isRecovery && _experimentalExitSetVersion is not null && sourceKind == BinanceKlineSourceKind.Rest)
            || !StringComparer.Ordinal.Equals(symbol, Symbol))
        {
            return;
        }

        RememberRevision(receipt);
        if (!StringComparer.Ordinal.Equals(kline.Timeframe, _feed.SetupTimeframe)
            || !kline.IsClosed)
        {
            return;
        }
        if (update.Status == BinanceKlineIngestionStatus.Duplicate)
        {
            return;
        }

        if (update.Status == BinanceKlineIngestionStatus.RevisionConflict)
        {
            throw new InvalidOperationException(
                "A public kline identity arrived with conflicting content.");
        }

        string inputEventId = receipt.EventId ?? update.Identity?.EventId
            ?? BinanceKlineIdentity.Create(Symbol, _feed.SetupTimeframe,
                kline.OpenTimeMilliseconds).EventId;
        if (_committedInputEventIds.Contains(inputEventId))
        {
            return;
        }

        string inputHash = ReceiptHash(receipt);
        UtcTimestamp eventTime = update.Evaluation?.TriggerRevision.CoreBar.EventTime
            ?? new UtcTimestamp(DateTimeOffset.FromUnixTimeMilliseconds(
                kline.CloseTimeMilliseconds));
        if (update.Evaluation is not { } evaluation)
        {
            CommitDiagnostic(inputEventId, inputHash, eventTime, availabilityTime,
                receipt.IntakeSequence, update.DiagnosticCode
                    ?? "closed-input-not-evaluated",
                update.DiagnosticCode is null ? [] : [update.DiagnosticCode],
                _experimentalExitSetVersion is null ? null
                    : UnavailableEntryEvaluations(update.DiagnosticCode ?? "closed-input-not-evaluated", isRecovery));
            return;
        }
        if (_experimentalExitSetVersion is not null)
        {
            ProcessExperimentalDecision(evaluation, inputEventId, inputHash,
                eventTime, availabilityTime, receipt.IntakeSequence, isRecovery);
            return;
        }
        if (_donchianFlowPolicy is not null)
        {
            ProcessDonchianFlow(evaluation, inputEventId, inputHash, availabilityTime,
                receipt.IntakeSequence, isRecovery);
            if (_researchStrategies is null)
            {
                return;
            }
        }


        if (!evaluation.IsReady)
        {
            CommitDiagnostic(inputEventId, inputHash, eventTime, availabilityTime,
                receipt.IntakeSequence, "signal-evaluation-not-ready",
                EvaluationReasons(evaluation));
            return;
        }

        SignalResearchStrategyEvaluation? research = _researchStrategies is null ? null
            : SignalResearchStrategyEvaluator.Evaluate(evaluation.LaneA.PriceContext,
                _researchStrategies);
        SetupCandidate[] candidates = ConfirmedCandidates(evaluation, research,
            _researchStrategies, _researchStrategyHash);
        if (candidates.Length == 0)
        {
            string code = EnabledBaselineComplete(evaluation, _researchStrategies)
                && (research is null || research.UnknownReasons.Count == 0)
                ? "no-confirmed-setup" : "signal-evaluation-unknown";
            CommitDiagnostic(inputEventId, inputHash, eventTime, availabilityTime,
                receipt.IntakeSequence, code, EvaluationReasons(evaluation)
                    .Concat(research is null ? Enumerable.Empty<string>() : research.UnknownReasons)
                    .Append(code));
            return;
        }

        foreach (SetupCandidate candidate in candidates)
        {
            CommitCandidate(evaluation, candidate, inputEventId, inputHash,
                availabilityTime, receipt.IntakeSequence, isRecovery);
        }
    }

    private void ProcessExperimentalInput(NativePublicKlineEvaluation evaluation,
        string sourceEventId, string inputHash, UtcTimestamp eventTime,
        UtcTimestamp availabilityTime, long intakeSequence, bool isRecovery)
    {
        string eventId = "experimental-state:" + sourceEventId;
        if (_committedInputEventIds.Contains(eventId))
            return;

        ScreenerBar[] bars = evaluation.Input.SetupBars
            .Where(bar => bar.IsEligible(evaluation.LaneA.PriceContext.Cursor))
            .ToArray();
        if (_experimentalCurrentSourceEventId != sourceEventId || _experimentalFeatures is null || _experimentalExitFeatures is null)
            PrepareExperimentalEvidence(evaluation, sourceEventId);
        ImmutableValueList<BoberResearchPoint> features = _experimentalFeatures!;
        ImmutableValueList<BoberExitResearchPoint> exitFeatures = _experimentalExitFeatures!;
        long stableSequence = NextStableSequence(intakeSequence);
        bool adjustedForClose = availabilityTime.Value < eventTime.Value;
        if (adjustedForClose)
            availabilityTime = eventTime;
        if (_currentState.Checkpoint is { } checkpoint
            && availabilityTime.Value < checkpoint.AvailabilityTime.Value)
            availabilityTime = checkpoint.AvailabilityTime;
        SignalScenarioInput input = SignalScenarioInput.Observe(_streamId,
            eventId, eventTime, availabilityTime, stableSequence);
        (SignalScenarioProjectionSnapshot snapshot, SignalScenarioEvent[] events) =
            SignalOnlyExitScenarioProjector.Advance(_scenarioEngine, _scenarioSnapshot,
                input, _scenarioSnapshot.Policies, bars, exitFeatures, _signalsById,
                signalId => _processingSignalId = signalId, isRecovery);
        SignalJournalChartReference[] charts = SaveChangedSignalCharts(snapshot, events, evaluation);
        SignalJournalDiagnostic diagnostic = SignalJournalDiagnostic.Create(
            _streamId, eventId, inputHash, "experimental-market-state",
            adjustedForClose
                ? ["experimental-diagnostics-only", "signal-admission-unchanged", "causal-close-effective-availability"]
                : ["experimental-diagnostics-only", "signal-admission-unchanged"],
            features.Count == 0 ? null : features[^1],
            exitFeatures.Count == 0 ? null : exitFeatures[^1], charts,
            _experimentalCurrentMarketState);
        bool processed = snapshot.ProcessedInputs.Any(item =>
            StringComparer.Ordinal.Equals(item.StreamId, _streamId)
            && StringComparer.Ordinal.Equals(item.EventId, eventId)
            && StringComparer.Ordinal.Equals(item.InputHash, input.InputHash));
        Commit(new SignalJournalCommit(_streamId, CurrentInputSequence,
            checked(CurrentInputSequence + 1), eventId, inputHash, eventTime,
            availabilityTime, stableSequence, processed ? input.InputHash : null,
            snapshot, events, diagnostic: diagnostic), isRecovery ? null : _targetNotifications.Admitted(events, bars.LastOrDefault()));
    }

    private SignalJournalChartReference[] SaveChangedSignalCharts(
        SignalScenarioProjectionSnapshot snapshot, IReadOnlyList<SignalScenarioEvent> events,
        NativePublicKlineEvaluation evaluation, SignalJournalSignal? addedSignal = null)
    {
        if (_chartDirectory is null)
            throw new InvalidOperationException("Experimental chart persistence is not configured.");
        CausalEventCursor cut = evaluation.LaneA.PriceContext.Cursor;
        MarketStructureEvidence local = new MarketStructureSeries(evaluation.Input,
            evaluation.LaneA.PriceContext.Configuration, higher: false).At(cut,
                includeHistoricalChannels: true);
        MarketStructureEvidence higher = new MarketStructureSeries(evaluation.Input,
            evaluation.LaneA.PriceContext.Configuration, higher: true).At(cut);
        ScreenerBar[] bars = local.Timeline.Frames.Select(static frame => frame.Bar).ToArray();
        ImmutableValueList<BoberResearchPoint> features = _experimentalFeatures is { } cached
            && cached.Count == bars.Length && cached.Count != 0
            && cached[^1].SourceEventId == bars[^1].Bar.EventId
                ? cached : BoberResearchAccumulator.CalculateSeries(bars, local.Timeline.Timeframe);
        ImmutableValueList<BoberExitResearchPoint> exitFeatures = _experimentalExitFeatures is { } cachedExits
            && cachedExits.Count == bars.Length && cachedExits.Count != 0
            && cachedExits[^1].SourceEventId == bars[^1].Bar.EventId
                ? cachedExits : BoberExitResearch.CalculateSegments(bars,
                    evaluation.LaneA.PriceContext.ConfirmedPivots.Pivots);
        if (features.Count != bars.Length || exitFeatures.Count != bars.Length)
            throw new InvalidDataException("Saved chart features do not align with the causal bars.");

        // The saved research manifest leaves regime thresholds unapproved; do not invent them for live admission.
        MarketRegimePolicy regimePolicy = new("market-regime-shadow-unapproved-v1", null, null);
        MarketRegimeSnapshot localRegime = MarketRegimeProjector.Apply(
            MarketRegimeSnapshot.Initial(local.Timeline.InstrumentId, local.Timeline.Timeframe,
                regimePolicy), local, regimePolicy).Snapshot;
        MarketRegimeSnapshot higherRegime = MarketRegimeProjector.Apply(
            MarketRegimeSnapshot.Initial(higher.Timeline.InstrumentId, higher.Timeline.Timeframe,
                regimePolicy), higher, regimePolicy).Snapshot;
        SignalMarketContext? marketContext = _multiLane is ISignalMarketContextSource contextSource
            && _profile.Indicators?.BoundaryMinimumChannelWidth is { } binSize
                ? SignalMarketContextCapture.FromLive(evaluation, contextSource, binSize, cut.AsOf)
                : null;
        _experimentalCurrentMarketState = new(local.Timeline.InstrumentId, cut,
            local.Timeline.Timeframe, higher.Timeline.Timeframe, local.Direction,
            higher.Direction, local.ActiveZones, higher.ActiveZones, local.Donchian,
            localRegime, higherRegime, marketContext);
        List<SignalJournalChartReference> charts = [];
        IEnumerable<string?> selectedSignals = events.Count == 0 ? new string?[] { null }
            : events.Select(static item => (string?)item.SignalId)
                .Distinct(StringComparer.Ordinal).OrderBy(static item => item, StringComparer.Ordinal);
        foreach (string? signalId in selectedSignals)
        {
            SignalJournalSignal? stored = null;
            SignalExitScenarioData? first = null;
            if (signalId is not null)
            {
                if (addedSignal is { } inserted
                    && StringComparer.Ordinal.Equals(inserted.Signal.Identity.SignalId, signalId))
                    stored = inserted;
                else if (!_signalsById.TryGetValue(signalId, out stored))
                    throw new InvalidDataException("An experimental exit event has no durable signal.");
                first = snapshot.ExitScenarioStates
                    .Where(item => StringComparer.Ordinal.Equals(item.Data.SignalId, signalId))
                    .Select(static item => item.Data).OrderBy(static item => item.PolicyKey,
                        StringComparer.Ordinal).FirstOrDefault()
                    ?? throw new InvalidDataException("An experimental signal has no exit scenarios.");
            }
            string svg = SignalDecisionChartRenderer.RenderExperimental(
                new SignalOnlyExperimentalChartInput(stored?.Signal, first?.InitialStop,
                    first?.Target, local, higher, localRegime, higherRegime,
                    features, exitFeatures, snapshot.Events));
            byte[] content = Encoding.UTF8.GetBytes(svg);
            string hash = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            string fileName = hash + ".svg";
            Directory.CreateDirectory(_chartDirectory);
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(_chartDirectory,
                fileName), svg);
            charts.Add(new SignalJournalChartReference(signalId, fileName, hash));
        }
        return [.. charts];
    }

    private (BoberResearchPoint? Features, BoberExitResearchPoint? ExitFeatures)
        ReadCurrentBoberEvidence(NativePublicKlineEvaluation evaluation, string sourceEventId)
    {
        if (StringComparer.Ordinal.Equals(_experimentalCurrentSourceEventId, sourceEventId))
            return (_experimentalCurrentFeatures, _experimentalCurrentExitFeatures);
        ScreenerBar[] bars = evaluation.Input.SetupBars
            .Where(bar => bar.IsEligible(evaluation.LaneA.PriceContext.Cursor))
            .ToArray();
        ImmutableValueList<BoberResearchPoint> features = BoberResearchAccumulator.CalculateSeries(
            bars, _feed.SetupTimeframe);
        ImmutableValueList<BoberExitResearchPoint> exitFeatures =
            BoberExitResearch.CalculateSegments(bars,
                evaluation.LaneA.PriceContext.ConfirmedPivots.Pivots);
        return (features.Count == 0 ? null : features[^1],
            exitFeatures.Count == 0 ? null : exitFeatures[^1]);
    }


    private void ProcessDonchianFlow(NativePublicKlineEvaluation evaluation, string inputEventId,
        string inputHash, UtcTimestamp availabilityTime, long intakeSequence, bool isRecovery)
    {
        if (!evaluation.IsReady)
        {
            if (_researchStrategies is null && _entryAttempts is null)
            {
                CommitDiagnostic(inputEventId, inputHash, evaluation.TriggerRevision.CoreBar.EventTime,
                    availabilityTime, intakeSequence, "signal-evaluation-not-ready", evaluation.ReadinessReasons);
            }
            return;
        }
        DonchianFlowSignalResult result = DonchianFlowSignalEvaluator.Evaluate(
            evaluation.Input.SetupBars, evaluation.LaneA.SetupObservations.Cursor,
            _donchianFlowPolicy!);
        RecordDonchianAssessment(evaluation, result);
        if (result.SignalBar is not null && result.Upper55 is not null && result.Lower55 is not null
            && _researchStrategies is null && _experimentalExitSetVersion is null)
        {
            InvalidateOnChannelExit(result, inputEventId, inputHash, availabilityTime, intakeSequence);
        }
        if (result.State != DonchianFlowSignalState.Ready || result.Direction is null)
        {
            if (_researchStrategies is null && _entryAttempts is null)
            {
                string code = result.State == DonchianFlowSignalState.Ready
                    ? "no-confirmed-setup" : "signal-evaluation-unknown";
                CommitDiagnostic(inputEventId, inputHash, evaluation.TriggerRevision.CoreBar.EventTime,
                    availabilityTime, intakeSequence, code, [result.UnknownReason ?? code]);
            }
            return;
        }
        Direction direction = result.Direction.Value;
        ScreenerBar anchor = direction == Direction.Long ? result.UpperAnchor! : result.LowerAnchor!;
        static string Number(decimal? value) =>
            value?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        List<string> reasonList =
        [
            $"channel-upper-55:{Number(result.Upper55)}",
            $"channel-lower-55:{Number(result.Lower55)}",
            $"channel-upper-13:{Number(result.Upper13)}",
            $"channel-lower-13:{Number(result.Lower13)}",
            $"channel-upper-21:{Number(result.Upper21)}",
            $"channel-lower-21:{Number(result.Lower21)}",
            $"channel-upper-89:{Number(result.Upper89)}",
            $"channel-lower-89:{Number(result.Lower89)}",
            $"channel-upper-144:{Number(result.Upper144)}",
            $"channel-lower-144:{Number(result.Lower144)}",
            $"flow-fast-wma-9:{Number(result.FastWma)}",
            $"flow-slow-wma-34:{Number(result.SlowWma)}",
            $"body-floor:{_donchianFlowPolicy!.BodyFloor.ToString(CultureInfo.InvariantCulture)}",
            $"volume-mean-20:{Number(result.VolumeMean)}",
            $"volume:{result.SignalBar!.Bar.Volume.Value.ToString(CultureInfo.InvariantCulture)}",
            $"signal-high:{result.SignalBar.Bar.High.Value.ToString(CultureInfo.InvariantCulture)}",
            $"signal-low:{result.SignalBar.Bar.Low.Value.ToString(CultureInfo.InvariantCulture)}"
        ];
        if (_donchianFlowPolicy!.StopChannelBars is { } stopPeriod)
        {
            decimal? stop = stopPeriod == 13
                ? direction == Direction.Long ? result.Lower13 : result.Upper13
                : direction == Direction.Long ? result.Lower21 : result.Upper21;
            decimal reference = result.SignalBar!.Close.Value;
            if (stop is { } level && (direction == Direction.Long ? level >= reference : level <= reference))
            {
                stop = null;
            }
            reasonList.Add($"model-stop-period:{stopPeriod}");
            reasonList.Add($"model-stop:{Number(stop)}");
        }
        if (_donchianFlowPolicy.TargetChannelBars is { } targetPeriod)
        {
            decimal? target = targetPeriod == 89
                ? direction == Direction.Long ? result.Upper89 : result.Lower89
                : direction == Direction.Long ? result.Upper144 : result.Lower144;
            decimal reference = result.SignalBar!.Close.Value;
            if (target is { } level && (direction == Direction.Long ? level <= reference : level >= reference))
            {
                target = null;
            }
            reasonList.Add($"model-target-period:{targetPeriod}");
            reasonList.Add($"model-target:{Number(target)}");
        }
        ImmutableValueList<string> reasons = new(reasonList);
        SetupCandidate candidate = new(SetupType.DonchianFlowBreakout, direction,
            result.SignalBar!, reasons, DonchianFlowSignalPolicy.AlgorithmVersion, anchor);
        CommitCandidate(evaluation, candidate, inputEventId, inputHash, availabilityTime,
            intakeSequence, isRecovery);
    }

    private void InvalidateOnChannelExit(DonchianFlowSignalResult result, string sourceEventId,
        string inputHash, UtcTimestamp availabilityTime, long intakeSequence)
    {
        ScreenerBar bar = result.SignalBar!;
        SignalScenarioEpisode[] active = _scenarioSnapshot.Episodes
            .Where(item => item.State == SignalScenarioEpisodeState.Active
                && item.Identity.Family == SetupType.DonchianFlowBreakout
                && bar.EventTime.Value > item.CreatedAt.Value)
            .OrderBy(static item => item.Identity.SignalId, StringComparer.Ordinal).ToArray();
        foreach (SignalScenarioEpisode episode in active)
        {
            if (!_donchianExitLevels.TryGetValue(episode.Identity.SignalId, out DonchianExitLevels levels))
            {
                throw new InvalidDataException("The active Donchian scenario has no durable levels.");
            }
            bool isLong = episode.Identity.Direction == Direction.Long;
            bool opposite = isLong ? bar.Bar.Low.Value < result.Lower55
                : bar.Bar.High.Value > result.Upper55;
            bool stop = levels.Stop is { } stopLevel
                && (isLong ? bar.Bar.Low.Value <= stopLevel : bar.Bar.High.Value >= stopLevel);
            bool target = levels.Target is { } targetLevel
                && (isLong ? bar.Bar.High.Value >= targetLevel : bar.Bar.Low.Value <= targetLevel);
            if (!opposite && !stop && !target)
            {
                continue;
            }
            string reason = target && (stop || opposite) ? "channel-exit-ambiguous"
                : target ? "channel-target-touched"
                : stop ? "channel-stop-touched" : "opposite-channel-55-breakout";
            string eventId = $"scenario-invalidate:{sourceEventId}:{episode.Identity.SignalId}";
            if (_committedInputEventIds.Contains(eventId))
            {
                continue;
            }
            if (_currentState.Checkpoint is { } checkpoint
                && availabilityTime.Value < checkpoint.AvailabilityTime.Value)
            {
                availabilityTime = checkpoint.AvailabilityTime;
            }
            long stableSequence = NextStableSequence(intakeSequence);
            SignalScenarioInput input = SignalScenarioInput.Invalidate(_streamId, eventId,
                episode.Identity.SignalId, reason, bar.EventTime, availabilityTime, stableSequence);
            SignalScenarioProjectionTransition transition = _scenarioEngine.Apply(_scenarioSnapshot, input);
            if (transition.Status is SignalScenarioTransitionStatus.Late
                or SignalScenarioTransitionStatus.UnknownPolicy or SignalScenarioTransitionStatus.IdentityConflict)
            {
                throw new InvalidOperationException("The opposite-breakout scenario transition failed.");
            }
            Commit(new SignalJournalCommit(_streamId, CurrentInputSequence,
                checked(CurrentInputSequence + 1), eventId, inputHash, input.EventTime,
                input.AvailabilityTime, stableSequence, input.InputHash, transition.NextSnapshot,
                transition.EmittedEvents, null, null, null));
        }
    }

    private void CommitCandidate(NativePublicKlineEvaluation evaluation,
        SetupCandidate candidate, string sourceEventId, string inputHash,
        UtcTimestamp availabilityTime, long intakeSequence, bool isRecovery)
    {
        _processingStage = "candidate-anchor";
        string scenarioEventId = ScenarioInputEventId(sourceEventId, candidate);
        if (_committedInputEventIds.Contains(scenarioEventId))
        {
            SetEntryStage(candidate, "qualification", "Passed", ["candidate-already-committed"], "AlreadyCommitted");
            return;
        }

        ScreenerBar? anchorBar = candidate.AnchorBar;
        if (anchorBar is null)
        {
            PriceContextPivotKind anchorKind = candidate.Direction == Direction.Long
                ? PriceContextPivotKind.Low : PriceContextPivotKind.High;
            anchorBar = evaluation.LaneA.PriceContext.ConfirmedPivots.Pivots
                .Where(item => item.Kind == anchorKind
                    && item.PivotBar.EventTime.Value < candidate.SignalBar.EventTime.Value
                    && item.ConfirmationSequence <= evaluation.IntakeSequence)
                .OrderBy(static item => item.ConfirmationTime.Value)
                .ThenBy(static item => item.ConfirmationSequence)
                .LastOrDefault()?.PivotBar;
        }
        if (anchorBar is null
            || anchorBar.EventTime.Value >= candidate.SignalBar.EventTime.Value
            || anchorBar.AvailabilityTime.Value > evaluation.LaneA.SetupObservations.Cursor.AsOf.Value)
        {
            SetEntryStage(candidate, "geometry", "Unknown", ["confirmed-setup-anchor-unavailable"], "Rejected");
            CommitDiagnostic(scenarioEventId, inputHash, candidate.SignalBar.EventTime,
                availabilityTime, intakeSequence,
                "confirmed-setup-anchor-unavailable",
                ["confirmed-setup-anchor-unavailable"]);
            return;
        }

        SignalMultiLaneInput? multiLaneInput = null;
        if (_multiLane is not null && (!isRecovery || _experimentalExitSetVersion is null))
        {
            if (isRecovery)
            {
                CommitDiagnostic(scenarioEventId, inputHash, candidate.SignalBar.EventTime,
                    availabilityTime, intakeSequence, "multi-lane-recovery-unavailable",
                    ["multi-lane-recovery-evidence-unavailable"]);
                return;
            }
            _processingStage = "candidate-auxiliary-context";
            multiLaneInput = _multiLane.Capture(candidate.Direction,
                evaluation.LaneA.SetupObservations.Cursor.AsOf);
            if (multiLaneInput.InstrumentId.Value != Symbol
                || multiLaneInput.Direction != candidate.Direction
                || multiLaneInput.Policy != _multiLane.Policy
                || multiLaneInput.DecisionAt.Value < availabilityTime.Value)
            {
                throw new InvalidDataException("The multi-lane input does not match its signal.");
            }
            SignalMultiLaneAssessment assessment =
                SignalMultiLaneResearchEvaluator.Evaluate(multiLaneInput);
            availabilityTime = multiLaneInput.DecisionAt;
            if (!assessment.IsAllowed && candidate.Family != SetupType.DonchianFlowBreakout)
            {
                SetEntryDiagnosticContext(candidate, multiLaneInput);
                SetEntryStage(candidate, "qualification", "Failed", assessment.Reasons, "Rejected");
                CommitDiagnostic(scenarioEventId, inputHash, candidate.SignalBar.EventTime,
                    availabilityTime, intakeSequence, "multi-lane-blocked",
                    assessment.Reasons.Append($"lane-b-{assessment.LaneB.ToString().ToLowerInvariant()}")
                        .Append($"lane-c-{assessment.LaneC.ToString().ToLowerInvariant()}"));
                return;
            }
        }

        SignalScenarioAnchor anchor = SignalScenarioAnchor.Create(
            new InstrumentId(Symbol), BinanceKlineIdentity.VenueName, _feed.SetupTimeframe,
            candidate.Direction, candidate.Family, _profile.ProfileVersion!,
            candidate.AlgorithmVersion, anchorBar.Bar.EventId,
            anchorBar.EventTime, anchorBar.StableSequence);
        SetEntryIdentity(candidate, anchor.Identity.SignalId, multiLaneInput);
        _processingStage = "signal-provenance";
        SignalScenarioProcessedInput? prior = _scenarioSnapshot.ProcessedInputs
            .FirstOrDefault(item => StringComparer.Ordinal.Equals(item.StreamId, _streamId)
                && StringComparer.Ordinal.Equals(item.EventId, scenarioEventId));
        long stableSequence = prior?.StableSequence ?? NextStableSequence(intakeSequence);
        SignalScenarioInput scenarioInput = SignalScenarioInput.Confirm(_streamId,
            scenarioEventId, anchor, candidate.SignalBar.EventTime,
            availabilityTime, stableSequence);
        if (prior is not null)
        {
            if (!StringComparer.Ordinal.Equals(prior.InputHash, scenarioInput.InputHash))
            {
                throw new InvalidOperationException(
                    "A persisted scenario input identity has conflicting content.");
            }

            return;
        }

        ScreenerBar[]? rearmBars = _experimentalExitSetVersion is not null && !isRecovery
            && candidate.Family == SetupType.DonchianFlowBreakout && _feed.SetupTimeframe == "1h"
            ? evaluation.Input.SetupBars.Where(bar => bar.IsEligible(evaluation.LaneA.SetupObservations.Cursor)).ToArray()
            : null;
        if (rearmBars is not null && SignalScenarioProjectionEngine.DonchianRearm(
                _scenarioSnapshot, scenarioInput, rearmBars) is { } marker)
            candidate = candidate with { Reasons = new ImmutableValueList<string>(candidate.Reasons.Append(marker)) };
        (SignalRecord Signal, SignalEvidenceRecord Evidence) signal =
            CreateSignal(evaluation, candidate, anchor.Identity, anchorBar, multiLaneInput);
        decimal? experimentalInitialStop = null;
        decimal? experimentalFixedTarget = null;
        if (_experimentalExitSetVersion is not null)
        {
            if (!SignalOnlyExitScenarioProjector.TryReadGeometry(signal.Signal,
                    signal.Evidence, out decimal initialStop,
                    out experimentalFixedTarget))
            {
                SetEntryStage(candidate, "geometry", "Unknown",
                    [signal.Signal.PriceLevels?.UnknownReason ?? "experimental-protective-stop-unavailable"], "Rejected");
                CommitDiagnostic(scenarioEventId, inputHash,
                    candidate.SignalBar.EventTime, availabilityTime, intakeSequence,
                    "experimental-protective-stop-unavailable",
                    ["experimental-signal-not-published-without-initial-stop"]);
                return;
            }
            experimentalInitialStop = initialStop;
            SetEntryStage(candidate, "geometry", "Passed", ["initial-protective-stop-valid"]);
        }
        if (isRecovery && _experimentalExitSetVersion is not null)
        {
            SetEntryStage(candidate, "qualification", "NotApplicable",
                ["historical-recovery-entry-not-published"], "RecoverySuppressed");
            CommitDiagnostic(scenarioEventId, inputHash, candidate.SignalBar.EventTime,
                availabilityTime, intakeSequence, "historical-entry-suppressed",
                ["historical-recovery-entry-not-published"]);
            return;
        }
        _processingStage = "scenario-qualification";
        SignalScenarioProjectionTransition transition = _scenarioEngine.Apply(
            _scenarioSnapshot, scenarioInput, rearmBars);
        if (transition.Status == SignalScenarioTransitionStatus.IdentityConflict)
        {
            throw new InvalidOperationException(
                "The scenario projector detected an input identity conflict.");
        }

        if (transition.Status is SignalScenarioTransitionStatus.Late
            or SignalScenarioTransitionStatus.UnknownPolicy)
        {
            SetEntryStage(candidate, "qualification", "Failed", [transition.ReasonCode], "Rejected");
            CommitDiagnostic(scenarioEventId, inputHash,
                candidate.SignalBar.EventTime, availabilityTime, intakeSequence,
                "scenario-input-not-applied", [transition.ReasonCode]);
            return;
        }

        SignalScenarioEvent? alert = transition.EmittedEvents.FirstOrDefault(item =>
            item.Kind == SignalScenarioEventKind.AlertCreated);
        SetEntryStage(candidate, "qualification", transition.Status == SignalScenarioTransitionStatus.Rejected ? "Failed" : "Passed",
            [transition.ReasonCode, "experimental-signal-only-not-execution-qualified"],
            transition.Status == SignalScenarioTransitionStatus.Rejected ? "Rejected"
                : transition.Status == SignalScenarioTransitionStatus.Continued ? "Continued" : "Confirmed");
        SignalScenarioProjectionSnapshot nextSnapshot = transition.NextSnapshot;
        List<SignalScenarioEvent> emitted = [.. transition.EmittedEvents];
        SignalJournalDiagnostic? diagnostic = transition.Status
            == SignalScenarioTransitionStatus.Rejected
            ? SignalJournalDiagnostic.Create(_streamId, scenarioEventId, inputHash,
                "scenario-transition-rejected", [transition.ReasonCode])
            : null;
        if (alert is not null && _experimentalExitSetVersion is not null)
        {
            nextSnapshot = SignalOnlyExitScenarioProjector.AddCreated(nextSnapshot,
                scenarioInput, signal.Signal, experimentalInitialStop!.Value,
                experimentalFixedTarget, _scenarioSnapshot.Policies,
                out SignalScenarioEvent[] created, _filledExitTickAt is not null,
                _filledExitTickAt?.Invoke(signal.Signal.BarInterval.CloseTime.Value),
                isRecovery ? "Recovery" : "Live");
            emitted.AddRange(created);
            SignalJournalSignal chartSignal = new(signal.Signal, signal.Evidence);
            _processingStage = "entry-saved-evidence-chart";
            SignalJournalChartReference[] charts = SaveChangedSignalCharts(nextSnapshot,
                emitted, evaluation, chartSignal);
            (BoberResearchPoint? boberFeatures,
                BoberExitResearchPoint? boberExitFeatures) = ReadCurrentBoberEvidence(
                    evaluation, sourceEventId);
            diagnostic = SignalJournalDiagnostic.Create(_streamId, scenarioEventId,
                inputHash, "experimental-signal-entry",
                ["experimental-edge-not-confirmed", "modeled-not-executed"],
                boberFeatures, boberExitFeatures, charts, _experimentalCurrentMarketState);
        }
        bool processed = nextSnapshot.ProcessedInputs.Any(item =>
            StringComparer.Ordinal.Equals(item.StreamId, _streamId)
            && StringComparer.Ordinal.Equals(item.EventId, scenarioEventId)
            && StringComparer.Ordinal.Equals(item.InputHash, scenarioInput.InputHash));
        Commit(new SignalJournalCommit(_streamId, CurrentInputSequence,
            checked(CurrentInputSequence + 1), scenarioEventId, inputHash,
            scenarioInput.EventTime, scenarioInput.AvailabilityTime, stableSequence,
            processed ? scenarioInput.InputHash : null, nextSnapshot,
            emitted, alert is null ? null : signal.Signal,
            alert is null ? null : signal.Evidence, diagnostic));
        if (alert is not null && _experimentalExitSetVersion is null
            && candidate.Family == SetupType.DonchianFlowBreakout)
            _donchianExitLevels[signal.Signal.Identity.SignalId] = ReadDonchianExitLevels(signal.Evidence);
    }

    private (SignalRecord Signal, SignalEvidenceRecord Evidence) CreateSignal(
        NativePublicKlineEvaluation evaluation, SetupCandidate candidate,
        SignalIdentity identity, ScreenerBar anchorBar, SignalMultiLaneInput? multiLaneInput)
    {
        ScreenerBar signalBar = candidate.SignalBar;
        string setupVersion = _profile.Setup!.SourceVersion!;
        string contextVersion = _profile.Context!.SourceVersion!;
        List<SignalInputReference> references = [];
        HashSet<string> setupEventIds = new(StringComparer.Ordinal);
        foreach (ScreenerBar bar in evaluation.Input.SetupBars.Append(anchorBar))
        {
            if (setupEventIds.Add(bar.Bar.EventId))
            {
                references.Add(CreateInputReference(bar, SignalInputRole.Setup,
                    _feed.SetupTimeframe, setupVersion));
            }
        }

        if (candidate.Family != SetupType.DonchianFlowBreakout || _researchStrategies is not null)
        {
            foreach (ScreenerBar bar in evaluation.Input.HtfBars)
            {
                references.Add(CreateInputReference(bar, SignalInputRole.HigherTimeframe,
                    _feed.ContextTimeframe, contextVersion));
            }

            if (evaluation.HtfCutEventId is null || evaluation.HtfCutTime is null
                || !references.Any(reference => reference.Role == SignalInputRole.HigherTimeframe
                    && StringComparer.Ordinal.Equals(reference.EventId, evaluation.HtfCutEventId)))
            {
                throw new InvalidDataException(
                    "A confirmed signal is missing its causal higher-timeframe cut.");
            }
        }

        CausalEventCursor decisionCut = evaluation.LaneA.SetupObservations.Cursor;
        SignalProvenance provenance = candidate.Family == SetupType.DonchianFlowBreakout && _researchStrategies is not null
            ? SignalProvenance.CreateWithHtfDonchian(_profile.ProfileVersion!, _profileHash, decisionCut, decisionCut, references)
            : SignalProvenance.Create(_profile.ProfileVersion!, _profileHash, decisionCut, decisionCut, references);
        IEnumerable<string> featureReasons = candidate.Family == SetupType.DonchianFlowBreakout
            && _researchStrategies is null
                ? [] : evaluation.LaneA.Quality.Features.SelectMany(static feature => feature.Reasons);
        string[] qualityReasons = featureReasons.Concat(candidate.Reasons)
            .Where(static reason => !string.IsNullOrWhiteSpace(reason))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static reason => reason, StringComparer.Ordinal)
            .ToArray();
        SignalMarketContext? marketContext = _multiLane is ISignalMarketContextSource contextSource
            && multiLaneInput is not null && _profile.Indicators?.BoundaryMinimumChannelWidth is { } binSize
                ? candidate.Family == SetupType.DonchianFlowBreakout
                    ? SignalMarketContextCapture.FromLive(evaluation, contextSource, binSize, multiLaneInput.DecisionAt)
                    : SignalMarketContextCapture.FromDecision(evaluation, multiLaneInput, contextSource, binSize)
                : null;
        SignalEvidenceRecord evidence = SignalEvidenceRecord.Create(identity,
            provenance, SignalEvidenceState.Complete, qualityReasons,
            candidate.Family == SetupType.DonchianFlowBreakout ? null : multiLaneInput, marketContext);
        decimal? structuralExtreme = candidate.Family == SetupType.FailedBreakoutReclaim
            && SignalResearchStrategyEvaluator.TryParseSweepExtreme(candidate.Reasons, out decimal parsedSweepExtreme)
            ? parsedSweepExtreme
            : null;
        SignalPriceLevels? priceLevels = _priceLevelsPolicy is null
            || candidate.Family == SetupType.DonchianFlowBreakout ? null
            : SignalPriceLevelEvaluator.Evaluate(evaluation.LaneA.PriceContext, signalBar,
                candidate.Family, candidate.Direction, _priceLevelsPolicy, structuralExtreme);
        SignalRecord signal = SignalRecord.Create(identity, evidence,
            SignalAssessmentState.ConfirmedOnClosedBar,
            new SignalBarInterval(signalBar.Bar.OpenTime, signalBar.Bar.CloseTime),
            multiLaneInput?.DecisionAt ?? decisionCut.AsOf,
            new SignalReferencePrice(signalBar.SourceId, setupVersion,
                signalBar.Bar.EventId, signalBar.EventTime, signalBar.Bar.Close),
            priceLevels: priceLevels);
        return (signal, evidence);
    }

    private SignalInputReference CreateInputReference(ScreenerBar bar,
        SignalInputRole role, string timeframe, string sourceVersion)
    {
        if (!_revisionHashes.TryGetValue(bar.Bar.EventId, out string? revisionHash))
        {
            throw new InvalidDataException(
                "A signal provenance bar is missing its durable public input hash.");
        }

        return new SignalInputReference(bar.SourceId, sourceVersion, bar.Bar.EventId,
            revisionHash, role, timeframe, bar.EventTime, bar.AvailabilityTime,
            bar.StableSequence);
    }

    private void CommitDiagnostic(string eventId, string inputHash,
        UtcTimestamp eventTime, UtcTimestamp availabilityTime, long intakeSequence,
        string code, IEnumerable<string> reasons, IEnumerable<SignalEntryEvaluation>? entryEvaluations = null)
    {
        SignalJournalDiagnostic diagnostic = SignalJournalDiagnostic.Create(
            _streamId, eventId, inputHash, code, reasons, entryEvaluations: entryEvaluations);
        long stableSequence = NextStableSequence(intakeSequence);
        // The journal cursor orders projections; the original receipt time remains in the input ledger.
        if (_currentState.Checkpoint is { } checkpoint
            && availabilityTime.Value < checkpoint.AvailabilityTime.Value)
        {
            availabilityTime = checkpoint.AvailabilityTime;
        }
        SignalScenarioInput observation = SignalScenarioInput.Observe(_streamId, eventId,
            eventTime, availabilityTime, stableSequence);
        SignalScenarioProjectionTransition transition = _scenarioEngine.Apply(
            _scenarioSnapshot, observation);
        if (transition.Status is SignalScenarioTransitionStatus.IdentityConflict
            or SignalScenarioTransitionStatus.UnknownPolicy)
        {
            throw new InvalidOperationException("The scenario observation could not be committed.");
        }
        bool applied = transition.Status == SignalScenarioTransitionStatus.Applied;
        Commit(new SignalJournalCommit(_streamId, CurrentInputSequence,
            checked(CurrentInputSequence + 1), eventId, inputHash, eventTime,
            availabilityTime, stableSequence, applied ? observation.InputHash : null,
            transition.NextSnapshot, transition.EmittedEvents, diagnostic: diagnostic));
    }

    private void Commit(SignalJournalCommit commit, IReadOnlySet<string>? liveTargetOutboxEventIds = null)
    {
        _signalJournal.Append(commit, liveTargetOutboxEventIds);
        _currentState = _signalJournal.ReadCurrentState(_streamId);
        _scenarioSnapshot = _currentState.ScenarioSnapshot
            ?? throw new InvalidDataException(
                "The committed signal journal is missing its scenario checkpoint.");
        _committedInputEventIds.Add(commit.InputEventId);
        if (commit.SignalRecord is { } signal && commit.EvidenceRecord is { } evidence)
            _signalsById[signal.Identity.SignalId] = new SignalJournalSignal(signal, evidence);
        foreach (SignalScenarioEvent item in commit.NewScenarioEvents)
        {
            if (item.Kind is SignalScenarioEventKind.Canceled or SignalScenarioEventKind.Expired)
            {
                _donchianExitLevels.Remove(item.SignalId);
            }
        }
    }

    private void RememberRevision(NativeBarInputLedgerReceipt receipt)
    {
        if (receipt.EventId is null || receipt.RevisionHash is null
            || receipt.Status is not (NativeBarInputReceiptStatus.Accepted
                or NativeBarInputReceiptStatus.Duplicate))
        {
            return;
        }

        if (_revisionHashes.TryGetValue(receipt.EventId, out string? priorHash)
            && !StringComparer.Ordinal.Equals(priorHash, receipt.RevisionHash))
        {
            throw new InvalidOperationException(
                "A public input identity has conflicting durable content hashes.");
        }

        _revisionHashes[receipt.EventId] = receipt.RevisionHash;
    }

    private long CurrentInputSequence => _currentState.Checkpoint?.InputSequence ?? 0;

    private long NextStableSequence(long intakeSequence) => checked(Math.Max(
        _currentState.Checkpoint?.StableSequence ?? 0, intakeSequence) + 1);

    private static string? ComputeLegacyFiveToTwentyProfileHash(PublicSignalProfileConfiguration profile,
        SignalMultiLanePolicy? policy, SignalResearchStrategyPolicy? researchStrategies,
        SignalPriceLevelPolicy? priceLevelsPolicy, DonchianFlowSignalPolicy? donchianFlowPolicy,
        string? experimentalExitSetVersion)
    {
        if (profile.Universe is not
            {
                SelectionVersion: "local-experimental-twenty-public-v1",
                MinimumSymbols: 1,
                MaximumSymbols: 20
            })
        {
            return null;
        }

        PublicSignalProfileConfiguration legacyProfile = new(
            profile.FormatVersion,
            profile.ProfileVersion,
            profile.Setup,
            profile.Context,
            profile.Indicators,
            new PublicSignalUniverseConfiguration("local-experimental-five-public-v1", 1, 5));
        return ComputeConfiguredProfileHash(legacyProfile, policy, researchStrategies,
            priceLevelsPolicy, donchianFlowPolicy, experimentalExitSetVersion);
    }

    internal static string ComputeConfiguredProfileHash(PublicSignalProfileConfiguration profile,
        SignalMultiLanePolicy? policy, SignalResearchStrategyPolicy? researchStrategies,
        SignalPriceLevelPolicy? priceLevelsPolicy, DonchianFlowSignalPolicy? donchianFlowPolicy,
        string? experimentalExitSetVersion = null)
    {
        string profileHash = donchianFlowPolicy is null
            ? ComputeProfileHash(profile, policy, researchStrategies, priceLevelsPolicy)
            : researchStrategies is null
                ? Hash(CoreJsonSerializer.Serialize(new { Profile = profile, DonchianFlowPolicy = donchianFlowPolicy }))
                : Hash(CoreJsonSerializer.Serialize(new
                {
                    Profile = profile,
                    MultiLanePolicy = policy,
                    ResearchStrategies = researchStrategies,
                    PriceLevelsPolicy = priceLevelsPolicy,
                    DonchianFlowPolicy = donchianFlowPolicy
                }));
        return experimentalExitSetVersion is null ? profileHash
            : Hash(CoreJsonSerializer.Serialize(new
            {
                ProfileHash = profileHash,
                ExperimentalExitSetVersion = experimentalExitSetVersion
            }));
    }

    private static string ComputeProfileHash(PublicSignalProfileConfiguration profile,
        SignalMultiLanePolicy? policy, SignalResearchStrategyPolicy? researchStrategies,
        SignalPriceLevelPolicy? priceLevelsPolicy)
    {
        if (priceLevelsPolicy is not null)
        {
            return Hash(CoreJsonSerializer.Serialize(new
            {
                Profile = profile,
                MultiLanePolicy = policy,
                ResearchStrategies = researchStrategies,
                PriceLevelsPolicy = priceLevelsPolicy
            }));
        }
        string json = researchStrategies is not null
            ? CoreJsonSerializer.Serialize(new { Profile = profile, MultiLanePolicy = policy, ResearchStrategies = researchStrategies })
            : policy is null ? CoreJsonSerializer.Serialize(profile)
                : CoreJsonSerializer.Serialize(new { Profile = profile, MultiLanePolicy = policy });
        return Hash(json);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static string ReceiptHash(NativeBarInputLedgerReceipt receipt) =>
        receipt.RevisionHash ?? Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(receipt.PayloadJson))).ToLowerInvariant();

    internal static string SourceEventId(string inputEventId)
    {
        const string experimentalPrefix = "experimental-state:";
        if (inputEventId.StartsWith(experimentalPrefix, StringComparison.Ordinal))
            return inputEventId[experimentalPrefix.Length..];
        const string invalidatePrefix = "scenario-invalidate:";
        if (inputEventId.StartsWith(invalidatePrefix, StringComparison.Ordinal))
        {
            int separator = inputEventId.LastIndexOf(':');
            if (separator > invalidatePrefix.Length
                && inputEventId.Length - separator - 1 == 64
                && IsLowerHex(inputEventId.AsSpan(separator + 1)))
            {
                return inputEventId[invalidatePrefix.Length..separator];
            }
            return inputEventId;
        }

        const string prefix = "scenario-confirm:";
        if (!inputEventId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return inputEventId;
        }

        int directionSeparator = inputEventId.LastIndexOf(':');
        int familySeparator = directionSeparator > prefix.Length
            ? inputEventId.LastIndexOf(':', directionSeparator - 1) : -1;
        if (familySeparator <= prefix.Length
            || directionSeparator <= familySeparator + 1)
        {
            return inputEventId;
        }

        string family = inputEventId[(familySeparator + 1)..directionSeparator];
        string direction = inputEventId[(directionSeparator + 1)..];
        if (!Enum.TryParse(family, out SetupType parsedFamily)
            || !Enum.IsDefined(parsedFamily)
            || !StringComparer.Ordinal.Equals(parsedFamily.ToString(), family)
            || direction is not (nameof(Direction.Long) or nameof(Direction.Short)))
        {
            return inputEventId;
        }

        return inputEventId[prefix.Length..familySeparator];
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (char character in value)
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                return false;
            }
        }
        return true;
    }

    private static bool EnabledBaselineComplete(NativePublicKlineEvaluation evaluation,
        SignalResearchStrategyPolicy? policy)
    {
        LaneASetupObservationProjection projection = evaluation.LaneA.SetupObservations;
        if (policy is null)
        {
            return projection.IsComplete;
        }
        string timeframe = evaluation.Input.SetupTimeframe;
        return (!policy.BoundaryTimeframes.Contains(timeframe)
                || projection.BoundaryLongStatus != LaneASetupObservationStatus.Unknown
                    && projection.BoundaryShortStatus != LaneASetupObservationStatus.Unknown)
            && (!policy.CenterRetestTimeframes.Contains(timeframe)
                || projection.CenterRetestLongStatus != LaneASetupObservationStatus.Unknown
                    && projection.CenterRetestShortStatus != LaneASetupObservationStatus.Unknown);
    }

    private static SetupCandidate[] ConfirmedCandidates(
        NativePublicKlineEvaluation evaluation, SignalResearchStrategyEvaluation? research,
        SignalResearchStrategyPolicy? policy, string? researchStrategyHash)
    {
        LaneASetupObservationProjection projection = evaluation.LaneA.SetupObservations;
        List<SetupCandidate> candidates = [];
        string timeframe = evaluation.Input.SetupTimeframe;
        if (policy is null || policy.BoundaryTimeframes.Contains(timeframe))
        {
            AddBoundary(Direction.Long, projection.BoundaryLongStatus,
                evaluation.LaneA.BoundaryRejection.Long);
            AddBoundary(Direction.Short, projection.BoundaryShortStatus,
                evaluation.LaneA.BoundaryRejection.Short);
        }
        if (policy is null || policy.CenterRetestTimeframes.Contains(timeframe))
        {
            AddCenter(Direction.Long, projection.CenterRetestLongStatus,
                evaluation.LaneA.CenterRetest.Long);
            AddCenter(Direction.Short, projection.CenterRetestShortStatus,
                evaluation.LaneA.CenterRetest.Short);
        }
        if (research is not null)
        {
            foreach (SignalResearchStrategyCandidate item in research.Candidates)
            {
                candidates.Add(new SetupCandidate(item.Family, item.Direction, item.SignalBar,
                    item.Reasons, $"{item.AlgorithmVersion}:{researchStrategyHash}", item.AnchorBar));
            }
        }
        return [.. candidates];

        void AddBoundary(Direction direction, LaneASetupObservationStatus status,
            BoundaryRejectionSetupObservation observation)
        {
            if (status != LaneASetupObservationStatus.Confirmed)
            {
                return;
            }

            if (!observation.IsReady || observation.SignalBar is null)
            {
                throw new InvalidDataException(
                    "The passive SETUP-01 projection disagrees with evaluator evidence.");
            }

            candidates.Add(new SetupCandidate(SetupType.BoundaryRejection, direction,
                observation.SignalBar, observation.Reasons,
                BoundaryRejectionSetupResult.CurrentAlgorithmVersion));
        }

        void AddCenter(Direction direction, LaneASetupObservationStatus status,
            CenterRetestSetupObservation observation)
        {
            if (status != LaneASetupObservationStatus.Confirmed)
            {
                return;
            }

            if (!observation.IsReady || observation.SignalBar is null)
            {
                throw new InvalidDataException(
                    "The passive SETUP-02 projection disagrees with evaluator evidence.");
            }

            candidates.Add(new SetupCandidate(SetupType.CenterRetest, direction,
                observation.SignalBar, observation.Reasons,
                CenterRetestSetupResult.CurrentAlgorithmVersion));
        }
    }

    private static string[] EvaluationReasons(
        NativePublicKlineEvaluation evaluation)
    {
        IEnumerable<string> reasons = evaluation.ReadinessReasons
            .Concat(evaluation.LaneA.Quality.Features.SelectMany(
                static feature => feature.Reasons))
            .Concat(evaluation.LaneA.BoundaryRejection.Long.Reasons)
            .Concat(evaluation.LaneA.BoundaryRejection.Short.Reasons)
            .Concat(evaluation.LaneA.CenterRetest.Long.Reasons)
            .Concat(evaluation.LaneA.CenterRetest.Short.Reasons);
        string[] stable = reasons.Where(static reason => !string.IsNullOrWhiteSpace(reason))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static reason => reason, StringComparer.Ordinal)
            .ToArray();
        return stable.Length == 0 ? ["signal-evidence-unknown"] : stable;
    }

    private static DonchianExitLevels ReadDonchianExitLevels(SignalEvidenceRecord evidence)
    {
        decimal? ReadLevel(string prefix)
        {
            foreach (string reason in evidence.QualityReasons)
            {
                if (reason.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return decimal.TryParse(reason.AsSpan(prefix.Length), NumberStyles.Number,
                        CultureInfo.InvariantCulture, out decimal value) ? value : null;
                }
            }
            return null;
        }
        return new DonchianExitLevels(ReadLevel("model-stop:"), ReadLevel("model-target:"));
    }

    private readonly record struct DonchianExitLevels(decimal? Stop, decimal? Target);

    private static string ScenarioInputEventId(string sourceEventId,
        SetupCandidate candidate) =>
        $"scenario-confirm:{sourceEventId}:{candidate.Family}:{candidate.Direction}";

    private sealed record SetupCandidate(SetupType Family, Direction Direction,
        ScreenerBar SignalBar, ImmutableValueList<string> Reasons,
        string AlgorithmVersion, ScreenerBar? AnchorBar = null);
}
