using TradingBot.Core;

namespace TradingBot.Backtesting;

public static partial class PrizrakComparison
{
    // Read-only adapters for the unchanged, historically specified C134 decision and entry.
    public static (int Index, Direction Side, decimal Stop)[] HistoricalC134(
        IReadOnlyList<ScreenerBar> hourly, ScreenerBar[] four, IReadOnlyList<ScreenerBar> daily,
        IReadOnlyList<PrizrakCFrame> frames, ResearchSymbolFilters filters, CancellationToken token)
    {
        if (four.Length == 0) return [];
        string symbol = four[0].InstrumentId.Value;
        var market = new PrizrakMarket(symbol, hourly, four, new(symbol, new([]), new([])), filters);
        return FourHourC134(market, four, daily, frames, SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly), token).Signals;
    }

    public static decimal? HistoricalC134Limit(IReadOnlyList<PrizrakCFrame> frames,
        IReadOnlyList<ScreenerBar> four, int index, Direction side, decimal tick) =>
        new PrizrakCExecution(frames, index, Adaptive: true, Limit: true, AsymmetricExit: true, FourHourSetup: four)
            .PassivePrice(side == Direction.Long, four[index].Close.Value, tick);
}
