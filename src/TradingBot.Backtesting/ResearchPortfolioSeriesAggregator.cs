using TradingBot.Core;

namespace TradingBot.Backtesting;

public sealed record PortfolioReturnBucket(
    UtcTimestamp BucketStartUtc,
    UtcTimestamp BucketEndUtc,
    decimal StartEquityUsdt,
    decimal RealizedNetPnlUsdt,
    double BucketReturnFraction,
    int ClosedTradesInBucket);

public sealed record PortfolioAggregationSummary(
    int TotalCandidateTrades,
    int AdmittedTrades,
    int SkippedByMaxOpenPositions,
    int SkippedByPerSymbolCap,
    int SkippedByGrossExposureCap,
    int BucketHours,
    ImmutableValueList<PortfolioReturnBucket> Buckets,
    decimal InitialEquityUsdt,
    decimal FinalEquityUsdt,
    decimal TotalNetPnlQuote,
    decimal TotalReturnFraction,
    decimal MaxDrawdownFraction,
    decimal? MeanTradeNetExpectancyQuote,
    decimal? MeanTradeNetExpectancyR,
    double? PerBucketSharpe,
    double? AnnualizedSharpe,
    double? Skewness,
    double? ExcessKurtosis);

public sealed record StationaryBootstrapResult(
    bool SufficientSample,
    int Iterations,
    double MeanBlockLength,
    ulong Seed,
    double ConfidenceLevel,
    double? MeanBucketReturn,
    double? MeanBucketReturnCiLower,
    double? MeanBucketReturnCiUpper,
    double? AnnualizedSharpe,
    double? AnnualizedSharpeCiLower,
    double? AnnualizedSharpeCiUpper,
    double OneSidedMeanPValue,
    double OneSidedSharpePValue,
    string Reason);

public sealed record MarkToMarketTradePosition(
    ResearchPortfolioTradeRecord Trade,
    Direction Direction,
    decimal EntryFillPrice,
    decimal Quantity);

public sealed record MarkToMarketReturnBucket(
    UtcTimestamp BucketStartUtc,
    UtcTimestamp BucketEndUtc,
    decimal StartMtmEquityUsdt,
    decimal EndMtmEquityUsdt,
    decimal UnrealizedPnlUsdt,
    double MtmBucketReturnFraction,
    int OpenPositionsAtEnd);

public sealed record MarkToMarketPortfolioSummary(
    PortfolioAggregationSummary RealizedSummary,
    ImmutableValueList<MarkToMarketReturnBucket> MtmBuckets,
    decimal MtmMaxDrawdownFraction,
    double? MtmPerBucketSharpe,
    double? MtmAnnualizedSharpe,
    decimal PnlWithoutTop5Quote);

