namespace TradingBot.Backtesting;

public sealed record ResearchContractSnapshot(
    string InstrumentId, string Venue, string Product,
    DateTimeOffset ListedAt, DateTimeOffset? DelistedAt, DateTimeOffset KnownAt);

public sealed record ResearchClose(
    string InstrumentId, DateTimeOffset CloseTime, DateTimeOffset AvailableAt,
    decimal Close, string Venue, string Product);

public sealed record ResearchRankSignal(string SignalId, string InstrumentId, bool IsLong);

public sealed record ResearchRelativeStrengthOptions(
    TimeSpan Interval, TimeSpan MaxCloseAge, int HorizonBars, int CalibrationReturns, int WarmupBars = 0);

public enum ResearchMarketStatus
{
    Eligible,
    OutsideCatalog,
    MissingMetadata,
    ConflictingMetadata,
    NotListed,
    Delisted,
    MissingHistory,
    StaleHistory,
    ConflictingHistory,
    MissingBenchmark,
    DegenerateBenchmark,
    DegenerateResidual
}

public sealed record ResearchRankedSignal(
    ResearchRankSignal Signal, ResearchMarketStatus Status, DateTimeOffset? LastClose = null,
    double? Beta = null, double? RelativeStrength = null, double? ResidualVolatility = null,
    double? DirectionalScore = null);

/// <summary>Offline proposal catalog and decision-time cross-sectional scoring. No live enrollment.</summary>
public static class ResearchUniverse
{
    public const string Benchmark = "BTC-USDT-SWAP";
    private const string Venue = "OKX";
    private const string Product = "USDT-SWAP";

    // The first five are controls. The remaining contracts are hypotheses, not verified current listings.
    public static IReadOnlyList<string> Catalog { get; } = Array.AsReadOnly(new[]
    {
        Benchmark, "ETH-USDT-SWAP", "BNB-USDT-SWAP", "XRP-USDT-SWAP", "SOL-USDT-SWAP",
        "DOGE-USDT-SWAP", "ADA-USDT-SWAP", "AVAX-USDT-SWAP", "LINK-USDT-SWAP", "LTC-USDT-SWAP",
        "BCH-USDT-SWAP", "DOT-USDT-SWAP", "NEAR-USDT-SWAP", "SUI-USDT-SWAP", "APT-USDT-SWAP",
        "TRX-USDT-SWAP", "AAVE-USDT-SWAP", "UNI-USDT-SWAP", "FIL-USDT-SWAP", "ETC-USDT-SWAP"
    });

