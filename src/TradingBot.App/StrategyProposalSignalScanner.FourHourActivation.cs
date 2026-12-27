using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    internal sealed record FourHourDispatch(FourHourReadiness Readiness, IReadOnlyList<ProposalHit> Candidates);

    // The trusted intake supplies a point-in-time tick for precisely this instrument and
    // entire feature window, or null. A present-day tick must never be projected backward.
    internal static FourHourDispatch DispatchVerifiedFourHour(IReadOnlyList<ScreenerBar> bars,
        DateTimeOffset latestHourlyClose, bool freshLiveClose, DateTimeOffset now,
        Func<string, DateTimeOffset, DateTimeOffset, DateTimeOffset, decimal?>? verifiedTick)
    {
        try
        {
            return DispatchCore(bars, latestHourlyClose, freshLiveClose, now, verifiedTick);
        }
        catch (Exception ex) when (IsInputFailure(ex))
        {
            // A failure in this optional branch must not discard independently valid 1H results.
            string reason = "blocked-4h-input:" + ex.GetType().Name;
            return new(new(0, 0, reason, reason), []);
        }
    }

    private static FourHourDispatch DispatchCore(IReadOnlyList<ScreenerBar> bars,
        DateTimeOffset latestHourlyClose, bool freshLiveClose, DateTimeOffset now,
        Func<string, DateTimeOffset, DateTimeOffset, DateTimeOffset, decimal?>? verifiedTick)
    {
        var readiness = DescribeFourHourReadiness(bars);
        const string needsMetadata = "blocked-instrument-metadata";
        bool prizrak = readiness.Prizrak == needsMetadata;
        bool retest = readiness.Retest == needsMetadata;
        if ((!prizrak && !retest) || verifiedTick is null)
            return new(readiness, []);

        var last = bars[^1];
        var asOf = last.ClosedValueAvailableAt.Value;
        if (last.CloseTime.Value > now || asOf > now || asOf < last.CloseTime.Value)
            return new(readiness, []);
        decimal? tick = verifiedTick(last.InstrumentId.Value, bars[0].Bar.OpenTime.Value,
            last.CloseTime.Value, asOf);
        if (tick is not > 0m)
            return new(readiness, []);

        bool due = freshLiveClose && latestHourlyClose == last.CloseTime.Value;
        string state = due ? "evaluated-fresh-close" : "waiting-for-fresh-4h-close";
        var admitted = readiness with
        {
            Prizrak = prizrak ? state : readiness.Prizrak,
            Retest = retest ? state : readiness.Retest
        };
        if (!due)
            return new(admitted, []);

        List<ProposalHit> hits = [];
        if (prizrak) hits.AddRange(Prizrak(bars, tick.Value));
        if (retest) hits.AddRange(Retest(bars, tick.Value));
        return new(admitted, hits);
    }
}
