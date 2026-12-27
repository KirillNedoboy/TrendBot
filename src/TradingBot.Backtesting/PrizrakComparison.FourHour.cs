using TradingBot.Core;

namespace TradingBot.Backtesting;

public static partial class PrizrakComparison
{
    // Keep replacement, confirmation and admission in the same implementation as the T019 control.
    internal static ((int Index, Direction Side, decimal Stop)[] Signals, string State) FourHourC134(
        PrizrakMarket market, ScreenerBar[] setup, IReadOnlyList<ScreenerBar> daily,
        IReadOnlyList<PrizrakCFrame> frames, decimal?[] atr, CancellationToken token)
    {
        History history = new(market, setup, atr, frames) { Daily = daily };
        List<Candidate> retests = [];
        foreach (var signal in PrizrakResearch.Evaluate(setup, daily, market.Filters.TickSize))
        {
            token.ThrowIfCancellationRequested();
            if (signal.Variant == PrizrakVariant.Hybrid)
                retests.Add(new(history, signal.BarIndex, signal.Direction, C45Stop(history, signal.BarIndex, signal.Direction),
                    signal.Stop, signal.Target));
        }

        // PrepareC45 uses an exclusive end. The latest completed setup must be eligible immediately.
        var decisions = PrepareC45([.. retests], setup[^1].CloseTime.Value.AddTicks(1), token);
        const C45Factor factors = C45Factor.Daily | C45Factor.Confirmation | C45Factor.Asymmetry;
        var accepted = decisions.Accepted((int)factors);
        var signals = accepted.Select(c => (c.Index, c.Side, c.ChannelStop)).ToArray();
        int last = setup.Length - 1;
        if (accepted.LastOrDefault()?.Index == last)
            return (signals, "confirmed");
        // HigherRegime needs ATR14 and two consecutive directional observations.
        // A day ending on the decision close cannot contribute until the next 4h bar.
        const int warmupDays = 15;
        if (daily.Count < warmupDays || daily[warmupDays - 1].CloseTime.Value > setup[last].Bar.OpenTime.Value)
            return (signals, "warmup");
        if (retests.LastOrDefault() is { } retest && last - retest.Index <= 3)
        {
            if (decisions.Delayed.LastOrDefault()?.RetestUtc == retest.At)
            {
                if (decisions.Delayed[^1].Index == last)
                    return (signals, "filtered");
            }
            else
            {
                for (int i = retest.Index + 1; i <= last; i++)
                {
                    Bar bar = setup[i].Bar;
                    if (frames[i].Regime != retest.Side || (retest.Side == Direction.Long
                        ? bar.Low.Value <= retest.ChannelStop : bar.High.Value >= retest.ChannelStop))
                        return (signals, i == last ? "cancelled" : Idle());
                }
                return (signals, last - retest.Index == 3 ? "expired" : "awaiting-confirmation");
            }
        }
        return (signals, Idle());

        string Idle() => frames[last].Regime.HasValue ? "watch" : "neutral";
    }
}
