using System.Globalization;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // Expensive by design: replay each requested decision using the EXACT observer entry point,
    // including its changing window origin. This is not a fast sweep over arbitrarily long history.
    private static IEnumerable<HistoricalCut> HistoricalRollingCompression(ScreenerBar[] hours,
        CompressionControl control, DateTimeOffset start, CancellationToken token)
    {
        const int maxCutsPerSymbol = 168; // offline run guard, NOT a strategy or lookback parameter
        int count = hours.Count(b => b.CloseTime.Value >= start);
        if (count > maxCutsPerSymbol)
            throw new ArgumentException("Exact rolling mode accepts at most 168 decision cuts per symbol; partition long requested windows.");
        for (int i = 0; i < hours.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var b = hours[i];
            if (b.CloseTime.Value < start) continue;
            int origin = Math.Max(0, i - 511);
            var prefix = new ArraySegment<ScreenerBar>(hours, origin, i - origin + 1);
            var transitions = new List<(string Arm, ResearchCompressionTransition Step)>();
            var ready = new HashSet<string>(StringComparer.Ordinal);
            var hits = Compression(prefix, (arm, step) => transitions.Add((arm, step)), arm => ready.Add(arm)).ToArray();
            foreach (var arm in CompressionArms)
            {
                var steps = transitions.Where(t => t.Arm == arm.Name).Select(t => t.Step).ToArray();
                foreach (var s in steps)
                {
                    var key = Key("Compression", s.AnchorUtc.UtcTicks.ToString(CultureInfo.InvariantCulture), null);
                    if (s.Stage == ResearchCompressionStage.Compressed)
                        yield return Row("Compression", arm.Name, b, "Setup", s.Reason, s.Side, key);
                    else if (s.Stage is ResearchCompressionStage.Failed or ResearchCompressionStage.Expired or ResearchCompressionStage.Invalidated)
                    {
                        bool unknown = s.Reason == "width-unavailable" || s.Reason == "breakout-htf-treatment"
                            && s.Htf == ResearchCompressionAlignment.Unknown;
                        yield return Row("Compression", arm.Name, b, unknown ? "Unavailable" : "Rejected",
                            s.Reason == "breakout-htf-treatment" ? s.Reason + ":" + s.Htf : s.Reason, s.Side, key);
                    }
                }
                var hit = hits.SingleOrDefault(h => h.Variant == arm.Name);
                if (hit is null)
                {
                    if (steps.Length == 0)
                        yield return Row("Compression", arm.Name, b, ready.Contains(arm.Name) ? "NoSignal" : "Unavailable",
                            ready.Contains(arm.Name) ? "rolling-no-confirmation" : "rolling-no-confirmation-gate-coverage-unproven");
                    continue;
                }
                var higher = AggregateFourHour(prefix);
                var input = new PriceContextFeatureInput(b.SourceId, b.InstrumentId, "1h", prefix[0].Bar.OpenTime, prefix,
                    "4h", higher[0].Bar.OpenTime, [], []);
                var features = PriceContextFeatureCalculator.Calculate(input, new(b.CloseTime, b.StableSequence), CompressionContext);
                var levels = SignalPriceLevelEvaluator.Evaluate(features, b, SetupType.VolatilityCompressionExpansion, hit.Side, control.Levels);
                var anchor = Key("Compression", hit.AnchorUtc.UtcTicks.ToString(CultureInfo.InvariantCulture), null);
                yield return Candidate("Compression", arm.Name, b, hit.Side, anchor, levels.StopLoss, null,
                    EconomicExitManagement.Trailing21, null, levels.UnknownReason ?? "observer-rolling512-T019-price-levels-trailing21");
            }
        }
    }
}
