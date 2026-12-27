using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    private static IEnumerable<ProposalHit> Retest(IReadOnlyList<ScreenerBar> bars, decimal tickSize,
        Func<int, decimal>? decisionTickAt = null)
    {
        if (bars.Count == 0 || tickSize <= 0m)
            yield break;

        // The existing offline evaluator computes closed-bar features with an at-close
        // clock. Use it only when that projection cannot introduce bar-order leakage:
        // every preceding block was observed before its successor closed. Retain the
        // real availability for publication and do not claim an earlier fill.
        var modeled = new ScreenerBar[bars.Count];
        for (int i = 0; i < bars.Count; i++)
        {
            ScreenerBar source = bars[i];
            if (i + 1 < bars.Count && source.ClosedValueAvailableAt.Value >= bars[i + 1].CloseTime.Value)
                yield break;

            Bar raw = source.Bar;
            UtcTimestamp close = source.CloseTime;
            Bar featureClock = new(raw.EventId, raw.InstrumentId, close, raw.OpenTime, close,
                raw.Open, raw.High, raw.Low, raw.Close, raw.Volume);
            modeled[i] = new(source.SourceId, featureClock, source.QuoteVolume,
                close, close, source.StableSequence);
        }

        foreach (RetestEntry entry in new[] { RetestEntry.Current, RetestEntry.MarketConfirmation })
        {
            RetestStudyFrame frame = ResearchRetest.Run(modeled, RetestReplacement.ConfirmFirst, entry,
                decisionTickAt: decisionTickAt ?? (_ => tickSize))[^1];
            if (frame is not { State: "confirmed", SetupIndex: int setup, Order: { } order }
                || setup < 0 || setup >= bars.Count - 1)
                continue;

            ScreenerBar latest = bars[^1];
            bool shortSide = order.Side == Direction.Short;
            decimal stop = RetestTick(order.InitialStop, tickSize, roundUp: shortSide);
            decimal? reference = order.Price is decimal price
                ? RetestTick(price, tickSize, roundUp: shortSide) : null;
            decimal geometry = reference ?? latest.Close.Value;
            if (stop <= 0m || geometry <= 0m || (shortSide ? stop <= geometry : stop >= geometry))
                continue;

            yield return new ProposalHit("Retest", entry == RetestEntry.Current
                    ? "Confirm First / Limit" : "Confirm First / Market Confirmation",
                latest.InstrumentId.Value, "4H", bars[setup].CloseTime.Value, latest.CloseTime.Value,
                latest.ClosedValueAvailableAt.Value, order.Side, reference, stop);
        }
    }

    private static decimal RetestTick(decimal price, decimal tickSize, bool roundUp)
    {
        decimal steps = price / tickSize;
        return (roundUp ? decimal.Ceiling(steps) : decimal.Floor(steps)) * tickSize;
    }
}

