using TradingBot.Core;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.Services;

/// <summary>Committed four-hour journal evidence, causal visibility and no rendering data.</summary>
internal static class FourHourJournalProjection
{
    // Text-only consumers need the committed series and causal cut, not a second candle/render cache.
    internal static DesktopFrame? CreateJournalFrame(DesktopFrame empty, DesktopJournalState journal, DateTimeOffset now)
    {
        if (!IsLocal(empty.Selection) || journal.Scope != empty.Selection.Scope
            || journal.FourHour is not { MarketData: "okx", Execution: "none" } book
            || book.Streams.FirstOrDefault(s => s.Symbol == empty.Selection.Symbol) is not { } series) return null;
        DateTimeOffset cut = book.UpdatedUtc < now ? book.UpdatedUtc : now;
        return empty with
        {
            FourHour = series,
            FourHourCut = cut,
            JournalClosedAt = series.Candles.LastOrDefault(c => c.CloseUtc <= cut && c.AvailableUtc <= cut)?.CloseUtc
        };
    }

    public static bool IsLocal(DesktopSelection selection) => selection is { Scope: DesktopScope.Local, Timeframe: "4h" };

    public static IEnumerable<FourHourSignal> VisibleSignals(DesktopFrame frame)
    {
        if (!IsLocal(frame.Selection)
            || frame.FourHour is not { } stream || stream.Symbol != frame.Selection.Symbol
            || frame.FourHourCut is not { } cut) return [];
        return VisibleSignals(stream, cut);
    }

    public static IEnumerable<FourHourSignal> VisibleSignals(FourHourSeries stream, DateTimeOffset cut)
    {
        DateTimeOffset through = stream.SourceCloseUtc is { } source && source < cut ? source : cut;
        foreach (FourHourSignal signal in stream.Signals)
        {
            if (signal.Symbol != stream.Symbol || signal.DecisionUtc > through || signal.AvailableUtc > cut
                || signal.ObservedUtc > cut || signal.Strategy is not (FourHourStrategies.Prizrak or FourHourStrategies.Retest))
                continue;
            // A completed snapshot can contain later hourly fills and trailing steps. Never use its final
            // state, exit or current stop when the corresponding evidence is outside the displayed cut.
            bool pending = signal.EntryUtc > through || signal.ExpiresUtc > through
                && (signal.State == "Expired" || signal.Reason == "limit-marketable");
            bool futureExit = signal.ExitUtc > through;
            FourHourStop[] steps = signal.Stops.Where(s => s.AtUtc >= signal.DecisionUtc && s.AtUtc <= through
                && (signal.ExitUtc is null || s.AtUtc <= signal.ExitUtc)).OrderBy(s => s.AtUtc).ToArray();
            yield return signal with
            {
                State = pending ? "Pending" : futureExit ? "Active" : signal.State,
                EntryUtc = pending ? null : signal.EntryUtc,
                ExitUtc = pending || futureExit ? null : signal.ExitUtc,
                ExitPrice = pending || futureExit ? null : signal.ExitPrice,
                NetPercent = pending || futureExit ? null : signal.NetPercent,
                GrossPercent = pending || futureExit ? null : signal.GrossPercent,
                Reason = pending || futureExit ? null : signal.Reason,
                Stops = steps,
                CurrentStop = steps.LastOrDefault()?.Price ?? signal.InitialStop
            };
        }
    }

    internal static IEnumerable<FourHourExitAlternative> VisibleAlternatives(DesktopFrame frame, FourHourSignal signal)
    {
        if (frame.FourHour is not { } stream || frame.FourHourCut is not { } cut || signal.EntryUtc is null) return [];
        return VisibleAlternatives(stream, cut, signal);
    }

    internal static IEnumerable<FourHourExitAlternative> VisibleAlternatives(FourHourSeries stream, DateTimeOffset cut, FourHourSignal signal)
    {
        if (signal.EntryUtc is null) return [];
        DateTimeOffset through = stream.SourceCloseUtc is { } source && source < cut ? source : cut;
        return stream.ExitAlternatives.Where(x => x.SignalId == signal.SignalId
            && x.EnteredAt == signal.EntryUtc && x.AvailableAt <= cut && x.EnteredAt <= through
            && (x.ExitedAt is null || x.ExitedAt <= through) && (x.MarkedAt is null || x.MarkedAt <= through));
    }

}
