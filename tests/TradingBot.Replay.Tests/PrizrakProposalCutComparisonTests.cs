using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.Replay.Tests;

public sealed class PrizrakProposalCutComparisonTests
{
    private const string Source = "synthetic-prizrak-same-cut";
    private static readonly InstrumentId Instrument = new("BTCUSDT");
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset Cut = Start.AddDays(16).AddHours(4);
    private static readonly ResearchSymbolFilters Filters = new(0.1m, 0.001m, 0.001m, 100m);
    private static readonly PrizrakFixedTickEvidence Coverage =
        new(Source, Instrument, Start, Cut, Cut, 0.1m, new string('A', 64));

    [Fact]
    public void CausalSyntheticCutBindsTheThreeDistinctPoliciesButDoesNotInventAConfirmation()
    {
        var actual = Run(Hours(), Coverage);
        Assert.Equal(["T019-C134-control", "Prizrak-Level-Retest", "Prizrak-EMA-Pullback"], actual.Select(a => a.Id));
        Assert.All(actual, a =>
        {
            Assert.StartsWith("no-confirmed-candidate", a.State);
            Assert.Null(a.Direction);
            Assert.Null(a.UnroundedStop);
        });
    }

    [Fact]
    public void MissingLateOrMismatchedCoverageIsUnavailableNotAbstention()
    {
        foreach (var invalid in new PrizrakFixedTickEvidence?[]
        {
            null, Coverage with { KnownAtUtc = Cut.AddTicks(1) }, Coverage with { Tick = 0.02m },
            Coverage with { StartUtc = Start.AddHours(1) }, Coverage with { EndUtc = Cut.AddHours(-1) }
        })
            Assert.All(Run(Hours(), invalid), a => Assert.Equal("unavailable-fixed-tick-coverage", a.State));
    }