/// <summary>
/// Deterministic cross-symbol timestamp-aligned portfolio aggregator and Politis–Romano stationary block bootstrap.
/// Treats simultaneous correlated trades as ONE portfolio time series rather than independent IID samples.
/// </summary>
public static class ResearchPortfolioSeriesAggregator
{
    public static PortfolioAggregationSummary Aggregate(
        IReadOnlyList<ResearchPortfolioTradeRecord> trades,
        ResearchPortfolioAggregationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(trades);
        ArgumentNullException.ThrowIfNull(policy);

        if (trades.Count == 0)
        {
            return new PortfolioAggregationSummary(
                0, 0, 0, 0, 0, policy.BucketHours, new([]),
                policy.InitialEquityUsdt, policy.InitialEquityUsdt, 0m, 0m, 0m,
                null, null, null, null, null, null);
        }

        ResearchPortfolioTradeRecord[] ordered = trades
            .OrderBy(static t => t.EnteredAtUtc.Value)
            .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
            .ThenBy(static t => t.ExitedAtUtc.Value)
            .ThenBy(static t => t.HypothesisId, StringComparer.Ordinal)
            .ToArray();

        List<ResearchPortfolioTradeRecord> active = [];
        List<ResearchPortfolioTradeRecord> admitted = [];
        decimal equity = policy.InitialEquityUsdt;
        int skippedOpen = 0, skippedSymbol = 0, skippedExposure = 0;

        foreach (ResearchPortfolioTradeRecord candidate in ordered)
        {
            // Release all positions closed at or before candidate entry time
            for (int i = active.Count - 1; i >= 0; i--)
            {
                if (active[i].ExitedAtUtc.Value <= candidate.EnteredAtUtc.Value)
                {
                    equity = checked(equity + active[i].NetQuotePnl);
                    active.RemoveAt(i);
                }
            }

            if (active.Count >= policy.MaxOpenPositions)
            {
                skippedOpen++;
                continue;
            }

            int symbolOpen = 0;
            decimal activeNotional = 0m;
            foreach (ResearchPortfolioTradeRecord pos in active)
            {
                if (StringComparer.Ordinal.Equals(pos.Symbol, candidate.Symbol))
                {
                    symbolOpen++;
                }
                activeNotional = checked(activeNotional + pos.EntryNotional);
            }

            if (symbolOpen >= policy.MaxPerSymbolPositions)
            {
                skippedSymbol++;
                continue;
            }

            decimal maxAllowedExposure = equity > 0m ? checked(equity * policy.MaxGrossExposureFraction) : 0m;
            if (checked(activeNotional + candidate.EntryNotional) > maxAllowedExposure)
            {
                skippedExposure++;
                continue;
            }

            active.Add(candidate);
            admitted.Add(candidate);
        }

        foreach (ResearchPortfolioTradeRecord remaining in active)
        {
            equity = checked(equity + remaining.NetQuotePnl);
        }
        active.Clear();

        if (admitted.Count == 0)
        {
            return new PortfolioAggregationSummary(
                ordered.Length, 0, skippedOpen, skippedSymbol, skippedExposure, policy.BucketHours, new([]),
                policy.InitialEquityUsdt, policy.InitialEquityUsdt, 0m, 0m, 0m,
                null, null, null, null, null, null);
        }

        // Build uniform UTC timestamp grid from first entry bucket through last exit bucket (inclusive)
        DateTimeOffset firstBucket = FloorToBucketUtc(admitted.Min(static t => t.EnteredAtUtc.Value), policy.BucketHours);
        DateTimeOffset lastBucket = FloorToBucketUtc(admitted.Max(static t => t.ExitedAtUtc.Value), policy.BucketHours);

        Dictionary<DateTimeOffset, (decimal Pnl, int Count)> pnlByBucket = [];
        foreach (ResearchPortfolioTradeRecord trade in admitted)
        {
            DateTimeOffset exitBucket = FloorToBucketUtc(trade.ExitedAtUtc.Value, policy.BucketHours);
            (decimal prevPnl, int prevCount) = pnlByBucket.GetValueOrDefault(exitBucket);
            pnlByBucket[exitBucket] = (checked(prevPnl + trade.NetQuotePnl), prevCount + 1);
        }

        List<PortfolioReturnBucket> buckets = [];
        decimal runningEquity = policy.InitialEquityUsdt;
        decimal peakEquity = policy.InitialEquityUsdt;
        decimal maxDrawdown = 0m;

        for (DateTimeOffset cursor = firstBucket; cursor <= lastBucket; cursor = cursor.AddHours(policy.BucketHours))
        {
            (decimal realized, int closedCount) = pnlByBucket.GetValueOrDefault(cursor);
            decimal startEq = runningEquity;
            double bucketRet = startEq > 0m ? (double)(realized / startEq) : 0.0;
            runningEquity = checked(runningEquity + realized);
            if (runningEquity > peakEquity)
            {
                peakEquity = runningEquity;
            }
            if (peakEquity > 0m)
            {
                decimal dd = (peakEquity - runningEquity) / peakEquity;
                if (dd > maxDrawdown)
                {
                    maxDrawdown = dd;
                }
            }

            buckets.Add(new PortfolioReturnBucket(
                new UtcTimestamp(cursor),
                new UtcTimestamp(cursor.AddHours(policy.BucketHours)),
                startEq,
                realized,
                bucketRet,
                closedCount));
        }

        decimal totalNetPnl = admitted.Sum(static t => t.NetQuotePnl);
        decimal totalReturnFraction = totalNetPnl / policy.InitialEquityUsdt;
        decimal meanTradePnl = totalNetPnl / admitted.Count;
        decimal[] rValues = admitted.Where(static t => t.NetRMultiple is not null).Select(static t => t.NetRMultiple!.Value).ToArray();
        decimal? meanTradeR = rValues.Length == 0 ? null : rValues.Sum() / rValues.Length;

        double[] returns = buckets.Select(static b => b.BucketReturnFraction).ToArray();
        ComputeReturnMoments(returns, policy.BucketHours, out double? perBucketSharpe, out double? annualizedSharpe, out double? skewness, out double? excessKurtosis);

        return new PortfolioAggregationSummary(
            ordered.Length,
            admitted.Count,
            skippedOpen,
            skippedSymbol,
            skippedExposure,
            policy.BucketHours,
            new ImmutableValueList<PortfolioReturnBucket>(buckets),
            policy.InitialEquityUsdt,
            runningEquity,
            totalNetPnl,
            totalReturnFraction,
            maxDrawdown,
            meanTradePnl,
            meanTradeR,
            perBucketSharpe,
            annualizedSharpe,
            skewness,
            excessKurtosis);
    }

