using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    private static IEnumerable<ProposalHit> Prizrak(IReadOnlyList<ScreenerBar> bars, decimal tickSize)
    {
        // The research engine owns its 55-bar breakout, 13-bar stop, and three-close confirmation windows.
        // No calibration: use the documented full price+volume/pressure, daily and asymmetric entry gates.
        if (bars.Count <= 55 || tickSize <= 0m)
            yield break;

        ScreenerBar latest = bars[^1];
        string source = latest.SourceId;
        var modeled = new ScreenerBar[bars.Count];
        for (int i = 0; i < bars.Count; i++)
        {
            ScreenerBar input = bars[i];
            Bar bar = input.Bar;
            if (input.SourceId != source || input.InstrumentId != latest.InstrumentId
                || bar.CloseTime.Value - bar.OpenTime.Value != TimeSpan.FromHours(4)
                || (i > 0 && bars[i - 1].CloseTime.Value != bar.OpenTime.Value))
                yield break;

            // The close-index research automaton may be projected only if each real observation
            // became available strictly before the next close. This guarantees its state transition
            // was known before any subsequent modeled decision. The projection never reaches the alert.
            if (i + 1 < bars.Count && input.ClosedValueAvailableAt.Value >= bars[i + 1].CloseTime.Value)
                yield break;
            modeled[i] = new(source, new(bar.EventId, bar.InstrumentId, bar.CloseTime, bar.OpenTime,
                    bar.CloseTime, bar.Open, bar.High, bar.Low, bar.Close, bar.Volume),
                input.QuoteVolume, bar.CloseTime, bar.CloseTime, input.StableSequence);
        }

        // Aggregate from the actual single-source inputs, not from the projection. Keep their real
        // availability (the engine may conservatively decline a late daily update at a modeled close).
        // The daily candle still belongs to the same feed; its event ID records the derived interval.
        ScreenerBar[] daily = PrizrakResearch.DailyFromFourHour(bars)
            .Select(bar => new ScreenerBar(source, bar.Bar, bar.QuoteVolume, bar.ReceiveTime,
                bar.AvailabilityTime, bar.StableSequence)).ToArray();
        // Run independent automata: a level touch can consume the union's setup while
        // the EMA branch must keep waiting (and vice versa). A genuinely shared
        // confirming event is one observer candidate, not two independent events.
        var level = ResearchPrizrak.Evaluate(modeled, daily, tickSize, new(EligibleReturns: ResearchPrizrakReturn.Level));
        var ema = ResearchPrizrak.Evaluate(modeled, daily, tickSize, new(EligibleReturns: ResearchPrizrakReturn.Ema));
        foreach (var hit in ProjectPrizrakHits(bars, level, ema, "Prizrak"))
            yield return hit;
    }

    private static IEnumerable<ProposalHit> ProjectPrizrakHits(IReadOnlyList<ScreenerBar> bars,
        ResearchPrizrakResult levelResult, ResearchPrizrakResult emaResult, string strategy)
    {
        var latest = bars[^1];
        var lastIndex = bars.Count - 1;
        var level = levelResult.Decisions.Where(d => d.DecisionIndex == lastIndex);
        var ema = emaResult.Decisions.Where(d => d.DecisionIndex == lastIndex);
        foreach (var group in level.Select(d => (Arm: ResearchPrizrakReturn.Level, Decision: d))
            .Concat(ema.Select(d => (Arm: ResearchPrizrakReturn.Ema, Decision: d)))
            .GroupBy(x => x.Decision))
        {
            var decision = group.Key;
            var retest = decision.Retest;
            bool shared = group.Count() == 2;
            var arm = group.First().Arm;
            string variant = shared ? "confirmed-level-and-ema34"
                : arm == ResearchPrizrakReturn.Ema ? "confirmed-ema34-pullback" : "confirmed-level-retest";
            decimal reference = !shared && arm == ResearchPrizrakReturn.Ema ? retest.Center : retest.Level;
            yield return new ProposalHit(strategy, variant, latest.InstrumentId.Value, "4H", bars[retest.BreakoutIndex].CloseTime.Value,
                latest.CloseTime.Value, latest.ClosedValueAvailableAt.Value, retest.Side, reference, decision.ChannelStop)
            {
                PrizrakEvidence = new(retest.Level, retest.Center, bars[retest.RetestIndex].CloseTime.Value,
                    bars[retest.RetestIndex].ClosedValueAvailableAt.Value)
            };
        }
    }
}

