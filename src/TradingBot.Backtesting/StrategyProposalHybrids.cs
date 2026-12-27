using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>Connects closed-bar research candidates without converting them into trade requests.</summary>
public static class StrategyProposalHybrids
{
    /// <summary>Donchian accepted breakthroughs (not wick-only attempts) seed the Prizrak confirmation policy.</summary>
    public static ResearchPrizrakResult DonchianPrizrak(IReadOnlyList<ScreenerBar> setup, IReadOnlyList<ScreenerBar> higher,
        decimal tickSize, ResearchPrizrakPolicy confirmation)
    {
        List<ResearchPrizrakBreakout> seeds = [];
        for (int i = 0; i < setup.Count; i++)
        {
            ScreenerBar bar = setup[i];
            var cut = ResearchDonchian.Detect(setup, new(bar.ClosedValueAvailableAt, bar.StableSequence), i);
            foreach (var item in cut.Events)
            {
                if (item.Kind != DonchianBreakoutKind.Accepted || item.IsOutsideBar) continue;
                seeds.Add(new(i, bar.ClosedValueAvailableAt.Value, item.Direction, item.Level, item.Extreme));
            }
        }
        return ResearchPrizrak.Evaluate(setup, higher, tickSize, confirmation, seeds);
    }

    /// <summary>Fixed-box breakthroughs feed actual Prizrak confirmation, not a same-bar surrogate.</summary>
    public static ResearchPrizrakResult CompressionPrizrak(IReadOnlyList<ScreenerBar> setup,
        IReadOnlyList<ScreenerBar> higher, IReadOnlyList<ResearchCompressionBar> features, decimal tickSize,
        ResearchCompressionPolicy compression, ResearchPrizrakPolicy confirmation)
    {
        return ResearchPrizrak.Evaluate(setup, higher, tickSize, confirmation,
            CompressionSeeds(setup, features, compression));
    }

    public static IReadOnlyList<ResearchPrizrakBreakout> CompressionSeeds(IReadOnlyList<ScreenerBar> setup,
        IReadOnlyList<ResearchCompressionBar> features, ResearchCompressionPolicy compression)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(compression);
        if (setup.Count != features.Count)
            throw new ArgumentException("Features must bind to this exact setup timeline.", nameof(features));
        Dictionary<DateTimeOffset, int> indices = new(setup.Count);
        for (int i = 0; i < setup.Count; i++)
        {
            var source = setup[i];
            var input = features[i];
            Bar bar = source.Bar;
            if (input.CloseUtc != source.CloseTime.Value || source.ClosedValueAvailableAt.Value != input.CloseUtc
                || source.Bar.CloseTime.Value - source.Bar.OpenTime.Value != TimeSpan.FromHours(1)
                || (source.InstrumentId, source.SourceId) != (setup[0].InstrumentId, setup[0].SourceId)
                || (input.Open, input.High, input.Low, input.Close, input.Volume)
                    != (bar.Open.Value, bar.High.Value, bar.Low.Value, bar.Close.Value, bar.Volume.Value)
                || !indices.TryAdd(input.CloseUtc, i))
                throw new ArgumentException("Unmatched, unavailable, or duplicate close observation.", nameof(features));
        }

        // A direct confirmation means the breakout passed this arm's HTF treatment.
        var direct = compression with { Entry = ResearchCompressionEntry.Direct };
        return ResearchCompression.Evaluate(features, direct)
            .Where(static transition => transition.Stage == ResearchCompressionStage.Confirmed)
            .Select(transition =>
            {
                int i = indices[transition.NowUtc];
                Direction side = transition.Side!.Value;
                bool longSide = side == Direction.Long;
                return new ResearchPrizrakBreakout(i, transition.NowUtc, side,
                    longSide ? transition.BoxHigh : transition.BoxLow,
                    longSide ? setup[i].Bar.High.Value : setup[i].Bar.Low.Value);
            }).ToArray();
    }
}
