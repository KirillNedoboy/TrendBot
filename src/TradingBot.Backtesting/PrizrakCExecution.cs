using System.Runtime.CompilerServices;
using TradingBot.Core;

[assembly: InternalsVisibleTo("TradingBot.Replay.Tests")]

namespace TradingBot.Backtesting;

/// <summary>Frames use absolute setup indices. Holding bars can be a shorter view of that path.</summary>
internal sealed record PrizrakCExecution(IReadOnlyList<PrizrakCFrame> Frames, int SignalIndex,
    bool Adaptive, bool Limit, decimal OffsetAtr = 0.25m, int LifetimeHours = 1, bool AsymmetricExit = false,
    IReadOnlyList<ScreenerBar>? FourHourSetup = null)
{
    public int SetupHours => FourHourSetup is null ? 1 : 4;

    public decimal OffsetAtr { get; } = OffsetAtr > 0m
        ? OffsetAtr : throw new ArgumentOutOfRangeException(nameof(OffsetAtr));

    public int LifetimeHours { get; } = LifetimeHours is >= 1 and <= 4
        ? LifetimeHours : throw new ArgumentOutOfRangeException(nameof(LifetimeHours));

    public decimal? PassivePrice(bool longSide, decimal signalClose, decimal tick)
    {
        if (Frames[SignalIndex].Atr is not > 0m) return null;
        if (FourHourSetup is not null) signalClose = FourHourSetup[SignalIndex].Close.Value;
        decimal offset = OffsetAtr * Frames[SignalIndex].Atr!.Value;
        decimal units = (longSide ? signalClose - offset : signalClose + offset) / tick;
        return (longSide ? decimal.Floor(units) : decimal.Ceiling(units)) * tick;
    }

    public static decimal Ratchet(Direction side, decimal stop, decimal bestClose, decimal close,
        PrizrakCFrame frame, ResearchSymbolFilters filters, bool asymmetricExit = false)
    {
        bool longSide = side == Direction.Long;
        decimal atr = frame.Atr!.Value;
        decimal distance = asymmetricExit ? (longSide ? 2.5m : 1.5m) * atr : 2m * atr;
        decimal candidate = longSide ? bestClose - distance : bestClose + distance;
        // A carried pivot on the wrong side of the close cannot anchor fresh protection.
        if (longSide && frame.PivotLow is { } low && low < close)
        {
            candidate = decimal.Max(candidate, low - 0.15m * atr);
        }
        else if (!longSide && frame.PivotHigh is { } high && high > close)
        {
            candidate = decimal.Min(candidate, high + 0.15m * atr);
        }

        if (longSide ? candidate <= stop : candidate >= stop) return stop;
        return filters.ConservativePrice(side, ResearchFillRole.Stop, candidate);
    }
}