    /// <summary>
    /// Computes true mark-to-market bucket equity, MTM max drawdown, MTM Sharpe, and top-5 concentration
    /// by revaluing open admitted positions at each UTC bucket close using supplied causal mark prices.
    /// </summary>
    public static MarkToMarketPortfolioSummary AggregateMarkToMarket(
        IReadOnlyList<MarkToMarketTradePosition> positions,
        ResearchPortfolioAggregationPolicy policy,
        Func<string, UtcTimestamp, decimal?> resolveMarkPriceAtBucketEnd)
    {
        ArgumentNullException.ThrowIfNull(positions);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(resolveMarkPriceAtBucketEnd);

        ResearchPortfolioTradeRecord[] rawTrades = positions.Select(static p => p.Trade).ToArray();
        PortfolioAggregationSummary realized = Aggregate(rawTrades, policy);
        if (realized.AdmittedTrades == 0 || realized.Buckets.Count == 0)
        {
            return new MarkToMarketPortfolioSummary(realized, new([]), 0m, null, null, 0m);
        }

        // Reproduce exact admission order to identify admitted MarkToMarketTradePositions
        MarkToMarketTradePosition[] ordered = positions
            .OrderBy(static p => p.Trade.EnteredAtUtc.Value)
            .ThenBy(static p => p.Trade.Symbol, StringComparer.Ordinal)
            .ThenBy(static p => p.Trade.ExitedAtUtc.Value)
            .ThenBy(static p => p.Trade.HypothesisId, StringComparer.Ordinal)
            .ToArray();

        List<MarkToMarketTradePosition> active = [];
        List<MarkToMarketTradePosition> admitted = [];
        decimal equity = policy.InitialEquityUsdt;
        foreach (MarkToMarketTradePosition candidate in ordered)
        {
            for (int i = active.Count - 1; i >= 0; i--)
            {
                if (active[i].Trade.ExitedAtUtc.Value <= candidate.Trade.EnteredAtUtc.Value)
                {
                    equity = checked(equity + active[i].Trade.NetQuotePnl);
                    active.RemoveAt(i);
                }
            }

            if (active.Count >= policy.MaxOpenPositions)
            {
                continue;
            }

            int symbolOpen = 0;
            decimal activeNotional = 0m;
            foreach (MarkToMarketTradePosition pos in active)
            {
                if (StringComparer.Ordinal.Equals(pos.Trade.Symbol, candidate.Trade.Symbol))
                {
                    symbolOpen++;
                }
                activeNotional = checked(activeNotional + pos.Trade.EntryNotional);
            }

            if (symbolOpen >= policy.MaxPerSymbolPositions)
            {
                continue;
            }

            decimal maxAllowedExposure = equity > 0m ? checked(equity * policy.MaxGrossExposureFraction) : 0m;
            if (checked(activeNotional + candidate.Trade.EntryNotional) > maxAllowedExposure)
            {
                continue;
            }

            active.Add(candidate);
            admitted.Add(candidate);
        }

        List<MarkToMarketReturnBucket> mtmBuckets = new(realized.Buckets.Count);
        decimal prevMtmEq = policy.InitialEquityUsdt;
        decimal peakMtmEq = policy.InitialEquityUsdt;
        decimal maxMtmDd = 0m;

        foreach (PortfolioReturnBucket bucket in realized.Buckets)
        {
            DateTimeOffset bucketEnd = bucket.BucketEndUtc.Value;
            decimal closedPnl = 0m;
            decimal unrealizedPnl = 0m;
            int openCount = 0;

            foreach (MarkToMarketTradePosition pos in admitted)
            {
                if (pos.Trade.ExitedAtUtc.Value <= bucketEnd)
                {
                    closedPnl = checked(closedPnl + pos.Trade.NetQuotePnl);
                }
                else if (pos.Trade.EnteredAtUtc.Value < bucketEnd)
                {
                    openCount++;
                    if (resolveMarkPriceAtBucketEnd(pos.Trade.Symbol, bucket.BucketEndUtc) is { } markPrice && markPrice > 0m)
                    {
                        decimal sign = pos.Direction == Direction.Long ? 1m : -1m;
                        unrealizedPnl = checked(unrealizedPnl + checked(sign * (markPrice - pos.EntryFillPrice) * pos.Quantity));
                    }
                }
            }

            decimal endMtmEq = checked(policy.InitialEquityUsdt + closedPnl + unrealizedPnl);
            double ret = prevMtmEq > 0m ? (double)((endMtmEq - prevMtmEq) / prevMtmEq) : 0.0;
            if (endMtmEq > peakMtmEq)
            {
                peakMtmEq = endMtmEq;
            }
            if (peakMtmEq > 0m)
            {
                decimal dd = (peakMtmEq - endMtmEq) / peakMtmEq;
                if (dd > maxMtmDd)
                {
                    maxMtmDd = dd;
                }
            }

            mtmBuckets.Add(new MarkToMarketReturnBucket(
                bucket.BucketStartUtc,
                bucket.BucketEndUtc,
                prevMtmEq,
                endMtmEq,
                unrealizedPnl,
                ret,
                openCount));
            prevMtmEq = endMtmEq;
        }

        double[] mtmReturns = mtmBuckets.Select(static b => b.MtmBucketReturnFraction).ToArray();
        ComputeReturnMoments(mtmReturns, policy.BucketHours, out double? mtmPerBucketSr, out double? mtmAnnSr, out _, out _);

        decimal pnlWithoutTop5 = admitted
            .Select(static p => p.Trade.NetQuotePnl)
            .OrderByDescending(static x => x)
            .Skip(5)
            .Sum();

        return new MarkToMarketPortfolioSummary(
            realized,
            new ImmutableValueList<MarkToMarketReturnBucket>(mtmBuckets),
            maxMtmDd,
            mtmPerBucketSr,
            mtmAnnSr,
            pnlWithoutTop5);
    }