    [Fact]
    public void WrongSourceAndDelayedCandleCannotBeSilentlyUsed()
    {
        var hours = Hours();
        var first = hours[0];
        var late = new UtcTimestamp(first.CloseTime.Value.AddSeconds(1));
        hours[0] = new(Source, first.Bar, first.QuoteVolume, late, late, first.StableSequence);
        Assert.All(Run(hours, Coverage), a => Assert.Equal("unavailable-causal-hourly-prefix", a.State));
        hours[0] = new("foreign-source", first.Bar, first.QuoteVolume, first.ReceiveTime, first.AvailabilityTime, first.StableSequence);
        Assert.All(Run(hours, Coverage), a => Assert.Equal("unavailable-shared-cut", a.State));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SameCutBindsActualControlAndProposalToSharedPassiveQuoteReplay(bool mirror, bool overlap)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var hours = ConfirmationPath(mirror, overlap);
        var cut = hours[^1].CloseTime;
        ProposalOpportunity opportunity = new("prizrak-cut", Instrument, cut);
        var coverage = Coverage with { EndUtc = cut.Value, KnownAtUtc = cut.Value };
        var latency = TimeSpan.FromSeconds(3);
        var arms = PrizrakProposalCutComparison.BindPassiveEntries(opportunity, hours, Source, Filters, coverage, latency, cancellationToken);
        var actual = FourHourSignalEngine.Evaluate(Instrument.Value, hours, cancellationToken).Signals
            .Single(s => s.Strategy == FourHourStrategies.Prizrak && s.DecisionUtc == cut.Value);
        var control = Assert.Single(arms[0].Decisions).Intent!;
        Assert.Equal(actual.Limit, control.OrderLevel);
        Assert.Equal(actual.ExpiresUtc - actual.DecisionUtc, control.TimeToLive);
        var level = Assert.Single(arms[1].Decisions).Intent!;
        Assert.Equal(control, level);
        var ema = Assert.Single(arms[2].Decisions);
        if (overlap) Assert.Equal(control, ema.Intent);
        else Assert.Equal(ProposalNonEntryKind.PolicyAbstention, ema.NonEntry);
        Assert.Equal(mirror ? Direction.Short : Direction.Long, level.Direction);
        decimal limit = control.OrderLevel!.Value;
        var after = new UtcTimestamp(cut.Value.Add(latency));
        ProposalEntryQuote quote = new("cross", Instrument, after, after, 1,
            mirror ? limit : limit - 0.1m, mirror ? limit + 0.1m : limit);
        var fills = StrategyProposalEntryReplay.Compare([opportunity], arms, [quote],
            [new(Instrument, cut, new(cut.Value.AddHours(1)))], cancellationToken);
        Assert.All(fills.Where(x => x.ArmId == arms[0].Id || x.ArmId == arms[1].Id || (overlap && x.ArmId == arms[2].Id)), x =>
        {
            Assert.Equal(ProposalEntryOutcome.ModeledFill, x.Outcome);
            Assert.Equal(limit, x.ModeledFillPrice);
        });
        Assert.All(StrategyProposalEntryReplay.Compare([opportunity], arms, [quote], [], cancellationToken)
            .Where(x => x.ArmId == arms[0].Id || x.ArmId == arms[1].Id || (overlap && x.ArmId == arms[2].Id)),
            x => Assert.Equal(ProposalEntryOutcome.Unavailable, x.Outcome));
        var missing = PrizrakProposalCutComparison.BindPassiveEntries(opportunity, hours, Source, Filters, null, latency, cancellationToken);
        Assert.All(missing, a => Assert.Equal(ProposalNonEntryKind.MissingEvidence, Assert.Single(a.Decisions).NonEntry));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PrizrakProposalCutComparison.BindPassiveEntries(opportunity, hours, Source, Filters, coverage, TimeSpan.FromHours(1), cancellationToken));
    }

    private static ScreenerBar[] ConfirmationPath(bool mirror, bool overlap) => Enumerable.Range(0, 183 * 4).Select(n =>
    {
        int i = n / 4;
        decimal trend = Math.Min(100m, 50m + 3m * (i / 6));
        (decimal o, decimal h, decimal l, decimal c, decimal v) = i switch
        {
            180 => (100m, 112m, 100m, 110m, 10m),
            181 => (101m, 105m, overlap ? 99.8m : 100.8m, 104m, 10m),
            182 => (104m, 108m, 103m, 107m, 20m),
            84 => (trend, trend + 1m, 72m, trend, 10m),
            _ => (trend, trend + 1m, trend - 1m, trend, 10m)
        };
        if (mirror) (o, h, l, c) = (220m - o, 220m - l, 220m - h, 220m - c);
        var open = new UtcTimestamp(Start.AddHours(n));
        var close = new UtcTimestamp(Start.AddHours(n + 1));
        var bar = new Bar($"synthetic-confirmation-hour:{n}", Instrument, close, open, close,
            new(o), new(h), new(l), new(c), new(v / 4m));
        return new ScreenerBar(Source, bar, c * v / 4m, close, close, n + 1);
    }).ToArray();

    private static IReadOnlyList<PrizrakCutArm> Run(IReadOnlyList<ScreenerBar> hours, PrizrakFixedTickEvidence? coverage) =>
        PrizrakProposalCutComparison.Evaluate(hours, Source, Instrument, Cut, Cut, Filters, coverage, TestContext.Current.CancellationToken);

    private static ScreenerBar[] Hours() => Enumerable.Range(0, (int)(Cut - Start).TotalHours).Select(i =>
    {
        var open = new UtcTimestamp(Start.AddHours(i));
        var close = new UtcTimestamp(Start.AddHours(i + 1));
        var bar = new Bar($"synthetic-cut-hour:{i}", Instrument, close, open, close,
            new(100m), new(101m), new(99m), new(100m), new(10m));
        return new ScreenerBar(Source, bar, 1000m, close, close, i + 1);
    }).ToArray();
}
