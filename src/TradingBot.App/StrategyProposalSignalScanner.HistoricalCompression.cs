using System.Globalization;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // In an archive the EMA/ATR are initialized once at the declared history origin, not
    // repeatedly re-initialized on the observer's 512-hour display window. Never market this
    // full-prefix historical treatment as byte-for-byte parity with the rolling live observer.
    private static IEnumerable<HistoricalCut> HistoricalCompression(ScreenerBar[] hour, ScreenerBar[] four,
        CompressionControl control, DateTimeOffset start, CancellationToken token)
    {
        if (four.Length == 0 || hour.Length < 94)
        {
            foreach (var arm in CompressionArms)
                yield return Row("Compression", arm.Name, hour[^1], "Unavailable", "H1-H4-warmup");
            yield break;
        }
        var first = hour[0];
        var last = hour[^1];
        var fullCursor = new CausalEventCursor(last.CloseTime, last.StableSequence);
        var channelInput = new PriceContextFeatureInput(first.SourceId, first.InstrumentId, "1h", first.Bar.OpenTime,
            hour, "4h", four[0].Bar.OpenTime, [], []);
        var widths = PriceContextFeatureCalculator.CalculateStructureTimeline(channelInput, fullCursor,
            CompressionContext, false).ChannelTrace.ToDictionary(p => p.StableSequence);
        var observations = new ResearchCompressionBar[hour.Length];
        var htfEvidence = new string[hour.Length];
        string evidence = "no-known-complete-H4";
        int h = 0;
        var regime = ResearchCompressionHtf.Unknown;
        for (int i = 0; i < hour.Length; i++)
        {
            var b = hour[i]; var cursor = new CausalEventCursor(b.CloseTime, b.StableSequence);
            token.ThrowIfCancellationRequested();
            if (h < four.Length && four[h].CloseTime == b.CloseTime && four[h].IsEligible(cursor))
            {
                h++;
                var input = new PriceContextFeatureInput(first.SourceId, first.InstrumentId, "1h", first.Bar.OpenTime,
                    [], "4h", four[0].Bar.OpenTime, new ArraySegment<ScreenerBar>(four, 0, h), []);
                var ctx = PriceContextFeatureCalculator.CalculateArchiveHtf(input, cursor, CompressionContext);
                evidence = ctx.State + ":" + (!ctx.IsReady ? string.Join("+", ctx.Reasons.Distinct(StringComparer.Ordinal))
                    : ctx.CurrentBar != four[h - 1] ? "last-bar-mismatch" : ctx.ConfirmedRegime?.ToString() ?? "no-confirmed-regime");
                regime = !ctx.IsReady || ctx.CurrentBar != four[h - 1] ? ResearchCompressionHtf.Unknown
                    : ctx.ConfirmedRegime switch
                    {
                        PriceContextHtfRegime.Bull => ResearchCompressionHtf.Bull,
                        PriceContextHtfRegime.Bear => ResearchCompressionHtf.Bear,
                        PriceContextHtfRegime.Neutral => ResearchCompressionHtf.Neutral,
                        _ => ResearchCompressionHtf.Unknown
                    };
            }
            htfEvidence[i] = evidence;
            decimal? width = null, atr = null;
            if (widths.TryGetValue(b.StableSequence, out var pt) && pt.SourceEventId == b.Bar.EventId
                && pt.ClosedAt == b.CloseTime && pt.AvailableAt == b.ClosedValueAvailableAt && pt.Center > 0m)
            {
                width = (pt.Upper - pt.Lower) / pt.Center;
                atr = pt.Atr;
            }
            var bar = b.Bar;
            observations[i] = new(b.CloseTime.Value, bar.Open.Value, bar.High.Value, bar.Low.Value,
                bar.Close.Value, bar.Volume.Value, width, atr, regime);
        }
        var levelsCache = new Dictionary<(int, Direction), SignalPriceLevels>();
        foreach (var arm in CompressionArms)
        {
            foreach (var t in ResearchCompression.Evaluate(observations, arm.Policy))
            {
                if (t.NowUtc < start) continue;
                int i = checked((int)((t.NowUtc - first.CloseTime.Value).Ticks / TimeSpan.TicksPerHour));
                var b = hour[i];
                string key = Key("Compression", t.AnchorUtc.UtcTicks.ToString(CultureInfo.InvariantCulture), null);
                switch (t.Stage)
                {
                    case ResearchCompressionStage.Compressed:
                        yield return Row("Compression", arm.Name, b, "Setup", t.Reason, t.Side, key);
                        break;
                    case ResearchCompressionStage.Failed:
                    case ResearchCompressionStage.Invalidated:
                    case ResearchCompressionStage.Expired:
                        yield return Row("Compression", arm.Name, b,
                            t.Reason == "width-unavailable" || t.Reason == "breakout-htf-treatment" && t.Htf == ResearchCompressionAlignment.Unknown
                                ? "Unavailable" : "Rejected", t.Reason == "breakout-htf-treatment"
                                    ? t.Reason + ":" + t.Htf + ":" + htfEvidence[i] : t.Reason, t.Side, key);
                        break;
                    case ResearchCompressionStage.Confirmed when t.Side is { } side:
                        if (!levelsCache.TryGetValue((i, side), out var levels))
                        {
                            var prefix = new PriceContextFeatureInput(first.SourceId, first.InstrumentId, "1h", first.Bar.OpenTime,
                                new ArraySegment<ScreenerBar>(hour, 0, i + 1), "4h", four[0].Bar.OpenTime, [], []);
                            var features = PriceContextFeatureCalculator.Calculate(prefix,
                                new(b.CloseTime, b.StableSequence), CompressionContext);
                            levelsCache[(i, side)] = levels = SignalPriceLevelEvaluator.Evaluate(features, b,
                                SetupType.VolatilityCompressionExpansion, side, control.Levels);
                        }
                        yield return Candidate("Compression", arm.Name, b, side, key, levels.StopLoss, null,
                            EconomicExitManagement.Trailing21, null, levels.UnknownReason ?? "T019-price-levels-trailing21-full-prefix");
                        break;
                }
            }
        }
    }
}
