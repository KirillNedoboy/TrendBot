using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>High-precision BCL-only standard normal CDF and inverse CDF (no external math packages).</summary>
public static class ResearchNormalDistribution
{
    public static double Cdf(double z)
    {
        if (double.IsNaN(z))
        {
            throw new ArgumentOutOfRangeException(nameof(z), "z cannot be NaN.");
        }
        if (double.IsPositiveInfinity(z))
        {
            return 1.0;
        }
        if (double.IsNegativeInfinity(z))
        {
            return 0.0;
        }

        double sign = z < 0.0 ? -1.0 : 1.0;
        double x = Math.Abs(z) / Math.Sqrt(2.0);

        // Abramowitz & Stegun 7.1.26 approximation for erf(x), max error < 1.5e-7
        const double a1 = 0.254829592;
        const double a2 = -0.284496736;
        const double a3 = 1.421413741;
        const double a4 = -1.453152027;
        const double a5 = 1.061405429;
        const double p = 0.3275911;

        double t = 1.0 / (1.0 + (p * x));
        double erf = 1.0 - (((((((((a5 * t) + a4) * t) + a3) * t) + a2) * t) + a1) * t * Math.Exp(-x * x));
        return 0.5 * (1.0 + (sign * erf));
    }

    public static double InverseCdf(double p)
    {
        if (double.IsNaN(p) || p <= 0.0 || p >= 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(p), "Probability p must be strictly in (0, 1).");
        }

        // Peter Acklam's rational approximation, relative error < 1.15e-9
        const double a1 = -3.969683028665376e+01;
        const double a2 = 2.209460984245205e+02;
        const double a3 = -2.759285104469687e+02;
        const double a4 = 1.383577518672690e+02;
        const double a5 = -3.066479806614716e+01;
        const double a6 = 2.506628277459239e+00;

        const double b1 = -5.447609879822406e+01;
        const double b2 = 1.615858368580409e+02;
        const double b3 = -1.556989798598866e+02;
        const double b4 = 6.680131188771972e+01;
        const double b5 = -1.328068155288572e+01;

        const double c1 = -7.784894002430293e-03;
        const double c2 = -3.223964580411365e-01;
        const double c3 = -2.400758277161838e+00;
        const double c4 = -2.549732539343734e+00;
        const double c5 = 4.374664141464968e+00;
        const double c6 = 2.938163982698783e+00;

        const double d1 = 7.784695709041462e-03;
        const double d2 = 3.224671290700398e-01;
        const double d3 = 2.445134137142996e+00;
        const double d4 = 3.754408661907416e+00;

        const double pLow = 0.02425;
        const double pHigh = 1.0 - pLow;

        if (p < pLow)
        {
            double q = Math.Sqrt(-2.0 * Math.Log(p));
            return (((((((((c1 * q) + c2) * q) + c3) * q) + c4) * q) + c5) * q + c6)
                / ((((((((d1 * q) + d2) * q) + d3) * q) + d4) * q) + 1.0);
        }

        if (p <= pHigh)
        {
            double q = p - 0.5;
            double r = q * q;
            return (((((((((a1 * r) + a2) * r) + a3) * r) + a4) * r) + a5) * r + a6) * q
                / (((((((((b1 * r) + b2) * r) + b3) * r) + b4) * r) + b5) * r + 1.0);
        }

        double qHi = Math.Sqrt(-2.0 * Math.Log(1.0 - p));
        return -(((((((((c1 * qHi) + c2) * qHi) + c3) * qHi) + c4) * qHi) + c5) * qHi + c6)
            / ((((((((d1 * qHi) + d2) * qHi) + d3) * qHi) + d4) * qHi) + 1.0);
    }
}

public sealed record MultipleTestingInput(
    string HypothesisId,
    double RawOneSidedPValue,
    double? PerBucketSharpe,
    int BucketCount,
    double? Skewness,
    double? ExcessKurtosis);

