using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    private static IEnumerable<ProposalHit> Donchian(IReadOnlyList<ScreenerBar> bars)
    {
        if (bars.Count <= ResearchDonchian.Lookback)
            yield break;

        int index = bars.Count - 1;
        ScreenerBar latest = bars[index];
        CausalEventCursor cut = new(latest.ClosedValueAvailableAt, latest.StableSequence);
        DonchianResearchCut result = ResearchDonchian.Detect(bars, cut, index);
        if (result.Status != DonchianResearchStatus.Ready || result.Events.Count != 1)
            yield break;

        DonchianResearchEvent candidate = result.Events[0];
        if (candidate.IsOutsideBar)
            yield break;

        string variant;
        Direction side;
        if (candidate.Kind == DonchianBreakoutKind.Accepted)
        {
            variant = "accepted-close-breakout";
            side = candidate.Direction;
        }
        else if (candidate.FailedBreakoutReversalSide is { } reversal)
        {
            // A one-sided wick with a close inside the channel is a distinct research hypothesis.
            variant = "failed-breakout-reversal-candidate";
            side = reversal;
        }
        else
        {
            yield break;
        }

        for (int prior = index - ResearchDonchian.Lookback; prior < index; prior++)
        {
            ScreenerBar anchor = bars[prior];
            decimal anchorLevel = candidate.Direction == Direction.Long ? anchor.Bar.High.Value : anchor.Bar.Low.Value;
            if (anchor.Bar.EventId != candidate.AnchorBarId || anchorLevel != candidate.Level)
                continue;

            // A structural level is not an execution price or a tested stop.
            yield return new("Donchian", variant, candidate.Instrument.Value,
                candidate.Duration == TimeSpan.FromHours(4) ? "4H" : "1H",
                anchor.CloseTime.Value, candidate.ClosedAt.Value, candidate.AvailableAt.Value, side,
                candidate.Level, null);
            yield break;
        }
    }
}
