using TradingBot.Core;

namespace TradingBot.Backtesting;

public static partial class FourHourSignalEngine
{
    private static readonly int[] PercentLevels = [1, 2, 3, 5];

    // Pure companion: no effects on the frozen legacy evaluation, selection, stop, signal ID or future admissions.
    public static IReadOnlyList<FourHourExitAlternative> FilledExits(string symbol, IReadOnlyList<FourHourSignal> signals,
        IReadOnlyList<ScreenerBar> hourly, DateTimeOffset observed, CancellationToken cancellationToken)
    {
        var filled = signals.Where(s => s.EntryUtc.HasValue && s.State is "Active" or "Closed").ToArray();
        if (filled.Length == 0) return [];
        var filters = FiltersFor(symbol);
        var atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
        var byClose = hourly.Select((bar, index) => (bar.CloseTime.Value, index)).ToDictionary(p => p.Value, p => p.index);
        List<FourHourExitAlternative> output = [];
        foreach (var s in filled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int begin = output.Count;
            try { AddSignal(s); }
            catch (Exception e) when (e is ArithmeticException or ArgumentException or InvalidDataException)
            {
                output.RemoveRange(begin, output.Count - begin);
                string reason = e is InvalidDataException ? "missing-four-hour-fill-evidence" : "four-hour-model-input-unusable";
                foreach (string model in FilledSignalExitModels.Keys)
                    output.Add(new(s.SignalId, model, "Unknown", s.Origin == "History" ? "History" : "Recovery",
                        s.Limit, s.InitialStop, null, s.EntryUtc!.Value, null, null, null, null, null, null,
                        null, null, null, null, null, reason, [], PercentLevels)
                    { AvailableAt = observed });
            }
        }
        return output;

        void AddSignal(FourHourSignal s)
        {
            var entered = s.EntryUtc!.Value;
            if (s.Symbol != symbol || !byClose.TryGetValue(entered, out int first) || hourly[first].InstrumentId.Value != symbol)
                throw new InvalidDataException("Missing four-hour fill evidence.");
            var fill = hourly[first].Bar;
            var path = hourly.Skip(first + 1).Take(97).ToArray(); // 96h ceiling plus next eligible open.
            bool buy = s.Side == "Long";
            var side = buy ? Direction.Long : Direction.Short;
            decimal Sign(decimal d) => buy ? d : -d;
            decimal Ret(decimal p) => Sign(p - s.Limit) * 100m / s.Limit;
            decimal favorable = buy ? fill.High.Value : fill.Low.Value;
            decimal adverse = buy ? fill.Low.Value : fill.High.Value;
            bool protective = Sign(adverse - s.InitialStop) <= 0m;
            foreach (string model in FilledSignalExitModels.Keys)
            {
                var res = FilledSignalExitModels.Observe(model, side, s.Limit, new(entered), s.InitialStop,
                    filters.TickSize, path, new(observed));
                var h = res.Holding;
                bool targetPossible = res.Target is { } tp && Sign(favorable - tp) >= 0m;
                bool targetCertain = res.Target is { } t && Sign(fill.Close.Value - t) >= 0m;
                // Passive trade-through was established by this bar. Its favorable wick might precede entry,
                // while a cross through the protective stop on the far side of the limit cannot precede entry.
                bool fillAmbiguous = targetPossible && (protective || !targetCertain);
                bool fillTerminal = protective || targetPossible;
                string state = fillAmbiguous ? "Ambiguous" : fillTerminal ? "Closed" : h.State switch
                {
                    ResearchHoldingState.Closed => "Closed",
                    ResearchHoldingState.Censored => "Active",
                    ResearchHoldingState.Ambiguous => "Ambiguous",
                    ResearchHoldingState.Rejected => "Rejected",
                    _ => "Unknown"
                };
                string reason = fillAmbiguous ? "passive-fill-hour-target-order-unknown" :
                    protective ? "initial-stop-during-passive-fill-hour" :
                    targetCertain ? "target-proven-by-passive-fill-hour-close" : h.Reason;
                decimal? reference = fillAmbiguous ? null : protective ? s.InitialStop :
                    targetCertain ? res.Target : res.ExitPrice;
                var exitAt = state == "Closed" ? fillTerminal ? entered : h.ExitedAt?.Value : null;
                decimal? gross = reference is { } xr ? Ret(xr) : null;
                decimal? exit = null, net = null;
                if (reference is { } price && exitAt is { } ex)
                {
                    // Legacy 4H costs: a passive limit fill; a protective/time (or target market-on-trigger)
                    // exit is conservative taker. No fabricated liquidity rebate. Prior closed ATR only.
                    int index = fillTerminal ? first : byClose.GetValueOrDefault(
                        reason is "time-exit-first-eligible-open" or "gap-through-initial-stop" or "target-open-conservative-reference"
                            ? ex.AddHours(1) : ex, -1);
                    var role = reason is "target-open-conservative-reference" or "fixed-target-intrabar"
                        or "target-proven-by-passive-fill-hour-close" ? ResearchFillRole.Target : ResearchFillRole.Stop;
                    if (index > 0 && Costs.VariableExecutionRatesFor(role, atr[index - 1], price) is { } costs)
                    {
                        exit = filters.ConservativePrice(side, role, price - Sign(price * (costs.HalfSpreadRate + costs.SlippageRate)));
                        decimal fee = s.Limit * Costs.FeeRateFor(ResearchFillRole.Entry) + exit.Value * Costs.FeeRateFor(role);
                        net = (Sign(exit.Value - s.Limit) - fee) * 100m / s.Limit;
                    }
                    else { reason += ":missing-causal-execution-cost"; }
                }
                bool active = state == "Active";
                decimal? mark = active ? res.MarkedAt?.Value == entered ? fill.Close.Value : res.MarkPrice : null;
                var initialReached = new List<int>();
                var initialUnknown = new List<int>();
                foreach (int level in PercentLevels)
                {
                    if (!protective && !fillAmbiguous && Ret(fill.Close.Value) >= level &&
                        (!fillTerminal || reference is { } px && Ret(px) >= level)) initialReached.Add(level);
                    else if (Ret(favorable) >= level) initialUnknown.Add(level);
                }
                var reached = (fillTerminal ? initialReached : initialReached.Concat(res.ReachedPercent)).Distinct().Order().ToArray();
                var unknown = (fillTerminal ? initialUnknown.Concat(protective ? [] : PercentLevels) :
                    initialUnknown.Concat(res.UnknownPercent)).Except(reached).Distinct().Order().ToArray();
                decimal? mfe = !fillTerminal && h.MaximumFavorablePercent is { } knownMfe
                    ? Math.Max(knownMfe, Math.Max(0m, Ret(fill.Close.Value))) : null;
                decimal? mae = !fillTerminal && h.MaximumAdversePercent is { } knownMae
                    ? Math.Min(knownMae, Math.Min(0m, Ret(adverse))) : null;
                output.Add(new(s.SignalId, model, state, s.Origin == "History" ? "History" : "Recovery",
                    s.Limit, s.InitialStop, res.Target, entered, exitAt, exit, active ? res.MarkedAt?.Value : null,
                    mark, mark is decimal p ? Ret(p) : null, gross, net, net / Math.Abs(Ret(s.InitialStop)), mfe, mae,
                    fillTerminal ? 0m : h.DurationHours, reason, reached, unknown)
                { AvailableAt = observed, ExitReference = reference });
            }
        }
    }
}