public sealed record MultipleTestingHypothesisResult(
    string HypothesisId,
    int TotalTrialsM,
    double RawPValue,
    double HolmAdjustedPValue,
    double BhFdrQValue,
    double? ObservedPerBucketSharpe,
    double? ExpectedMaxNullSharpe,
    double? DeflatedSharpeProbability,
    bool PassesHolm,
    bool PassesBhFdr,
    bool PassesDsr);

public sealed record LeaveOneOutSlice(
    string ExcludedKey,
    int AdmittedTrades,
    int Buckets,
    decimal TotalNetPnlQuote,
    decimal? MeanTradeNetExpectancyQuote,
    double? AnnualizedSharpe,
    bool Positive);

public sealed record LeaveOneOutSummary(
    string Axis,
    ImmutableValueList<LeaveOneOutSlice> Slices,
    decimal? MinTotalNetPnlQuote,
    double? MinAnnualizedSharpe,
    bool AllPositive);

/// <summary>
/// Implements Holm–Bonferroni, Benjamini–Hochberg FDR, and Bailey &amp; López de Prado (2014)
/// Deflated Sharpe Ratio (DSR) explicitly penalized by the cumulative trial counter M_total.
/// </summary>
public static class ResearchMultipleTestingEvaluator
{
    private const double EulerMascheroni = 0.5772156649015329;

    public static ImmutableValueList<MultipleTestingHypothesisResult> Evaluate(
        IReadOnlyList<MultipleTestingInput> inputs,
        int totalTrialsM,
        ResearchMultipleTestingPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(policy);
        if (inputs.Count == 0)
        {
            return new ImmutableValueList<MultipleTestingHypothesisResult>([]);
        }
        if (totalTrialsM < inputs.Count || totalTrialsM < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(totalTrialsM),
                $"M_total ({totalTrialsM}) must be >= number of evaluated hypotheses ({inputs.Count}).");
        }

        int k = inputs.Count;
        int[] sortedIdx = Enumerable.Range(0, k)
            .OrderBy(i => Math.Clamp(inputs[i].RawOneSidedPValue, 0.0, 1.0))
            .ThenBy(i => inputs[i].HypothesisId, StringComparer.Ordinal)
            .ToArray();

        // 1. Holm–Bonferroni step-down penalized by M_total
        double[] holm = new double[k];
        double runningMax = 0.0;
        for (int rank = 0; rank < k; rank++)
        {
            double raw = Math.Clamp(inputs[sortedIdx[rank]].RawOneSidedPValue, 0.0, 1.0);
            double candidate = Math.Min(1.0, (totalTrialsM - rank) * raw);
            runningMax = Math.Max(runningMax, candidate);
            holm[sortedIdx[rank]] = runningMax;
        }

        // 2. Benjamini–Hochberg FDR penalized by M_total
        double[] bh = new double[k];
        double runningMin = 1.0;
        for (int rank = k - 1; rank >= 0; rank--)
        {
            double raw = Math.Clamp(inputs[sortedIdx[rank]].RawOneSidedPValue, 0.0, 1.0);
            double candidate = Math.Min(1.0, totalTrialsM * raw / (rank + 1.0));
            runningMin = Math.Min(runningMin, candidate);
            bh[sortedIdx[rank]] = runningMin;
        }

        // 3. Cross-trial variance of observed per-bucket Sharpes for DSR
        double[] validSharpes = inputs
            .Where(static item => item.PerBucketSharpe is not null && !double.IsNaN(item.PerBucketSharpe.Value))
            .Select(static item => item.PerBucketSharpe!.Value)
            .ToArray();
        double crossTrialVariance = 0.0;
        if (validSharpes.Length >= 2)
        {
            double meanSr = validSharpes.Average();
            crossTrialVariance = validSharpes.Sum(sr => (sr - meanSr) * (sr - meanSr)) / (validSharpes.Length - 1);
        }

