namespace TradingBot.Core;

/// <summary>
/// Offline state at a setup close. RegimeId starts at zero and increments on each
/// new non-null regime, including resumption after a missing higher snapshot.
/// Pivot prices are carried forward from their confirmation close.
/// </summary>
public sealed record PrizrakCFrame(Direction? Regime, int RegimeId, decimal Center, decimal? Atr,
    bool DirectionPass, bool StrengthPass, decimal? PivotLow, decimal? PivotHigh);

public static partial class PrizrakResearch
{
    /// <summary>One frame per setup bar, using the same closed-bar clock as Evaluate.</summary>
    public static IReadOnlyList<PrizrakCFrame> CFrames(IReadOnlyList<ScreenerBar> setup,
        IReadOnlyList<ScreenerBar> higher)
    {
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(higher);
        if (setup.Count == 0)
        {
            return [];
        }

        var state = new SetupState(setup, higher);
        var frames = new PrizrakCFrame[setup.Count];
        Direction? previous = null;
        int regimeId = 0;
        decimal? pivotLow = null;
        decimal? pivotHigh = null;
        for (int index = 0; index < setup.Count; index++)
        {
            (Direction? trend, decimal center, decimal? atr) = state.Advance(index);
            if (trend.HasValue && trend != previous)
            {
                regimeId++;
            }
            previous = trend;

            (decimal? low, decimal? high) = ConfirmedPivots(setup, index);
            pivotLow = low ?? pivotLow;
            pivotHigh = high ?? pivotHigh;
            decimal close = setup[index].Close.Value;
            bool directionPass = trend == Direction.Long && close > center
                || trend == Direction.Short && close < center && state.Regime.FreshShort;
            frames[index] = new(trend, regimeId, center, atr, directionPass,
                trend.HasValue && state.Regime.Strong, pivotLow, pivotHigh);
        }

        return Array.AsReadOnly(frames);
    }
}
