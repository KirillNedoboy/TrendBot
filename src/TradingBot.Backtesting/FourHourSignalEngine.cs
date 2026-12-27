using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>Independent T019 price paths on a gated prefix of closed hours. No portfolio or funding model.</summary>
public static partial class FourHourSignalEngine
{
    private static readonly ResearchExecutionCostProfile Costs = new("four-hour-passive-v1",
        2m, 5m, 1.5m, new(1m, 0.05m), ResearchLiquidityRole.Maker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker);

    public static FourHourEvaluation Evaluate(string symbol, IReadOnlyList<ScreenerBar> hourly,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hourly);
        cancellationToken.ThrowIfCancellationRequested();
        ResearchSymbolFilters filters = FiltersFor(symbol);
        if (hourly.Count > 0 && hourly[0].InstrumentId.Value != symbol)
            throw new ArgumentException("Instrument does not match the requested symbol.", nameof(hourly));

        var setup = ConfirmedBreakoutStrategy.AggregateFourHour(hourly).ToArray();
        if (setup.Length == 0)
            return new([], "warmup", "warmup");

        var atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
        var daily = PrizrakResearch.DailyFromFourHour(setup);
        var frames = PrizrakResearch.CFrames(setup, daily);
        PrizrakMarket market = new(symbol, hourly, setup, new(symbol, new([]), new([])), filters);
        var prizrak = PrizrakComparison.FourHourC134(market, setup, daily, frames, atr, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var retest = ConfirmedBreakoutStrategy.Evaluate(setup, ConfirmedBreakoutMode.Retest);
        var exits = retest.Select(frame => frame.Exit).ToArray();
        List<FourHourSignal> signals = [];
        foreach (var (index, side, stop) in prizrak.Signals)
            Add(FourHourStrategies.Prizrak, index, side, stop, frames);
        for (int i = 0; i < retest.Count; i++)
            if (retest[i].Signal is { } side)
                Add(FourHourStrategies.Retest, i, side, retest[i].InitialStop!.Value, exits);
        cancellationToken.ThrowIfCancellationRequested();
        return new(signals.OrderBy(s => s.DecisionUtc).ThenBy(s => s.Strategy, StringComparer.Ordinal).ToArray(),
            prizrak.State, retest[^1].State);

        void Add(string strategy, int index, Direction side, decimal stop, IReadOnlyList<PrizrakCFrame> path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PrizrakCExecution execution = new(path, index, Adaptive: true, Limit: true, AsymmetricExit: true,
                FourHourSetup: setup);
            signals.Add(Follow(market, atr, strategy, execution, side, stop));
        }
    }

    public static bool TryGetTickSize(string symbol, out decimal tickSize)
    {
        if (FourHourUniverse.IsApprovedSymbol(symbol))
        {
            tickSize = FiltersFor(symbol).TickSize;
            return true;
        }
        tickSize = 0m;
        return false;
    }

    internal static ResearchSymbolFilters GetFilters(string symbol) => FiltersFor(symbol);

    internal static ResearchExecutionCostProfile GetCosts => Costs;

    private static ResearchSymbolFilters FiltersFor(string symbol) => symbol switch
    {
        "BTCUSDT" => new(0.1m, 0.001m, 0.001m, 100m),
        "ETHUSDT" => new(0.01m, 0.001m, 0.001m, 20m),
        "SOLUSDT" or "BNBUSDT" => new(0.01m, 0.01m, 0.01m, 5m),
        "XRPUSDT" => new(0.0001m, 0.1m, 0.1m, 5m),
        "DOGEUSDT" => new(0.00001m, 10m, 10m, 5m),
        "ADAUSDT" => new(0.0001m, 10m, 10m, 5m),
        "AVAXUSDT" => new(0.001m, 0.1m, 0.1m, 5m),
        "LINKUSDT" => new(0.001m, 0.1m, 0.1m, 5m),
        "LTCUSDT" => new(0.01m, 0.1m, 0.1m, 5m),
        "BCHUSDT" => new(0.01m, 0.01m, 0.01m, 5m),
        "DOTUSDT" => new(0.0001m, 1m, 1m, 5m),
        "NEARUSDT" => new(0.001m, 1m, 1m, 5m),
        "SUIUSDT" => new(0.0001m, 1m, 1m, 5m),
        "APTUSDT" => new(0.0001m, 1m, 1m, 5m),
        "TRXUSDT" => new(0.00001m, 10m, 10m, 5m),
        "AAVEUSDT" => new(0.01m, 0.01m, 0.01m, 5m),
        "UNIUSDT" => new(0.001m, 1m, 1m, 5m),
        "FILUSDT" => new(0.0001m, 0.1m, 0.1m, 5m),
        "ETCUSDT" => new(0.001m, 0.1m, 0.1m, 5m),
        _ => throw new ArgumentOutOfRangeException(nameof(symbol))
    };

