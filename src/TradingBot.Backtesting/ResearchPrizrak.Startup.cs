using TradingBot.Core;

namespace TradingBot.Backtesting;

public static partial class ResearchPrizrak
{
    private const int StartupMaximumSeedBars = 185, StartupMaximumLiveBars = 192;
    private static readonly TimeSpan StartupFourHours = TimeSpan.FromHours(4);
    private static readonly TimeSpan StartupLiveGrace = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Opt-in prospective Prizrak C45 startup policy, not a replacement for either control.
    /// The verified 30-day batch warms only OHLCV-dependent indicators; pressure, breakout,
    /// retest and confirmation start empty at the first post-seed live close. Only latest-close
    /// retests and decisions are returned, with indices in the concatenated seed/live timeline.
    /// </summary>
    public static ResearchPrizrakResult EvaluateStartupV1(string contract, IReadOnlyList<ScreenerBar> seed,
        DateTimeOffset batchKnownUtc, Func<string, DateTimeOffset, IReadOnlyList<ScreenerBar>, bool> verifySeed,
        IReadOnlyList<ScreenerBar> live, IReadOnlyList<ResearchPrizrakDecisionTick> ticks, DateTimeOffset asOf,
        ResearchPrizrakPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(seed);
        ArgumentNullException.ThrowIfNull(verifySeed);
        ArgumentNullException.ThrowIfNull(live);
        ArgumentNullException.ThrowIfNull(ticks);
        ArgumentNullException.ThrowIfNull(policy);
        if (!ResearchUniverse.Catalog.Contains(contract, StringComparer.Ordinal) || seed.Count is < 180 or > StartupMaximumSeedBars
            || live.Count is < 1 or > StartupMaximumLiveBars || ticks.Count != live.Count
            || batchKnownUtc.Offset != TimeSpan.Zero || asOf.Offset != TimeSpan.Zero || batchKnownUtc >= asOf)
            throw new ArgumentException("Expected an exact catalog contract, bounded verified seed, timely live tape and UTC cutoff.");

        string symbol = contract[..^"-USDT-SWAP".Length] + "USDT";
        string source = $"okx-usdt-swap:{symbol}";
        var seedCopy = seed.ToArray();
        var observed = seedCopy.Concat(live).ToArray();
        var modeled = new ScreenerBar[observed.Length];
        var decisions = new (decimal Tick, DateTimeOffset KnownUtc)[observed.Length];
        DateTimeOffset seedCut = seedCopy[^1].CloseTime.Value;
        DateTimeOffset seedReceivedAt = seedCopy[0].ReceiveTime.Value;
        DateTimeOffset finalClose = observed[^1].CloseTime.Value;
        if (seedCopy[0].Bar.OpenTime.Value.TimeOfDay != TimeSpan.Zero
            || seedReceivedAt < seedCut || seedReceivedAt > batchKnownUtc
            || batchKnownUtc - seedCut >= StartupFourHours || seedCut > batchKnownUtc
            || finalClose > asOf || asOf - finalClose >= StartupLiveGrace)
            throw new ArgumentException("Seed requires 30 complete UTC days and a fresh final live close.");

        for (int i = 0; i < observed.Length; i++)
        {
            var row = observed[i];
            var bar = row.Bar;
            DateTimeOffset close = row.CloseTime.Value;
            DateTimeOffset known = row.ClosedValueAvailableAt.Value;
            if (row.SourceId != source || row.InstrumentId.Value != symbol || bar.EventTime.Value != close
                || close.UtcTicks % StartupFourHours.Ticks != 0 || close - bar.OpenTime.Value != StartupFourHours
                || (i > 0 && observed[i - 1].CloseTime.Value != bar.OpenTime.Value))
                throw new ArgumentException("Expected contiguous native closed OKX USDT-SWAP bars.");

            if (i < seedCopy.Length)
            {
                if (row.ReceiveTime.Value != seedReceivedAt || row.AvailabilityTime.Value != batchKnownUtc)
                    throw new ArgumentException("Seed must retain one actual batch receipt.");
            }
            else
            {
                var tick = ticks[i - seedCopy.Length];
                if (close <= batchKnownUtc || row.ReceiveTime.Value < close || known > asOf
                    || known - close >= StartupLiveGrace || tick.Symbol != symbol || tick.SourceId != source
                    || tick.CloseUtc.Offset != TimeSpan.Zero || tick.CloseUtc != close || tick.TickSize <= 0m
                    || tick.TickObservedUtc.Offset != TimeSpan.Zero || tick.TickObservedUtc < close || tick.TickObservedUtc > known)
                    throw new ArgumentException("Missing or noncausal live price-step evidence.");
                decisions[i] = (tick.TickSize, known);
            }

            // This projection is private to closed-grid feature calculation. Daily input below
            // keeps actual receive/availability; published confirmation also keeps actual time.
            modeled[i] = new(source, bar, row.QuoteVolume, row.CloseTime, row.CloseTime, row.StableSequence);
        }

        if (!verifySeed(contract, batchKnownUtc, Array.AsReadOnly(seedCopy)))
            throw new ArgumentException("Seed batch failed its independent identity check.", nameof(verifySeed));
        var daily = PrizrakResearch.DailyFromFourHour(observed)
            .Select(day => new ScreenerBar(source, day.Bar, day.QuoteVolume, day.ReceiveTime,
                day.AvailabilityTime, day.StableSequence)).ToArray();
        var result = EvaluateCore(modeled, daily, 0m, decisions, policy, null, firstDecision: seedCopy.Length);
        int latest = observed.Length - 1;
        return new(Array.AsReadOnly(result.Retests.Where(r => r.RetestIndex == latest).ToArray()),
            Array.AsReadOnly(result.Decisions.Where(d => d.DecisionIndex == latest).ToArray()));
    }
}
