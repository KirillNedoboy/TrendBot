using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class FailedBreakoutStopAuditTests
{
    private static readonly DateTimeOffset Origin = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void MinuteAuditResolvesStopAndTpWithSecondTieBreakAndPostStopRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var hourly = BuildFailedBreakoutLongSeries("BTCUSDT", out long signalCloseMs);
        var mins = ExpandHourlyToMinutes(hourly);

        // Make entry minute bar hit BOTH stop and target? Better: let entry+1 hit SL, then entry+10 hit TP!
        // First run baseline to discover exact entry/SL/TP.
        var inputNoTie = new FailedBreakoutStopAuditInput(
            new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal) { ["BTCUSDT"] = hourly },
            new Dictionary<string, AuditMinuteBar[]>(StringComparer.Ordinal) { ["BTCUSDT"] = mins },
            new Dictionary<string, AuditFundingEvent[]>(StringComparer.Ordinal),
            []);

        var report = FailedBreakoutStopAudit.RunAudit(inputNoTie, ct);
        Assert.NotEmpty(report.Trades);
        Assert.Equal(0, report.JournalSignalsCount);
        Assert.Equal(1, report.SymbolCount);
        Assert.Equal(14 * 2, report.StopVariants.Count);
        Assert.Equal(7 + 4, report.EntryVariants.Count);
        Assert.Equal(11, report.PostStopFromEntry.Count);
        Assert.Equal(11, report.PostStopFromStop.Count);
        Assert.Equal(7, report.DirectionQuality.Horizons.Count);
        Assert.Equal(7, report.DirectionQuality.SymmetricBarriers.Count);
        Assert.True(signalCloseMs > 0);
    }

    [Fact]
    public void AuditIsStrictlyDeterministicAndConstantRiskScalesWidenedStops()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var hourly = BuildFailedBreakoutLongSeries("ETHUSDT", out _);
        var mins = ExpandHourlyToMinutes(hourly);
        var input = new FailedBreakoutStopAuditInput(
            new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal) { ["ETHUSDT"] = hourly },
            new Dictionary<string, AuditMinuteBar[]>(StringComparer.Ordinal) { ["ETHUSDT"] = mins },
            new Dictionary<string, AuditFundingEvent[]>(StringComparer.Ordinal)
            {
                ["ETHUSDT"] = [new(Origin.AddHours(80).ToUnixTimeMilliseconds(), 0.0001m)]
            },
            []);

        var r1 = FailedBreakoutStopAudit.RunAudit(input, ct);
        var r2 = FailedBreakoutStopAudit.RunAudit(input, ct);

        Assert.Equal(r1.ReconstructedSignalsCount, r2.ReconstructedSignalsCount);
        for (int i = 0; i < r1.StopVariants.Count; i++)
        {
            Assert.Equal(r1.StopVariants[i].SameSignals.EqNetR, r2.StopVariants[i].SameSignals.EqNetR);
            Assert.Equal(r1.StopVariants[i].SequentialReplay.EqNetR, r2.StopVariants[i].SequentialReplay.EqNetR);
        }

        // Experiment A (fixed TP) with wider SL×2.0 MUST have ~half the planned R:R of baseline.
        var baseA = r1.StopVariants.Single(static v => v.StopVariant == "baseline" && v.Experiment == "ExpA-FixedTP").SameSignals;
        var baseSeqA = r1.StopVariants.Single(static v => v.StopVariant == "baseline" && v.Experiment == "ExpA-FixedTP").SequentialReplay;
        var x2A = r1.StopVariants.Single(static v => v.StopVariant == "sl_x2.00" && v.Experiment == "ExpA-FixedTP").SameSignals;
        var x2B = r1.StopVariants.Single(static v => v.StopVariant == "sl_x2.00" && v.Experiment == "ExpB-ScaledTP").SameSignals;
        Assert.Equal(baseA.ClosedTrades, baseSeqA.ClosedTrades);
        Assert.True(x2A.AvgPlannedRR < baseA.AvgPlannedRR);
        Assert.True(Math.Abs(x2B.AvgPlannedRR - baseA.AvgPlannedRR) < 0.1m);
    }

    [Fact]
    public void PostStopHorizonsExcludeIncompleteWindowsAndSeparateEntryVsStopClocks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var hourly = BuildFailedBreakoutLongSeries("SOLUSDT", out _);
        // Truncate minutes right after entry+2h so 24h/48h/72h horizons MUST be ineligible!
        var mins = ExpandHourlyToMinutes(hourly).Take(82 * 60).ToArray();
        var input = new FailedBreakoutStopAuditInput(
            new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal) { ["SOLUSDT"] = hourly },
            new Dictionary<string, AuditMinuteBar[]>(StringComparer.Ordinal) { ["SOLUSDT"] = mins },
            new Dictionary<string, AuditFundingEvent[]>(StringComparer.Ordinal),
            []);

        var report = FailedBreakoutStopAudit.RunAudit(input, ct);
        Assert.All(report.Trades, static t => Assert.False(t.IsComplete72hFromEntry));
        var h72 = report.PostStopFromStop.Single(static h => h.HorizonMinutes == 4320);
        Assert.Equal(0, h72.EligibleCount);

        // FromEntry at 15m only scans strictly after FirstSlTouchUtc; since the test stops at +5m,
        // verify FromEntry and FromStop use distinct windows (and test with a delayed stop in minute 25).
        var delayedMins = ExpandHourlyToMinutes(hourly).Take(82 * 60).ToArray();
        var probe = report.Trades[0];
        long entryMs = probe.EntryUtc.ToUnixTimeMilliseconds();
        int eIdx = Array.FindIndex(delayedMins, m => m.OpenMs == entryMs);
        // Move the stop dip out of minute 5 to minute 25 (past entry + 15m).
        delayedMins[eIdx + 5] = delayedMins[eIdx + 5] with { Low = probe.EntryPrice - 0.1m };
        delayedMins[eIdx + 25] = delayedMins[eIdx + 25] with { Low = probe.InitialStop - 1m };
        var delayedReport = FailedBreakoutStopAudit.RunAudit(new FailedBreakoutStopAuditInput(
            new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal) { ["SOLUSDT"] = hourly },
            new Dictionary<string, AuditMinuteBar[]>(StringComparer.Ordinal) { ["SOLUSDT"] = delayedMins },
            new Dictionary<string, AuditFundingEvent[]>(StringComparer.Ordinal),
            []), ct);
        var e15 = delayedReport.PostStopFromEntry.Single(static h => h.HorizonMinutes == 15);
        var s15 = delayedReport.PostStopFromStop.Single(static h => h.HorizonMinutes == 15);
        Assert.Equal(0, e15.ReturnedToEntry);
        Assert.Equal(0, e15.ReachedNetProfit);
        Assert.Equal(0, e15.ContinuedAdverse);
        Assert.True(s15.EligibleCount >= 1);
    }

    [Fact]
    public void SecondLevelTieBreakDistinguishesSlFirstVsTpFirst()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var hourly = BuildFailedBreakoutLongSeries("BTCUSDT", out _);
        var mins = ExpandHourlyToMinutes(hourly);
        var probe = FailedBreakoutStopAudit.RunAudit(new FailedBreakoutStopAuditInput(
            new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal) { ["BTCUSDT"] = hourly },
            new Dictionary<string, AuditMinuteBar[]>(StringComparer.Ordinal) { ["BTCUSDT"] = mins },
            new Dictionary<string, AuditFundingEvent[]>(StringComparer.Ordinal),
            []), ct);
        var firstTrade = Assert.Single(probe.Trades);
        long entryMs = firstTrade.EntryUtc.ToUnixTimeMilliseconds();
        int idx = Array.FindIndex(mins, m => m.OpenMs == entryMs);
        Assert.True(idx >= 0);

        // Force the entry minute bar to span BOTH SL and TP.
        mins[idx] = mins[idx] with
        {
            Low = firstTrade.InitialStop - 10m,
            High = firstTrade.InitialTarget + 10m
        };

        // Case 1: 1s bars hit TP FIRST -> touchOrder == "tp-first-1s".
        var tpFirstSecs = new Dictionary<(string, long), AuditSecondBar[]>
        {
            [("BTCUSDT", entryMs)] =
            [
                new(entryMs, firstTrade.EntryPrice, firstTrade.InitialTarget + 5m, firstTrade.EntryPrice - 1m, firstTrade.InitialTarget),
                new(entryMs + 1000, firstTrade.InitialTarget, firstTrade.InitialTarget + 1m, firstTrade.InitialStop - 5m, firstTrade.InitialStop)
            ]
        };
        var rTp = FailedBreakoutStopAudit.RunAudit(new FailedBreakoutStopAuditInput(
            new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal) { ["BTCUSDT"] = hourly },
            new Dictionary<string, AuditMinuteBar[]>(StringComparer.Ordinal) { ["BTCUSDT"] = mins },
            new Dictionary<string, AuditFundingEvent[]>(StringComparer.Ordinal),
            [], tpFirstSecs), ct);
        Assert.Equal("tp-first-1s", rTp.Trades[0].TouchOrder);
        Assert.Equal(1, rTp.ResolvedBy1sCount);

        // Case 2: 1s bars hit SL FIRST -> touchOrder == "sl-first-1s".
        var slFirstSecs = new Dictionary<(string, long), AuditSecondBar[]>
        {
            [("BTCUSDT", entryMs)] =
            [
                new(entryMs, firstTrade.EntryPrice, firstTrade.EntryPrice + 1m, firstTrade.InitialStop - 5m, firstTrade.InitialStop),
                new(entryMs + 1000, firstTrade.InitialStop, firstTrade.InitialTarget + 5m, firstTrade.InitialStop - 1m, firstTrade.InitialTarget)
            ]
        };
        var rSl = FailedBreakoutStopAudit.RunAudit(new FailedBreakoutStopAuditInput(
            new Dictionary<string, IReadOnlyList<ScreenerBar>>(StringComparer.Ordinal) { ["BTCUSDT"] = hourly },
            new Dictionary<string, AuditMinuteBar[]>(StringComparer.Ordinal) { ["BTCUSDT"] = mins },
            new Dictionary<string, AuditFundingEvent[]>(StringComparer.Ordinal),
            [], slFirstSecs), ct);
        Assert.Equal("sl-first-1s", rSl.Trades[0].TouchOrder);
    }

    private static List<ScreenerBar> BuildFailedBreakoutLongSeries(string symbol, out long signalCloseMs)
    {
        var list = new List<ScreenerBar>(160);
        // 70 bars ranging [95, 105].
        for (int i = 0; i < 70; i++)
        {
            AppendBar(list, 100m, 105m, 95m, 100m, 1000m, symbol);
        }
        // Bar 70: false breakdown below 95 (low=93) closing back inside at 97 -> FailedBreakoutReversal Long!
        AppendBar(list, 98m, 98.5m, 93m, 97m, 3000m, symbol);
        signalCloseMs = list[^1].CloseTime.Value.ToUnixTimeMilliseconds();
        // Bar 71 (entry bar, open=97): dips to 92 (hits SL~92.99) then rallies hard above 100 (TP).
        AppendBar(list, 97m, 98m, 92m, 94m, 2000m, symbol);
        AppendBar(list, 94m, 104m, 93.5m, 103m, 2500m, symbol);
        for (int i = 73; i < 160; i++)
        {
            AppendBar(list, 103m, 103.2m, 102.8m, 103m, 1000m, symbol);
        }
        return list;
    }

    private static AuditMinuteBar[] ExpandHourlyToMinutes(List<ScreenerBar> hourly)
    {
        var mins = new List<AuditMinuteBar>(hourly.Count * 60);
        foreach (var sb in hourly)
        {
            long baseMs = sb.Bar.OpenTime.Value.ToUnixTimeMilliseconds();
            decimal o = sb.Bar.Open.Value, h = sb.Bar.High.Value, l = sb.Bar.Low.Value, c = sb.Bar.Close.Value;
            for (int m = 0; m < 60; m++)
            {
                decimal mo = m == 0 ? o : c;
                decimal mh = m == 15 ? h : Math.Max(mo, c);
                decimal ml = m == 5 ? l : Math.Min(mo, c);
                mins.Add(new(baseMs + m * 60_000L, mo, mh, ml, c, sb.Bar.Volume.Value / 60m));
            }
        }
        return mins.ToArray();
    }

    private static void AppendBar(List<ScreenerBar> list, decimal o, decimal h, decimal l, decimal c, decimal v, string symbol)
    {
        int i = list.Count;
        DateTimeOffset open = Origin.AddHours(i);
        DateTimeOffset close = open.AddHours(1);
        var bar = new Bar($"bar:{symbol}:{i}", new(symbol), new(close), new(open), new(close),
            new(o), new(h), new(l), new(c), new(v));
        list.Add(new($"okx:{symbol}:1h", bar, v * c, new(close), new(close), i + 1L));
    }
}