        double expectedMaxZ = totalTrialsM <= 1
            ? 0.0
            : ((1.0 - EulerMascheroni) * ResearchNormalDistribution.InverseCdf(1.0 - (1.0 / totalTrialsM)))
                + (EulerMascheroni * ResearchNormalDistribution.InverseCdf(1.0 - (1.0 / (totalTrialsM * Math.E))));

        List<MultipleTestingHypothesisResult> results = new(k);
        for (int i = 0; i < k; i++)
        {
            MultipleTestingInput item = inputs[i];
            double? sr0 = null;
            double? dsr = null;

            if (item.PerBucketSharpe is { } sr && item.BucketCount >= 3)
            {
                // Conservative floor: null variance of sample Sharpe is at least 1/(T-1)
                double srStd = Math.Sqrt(Math.Max(crossTrialVariance, 1.0 / (item.BucketCount - 1.0)));
                sr0 = srStd * expectedMaxZ;

                double skew = item.Skewness ?? 0.0;
                double kurtosis = (item.ExcessKurtosis ?? 0.0) + 3.0;
                double denomSquared = 1.0 - (skew * sr) + (((kurtosis - 1.0) / 4.0) * sr * sr);
                if (denomSquared > 1e-12)
                {
                    double z = (sr - sr0.Value) * Math.Sqrt(item.BucketCount - 1.0) / Math.Sqrt(denomSquared);
                    dsr = ResearchNormalDistribution.Cdf(z);
                }
            }

            results.Add(new MultipleTestingHypothesisResult(
                item.HypothesisId,
                totalTrialsM,
                Math.Clamp(item.RawOneSidedPValue, 0.0, 1.0),
                holm[i],
                bh[i],
                item.PerBucketSharpe,
                sr0,
                dsr,
                PassesHolm: holm[i] <= policy.Alpha,
                PassesBhFdr: bh[i] <= policy.Alpha,
                PassesDsr: dsr is { } d && d >= policy.MinDeflatedSharpeProbability));
        }

        return new ImmutableValueList<MultipleTestingHypothesisResult>(results);
    }
}

/// <summary>Leave-one-symbol-out (LOSO) and leave-one-window-out (LOWO) robustness checks.</summary>
public static class ResearchLeaveOneOutEvaluator
{
    public static LeaveOneOutSummary EvaluateLeaveOneSymbolOut(
        IReadOnlyList<ResearchPortfolioTradeRecord> trades,
        IReadOnlyList<string> symbols,
        ResearchPortfolioAggregationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(trades);
        ArgumentNullException.ThrowIfNull(symbols);
        ArgumentNullException.ThrowIfNull(policy);

        string[] uniqueSymbols = symbols.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        List<LeaveOneOutSlice> slices = [];
        foreach (string excludedSymbol in uniqueSymbols)
        {
            ResearchPortfolioTradeRecord[] remaining = trades
                .Where(t => !StringComparer.Ordinal.Equals(t.Symbol, excludedSymbol))
                .ToArray();
            PortfolioAggregationSummary summary = ResearchPortfolioSeriesAggregator.Aggregate(remaining, policy);
            bool positive = summary.AdmittedTrades > 0 && summary.TotalNetPnlQuote > 0m;
            slices.Add(new LeaveOneOutSlice(
                excludedSymbol,
                summary.AdmittedTrades,
                summary.Buckets.Count,
                summary.TotalNetPnlQuote,
                summary.MeanTradeNetExpectancyQuote,
                summary.AnnualizedSharpe,
                positive));
        }

        return BuildSummary("leave-one-symbol-out", slices);
    }