    public static ResearchMarketStatus Evaluate(
        string instrumentId, DateTimeOffset decisionTime, IEnumerable<ResearchContractSnapshot> metadata,
        IEnumerable<ResearchClose> closes, TimeSpan interval, int warmupBars, TimeSpan maxCloseAge)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(warmupBars);
        ValidateTime(interval, maxCloseAge);
        return GetSeries(instrumentId, decisionTime, metadata, closes, interval, warmupBars, maxCloseAge).Status;
    }

    public static IReadOnlyList<ResearchRankedSignal> Rank(
        DateTimeOffset decisionTime, IEnumerable<ResearchRankSignal> candidates,
        IEnumerable<ResearchContractSnapshot> metadata, IEnumerable<ResearchClose> closes,
        ResearchRelativeStrengthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateTime(options.Interval, options.MaxCloseAge);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.HorizonBars);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.CalibrationReturns, 3);
        ArgumentOutOfRangeException.ThrowIfNegative(options.WarmupBars);
        var regressionBars = checked((options.CalibrationReturns + 1) * options.HorizonBars + 1);
        var count = Math.Max(regressionBars, options.WarmupBars);
        var meta = metadata.ToLookup(item => item.InstrumentId, StringComparer.Ordinal);
        var bars = closes.ToLookup(item => item.InstrumentId, StringComparer.Ordinal);
        var benchmark = GetSeries(Benchmark, decisionTime, meta[Benchmark], bars[Benchmark],
            options.Interval, count, options.MaxCloseAge);

        var signals = candidates.ToArray();
        if (signals.Any(item => string.IsNullOrWhiteSpace(item.SignalId))
            || signals.Select(item => item.SignalId).Distinct(StringComparer.Ordinal).Count() != signals.Length)
        {
            throw new ArgumentException("Candidate signal IDs must be non-empty and unique within the decision batch.", nameof(candidates));
        }

        return signals.Select(candidate =>
        {
            var series = GetSeries(candidate.InstrumentId, decisionTime, meta[candidate.InstrumentId],
                bars[candidate.InstrumentId], options.Interval, count, options.MaxCloseAge);
            if (series.Status != ResearchMarketStatus.Eligible)
            {
                return new ResearchRankedSignal(candidate, series.Status);
            }

            if (benchmark.Status != ResearchMarketStatus.Eligible || benchmark.LastClose != series.LastClose)
            {
                return new ResearchRankedSignal(candidate, ResearchMarketStatus.MissingBenchmark, series.LastClose);
            }

            return Score(candidate, series, benchmark, options);
        }).OrderBy(item => item.DirectionalScore.HasValue ? 0 : 1)
          .ThenByDescending(item => item.DirectionalScore)
          .ThenBy(item => item.Signal.InstrumentId, StringComparer.Ordinal)
          .ThenBy(item => item.Signal.SignalId, StringComparer.Ordinal)
          .ToArray();
    }

    private static ResearchRankedSignal Score(
        ResearchRankSignal signal, Series asset, Series benchmark, ResearchRelativeStrengthOptions options)
    {
        // Sample nonoverlapping return intervals; remove the entire scoring horizon from the regression.
        var x = new double[options.CalibrationReturns];
        var y = new double[options.CalibrationReturns];
        var last = asset.Prices.Length - 1;
        for (var i = 0; i < x.Length; i++)
        {
            var end = last - (x.Length - i) * options.HorizonBars;
            x[i] = Return(benchmark.Prices, end, options.HorizonBars);
            y[i] = Return(asset.Prices, end, options.HorizonBars);
        }

        var meanX = x.Average();
        var meanY = y.Average();
        var xx = 0.0;
        var xy = 0.0;
        for (var i = 0; i < x.Length; i++)
        {
            xx += (x[i] - meanX) * (x[i] - meanX);
            xy += (x[i] - meanX) * (y[i] - meanY);
        }

        const double numericalVarianceFloor = 1e-24;
        if (xx <= numericalVarianceFloor)
        {
            return new ResearchRankedSignal(signal, ResearchMarketStatus.DegenerateBenchmark, asset.LastClose);
        }

        var beta = xy / xx;
        var residualSquares = 0.0;
        for (var i = 0; i < x.Length; i++)
        {
            var residual = (y[i] - meanY) - beta * (x[i] - meanX);
            residualSquares += residual * residual;
        }

        var rs = Return(asset.Prices, last, options.HorizonBars)
            - beta * Return(benchmark.Prices, last, options.HorizonBars);
        if (residualSquares <= numericalVarianceFloor || !double.IsFinite(rs))
        {
            // BTC compared to itself falls here; no artificial zero or infinite score.
            return new ResearchRankedSignal(signal, ResearchMarketStatus.DegenerateResidual, asset.LastClose, beta);
        }

        // Sample standard deviation of the calibration residuals. The numerator follows the proposal's raw residual.
        var sigma = Math.Sqrt(residualSquares / (x.Length - 1));
        var directional = (signal.IsLong ? rs : -rs) / sigma;
        return new ResearchRankedSignal(signal, ResearchMarketStatus.Eligible, asset.LastClose, beta, rs, sigma, directional);
    }

    private static double Return(decimal[] prices, int end, int horizon) =>
        (double)prices[end] / (double)prices[end - horizon] - 1.0;

    private static Series GetSeries(
        string id, DateTimeOffset decision, IEnumerable<ResearchContractSnapshot> metadata,
        IEnumerable<ResearchClose> closes, TimeSpan interval, int count, TimeSpan maxAge)
    {
        if (!Catalog.Contains(id, StringComparer.Ordinal))
        {
            return Series.Unavailable(ResearchMarketStatus.OutsideCatalog);
        }

        var versions = metadata.Where(item => item.InstrumentId == id && item.Venue == Venue
                && item.Product == Product && item.KnownAt <= decision)
            .GroupBy(item => item.KnownAt).OrderByDescending(group => group.Key).FirstOrDefault();
        if (versions is null)
        {
            return Series.Unavailable(ResearchMarketStatus.MissingMetadata);
        }

        var contracts = versions.Distinct().Take(2).ToArray();
        var contract = contracts[0];
        if (contracts.Length != 1 || contract.DelistedAt <= contract.ListedAt)
        {
            return Series.Unavailable(ResearchMarketStatus.ConflictingMetadata);
        }

        if (decision < contract.ListedAt)
        {
            return Series.Unavailable(ResearchMarketStatus.NotListed);
        }

        if (contract.DelistedAt <= decision)
        {
            return Series.Unavailable(ResearchMarketStatus.Delisted);
        }

        var eligible = closes.Where(item => item.InstrumentId == id && item.Venue == Venue
                && item.Product == Product && item.CloseTime - contract.ListedAt >= interval && item.CloseTime <= decision
                && item.AvailableAt >= item.CloseTime && item.AvailableAt <= decision
                && (item.CloseTime.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) % interval.Ticks == 0)
            .GroupBy(item => item.CloseTime)
            .OrderByDescending(group => group.Key)
            .Take(count)
            .ToArray();
        if (eligible.Length == 0)
        {
            return Series.Unavailable(ResearchMarketStatus.MissingHistory);
        }

        if (decision - eligible[0].Key > maxAge)
        {
            return Series.Unavailable(ResearchMarketStatus.StaleHistory);
        }

        if (eligible.Length != count)
        {
            return Series.Unavailable(ResearchMarketStatus.MissingHistory);
        }

        var values = new decimal[count];
        for (var i = 0; i < count; i++)
        {
            if (i > 0 && eligible[i - 1].Key - eligible[i].Key != interval)
            {
                return Series.Unavailable(ResearchMarketStatus.MissingHistory);
            }

            // A known correction can supersede an older receipt, but an ambiguous simultaneous revision cannot.
            var newest = eligible[i].Max(item => item.AvailableAt);
            var revisions = eligible[i].Where(item => item.AvailableAt == newest)
                .Select(item => item.Close).Distinct().Take(2).ToArray();
            if (revisions.Length != 1 || revisions[0] <= 0)
            {
                return Series.Unavailable(ResearchMarketStatus.ConflictingHistory);
            }

            values[count - i - 1] = revisions[0];
        }

        return new Series(ResearchMarketStatus.Eligible, eligible[0].Key, values);
    }

    private static void ValidateTime(TimeSpan interval, TimeSpan age)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(age, TimeSpan.Zero);
    }

    private sealed record Series(ResearchMarketStatus Status, DateTimeOffset? LastClose, decimal[] Prices)
    {
        public static Series Unavailable(ResearchMarketStatus status) => new(status, null, []);
    }
}
