using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class FourHourFilledExitCompanionTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string Id = new('A', 64);
    private static readonly string Sha = new('B', 64);
    private const int First = 24;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OriginalFillGetsFiveIndependentModelsAndReferenceIsNotNetExit(bool shortSide)
    {
        var c = Fill(shortSide);
        // First hour's high is after the passive fill only if its final close proves it.
        var hours = Hours(shortSide, (101m, 101.1m, 99.5m, 101.1m), (101.1m, 101.5m, 100.5m, 101.3m));
        var rows = Run(c, hours);
        Assert.Equal(5, rows.Count);
        var tp = Assert.Single(rows, r => r.Model == "fixed-tp-1pct");
        Assert.Equal("Closed", tp.Status);
        Assert.Equal(c.EntryUtc, tp.ExitedAt);
        Assert.Equal(shortSide ? 99m : 101m, tp.ExitReference);
        Assert.Equal(1m, tp.GrossPercent);
        Assert.True(tp.ExitPrice != tp.ExitReference && tp.NetPercent < tp.GrossPercent);
        Assert.Contains(1, tp.ReachedPercent);
        var others = rows.Where(r => r != tp).ToArray();
        Assert.All(others, r =>
        {
            Assert.Equal("Active", r.Status);
            Assert.Equal(c.Limit, r.Entry);
            Assert.Equal(c.InitialStop, r.InitialStop);
            Assert.Null(r.NetPercent);
            Assert.True(r.MtmPercent > 0);
            Assert.Equal("Recovery", r.Origin); // live signal, reconstructed alternative
        });
        Assert.Empty(Run(c with { EntryUtc = null, State = "Pending" }, hours));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AmbiguousPassiveFillHourDoesNotBecomeArtificialWin(bool shortSide)
    {
        var c = Fill(shortSide);
        var rows = Run(c, Hours(shortSide, (101m, 104m, 94m, 99m)));
        var tp = Assert.Single(rows, r => r.Model == "fixed-tp-2pct");
        Assert.Equal("Ambiguous", tp.Status);
        Assert.Null(tp.NetPercent);
        Assert.Null(tp.ExitPrice);
        Assert.Null(tp.MfePercent);
        var time = Assert.Single(rows, r => r.Model == "time-exit-48h");
        Assert.Equal("Closed", time.Status);
        Assert.Equal(c.InitialStop, time.ExitReference);
        Assert.Contains(2, time.UnknownPercent);
    }

    [Fact]
    public void CompanionBindsOnlyToCorrectJournalAndFillAcrossRestart()
    {
        var c = Fill(false);
        var hours = Hours(false, (101m, 101.1m, 99.5m, 101.1m));
        var rows = Run(c, hours);
        var series = new FourHourSeries("ETHUSDT", "ready", null, hours[^1].CloseTime.Value,
            "confirmed", "neutral", [], [c]);
        var book = new FourHourBook(1, hours[^1].CloseTime.Value, "running", "okx", "none", [series]);
        var data = FourHourExitCompanion.Create(Sha, rows);
        var restart = JsonSerializer.Deserialize<FourHourExitCompanion>(JsonSerializer.Serialize(data))!;
        var restored = restart.Bind(book, Sha);
        Assert.Equal(5, Assert.Single(restored.Streams).ExitAlternatives.Count);
        Assert.Equal(JsonSerializer.Serialize(book), JsonSerializer.Serialize(restored)); // legacy bytes unaffected
        Assert.Throws<InvalidDataException>(() => restart.Bind(book, new string('C', 64)));
        Assert.Throws<InvalidDataException>(() => (restart with { Rows = [.. rows.Skip(1)] }).Bind(book, Sha));
        Assert.Throws<InvalidDataException>(() => FourHourExitCompanion.Create(Sha, [.. rows, rows[0]]).Bind(book, Sha));
        Assert.Throws<InvalidDataException>(() => FourHourExitCompanion.Create(Sha, [.. rows.Skip(1)]).Bind(book, Sha));
    }

    [Fact]
    public void MissingFillEvidenceDoesNotDiscardOtherFilledSignals()
    {
        var valid = Fill(false);
        var other = valid with { SignalId = new string('C', 64), EntryUtc = Start.AddHours(-9) };
        var hours = Hours(false, (101m, 101.1m, 99.5m, 101.1m));
        var rows = FourHourSignalEngine.FilledExits("ETHUSDT", [other, valid], hours, hours[^1].CloseTime.Value,
            TestContext.Current.CancellationToken);
        Assert.Equal(10, rows.Count);
        Assert.All(rows.Where(x => x.SignalId == other.SignalId), x =>
        {
            Assert.Equal("Unknown", x.Status);
            Assert.Null(x.ExitPrice);
            Assert.Equal("missing-four-hour-fill-evidence", x.Reason);
        });
        Assert.Contains(rows, x => x.SignalId == valid.SignalId && x.Status == "Closed");
    }

    private static FourHourSignal Fill(bool shortSide) => new(Id, "ETHUSDT", FourHourStrategies.Retest,
        shortSide ? "Short" : "Long", Start.AddHours(First), Start.AddHours(First + 1), 100m, shortSide ? 105m : 95m,
        shortSide ? 105m : 95m, "Active", Start.AddHours(First + 1), null, null, null, null, null,
        [new(Start.AddHours(First), shortSide ? 105m : 95m)])
    { Origin = "Live" };
    private static IReadOnlyList<FourHourExitAlternative> Run(FourHourSignal signal, ScreenerBar[] hours) =>
        FourHourSignalEngine.FilledExits("ETHUSDT", [signal], hours, hours[^1].CloseTime.Value, TestContext.Current.CancellationToken);
    private static ScreenerBar[] Hours(bool mirror, params (decimal Open, decimal High, decimal Low, decimal Close)[] after) =>
        Enumerable.Range(0, First + after.Length).Select(i =>
        {
            var (o, h, l, c) = i < First ? (100m, 102m, 98m, 100m) : after[i - First];
            if (mirror) (o, h, l, c) = (200m - o, 200m - l, 200m - h, 200m - c);
            UtcTimestamp open = new(Start.AddHours(i)), close = new(Start.AddHours(i + 1));
            var bar = new Bar($"synthetic-{i}", new("ETHUSDT"), close, open, close, new(o), new(h), new(l), new(c), new(10m));
            return new ScreenerBar("synthetic", bar, 10m * c, close, close, i + 1);
        }).ToArray();
}