    public static LeaveOneOutSummary EvaluateLeaveOneWindowOut(
        IReadOnlyList<ResearchPortfolioTradeRecord> trades,
        IReadOnlyList<string> windows,
        ResearchPortfolioAggregationPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(trades);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(policy);

        string[] uniqueWindows = windows.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        List<LeaveOneOutSlice> slices = [];
        foreach (string excludedWindow in uniqueWindows)
        {
            ResearchPortfolioTradeRecord[] remaining = trades
                .Where(t => !StringComparer.Ordinal.Equals(t.Period, excludedWindow))
                .ToArray();
            PortfolioAggregationSummary summary = ResearchPortfolioSeriesAggregator.Aggregate(remaining, policy);
            bool positive = summary.AdmittedTrades > 0 && summary.TotalNetPnlQuote > 0m;
            slices.Add(new LeaveOneOutSlice(
                excludedWindow,
                summary.AdmittedTrades,
                summary.Buckets.Count,
                summary.TotalNetPnlQuote,
                summary.MeanTradeNetExpectancyQuote,
                summary.AnnualizedSharpe,
                positive));
        }

        return BuildSummary("leave-one-window-out", slices);
    }

    private static LeaveOneOutSummary BuildSummary(string axis, List<LeaveOneOutSlice> slices)
    {
        if (slices.Count == 0)
        {
            return new LeaveOneOutSummary(axis, new([]), null, null, AllPositive: false);
        }

        decimal minPnl = slices.Min(static s => s.TotalNetPnlQuote);
        double[] sharpes = slices.Where(static s => s.AnnualizedSharpe is not null).Select(static s => s.AnnualizedSharpe!.Value).ToArray();
        double? minSharpe = sharpes.Length == slices.Count ? sharpes.Min() : null;
        return new LeaveOneOutSummary(
            axis,
            new ImmutableValueList<LeaveOneOutSlice>(slices),
            minPnl,
            minSharpe,
            AllPositive: slices.All(static s => s.Positive));
    }
}

public sealed record BlindHoldoutReceipt(
    string HoldoutId,
    string DatasetSha256,
    string ManifestSha256,
    UtcTimestamp ConsumedAtUtc);

/// <summary>
/// Single-use Blind Holdout receipt journal. Prevents re-running or tuning a second manifest on the same Blind Holdout.
/// </summary>
public sealed class ResearchBlindHoldoutJournal
{
    private readonly string _directory;

    public ResearchBlindHoldoutJournal(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
    }

    public BlindHoldoutReceipt ConsumeOnce(ResearchBlindHoldoutSpec holdout, string manifestSha256, UtcTimestamp nowUtc)
    {
        ArgumentNullException.ThrowIfNull(holdout);
        ArgumentException.ThrowIfNullOrWhiteSpace(manifestSha256);
        ArgumentNullException.ThrowIfNull(nowUtc);

        Directory.CreateDirectory(_directory);
        string safeKey = string.Concat(holdout.DatasetSha256.Where(char.IsAsciiLetterOrDigit));
        if (safeKey.Length == 0)
        {
            throw new ArgumentException("Blind holdout DatasetSha256 must contain hexadecimal characters.", nameof(holdout));
        }

        string receiptPath = Path.Combine(_directory, safeKey + ".json");
        if (File.Exists(receiptPath))
        {
            BlindHoldoutReceipt existing = CoreJsonSerializer.Deserialize<BlindHoldoutReceipt>(File.ReadAllText(receiptPath));
            if (!StringComparer.Ordinal.Equals(existing.ManifestSha256, manifestSha256))
            {
                throw new InvalidDataException(
                    $"Blind holdout '{holdout.HoldoutId}' (dataset {holdout.DatasetSha256}) was already consumed at {existing.ConsumedAtUtc.Value:O} by manifest '{existing.ManifestSha256}'; single-use policy forbids reuse by '{manifestSha256}'.");
            }

            return existing;
        }

        BlindHoldoutReceipt created = new(holdout.HoldoutId, holdout.DatasetSha256, manifestSha256, nowUtc);
        using FileStream stream = new(receiptPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using StreamWriter writer = new(stream);
        writer.Write(CoreJsonSerializer.Serialize(created));
        return created;
    }
}
