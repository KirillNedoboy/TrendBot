// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms at https://mozilla.org/MPL/2.0/.
// Research attribution: Bober XM v2.0, Cryptobeat / buble_lab; KEMAD: QuantumResearch.
namespace TradingBot.Core;

public sealed record BoberExitResearchPoint(string SourceEventId, UtcTimestamp AvailableAt,
    long StableSequence, decimal Obv, decimal? ObvHma22, bool ObvCrossDown, bool ObvCrossUp,
    decimal? PlusDi60, decimal? MinusDi60, decimal? OriginalPivotCenter,
    decimal? OriginalPivotLower, decimal? OriginalPivotUpper, ResearchChannelDirection OriginalPivotDirection,
    decimal? StructuralPivotCenter, ResearchChannelDirection StructuralPivotDirection,
    UtcTimestamp? PivotExtremeAt, UtcTimestamp? PivotConfirmedAt, bool PivotTieAmbiguous);

/// <summary>Offline native-bar research only. HMA uses explicit integer windows 11/22/4; Pine numerical parity is unverified.</summary>
public static class BoberExitResearch
{
    public const string Version = "native-obv-ohlc4-hma11-22-4-di60-pivot25-atr41-v1";

    public static ImmutableValueList<BoberExitResearchPoint> Calculate(IReadOnlyList<ScreenerBar> bars,
        IReadOnlyList<PriceContextPivotEvidence> structuralPivots)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(structuralPivots);
        if (bars.Count > 20_000) throw new ArgumentException("Bounded frozen research cell required.", nameof(bars));
        List<BoberExitResearchPoint> points = new(bars.Count);
        decimal[] obv = new decimal[bars.Count], differences = new decimal[bars.Count];
        decimal? atr41 = null, dmPlus = null, dmMinus = null, diTr = null, previousHma = null;
        decimal atrSeed = 0m, plusSeed = 0m, minusSeed = 0m, diSeed = 0m;
        PivotState original = new(Direction: ResearchChannelDirection.Bullish), structural = new();
        PriceContextPivotEvidence[] pivots = structuralPivots.OrderBy(pivot => pivot.AvailabilityTime.Value)
            .ThenBy(pivot => pivot.ConfirmationSequence).ThenBy(pivot => pivot.Kind).ToArray();
        int nextPivot = 0;
        for (int i = 0; i < bars.Count; i++)
        {
            ScreenerBar current = bars[i];
            if (i > 0 && (current.InstrumentId != bars[0].InstrumentId
                || current.Bar.OpenTime.Value != bars[i - 1].CloseTime.Value
                || current.StableSequence <= bars[i - 1].StableSequence
                || current.ClosedValueAvailableAt.Value < bars[i - 1].ClosedValueAvailableAt.Value))
                throw new ArgumentException("A contiguous ordered native cell is required.", nameof(bars));
            decimal previousClose = i == 0 ? current.Close.Value : bars[i - 1].Close.Value;
            decimal tr = RollingIndicatorMath.TrueRange(current.Bar.High.Value, current.Bar.Low.Value, previousClose);
            if (i < 41) atrSeed = checked(atrSeed + tr);
            atr41 = i < 40 ? null : i == 40 ? atrSeed / 41m : checked(atr41!.Value + (tr - atr41.Value) / 41m);
            decimal? plus = null, minus = null;
            if (i > 0)
            {
                decimal up = current.Bar.High.Value - bars[i - 1].Bar.High.Value;
                decimal down = bars[i - 1].Bar.Low.Value - current.Bar.Low.Value;
                decimal pdm = up > down && up > 0m ? up : 0m, mdm = down > up && down > 0m ? down : 0m;
                if (i <= 60) { plusSeed += pdm; minusSeed += mdm; diSeed += tr; }
                if (i == 60) { dmPlus = plusSeed / 60m; dmMinus = minusSeed / 60m; diTr = diSeed / 60m; }
                else if (i > 60)
                {
                    dmPlus += (pdm - dmPlus) / 60m; dmMinus += (mdm - dmMinus) / 60m; diTr += (tr - diTr) / 60m;
                }
                if (diTr is > 0m) { plus = 100m * dmPlus / diTr; minus = 100m * dmMinus / diTr; }
                obv[i] = checked(obv[i - 1] + Math.Sign(Ohlc4(current) - Ohlc4(bars[i - 1])) * current.Bar.Volume.Value);
            }
            decimal? hma = null;
            if (i >= 21)
            {
                differences[i] = checked(2m * Weighted(obv, i, 11) - Weighted(obv, i, 22));
                if (i >= 24) hma = Weighted(differences, i, 4);
            }
            bool crossDown = hma is { } h && previousHma is { } prior && obv[i] < h && obv[i - 1] >= prior;
            bool crossUp = hma is { } h2 && previousHma is { } prior2 && obv[i] > h2 && obv[i - 1] <= prior2;
            previousHma = hma;
            decimal? hl2Pivot = null;
            UtcTimestamp? extreme = null, confirmed = null;
            bool ties = false;
            if (i >= 50)
            {
                int candidate = i - 25;
                decimal value = Hl2(bars[candidate]);
                bool high = true, low = true;
                for (int j = i - 50; j <= i; j++)
                {
                    if (j == candidate) continue;
                    decimal other = Hl2(bars[j]);
                    if (other == value) ties = true;
                    high &= value > other; low &= value < other;
                }
                if (high || low)
                {
                    hl2Pivot = value; extreme = bars[candidate].CloseTime;
                    confirmed = current.ClosedValueAvailableAt;
                }
            }
            decimal? structuralAnchor = null;
            while (nextPivot < pivots.Length && pivots[nextPivot].AvailabilityTime.Value <= current.ClosedValueAvailableAt.Value)
            {
                PriceContextPivotEvidence pivot = pivots[nextPivot];
                if (pivot.ConfirmationTime.Value > current.CloseTime.Value || pivot.ConfirmationSequence > current.StableSequence) break;
                if (pivot.PivotBar.InstrumentId != current.InstrumentId)
                    throw new ArgumentException("Foreign structural pivot.", nameof(structuralPivots));
                structuralAnchor = pivot.Anchor;
                nextPivot++;
            }
            original = UpdatePivot(original, hl2Pivot, atr41, previousClose, current.Close.Value);
            structural = UpdatePivot(structural, structuralAnchor, atr41, previousClose, current.Close.Value);
            points.Add(new(current.Bar.EventId, current.ClosedValueAvailableAt, current.StableSequence,
                obv[i], hma, crossDown, crossUp, plus, minus, original.Center, original.Lower,
                original.Upper, original.Lower is null ? ResearchChannelDirection.Neutral : original.Direction,
                structural.Center, structural.Lower is null ? ResearchChannelDirection.Neutral : structural.Direction, extreme, confirmed, ties));
        }
        return new(points);
    }

    public static ImmutableValueList<BoberExitResearchPoint> CalculateSegments(
        ScreenerBar[] bars, IReadOnlyList<PriceContextPivotEvidence> structuralPivots)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(structuralPivots);
        if (bars.Length > 20_000)
            throw new ArgumentException("The saved Bober exit window exceeds its bounded history.", nameof(bars));
        List<BoberExitResearchPoint> points = new(bars.Length);
        int start = 0;
        while (start < bars.Length)
        {
            int end = start + 1;
            while (end < bars.Length
                && bars[end - 1].InstrumentId == bars[end].InstrumentId
                && bars[end - 1].CloseTime == bars[end].Bar.OpenTime
                && bars[end - 1].StableSequence < bars[end].StableSequence
                && bars[end - 1].ClosedValueAvailableAt.Value <= bars[end].ClosedValueAvailableAt.Value)
                end++;
            points.AddRange(Calculate(bars.Skip(start).Take(end - start).ToArray(), structuralPivots));
            start = end;
        }
        return new(points);
    }

    private static decimal Ohlc4(ScreenerBar bar) => (bar.Bar.Open.Value + bar.Bar.High.Value + bar.Bar.Low.Value + bar.Close.Value) / 4m;
    private static decimal Hl2(ScreenerBar bar) => (bar.Bar.High.Value + bar.Bar.Low.Value) / 2m;

    private static decimal Weighted(decimal[] values, int end, int length)
    {
        decimal sum = 0m;
        for (int j = 0; j < length; j++) sum = checked(sum + values[end - length + 1 + j] * (j + 1));
        return sum / (length * (length + 1m) / 2m);
    }

    private static PivotState UpdatePivot(PivotState previous, decimal? pivot, decimal? atr,
        decimal previousClose, decimal close)
    {
        decimal? center = pivot is { } anchor ? previous.Center is { } prior ? (2m * prior + anchor) / 3m : anchor : previous.Center;
        if (center is not { } c || atr is not { } width) return previous with { Center = center };
        decimal lower = c - 2.2m * width, upper = c + 2.2m * width;
        if (previous.Lower is { } pl && previousClose > pl) lower = Math.Max(lower, pl);
        if (previous.Upper is { } pu && previousClose < pu) upper = Math.Min(upper, pu);
        ResearchChannelDirection direction = previous.Upper is { } u && close > u ? ResearchChannelDirection.Bullish
            : previous.Lower is { } l && close < l ? ResearchChannelDirection.Bearish : previous.Direction;
        return new(center, lower, upper, direction);
    }

    private sealed record PivotState(decimal? Center = null, decimal? Lower = null, decimal? Upper = null,
        ResearchChannelDirection Direction = ResearchChannelDirection.Neutral);
}