    public static StationaryBootstrapResult RunStationaryBootstrap(
        PortfolioAggregationSummary portfolio,
        ResearchBootstrapPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(portfolio);
        ArgumentNullException.ThrowIfNull(policy);

        if (portfolio.AdmittedTrades < policy.MinAdmittedTrades || portfolio.Buckets.Count < policy.MinBuckets)
        {
            return new StationaryBootstrapResult(
                SufficientSample: false,
                policy.Iterations,
                policy.MeanBlockLength,
                policy.Seed,
                policy.ConfidenceLevel,
                MeanBucketReturn: null,
                MeanBucketReturnCiLower: null,
                MeanBucketReturnCiUpper: null,
                AnnualizedSharpe: portfolio.AnnualizedSharpe,
                AnnualizedSharpeCiLower: null,
                AnnualizedSharpeCiUpper: null,
                OneSidedMeanPValue: 1.0,
                OneSidedSharpePValue: 1.0,
                Reason: $"insufficient-sample:trades={portfolio.AdmittedTrades}/{policy.MinAdmittedTrades},buckets={portfolio.Buckets.Count}/{policy.MinBuckets}");
        }

        double[] series = portfolio.Buckets.Select(static b => b.BucketReturnFraction).ToArray();
        int n = series.Length;
        double observedMean = series.Average();
        double annualizationFactor = Math.Sqrt(365.0 * 24.0 / portfolio.BucketHours);
        double newBlockProb = 1.0 / policy.MeanBlockLength;

        double[] bootMeans = new double[policy.Iterations];
        double[] bootSharpes = new double[policy.Iterations];
        int nonPositiveMeans = 0;
        int nonPositiveSharpes = 0;

        SplitMix64 rng = new(policy.Seed);
        for (int b = 0; b < policy.Iterations; b++)
        {
            int idx = rng.NextInt(n);
            double sum = 0.0;
            double sumSq = 0.0;
            for (int t = 0; t < n; t++)
            {
                if (t > 0)
                {
                    if (rng.NextDouble() < newBlockProb)
                    {
                        idx = rng.NextInt(n);
                    }
                    else
                    {
                        idx = (idx + 1) % n;
                    }
                }

                double r = series[idx];
                sum += r;
                sumSq += r * r;
            }

            double mean = sum / n;
            double variance = Math.Max(0.0, (sumSq - (n * mean * mean)) / (n - 1));
            double std = Math.Sqrt(variance);
            double annSharpe = std > 1e-12 ? (mean / std) * annualizationFactor : 0.0;

            bootMeans[b] = mean;
            bootSharpes[b] = annSharpe;
            if (mean <= 0.0)
            {
                nonPositiveMeans++;
            }
            if (annSharpe <= 0.0)
            {
                nonPositiveSharpes++;
            }
        }

        Array.Sort(bootMeans);
        Array.Sort(bootSharpes);
        double alphaHalf = (1.0 - policy.ConfidenceLevel) / 2.0;

        double pMean = (nonPositiveMeans + 1.0) / (policy.Iterations + 1.0);
        double pSharpe = (nonPositiveSharpes + 1.0) / (policy.Iterations + 1.0);

        return new StationaryBootstrapResult(
            SufficientSample: true,
            policy.Iterations,
            policy.MeanBlockLength,
            policy.Seed,
            policy.ConfidenceLevel,
            observedMean,
            Quantile(bootMeans, alphaHalf),
            Quantile(bootMeans, 1.0 - alphaHalf),
            portfolio.AnnualizedSharpe,
            Quantile(bootSharpes, alphaHalf),
            Quantile(bootSharpes, 1.0 - alphaHalf),
            pMean,
            pSharpe,
            "stationary-block-bootstrap-complete");
    }