    private static FourHourSignal Follow(PrizrakMarket market, decimal?[] atr, string strategy,
        PrizrakCExecution execution, Direction side, decimal initialStop)
    {
        var hours = market.Setup;
        var filters = market.Filters;
        bool buy = side == Direction.Long;
        var setup = execution.FourHourSetup!;
        var decision = setup[execution.SignalIndex];
        DateTimeOffset at = decision.CloseTime.Value;
        string key = FormattableString.Invariant($"4h-v1|{market.Symbol}|{strategy}|{at:O}|{side}");
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        decimal limit = execution.PassivePrice(buy, decision.Close.Value, filters.TickSize)
            ?? throw new InvalidDataException("Missing decision ATR.");
        decimal stop = filters.ConservativePrice(side, ResearchFillRole.Stop, initialStop);
        List<FourHourStop> stops = [new(at, stop)];
        FourHourSignal signal = new(id, market.Symbol, strategy, side.ToString(), at, at.AddHours(1), limit,
            stop, stop, "Pending", null, null, null, null, null, null, stops.AsReadOnly());
        if (limit <= 0m || Signed(limit - stop) <= 0m)
            return signal with { State = "Rejected", Reason = "invalid-risk" };

        // A partial first UTC block need not have contributed to setup[0].
        int first = (int)(at - hours[0].Bar.OpenTime.Value).TotalHours;
        if (first == hours.Count)
            return signal;
        Bar entry = hours[first].Bar;
        if (Signed(entry.Open.Value - limit) <= 0m)
            return signal with { State = "Rejected", Reason = "limit-marketable" };
        if (buy ? entry.Low.Value >= limit : entry.High.Value <= limit)
            return signal with { State = "Expired", Reason = "limit-unfilled" };

        // The entry is known only when the first hour closes. Its adverse extreme can already hit the stop.
        signal = signal with { State = "Active", EntryUtc = entry.CloseTime.Value };
        decimal? best = null;
        for (int i = first; i < hours.Count; i++)
        {
            Bar bar = hours[i].Bar;
            if (Signed(bar.Open.Value - stop) <= 0m)
                return Close(i, bar.OpenTime.Value, bar.Open.Value, "gap-through-stop-open-reference");
            if (buy ? bar.Low.Value <= stop : bar.High.Value >= stop)
                return Close(i, bar.CloseTime.Value, stop, "intrabar-stop-price-reference-time-bounded-by-bar");

            int elapsed = i + 1 - first;
            if (elapsed == PrizrakComparison.MaximumHours)
                return NextOpen(i + 1, "declared-time-exit-next-open");
            if (elapsed % execution.SetupHours != 0)
                continue;
            int frameIndex = execution.SignalIndex + elapsed / execution.SetupHours;
            PrizrakCFrame frame = execution.Frames[frameIndex];
            if (frame.Regime is { } regime && regime != side)
                return NextOpen(i + 1, "adaptive-regime-next-open");

            decimal close = setup[frameIndex].Close.Value;
            best = buy ? Math.Max(best ?? close, close) : Math.Min(best ?? close, close);
            decimal update = PrizrakCExecution.Ratchet(side, stop, best.Value, close, frame, filters, execution.AsymmetricExit);
            if (update != stop)
            {
                stop = update;
                stops.Add(new(bar.CloseTime.Value, stop));
                signal = signal with { CurrentStop = stop };
            }
            if (Signed(close - stop) <= 0m)
                return NextOpen(i + 1, "adaptive-trail-break-next-open");
        }
        return signal;

        decimal Signed(decimal amount) => buy ? amount : -amount;

        FourHourSignal NextOpen(int next, string reason) => next == hours.Count
            ? signal with { Reason = reason }
            : Close(next, hours[next].Bar.OpenTime.Value, hours[next].Bar.Open.Value, reason);

        FourHourSignal Close(int index, DateTimeOffset time, decimal reference, string reason)
        {
            var rates = Costs.VariableExecutionRatesFor(ResearchFillRole.Stop, atr[index - 1], reference)
                ?? throw new InvalidDataException("Missing causal hourly exit ATR.");
            decimal adverse = reference * rates.HalfSpreadRate + reference * rates.SlippageRate;
            decimal exit = filters.ConservativePrice(side, ResearchFillRole.Stop, reference - Signed(adverse));
            decimal fees = limit * Costs.FeeRateFor(ResearchFillRole.Entry) + exit * Costs.FeeRateFor(ResearchFillRole.Stop);
            return signal with
            {
                State = "Closed",
                ExitUtc = time,
                ExitPrice = exit,
                GrossPercent = Signed(reference - limit) / limit * 100m,
                NetPercent = (Signed(exit - limit) - fees) / limit * 100m,
                Reason = reason
            };
        }
    }
}
