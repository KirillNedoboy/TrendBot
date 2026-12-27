using TradingBot.Core;

namespace TradingBot.Backtesting;

public static partial class ModeledEconomicReplayCoordinator
{
    // The public Replay entry point never supplies this evidence. No exchange transport
    // can activate the OHLC proxy or alter the default economic replay behavior.
    private sealed partial class ReplayState
    {
        private readonly ProposalHistoricalOrder? _historical;
        private decimal? _historicalBest;
        private UtcTimestamp? _adaptiveExitKnownAt;
        private string? _adaptiveExitReason;

        private bool HistoricalRestingProxy(Position p, EconomicFillRole role, EconomicReplayObservation o) =>
            role == EconomicFillRole.Entry && _historical?.LimitPrice.HasValue == true &&
            _historical.OpportunityId == p.Request.PositionId && o is EconomicTradeObservation &&
            o.ObservationId == "proposal:" + p.Request.PositionId + ":ohlc-entry-proxy";

        private bool HistoricalClockExit(Position p, EconomicReplayObservation observation)
        {
            if (_historical is null || p.Entered is null || observation is not EconomicTradeObservation open
                || !open.ObservationId.StartsWith("proposal:" + p.Request.PositionId + ":ohlc-open:", StringComparison.Ordinal))
                return false;
            var at = open.EventTime;
            bool expired = _historical.MaximumHold is { } age && at.Value >= p.Entered.Value + age;
            bool regime = _adaptiveExitKnownAt is not null && at.Value >= _adaptiveExitKnownAt.Value;
            bool stop = StopHit(p, open), target = TargetHit(p, open);
            bool reverse = p.ReverseDue is not null && at.Value >= p.ReverseDue.Value;
            if (expired || regime || reverse || stop)
            {
                Fill(p, EconomicFillRole.Stop, p.Request.Stop, open, open.Price.Value, at);
                if (p.State == EconomicPositionState.Closed)
                    p.Reason = expired ? "declared-time-exit-next-open" : regime ? _adaptiveExitReason! : reverse ? "reverse55-next-eligible-price" : "gap-stop-open";
            }
            else if (target)
            {
                if (p.Request.Management.Rule == EconomicExitManagement.PartialTargetTrailing13)
                    p.TargetRemaining ??= p.Open * p.Request.Management.PartialFraction!.Value;
                Fill(p, EconomicFillRole.Target, p.Request.Target, open, p.Target, at);
            }
            // No favorable price improvement is inferred above/below the frozen target.
            return true;
        }

        private bool HistoricalAdaptiveManagement(Position p, EconomicBarObservation b)
        {
            if (_historical?.AdaptiveFrames is not { } frames) return false;
            // Decisions at the entry cut cannot be retroactively used to advance a trailing stop.
            if (b.EventTime.Value <= _historical.DecisionTime.Value ||
                b.EventTime.Value.UtcTicks % TimeSpan.FromHours(4).Ticks != 0) return true;
            if (!frames.TryGetValue(b.EventTime.Value, out var evidence) || evidence.KnownAt.Value < b.EventTime.Value
                || evidence.KnownAt.Value > b.AvailableAt.Value || evidence.Close != b.Close.Value)
            { p.State = EconomicPositionState.Unknown; p.Reason = "missing-or-late-adaptive-frame"; return true; }
            Direction side = p.Request.Direction;
            if (evidence.Frame.Regime is { } regime && regime != side)
            {
                _adaptiveExitKnownAt = b.AvailableAt; _adaptiveExitReason = "adaptive-regime-next-open"; return true;
            }
            if (evidence.Frame.Atr is not > 0m)
            { p.State = EconomicPositionState.Unknown; p.Reason = "adaptive-atr-unavailable"; return true; }
            bool buy = side == Direction.Long;
            decimal close = evidence.Close;
            _historicalBest = buy ? Math.Max(_historicalBest ?? close, close) : Math.Min(_historicalBest ?? close, close);
            var rules = _policy.InstrumentRules;
            var filters = new ResearchSymbolFilters(rules.TickSize.Value, rules.QuantityStep.Value,
                rules.MinimumQuantity.Value, rules.MinimumNotional.Amount);
            decimal next = PrizrakCExecution.Ratchet(side, p.Stop, _historicalBest.Value, close, evidence.Frame, filters, asymmetricExit: true);
            if (buy ? next >= close : next <= close)
            {
                _adaptiveExitKnownAt = b.AvailableAt; _adaptiveExitReason = "adaptive-trail-break-next-open"; return true;
            }
            p.PendingStop = next;
            p.AmendKnown = b.AvailableAt; p.AmendDue = b.AvailableAt; p.AmendSource = b.ObservationId;
            return true;
        }
    }
}

