using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>Finite, availability-ordered scenario replay. No exchange execution or actual-net authority.</summary>
public static partial class ModeledEconomicReplayCoordinator
{
    public static ModeledEconomicReplayResult Replay(EconomicReplayPolicy policy, IEnumerable<EconomicPositionRequest> requests,
        IEnumerable<EconomicReplayObservation> observations, CancellationToken cancellationToken = default) =>
        ReplayCore(policy, requests, observations, null, cancellationToken);

    internal static ModeledEconomicReplayResult ReplayCore(EconomicReplayPolicy policy, IEnumerable<EconomicPositionRequest> requests,
        IEnumerable<EconomicReplayObservation> observations, ProposalHistoricalOrder? historical, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(observations);
        List<EconomicPositionRequest> candidates = [];
        HashSet<string> requestIds = new(StringComparer.Ordinal);
        HashSet<long> requestSequences = [];
        foreach (EconomicPositionRequest request in requests)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (candidates.Count == policy.Limits.MaximumCandidates || !requestIds.Add(request.PositionId)
                || !requestSequences.Add(request.StableSequence)) throw new ArgumentException("Bounded unique candidates required.", nameof(requests));
            candidates.Add(request);
        }
        candidates.Sort(static (a, b) => a.DecisionTime.Value != b.DecisionTime.Value
            ? a.DecisionTime.Value.CompareTo(b.DecisionTime.Value) : a.StableSequence.CompareTo(b.StableSequence));
        Dictionary<string, EconomicReplayObservation> unique = new(StringComparer.Ordinal);
        HashSet<long> sequences = [];
        int supplied = 0;
        foreach (EconomicReplayObservation observation in observations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(observation);
            if (++supplied > policy.Limits.MaximumObservations) throw new ArgumentException("Observation budget exceeded.", nameof(observations));
            if (unique.TryGetValue(observation.ObservationId, out EconomicReplayObservation? prior))
            {
                if (prior != observation) throw new ArgumentException("Conflicting observation identity.", nameof(observations));
                continue;
            }
            if (!sequences.Add(observation.StableSequence)) throw new ArgumentException("Conflicting observation sequence.", nameof(observations));
            unique.Add(observation.ObservationId, observation);
        }
        List<EconomicReplayObservation> ordered = new(unique.Values);
        ordered.Sort(static (a, b) => a.AvailableAt.Value != b.AvailableAt.Value
            ? a.AvailableAt.Value.CompareTo(b.AvailableAt.Value) : a.EventTime.Value != b.EventTime.Value
                ? a.EventTime.Value.CompareTo(b.EventTime.Value) : a.StableSequence.CompareTo(b.StableSequence));
        ReplayState state = new(policy, candidates, historical);
        foreach (EconomicReplayObservation observation in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            state.Process(observation);
        }
        return state.Complete();
    }

    private sealed class Position
    {
        public readonly EconomicPositionRequest Request;
        public readonly decimal Quantity;
        public readonly List<ModeledEconomicFill> Fills = [];
        public readonly List<EconomicStopAmendment> Amendments = [];
        public EconomicPositionState State;
        public decimal Unfilled, Open, Filled, AverageEntry, Reserved, Gross;
        public decimal Stop;
        public decimal? Mark;
        public decimal? Target;
        public EconomicCostAttribution Costs = EconomicCostAttribution.Zero;
        public UtcTimestamp? Entered, Exited, ExitDue, ReverseDue, AmendDue, AmendKnown;
        public decimal? PendingStop, TriggerPrice, TargetRemaining;
        public EconomicFillRole? ExitRole;
        public string? AmendSource;
        public string Reason = "entry-path-or-latency-not-observed";
        public bool TargetCompleted;

        public Position(EconomicPositionRequest request, EconomicReplayPolicy policy)
        {
            Request = request;
            Quantity = Unfilled = EconomicQuantizer.FloorQuantity(request.RequestedQuantity.Value, policy.InstrumentRules);
            Stop = EconomicQuantizer.ConservativePrice(request.Direction, EconomicFillRole.Stop, request.StopPrice.Value, policy.InstrumentRules);
            Target = request.TargetPrice is null ? null : EconomicQuantizer.ConservativePrice(request.Direction,
                EconomicFillRole.Target, request.TargetPrice.Value, policy.InstrumentRules);
            decimal entry = EconomicQuantizer.ConservativePrice(request.Direction, EconomicFillRole.Entry, request.ReferenceEntryPrice.Value, policy.InstrumentRules);
            State = EconomicPositionState.Pending;
            if (Quantity < policy.InstrumentRules.MinimumQuantity.Value || entry * Quantity < policy.InstrumentRules.MinimumNotional.Amount)
                Reject("quantity-or-reference-notional-below-minimum");
            else if (!Geometry(request.Direction, entry, Stop, Target)) Reject("tick-quantized-geometry-invalid");
        }
        public void Reject(string reason)
        {
            Reason = reason;
            Unfilled = 0m;
            State = Open > 0m ? EconomicPositionState.Open : EconomicPositionState.Rejected;
        }
    }

    private sealed partial class ReplayState
    {
        private readonly EconomicReplayPolicy _policy;
        private readonly Position[] _positions;
        private readonly Dictionary<InstrumentId, Queue<EconomicBarObservation>> _bars = [];
        private readonly Dictionary<InstrumentId, DateTimeOffset> _priceClock = [];
        private readonly List<EconomicLedgerEntry> _ledger = [];
        private readonly List<EconomicPortfolioSample> _samples = [];
        private readonly List<string> _diagnostics = [];
        private decimal _cash, _peak, _drawdown, _tradeRemaining;

        public ReplayState(EconomicReplayPolicy policy, List<EconomicPositionRequest> requests, ProposalHistoricalOrder? historical)
        {
            _policy = policy;
            _historical = historical;
            _positions = new Position[requests.Count];
            for (int i = 0; i < requests.Count; i++) _positions[i] = new(requests[i], policy);
            _cash = _peak = policy.InitialCash.Amount;
        }

        public void Process(EconomicReplayObservation observation)
        {
            bool relevant = false;
            foreach (Position position in _positions)
                if (position.Request.InstrumentId == observation.InstrumentId) { relevant = true; break; }
            if (!relevant) return;
            _tradeRemaining = observation is EconomicTradeObservation trade ? trade.Quantity.Value : 0m;
            if (observation is EconomicFundingObservation funding) ApplyFunding(funding);
            else
            {
                if (_priceClock.TryGetValue(observation.InstrumentId, out DateTimeOffset prior) && observation.EventTime.Value < prior)
                    throw new InvalidDataException("Late price availability requires a separately declared price-path model.");
                _priceClock[observation.InstrumentId] = observation.EventTime.Value;
                foreach (Position position in _positions)
                    if (position.Request.InstrumentId == observation.InstrumentId)
                    {
                        position.Mark = observation.MarkPrice?.Value;
                        DateTimeOffset effectiveCut = observation is EconomicBarObservation interval ? interval.OpenTime.Value : observation.EventTime.Value;
                        if (position.Open > 0m && position.PendingStop is { } next && position.AmendDue!.Value <= effectiveCut)
                        {
                            decimal before = position.Stop;
                            position.Stop = position.Request.Direction == Direction.Long ? Math.Max(before, next) : Math.Min(before, next);
                            if (before != position.Stop) position.Amendments.Add(new(position.AmendSource!, position.AmendKnown!,
                                position.AmendDue, before, position.Stop));
                            position.PendingStop = null;
                        }
                    }
                if (_policy.SameTimestampOrdering == EconomicSameTimestampOrdering.ExitsBeforeEntries) { Exits(observation); Entries(observation); }
                else { Entries(observation); Exits(observation); }
                if (observation is EconomicBarObservation bar) Manage(bar);
            }
            Sample(observation);
        }

        private void Entries(EconomicReplayObservation observation)
        {
            if (observation is EconomicBarObservation { HasCompleteTradeCoverage: true }) return;
            foreach (Position position in _positions)
            {
                if (position.Request.InstrumentId != observation.InstrumentId || position.Unfilled <= 0m
                    || position.State is not (EconomicPositionState.Pending or EconomicPositionState.Open)
                    || position.ExitRole is not null || position.ReverseDue is not null
                    || observation.EventTime.Value < position.Request.DecisionTime.Value + position.Request.Entry.EventTimeLatency) continue;
                Fill(position, EconomicFillRole.Entry, position.Request.Entry, observation, null, null);
            }
        }

        private void Exits(EconomicReplayObservation observation)
        {
            foreach (Position position in _positions)
            {
                if (position.Request.InstrumentId != observation.InstrumentId || position.State != EconomicPositionState.Open || position.Open == 0m) continue;
                if (HistoricalClockExit(position, observation)) continue;
                if (position.ReverseDue is not null)
                {
                    if (observation.EventTime.Value < position.ReverseDue.Value) continue;
                    decimal? price = observation is EconomicTradeObservation trade ? trade.Price.Value
                        : observation is EconomicBarObservation bar && bar.OpenTime.Value >= position.ReverseDue.Value ? bar.Open.Value : null;
                    if (price is null) { Ambiguous(position, "reverse55-latency-inside-OHLC-bar"); continue; }
                    Fill(position, EconomicFillRole.Stop, position.Request.Stop, observation, price,
                        observation is EconomicBarObservation next ? next.OpenTime : null);
                    if (position.State == EconomicPositionState.Closed) position.Reason = "reverse55-next-eligible-price";
                    continue;
                }
                if (observation is EconomicBarObservation current
                    && (position.Entered!.Value >= current.EventTime.Value || current.HasCompleteTradeCoverage)) continue;
                if (position.ExitRole is { } pending)
                {
                    if (observation.EventTime.Value < position.ExitDue!.Value)
                    {
                        if (pending == EconomicFillRole.Target ? StopHit(position, observation) : TargetHit(position, observation))
                            Ambiguous(position, "exit-latency-crossed-by-opposite-trigger");
                        continue;
                    }
                    if (observation is EconomicBarObservation pendingBar && pendingBar.OpenTime.Value < position.ExitDue!.Value)
                    { Ambiguous(position, "exit-latency-inside-OHLC-bar"); continue; }
                    Fill(position, pending, pending == EconomicFillRole.Stop ? position.Request.Stop : position.Request.Target,
                        observation, observation is EconomicTradeObservation tick ? tick.Price.Value : ((EconomicBarObservation)observation).Open.Value,
                        observation is EconomicBarObservation eligibleBar ? eligibleBar.OpenTime : null);
                    continue;
                }
                bool stop = StopHit(position, observation), target = TargetHit(position, observation);
                if (stop && target)
                {
                    if (_historical is null) { Ambiguous(position, "same-OHLC-bar-stop-target-order-unknown"); continue; }
                    _diagnostics.Add(position.Request.PositionId + ":pessimistic-stop-first-OHLC-collision");
                }
                if (!stop && !target) continue;
                position.Unfilled = 0m;
                position.ExitRole = stop ? EconomicFillRole.Stop : EconomicFillRole.Target;
                EconomicExecutionPolicy execution = stop ? position.Request.Stop : position.Request.Target;
                position.ExitDue = new(observation.AvailableAt.Value + execution.EventTimeLatency);
                position.TriggerPrice = ExitReference(position, observation, stop);
                if (!stop && position.Request.Management.Rule == EconomicExitManagement.PartialTargetTrailing13)
                    position.TargetRemaining ??= position.Open * position.Request.Management.PartialFraction!.Value;
                if (execution.EventTimeLatency == TimeSpan.Zero)
                {
                    Fill(position, position.ExitRole.Value, execution, observation, position.TriggerPrice, null);
                    if (stop && target && _historical is not null && position.State == EconomicPositionState.Closed)
                        position.Reason = "pessimistic-stop-first-OHLC-collision";
                }
            }
        }

        private void Fill(Position position, EconomicFillRole role, EconomicExecutionPolicy execution,
            EconomicReplayObservation observation, decimal? forcedPrice, UtcTimestamp? filledAt)
        {
            if (position.Fills.Count == _policy.Limits.MaximumFillsPerPosition) throw new InvalidOperationException("Fill budget exceeded.");
            bool buy = EconomicQuantizer.IsBuy(position.Request.Direction, role);
            decimal reference = forcedPrice ?? observation.MarkPrice!.Value;
            decimal feeRate;
            decimal? selectedFee = execution.Liquidity == EconomicLiquidity.Maker ? _policy.Costs.MakerFeeRate : _policy.Costs.TakerFeeRate;
            if (selectedFee is null) { position.Reason = "fee-policy-unknown"; return; }
            feeRate = selectedFee.Value;
            decimal spread = 0m, slip = 0m, price;
            decimal available = role == EconomicFillRole.Entry ? position.Unfilled : position.Open;
            if (role == EconomicFillRole.Target && position.TargetRemaining is { } targetRemaining) available = Math.Min(available, targetRemaining);
            decimal quantity = available;
            if (execution.OrderType == EconomicOrderType.Limit)
            {
                if (observation is not EconomicTradeObservation tick || (buy ? tick.Price.Value > execution.LimitPrice!.Value : tick.Price.Value < execution.LimitPrice!.Value)) return;
                if (execution.Liquidity == EconomicLiquidity.Maker && !HistoricalRestingProxy(position, role, observation))
                {
                    if (observation.Bid is null || observation.Ask is null) { position.Reason = "maker-book-evidence-unknown"; return; }
                    if (buy ? execution.LimitPrice!.Value >= observation.Ask.Value : execution.LimitPrice!.Value <= observation.Bid.Value)
                    { position.Reject("marketable-limit-cannot-be-maker"); return; }
                }
                reference = price = EconomicQuantizer.ConservativePrice(position.Request.Direction, role, execution.LimitPrice!.Value, _policy.InstrumentRules);
                quantity = Math.Min(available, EconomicQuantizer.FloorQuantity(_tradeRemaining * execution.FillParticipation, _policy.InstrumentRules));
            }
            else
            {
                decimal? fullSpread = _policy.Costs.SpreadSource == EconomicSpreadSource.ScenarioAssumption ? _policy.Costs.ScenarioBidAskSpread
                    : observation.Ask is not null && observation.Bid is not null ? observation.Ask.Value - observation.Bid.Value : null;
                if (fullSpread is null || _policy.Costs.AdverseSlippagePerUnit is null) { position.Reason = "spread-or-slippage-unknown"; return; }
                spread = fullSpread.Value / 2m;
                price = EconomicQuantizer.ConservativePrice(position.Request.Direction, role,
                    reference + (buy ? 1m : -1m) * (spread + _policy.Costs.AdverseSlippagePerUnit.Value), _policy.InstrumentRules);
                slip = Math.Max(0m, (buy ? 1m : -1m) * (price - reference) - spread);
            }
            if (quantity < _policy.InstrumentRules.MinimumQuantity.Value || price * quantity < _policy.InstrumentRules.MinimumNotional.Amount)
            { position.Reason = "partial-fill-below-minimum-quantity-or-notional"; return; }
            decimal fee = checked(price * quantity * feeRate), spreadCost = checked(spread * quantity), slipCost = checked(slip * quantity);
            decimal cost = checked(fee + spreadCost + slipCost);
            if (role == EconomicFillRole.Entry)
            {
                if (!Geometry(position.Request.Direction, price, position.Stop, position.Target))
                { position.Reject("actual-entry-invalidates-predeclared-geometry"); return; }
                if (!Reserve(position, price * quantity, cost)) return;
            }
            ModeledEconomicFill fill = new($"{position.Request.PositionId}:fill:{position.Fills.Count + 1}", position.Request.PositionId,
                role, execution, quantity, reference, price, fee, spreadCost, slipCost, _policy.InitialCash.Currency, observation, filledAt);
            position.Fills.Add(fill);
            if (execution.OrderType == EconomicOrderType.Limit) _tradeRemaining = checked(_tradeRemaining - quantity);
            position.Costs = new(checked(position.Costs.Fees + fee), checked(position.Costs.Spread + spreadCost),
                checked(position.Costs.AdverseSlippage + slipCost), position.Costs.Funding);
            decimal cashFlow, gross = 0m;
            if (role == EconomicFillRole.Entry)
            {
                decimal collateral = checked(reference * quantity);
                position.AverageEntry = position.Filled == 0m ? reference : checked((position.AverageEntry * position.Filled + collateral) / (position.Filled + quantity));
                position.Filled += quantity; position.Unfilled -= quantity; position.Open += quantity; position.Reserved += collateral;
                cashFlow = -collateral - cost; position.Entered ??= fill.FilledAt; position.State = EconomicPositionState.Open;
                position.Reason = "follow-up-ended-with-open-quantity";
            }
            else
            {
                position.Unfilled = 0m;
                gross = checked(Sign(position, reference - position.AverageEntry) * quantity);
                decimal collateral = checked(position.AverageEntry * quantity);
                position.Gross += gross; position.Open -= quantity; position.Reserved -= collateral; cashFlow = collateral + gross - cost;
                if (role == EconomicFillRole.Target && position.TargetRemaining is not null)
                {
                    position.TargetRemaining -= quantity;
                    if (position.TargetRemaining == 0m)
                    { position.TargetCompleted = true; position.ExitRole = null; position.ExitDue = null; position.TriggerPrice = null; }
                }
                if (position.Open == 0m) { position.State = EconomicPositionState.Closed; position.Exited = fill.FilledAt; position.Reason = "modeled-position-closed"; }
                else if (position.TargetRemaining is null) position.ExitRole = null;
            }
            _cash = checked(_cash + cashFlow);
            _ledger.Add(new(fill.FillId, position.Request.PositionId, EconomicLedgerEntryKind.Fill, fill.FilledAt, gross,
                new(fee, spreadCost, slipCost, 0m), cashFlow, observation.ObservationId));
        }

        private bool Reserve(Position position, decimal notional, decimal costs)
        {
            decimal equity = Equity(out _, out decimal gross, out _, out int slots);
            string? reason = _policy.InitialCash.Amount - equity > _policy.MaximumLoss.Amount || _peak - equity > _policy.MaximumDrawdown.Amount
                ? "portfolio-loss-or-drawdown-cap-reached"
                : position.Open == 0m && slots >= _policy.MaximumConcurrentPositions ? "concurrent-position-cap-reached"
                : gross + notional > _policy.MaximumGrossNotional.Amount ? "gross-exposure-cap-reached"
                : notional + costs > _cash ? "cash-collateral-cap-reached" : null;
            if (reason is null) return true;
            position.Reject(reason); _diagnostics.Add(position.Request.PositionId + ":" + reason); return false;
        }

        private void Manage(EconomicBarObservation bar)
        {
            if (!_bars.TryGetValue(bar.InstrumentId, out Queue<EconomicBarObservation>? history)) { history = new(55); _bars.Add(bar.InstrumentId, history); }
            if (history.Count > 0 && history.Last().EventTime != bar.OpenTime) { history.Clear(); _diagnostics.Add("native-bar-gap-or-interval-change"); }
            foreach (Position position in _positions)
            {
                if (position.Request.InstrumentId != bar.InstrumentId || position.State != EconomicPositionState.Open) continue;
                if (HistoricalAdaptiveManagement(position, bar)) continue;
                EconomicExitManagement rule = position.Request.Management.Rule;
                if (rule == EconomicExitManagement.Reverse55 && history.Count == 55)
                {
                    decimal low = decimal.MaxValue, high = decimal.MinValue;
                    foreach (EconomicBarObservation prior in history) { low = Math.Min(low, prior.Low.Value); high = Math.Max(high, prior.High.Value); }
                    if (position.Request.Direction == Direction.Long ? bar.Low.Value < low : bar.High.Value > high)
                    { position.Unfilled = 0m; position.ReverseDue ??= new(bar.AvailableAt.Value + position.Request.Stop.EventTimeLatency); }
                }
                int period = rule is EconomicExitManagement.Trailing13 or EconomicExitManagement.PartialTargetTrailing13 ? 13 : rule == EconomicExitManagement.Trailing21 ? 21 : 0;
                if (period == 0 || history.Count + 1 < period) continue;
                decimal candidate = position.Request.Direction == Direction.Long ? bar.Low.Value : bar.High.Value;
                int skip = Math.Max(0, history.Count - period + 1), index = 0;
                foreach (EconomicBarObservation prior in history)
                    if (index++ >= skip) candidate = position.Request.Direction == Direction.Long ? Math.Min(candidate, prior.Low.Value) : Math.Max(candidate, prior.High.Value);
                candidate = EconomicQuantizer.ConservativePrice(position.Request.Direction, EconomicFillRole.Stop, candidate, _policy.InstrumentRules);
                position.PendingStop = candidate; position.AmendKnown = bar.AvailableAt;
                position.AmendDue = new(bar.AvailableAt.Value + position.Request.Stop.EventTimeLatency); position.AmendSource = bar.ObservationId;
            }
            history.Enqueue(bar);
            if (history.Count > 55) history.Dequeue();
        }

        private void ApplyFunding(EconomicFundingObservation funding)
        {
            foreach (Position position in _positions)
            {
                if (position.Request.InstrumentId != funding.InstrumentId) continue;
                decimal quantity = 0m;
                foreach (ModeledEconomicFill fill in position.Fills)
                    if (fill.Role == EconomicFillRole.Entry && fill.FilledAt.Value < funding.EventTime.Value) quantity += fill.Quantity.Value;
                    else if (fill.Role != EconomicFillRole.Entry && fill.FilledAt.Value <= funding.EventTime.Value) quantity -= fill.Quantity.Value;
                if (quantity <= 0m) continue;
                decimal payment = checked(Sign(position, funding.Rate * funding.FundingMarkPrice.Value * quantity));
                position.Costs = new(position.Costs.Fees, position.Costs.Spread, position.Costs.AdverseSlippage, checked(position.Costs.Funding + payment));
                _cash = checked(_cash - payment);
                _ledger.Add(new(position.Request.PositionId + ":funding:" + funding.ObservationId, position.Request.PositionId,
                    EconomicLedgerEntryKind.Funding, funding.AvailableAt, 0m, new(0m, 0m, 0m, payment), -payment, funding.ObservationId));
            }
        }

        private decimal Equity(out decimal reserved, out decimal gross, out decimal net, out int slots)
        {
            reserved = gross = net = 0m; slots = 0; decimal unrealized = 0m;
            foreach (Position position in _positions)
                if (position.Open > 0m)
                {
                    slots++; reserved = checked(reserved + position.Reserved);
                    decimal mark = position.Mark ?? position.AverageEntry, exposure = checked(mark * position.Open);
                    gross = checked(gross + exposure); net = checked(net + Sign(position, exposure));
                    unrealized = checked(unrealized + Sign(position, mark - position.AverageEntry) * position.Open);
                }
            return checked(_cash + reserved + unrealized);
        }
        private void Sample(EconomicReplayObservation observation)
        {
            decimal equity = Equity(out decimal reserved, out decimal gross, out decimal net, out int slots);
            _peak = Math.Max(_peak, equity); decimal drawdown = checked(_peak - equity); _drawdown = Math.Max(_drawdown, drawdown);
            _samples.Add(new(observation.ObservationId, observation, _cash, reserved, equity, gross, net, drawdown, slots, _policy.InitialCash.Currency));
        }
        private void Ambiguous(Position position, string reason) { position.State = EconomicPositionState.Ambiguous; position.Unfilled = 0m; position.Reason = reason; _diagnostics.Add(position.Request.PositionId + ":" + reason); }
        public ModeledEconomicReplayResult Complete()
        {
            List<ModeledEconomicPositionResult> results = [];
            bool known = true; decimal netTotal = 0m;
            foreach (Position position in _positions)
            {
                if (position.State == EconomicPositionState.Pending) position.State = EconomicPositionState.Unknown;
                bool fundingCovered = _policy.Funding.Mode == EconomicFundingMode.AssumeNoPayment
                    || position.Entered is not null && position.Exited is not null
                        && _policy.Funding.CoverageStart is not null && _policy.Funding.CoverageEndExclusive is not null
                        && _policy.Funding.CoverageStart.Value <= position.Entered.Value && _policy.Funding.CoverageEndExclusive.Value >= position.Exited.Value;
                EconomicNetValue net = position.State == EconomicPositionState.Rejected
                    ? EconomicNetValue.Known(0m)
                    : position.State == EconomicPositionState.Closed && fundingCovered
                        ? EconomicNetValue.Known(checked(position.Gross - position.Costs.Total))
                        : EconomicNetValue.Unknown(position.State == EconomicPositionState.Closed ? "funding-coverage-unknown" : position.Reason);
                if (net.State == EconomicValueState.Known) netTotal = checked(netTotal + net.Amount!.Value); else known = false;
                results.Add(new(position.Request.PositionId, position.State, position.Quantity, position.Filled, position.Open, position.Fills.ToArray(),
                    position.State == EconomicPositionState.Closed ? position.Gross : null, position.Costs, net, position.Reason, position.Entered, position.Exited,
                    position.Amendments.ToArray()));
            }
            decimal equity = Equity(out _, out _, out _, out _);
            return new(_policy, results.ToArray(), _ledger.ToArray(), _samples.ToArray(), known ? EconomicNetValue.Known(netTotal)
                : EconomicNetValue.Unknown("one-or-more-candidate-results-unknown"), _cash, equity, _drawdown, _diagnostics.ToArray());
        }
        private static decimal Sign(Position position, decimal value) => position.Request.Direction == Direction.Long ? value : -value;
        private static bool StopHit(Position position, EconomicReplayObservation observation) => observation is EconomicTradeObservation trade
            ? position.Request.Direction == Direction.Long ? trade.Price.Value <= position.Stop : trade.Price.Value >= position.Stop
            : observation is EconomicBarObservation bar && (position.Request.Direction == Direction.Long ? bar.Low.Value <= position.Stop : bar.High.Value >= position.Stop);
        private static bool TargetHit(Position position, EconomicReplayObservation observation) => !position.TargetCompleted && position.Target is { } target
            && (observation is EconomicTradeObservation trade ? position.Request.Direction == Direction.Long ? trade.Price.Value >= target : trade.Price.Value <= target
                : observation is EconomicBarObservation bar && (position.Request.Direction == Direction.Long ? bar.High.Value >= target : bar.Low.Value <= target));
        private static decimal ExitReference(Position position, EconomicReplayObservation observation, bool stop) => observation is EconomicTradeObservation trade ? trade.Price.Value
            : observation is EconomicBarObservation bar ? stop
                ? position.Request.Direction == Direction.Long ? Math.Min(bar.Open.Value, position.Stop) : Math.Max(bar.Open.Value, position.Stop)
                : position.Target!.Value : throw new ArgumentException("Funding cannot trigger a fill.");
    }
    private static bool Geometry(Direction direction, decimal entry, decimal stop, decimal? target) => direction == Direction.Long
        ? stop < entry && (target is null || target > entry) : stop > entry && (target is null || target < entry);
}
