using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record PrizrakFixedTickEvidence(string SourceId, InstrumentId Instrument,
    DateTimeOffset StartUtc, DateTimeOffset EndUtc, DateTimeOffset KnownAtUtc, decimal Tick, string Sha256);

public sealed record PrizrakCutArm(string Id, string State, Direction? Direction = null, decimal? UnroundedStop = null);

/// <summary>Decision comparison with an optional counterfactual entry projection. The caller attests coverage from independent interval evidence.
/// Neither a receipt hash nor isolated samples establish continuous coverage or executable fills.</summary>
public static class PrizrakProposalCutComparison
{
    public static IReadOnlyList<PrizrakCutArm> Evaluate(IReadOnlyList<ScreenerBar> hourly, string sourceId,
        InstrumentId instrument, DateTimeOffset closeUtc, DateTimeOffset decisionUtc, ResearchSymbolFilters filters,
        PrizrakFixedTickEvidence? coverage, CancellationToken cancellationToken = default)
    {
        return EvaluateCore(hourly, sourceId, instrument, closeUtc, decisionUtc, filters, coverage, null, cancellationToken);
    }

    /// <summary>Apply the same explicitly selected T019 passive entry policy to all three decisions
    /// on one synthetic at-close cut. This compares entries; the new policies themselves emit
    /// decisions, not orders. Queue, size, exits and portfolio returns are not modeled.</summary>
    public static IReadOnlyList<ProposalEntryArm> BindPassiveEntries(ProposalOpportunity opportunity,
        IReadOnlyList<ScreenerBar> hourly, string sourceId, ResearchSymbolFilters filters,
        PrizrakFixedTickEvidence? coverage, TimeSpan latency, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        ArgumentException.ThrowIfNullOrWhiteSpace(opportunity.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        if (!sourceId.StartsWith("synthetic-", StringComparison.Ordinal))
            throw new ArgumentException("Require an explicitly synthetic price series.", nameof(sourceId));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(latency, TimeSpan.Zero);
        var arms = new List<ProposalEntryArm>(3);
        var decisions = EvaluateCore(hourly, sourceId, opportunity.Instrument, opportunity.KnownAt.Value,
            opportunity.KnownAt.Value, filters, coverage, Project, cancellationToken);
        if (arms.Count == 0)
            foreach (var decision in decisions) Add(decision, null, decision.State, ProposalNonEntryKind.MissingEvidence);
        return arms.AsReadOnly();

        void Project(IReadOnlyList<PrizrakCutArm> rows, PrizrakCExecution execution, decimal close)
        {
            var ttl = TimeSpan.FromHours(execution.LifetimeHours);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(latency, ttl);
            foreach (var row in rows)
            {
                if (row.State.StartsWith("no-confirmed-candidate", StringComparison.Ordinal))
                    Add(row, null, row.State, ProposalNonEntryKind.PolicyAbstention);
                else if (row.State != "confirmed" || row.Direction is not { } side || row.UnroundedStop is not > 0m)
                    Add(row, null, row.State, ProposalNonEntryKind.MissingEvidence);
                else if (execution.PassivePrice(side == Direction.Long, close, filters.TickSize) is not { } limit)
                    Add(row, null, "missing-causal-atr", ProposalNonEntryKind.MissingEvidence);
                else
                {
                    decimal stop = filters.ConservativePrice(side, ResearchFillRole.Stop, row.UnroundedStop.Value);
                    if (limit <= 0m || stop <= 0m || (side == Direction.Long ? limit <= stop : limit >= stop))
                        Add(row, null, "invalid-risk", ProposalNonEntryKind.PolicyAbstention);
                    else Add(row, new(side, ProposalEntryKind.Limit, opportunity.KnownAt, latency, ttl, limit), null, null);
                }
            }
        }
        void Add(PrizrakCutArm row, ProposalEntryIntent? intent, string? reason, ProposalNonEntryKind? nonEntry) =>
            arms.Add(new(row.Id, [new(opportunity.Id, intent, nonEntry, reason)]));
    }

    private static IReadOnlyList<PrizrakCutArm> EvaluateCore(IReadOnlyList<ScreenerBar> hourly, string sourceId,
        InstrumentId instrument, DateTimeOffset closeUtc, DateTimeOffset decisionUtc, ResearchSymbolFilters filters,
        PrizrakFixedTickEvidence? coverage, Action<IReadOnlyList<PrizrakCutArm>, PrizrakCExecution, decimal>? project,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hourly);
        ArgumentNullException.ThrowIfNull(instrument);
        ArgumentNullException.ThrowIfNull(filters);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        cancellationToken.ThrowIfCancellationRequested();
        if (hourly.Count is < 1 or > 4096 || closeUtc.Offset != TimeSpan.Zero
            || decisionUtc.Offset != TimeSpan.Zero || decisionUtc < closeUtc || closeUtc.UtcTicks % TimeSpan.FromHours(4).Ticks != 0
            || hourly[^1].CloseTime.Value != closeUtc
            || hourly.Any(h => h.InstrumentId != instrument || h.SourceId != sourceId))
            return Unavailable("unavailable-shared-cut");

        if (coverage is null || coverage.SourceId != sourceId || coverage.Instrument != instrument
            || coverage.StartUtc.Offset != TimeSpan.Zero || coverage.EndUtc.Offset != TimeSpan.Zero
            || coverage.KnownAtUtc.Offset != TimeSpan.Zero || coverage.StartUtc > hourly[0].Bar.OpenTime.Value
            || coverage.EndUtc < closeUtc || coverage.KnownAtUtc < coverage.EndUtc || coverage.KnownAtUtc > decisionUtc
            || coverage.Tick != filters.TickSize || coverage.Tick <= 0 || coverage.Sha256 is not { Length: 64 }
            || !coverage.Sha256.All(Uri.IsHexDigit))
            return Unavailable("unavailable-fixed-tick-coverage");

        ScreenerBar[] setup;
        try
        {
            setup = ConfirmedBreakoutStrategy.AggregateFourHour(hourly).ToArray();
        }
        catch (ArgumentException)
        {
            return Unavailable("unavailable-causal-hourly-prefix");
        }
        if (setup.Length == 0)
            return Unavailable("unavailable-no-complete-4h-block");

        var daily = PrizrakResearch.DailyFromFourHour(setup);
        if (setup.Length <= 55 || daily.Count(d => d.CloseTime.Value <= setup[^1].Bar.OpenTime.Value) < 15)
            return Unavailable("unavailable-shared-warmup");

        var frames = PrizrakResearch.CFrames(setup, daily);
        var atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
        PrizrakMarket market = new(instrument.Value, hourly, setup, new(instrument.Value, new([]), new([])), filters);
        var control = PrizrakComparison.FourHourC134(market, setup, daily, frames, atr, cancellationToken);
        var pick = control.Signals.Where(x => x.Index == setup.Length - 1).ToArray();
        var baseline = pick.Length switch
        {
            0 => new PrizrakCutArm("T019-C134-control", "no-confirmed-candidate:" + control.State),
            1 => new PrizrakCutArm("T019-C134-control", "confirmed", pick[0].Side, pick[0].Stop),
            _ => new PrizrakCutArm("T019-C134-control", "unavailable-conflicting-candidates")
        };
        PrizrakCutArm[] rows = [baseline, Branch("Prizrak-Level-Retest", ResearchPrizrakReturn.Level),
            Branch("Prizrak-EMA-Pullback", ResearchPrizrakReturn.Ema)];
        project?.Invoke(rows, new(frames, setup.Length - 1, Adaptive: true, Limit: true, AsymmetricExit: true,
            FourHourSetup: setup), setup[^1].Close.Value);
        return rows;

        PrizrakCutArm Branch(string id, ResearchPrizrakReturn returns)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hits = ResearchPrizrak.Evaluate(setup, daily, filters.TickSize, new(EligibleReturns: returns))
                .Decisions.Where(x => x.DecisionIndex == setup.Length - 1).ToArray();
            return hits.Length switch
            {
                0 => new(id, "no-confirmed-candidate"),
                1 => new(id, "confirmed", hits[0].Retest.Side, hits[0].ChannelStop),
                _ => new(id, "unavailable-conflicting-candidates")
            };
        }
    }

    private static IReadOnlyList<PrizrakCutArm> Unavailable(string reason) =>
        [new("T019-C134-control", reason), new("Prizrak-Level-Retest", reason), new("Prizrak-EMA-Pullback", reason)];
}
