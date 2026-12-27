using System.Globalization;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    private static IEnumerable<HistoricalCut> HistoricalFour(ScreenerBar[] hours, ScreenerBar[] four, ScreenerBar[] exitOnlyFour,
        DateTimeOffset start, ResearchSymbolFilters? filters, Func<ScreenerBar, decimal?> tickAt, CancellationToken token)
    {
        const string baseRetest = "T019-Retest", market = "Confirm First / Market Confirmation", limit = "Confirm First / Limit";
        const string baseC = "T019-C134", level = "confirmed-level-retest", ema = "confirmed-ema34-pullback", both = "confirmed-level-and-ema34";
        var days = PrizrakResearch.DailyFromFourHour(four);
        bool cReady = days.Count >= 15 && days[14].CloseTime.Value <= four[^1].Bar.OpenTime.Value && four.Length > 55;
        bool retReady = days.Count >= 30 && days[29].CloseTime.Value <= four[^1].Bar.OpenTime.Value;
        bool tickReady = filters is not null && tickAt(four[^1]).HasValue;
        var tail = four[^1];
        foreach (var (family, variant) in new[] { ("Retest", "Retest-Startup-v1"), ("Prizrak", "Prizrak-Startup-v1") })
            yield return Row(family, variant, tail, "Unavailable", "prospective-seed-and-subsequent-live-observations-not-an-archive-baseline");
        var ticks = new HashSet<decimal>();
        for (int i = 0; i < four.Length; i++)
            if (tickAt(four[i]) is { } t) ticks.Add(t);
        if (!tickReady || ticks.Count != 1 || four.Any(b => tickAt(b) != filters!.TickSize))
        {
            foreach (string arm in new[] { baseRetest, market, limit })
                yield return Row("Retest", arm, tail, "Unavailable", "no-qualified-tick-for-executable-priority-and-limit");
            foreach (string arm in new[] { baseC, level, ema, both })
                yield return Row("Prizrak", arm, tail, "Unavailable", "fixed-tick-evidence-unavailable");
            yield break;
        }
        decimal tickSize = filters!.TickSize;
        if (retReady)
        {
            var control = ResearchRetest.Baseline(four);
            var exits = Frames((ReferenceEquals(exitOnlyFour, four) ? control : ResearchRetest.Baseline(exitOnlyFour)).Select(x => x.Exit).ToArray());
            for (int i = 0; i < four.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var b = four[i]; var f = control[i];
                if (b.CloseTime.Value < start || tickAt(b) is null) continue;
                if (f.Signal is { } d && f.SetupIndex is int setupIndex && f.InitialStop is { } stop && f.Limit is { } entry)
                {
                    string key = K("Retest", setupIndex, d);
                    // Original confirmed frame exposes its source setup index, but its Idle frames do
                    // not expose every setup/replacement. Do not call these all original raw setups.
                    yield return Adaptive(Candidate("Retest", baseRetest, b, d, key,
                        filters.ConservativePrice(d, ResearchFillRole.Stop, stop), null, EconomicExitManagement.Fixed,
                        RetestTick(entry, tickSize, d == Direction.Short), "T019-adaptive-1h-passive"), exits);
                }
            }
            foreach (var (name, entry) in new[] { (limit, RetestEntry.Current), (market, RetestEntry.MarketConfirmation) })
            {
                var state = ResearchRetest.Run(four, RetestReplacement.ConfirmFirst, entry, four[0].SourceId,
                    _ => tickSize);
                for (int i = 0; i < state.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var f = state[i]; var b = four[i];
                    if (b.CloseTime.Value < start || tickAt(b) is null) continue;
                    if (f.RejectedSetupIndex is int rejected && (uint)rejected < (uint)i)
                        yield return Row("Retest", name, b, "Rejected", "replaced-after-invalid-rounded-old-geometry", null, Key("RetestRejected", four[rejected].CloseTime.Value.UtcTicks.ToString(CultureInfo.InvariantCulture), null));
                    if (f.SetupIndex == i && f.Side is { } s)
                        yield return Row("Retest", name, b, "Setup", f.State, s, K("Retest", i, s));
                    if (f.Order is { } order && f.SetupIndex is int anchor)
                    {
                        var cut = Adaptive(Candidate("Retest", name, b, order.Side, K("Retest", anchor, order.Side),
                            order.InitialStop, null, EconomicExitManagement.Fixed, order.Price,
                            "confirm-first:" + entry + ":adaptive"), exits);
                        if (cut.Order is { } o)
                            cut = cut with { Order = o with { EntryTtl = order.ExpiresAt - order.DecisionAt } };
                        yield return cut;
                    }
                    else if (f.State is "invalid-risk" or "expired" or "cancelled")
                        yield return Row("Retest", name, b, "Rejected", f.State, f.Side);
                }
            }
        }
        else
            foreach (string arm in new[] { baseRetest, market, limit })
                yield return Row("Retest", arm, tail, "Unavailable", "30-complete-prior-UTC-days-unavailable");

        if (!cReady)
        {
            foreach (string arm in new[] { baseC, level, ema, both })
                yield return Row("Prizrak", arm, tail, "Unavailable", "15-complete-prior-UTC-days-or-55-H4-unavailable");
            yield break;
        }
        var frames = PrizrakResearch.CFrames(four, days);
        var cExits = Frames(ReferenceEquals(exitOnlyFour, four) ? frames
            : PrizrakResearch.CFrames(exitOnlyFour, PrizrakResearch.DailyFromFourHour(exitOnlyFour)));
        // A retrospectively received interval record is not a series of known-at-bar ticks.
        // Strict fixed control needs eligible metadata for EVERY pressure update, not just the last.
        if (four.Any(b => tickAt(b) != tickSize))
        {
            foreach (string arm in new[] { baseC, level, ema, both })
                yield return Row("Prizrak", arm, tail, "Unavailable", "continuous-causal-tick-history-missing");
            yield break;
        }
        foreach (var r in PrizrakResearch.Evaluate(four, days, tickSize))
        {
            if (r.Variant != PrizrakVariant.Hybrid || four[r.BarIndex].CloseTime.Value < start) continue;
            yield return Row("Prizrak", baseC, four[r.BarIndex], "Setup", "C134-original-hybrid-retest", r.Direction,
                K("PrizrakOriginalRetest", r.BarIndex, r.Direction));
        }
        foreach (var s in PrizrakComparison.HistoricalC134(hours, four, days, frames, filters, token))
        {
            var b = four[s.Index]; if (b.CloseTime.Value < start) continue;
            yield return C(baseC, s.Index, s.Side, s.Stop, K("PrizrakOriginalDecision", s.Index, s.Side), null);
        }
        var a = ResearchPrizrak.Evaluate(four, days, tickSize, new(EligibleReturns: ResearchPrizrakReturn.Level));
        var e = ResearchPrizrak.Evaluate(four, days, tickSize, new(EligibleReturns: ResearchPrizrakReturn.Ema));
        foreach (var (arm, result) in new[] { (level, a), (ema, e) })
            foreach (var r in result.Retests)
                if (four[r.RetestIndex].CloseTime.Value >= start)
                    yield return Row("Prizrak", arm, four[r.RetestIndex], "Setup", "eligible-retest",
                        r.Side, K("PrizrakBreakout", r.BreakoutIndex, r.Side));
        foreach (var g in a.Decisions.Select(d => (Arm: level, Decision: d)).Concat(
                     e.Decisions.Select(d => (Arm: ema, Decision: d))).GroupBy(x => x.Decision))
        {
            var d = g.Key; if (four[d.DecisionIndex].CloseTime.Value < start) continue;
            string arm = g.Count() == 2 ? both : g.First().Arm;
            yield return C(arm, d.DecisionIndex, d.Retest.Side, d.ChannelStop,
                K("PrizrakBreakout", d.Retest.BreakoutIndex, d.Retest.Side), arm == both ? level + "|" + ema : arm);
        }

        HistoricalCut C(string arm, int i, Direction d, decimal stop, string key, string? membership)
        {
            var b = four[i];
            var p = PrizrakComparison.HistoricalC134Limit(frames, four, i, d, tickSize);
            if (p is not > 0m) return Row("Prizrak", arm, b, "Candidate", "passive-ATR-price-unavailable", d, key) with { Membership = membership };
            return Adaptive(Candidate("Prizrak", arm, b, d, key, filters.ConservativePrice(d, ResearchFillRole.Stop, stop),
                null, EconomicExitManagement.Fixed, p, "C134-adaptive-1h-passive"), cExits) with
            { Membership = membership };
        }
        string K(string family, int i, Direction d) => Key(family, four[i].CloseTime.Value.UtcTicks.ToString(CultureInfo.InvariantCulture), d);
        IReadOnlyDictionary<DateTimeOffset, ProposalHistoricalExitFrame> Frames(IReadOnlyList<PrizrakCFrame> f) =>
            exitOnlyFour.Select((b, i) => new KeyValuePair<DateTimeOffset, ProposalHistoricalExitFrame>(b.CloseTime.Value,
                new(b.ClosedValueAvailableAt, b.Close.Value, f[i]))).ToDictionary();
        static HistoricalCut Adaptive(HistoricalCut cut, IReadOnlyDictionary<DateTimeOffset, ProposalHistoricalExitFrame> frames) =>
            cut.Order is { } o ? cut with { Order = o with { AdaptiveFrames = frames, MaximumHold = TimeSpan.FromHours(PrizrakComparison.MaximumHours) } } : cut;
    }
}
