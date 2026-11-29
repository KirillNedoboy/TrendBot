using TradingBot.Core;

namespace TradingBot.App;

internal static class SignalDecisionVisibleEvidence
{
    private const int VisibleBars = 180;

    public static MarketStructureEvidence Window(MarketStructureEvidence source, UtcTimestamp? requiredDetection = null)
    {
        int start = Math.Max(0, source.Timeline.Frames.Count - VisibleBars);
        if (requiredDetection is not null)
            while (start > 0 && source.Timeline.Frames[start].Bar.ClosedValueAvailableAt.Value > requiredDetection.Value) start--;
        UtcTimestamp? first = source.Timeline.Frames.Count == 0 ? null : source.Timeline.Frames[start].Bar.Bar.OpenTime;
        if (first is null) return source;
        return source with
        {
            Timeline = source.Timeline with
            {
                Frames = new(source.Timeline.Frames.Skip(start)),
                Pivots = new(source.Timeline.Pivots.Where(pivot => pivot.PivotBar.Bar.OpenTime.Value >= first.Value)),
                ChannelTrace = new(source.Timeline.ChannelTrace.Where(point => point.ClosedAt.Value > first.Value))
            },
            Swings = new(source.Swings.Where(swing => swing.Pivot.PivotBar.Bar.OpenTime.Value >= first.Value)),
            Events = new(source.Events.Where(item => item.AvailableAt.Value >= first.Value)),
            DonchianTrace = new(source.DonchianTrace.Where(point => point.AvailableAt.Value > first.Value))
        };
    }
}