    internal static void ComputeReturnMoments(
        double[] returns,
        int bucketHours,
        out double? perBucketSharpe,
        out double? annualizedSharpe,
        out double? skewness,
        out double? excessKurtosis)
    {
        perBucketSharpe = null;
        annualizedSharpe = null;
        skewness = null;
        excessKurtosis = null;

        int n = returns.Length;
        if (n < 2)
        {
            return;
        }

        double mean = 0.0;
        for (int i = 0; i < n; i++)
        {
            mean += returns[i];
        }
        mean /= n;

        double m2 = 0.0, m3 = 0.0, m4 = 0.0;
        for (int i = 0; i < n; i++)
        {
            double d = returns[i] - mean;
            double d2 = d * d;
            m2 += d2;
            m3 += d2 * d;
            m4 += d2 * d2;
        }

        double sampleVariance = m2 / (n - 1);
        double sampleStd = Math.Sqrt(sampleVariance);
        if (sampleStd <= 1e-12)
        {
            return;
        }

        double sr = mean / sampleStd;
        perBucketSharpe = sr;
        annualizedSharpe = sr * Math.Sqrt(365.0 * 24.0 / bucketHours);

        double popVar = m2 / n;
        if (popVar > 1e-24)
        {
            double popStd = Math.Sqrt(popVar);
            skewness = (m3 / n) / (popStd * popStd * popStd);
            excessKurtosis = ((m4 / n) / (popVar * popVar)) - 3.0;
        }
    }

    private static DateTimeOffset FloorToBucketUtc(DateTimeOffset utc, int bucketHours)
    {
        DateTimeOffset u = utc.ToUniversalTime();
        int flooredHour = (u.Hour / bucketHours) * bucketHours;
        return new DateTimeOffset(u.Year, u.Month, u.Day, flooredHour, 0, 0, TimeSpan.Zero);
    }

    private static double Quantile(double[] sorted, double p)
    {
        double pos = (sorted.Length - 1) * p;
        int lo = (int)Math.Floor(pos);
        int hi = (int)Math.Ceiling(pos);
        if (lo == hi)
        {
            return sorted[lo];
        }
        return sorted[lo] + ((sorted[hi] - sorted[lo]) * (pos - lo));
    }

    /// <summary>Deterministic, platform-independent SplitMix64 PRNG.</summary>
    private struct SplitMix64(ulong seed)
    {
        private ulong _state = seed;

        public ulong NextUInt64()
        {
            ulong z = _state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        public double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));

        public int NextInt(int exclusiveUpperBound) => (int)(NextUInt64() % (ulong)exclusiveUpperBound);
    }
}
