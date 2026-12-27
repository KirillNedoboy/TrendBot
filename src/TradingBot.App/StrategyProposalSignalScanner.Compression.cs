using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // Reuse the audited channel and HTF settings. Window/entry choices are research arms,
    // not estimates of profitability: 3 setup bars, 6 retest bars, prior base-volume SMA20.
    private static readonly PriceContextFeatureConfiguration CompressionContext = new("1h", "4h",
        new(PriceContextFeatureCalculator.CurrentAlgorithmVersion), 2, 2, 14, PriceContextAtrMode.Rma,
        PriceContextChannelCenterKind.Ema, 20, null, PriceContextChannelWidthKind.Atr, 14, 1m, 1m, 9, 21,
        PriceContextMovingAverageKind.Ema, 2, null, null, null);

    private static readonly (string Name, ResearchCompressionPolicy Policy)[] CompressionArms =
    [
        ("fixed-box-breakout", new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral)),
        ("fixed-box-first-retest", new(3, 6, ResearchCompressionEntry.FirstRetest, ResearchCompressionHtfFilter.AlignedOrNeutral)),
        ("fixed-box-price-volume-retest", new(3, 6, ResearchCompressionEntry.PriceVolumeRetest,
            ResearchCompressionHtfFilter.AlignedOrNeutral, VolumeMultiplier: 1m))
    ];

    private static IEnumerable<ProposalHit> Compression(IReadOnlyList<ScreenerBar> bars,
        Action<string, ResearchCompressionTransition>? observeAtCut = null,
        Action<string>? reportCompleteWindow = null)
    {
        // Bound per-symbol work. A later arrival or sequence cannot enter a historical decision prefix.
        // Do not bridge a hole or mix a repaired/reordered prefix with later in-order snapshots.
        const int maximumHours = 512;
        const int minimumHours = 94; // EMA20 + prior center, 72 preceding widths, then first eligible breakout.
        if (bars.Count < minimumHours)
        {
            yield break;
        }

        var latest = bars[^1];
        int start = bars.Count - 1;
        while (start > 0 && bars.Count - start < maximumHours)
        {
            var current = bars[start];
            var prior = bars[start - 1];
            if (prior.SourceId != latest.SourceId || prior.InstrumentId != latest.InstrumentId
                || prior.Bar.CloseTime != current.Bar.OpenTime
                || prior.Bar.CloseTime.Value - prior.Bar.OpenTime.Value != TimeSpan.FromHours(1)
                || prior.ClosedValueAvailableAt.Value > current.ClosedValueAvailableAt.Value
                || prior.StableSequence >= current.StableSequence)
            {
                break;
            }

            start--;
        }
        if (bars.Count - start < minimumHours)
        {
            yield break;
        }

        ScreenerBar[] hourly = bars.Skip(start).ToArray();
        var fourHour = AggregateFourHour(hourly);
        if (fourHour.Count == 0)
        {
            yield break;
        }

        var historyStart = hourly[0].Bar.OpenTime;
        var contextStart = fourHour[0].Bar.OpenTime;
        var latestCut = new CausalEventCursor(latest.ClosedValueAvailableAt, latest.StableSequence);
        var channelInput = new PriceContextFeatureInput(latest.SourceId, latest.InstrumentId, "1h", historyStart,
            hourly, "4h", contextStart, [], []);
        var trace = PriceContextFeatureCalculator.CalculateStructureTimeline(channelInput, latestCut,
            CompressionContext, higherTimeframe: false).ChannelTrace;
        if (trace.Count == 0)
        {
            yield break;
        }

        var bySequence = trace.ToDictionary(point => point.StableSequence);
        var observations = new ResearchCompressionBar[hourly.Length];
        int higherCount = 0, computedHigherCount = 0;
        var higherRegime = ResearchCompressionHtf.Unknown;
        for (int i = 0; i < hourly.Length; i++)
        {
            var observation = hourly[i];
            var cut = new CausalEventCursor(observation.ClosedValueAvailableAt, observation.StableSequence);
            while (higherCount < fourHour.Count && fourHour[higherCount].CloseTime.Value <= observation.CloseTime.Value
                && fourHour[higherCount].IsEligible(cut))
            {
                higherCount++;
            }

            if (higherCount != computedHigherCount)
            {
                var higherInput = new PriceContextFeatureInput(latest.SourceId, latest.InstrumentId, "1h", historyStart,
                    [], "4h", contextStart, fourHour.Take(higherCount), []);
                var context = PriceContextFeatureCalculator.CalculateArchiveHtf(higherInput, cut, CompressionContext);
                higherRegime = context.IsReady && context.CurrentBar == fourHour[higherCount - 1]
                    ? context.ConfirmedRegime switch
                    {
                        PriceContextHtfRegime.Bull => ResearchCompressionHtf.Bull,
                        PriceContextHtfRegime.Bear => ResearchCompressionHtf.Bear,
                        PriceContextHtfRegime.Neutral => ResearchCompressionHtf.Neutral,
                        _ => ResearchCompressionHtf.Unknown
                    }
                    : ResearchCompressionHtf.Unknown;
                computedHigherCount = higherCount;
            }

            var htf = higherCount != 0 && observation.CloseTime.Value - fourHour[higherCount - 1].CloseTime.Value < TimeSpan.FromHours(4)
                ? higherRegime : ResearchCompressionHtf.Unknown;
            decimal? width = null, atr = null;
            if (bySequence.TryGetValue(observation.StableSequence, out var point)
                && point.SourceEventId == observation.Bar.EventId && point.ClosedAt == observation.CloseTime
                && point.AvailableAt == observation.ClosedValueAvailableAt && point.AvailableAt.Value <= cut.AsOf.Value
                && point.Center > 0m)
            {
                width = (point.Upper - point.Lower) / point.Center;
                atr = point.Atr;
            }
            var bar = observation.Bar;
            observations[i] = new ResearchCompressionBar(bar.CloseTime.Value, bar.Open.Value, bar.High.Value,
                bar.Low.Value, bar.Close.Value, bar.Volume.Value, width, atr, htf);
        }

        foreach (var arm in CompressionArms)
        {
            if (reportCompleteWindow is not null)
            {
                int span = checked(Math.Max(arm.Policy.VolumeLookback, Math.Max(arm.Policy.LookbackBars, arm.Policy.BoxBars))
                    + arm.Policy.WaitBars + arm.Policy.RetestBars + 2);
                if (observations.Length >= span && observations.TakeLast(span)
                    .All(o => o.Width.HasValue && o.Htf != ResearchCompressionHtf.Unknown))
                    reportCompleteWindow(arm.Name);
            }
            foreach (var transition in ResearchCompression.Evaluate(observations, arm.Policy))
            {
                if (transition.NowUtc == latest.CloseTime.Value) observeAtCut?.Invoke(arm.Name, transition);
                if (transition.Stage != ResearchCompressionStage.Confirmed || transition.NowUtc != latest.CloseTime.Value
                    || transition.Side is not { } side)
                {
                    continue;
                }

                // Reference is the frozen breakout edge; the proposals did not validate a stop rule.
                yield return new("Compression", arm.Name, latest.InstrumentId.Value, "1H", transition.AnchorUtc,
                    transition.NowUtc, latest.ClosedValueAvailableAt.Value, side,
                    side == Direction.Long ? transition.BoxHigh : transition.BoxLow, null);
            }
        }
    }
}
