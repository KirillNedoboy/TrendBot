using System.Text.Json.Serialization;

namespace TradingBot.Core;

public enum ResearchLiquidityRole
{
    Maker,
    Taker
}

public enum ResearchFillRole
{
    Entry,
    Target,
    Stop
}

public enum IntrabarCollisionPolicy
{
    AmbiguousUnknown,
    PessimisticStopFirst
}

/// <summary>
/// Explicit per-symbol exchange filter snapshot used for conservative research quantization.
/// Declared snapshots are not point-in-time historical exchangeInfo proofs.
/// </summary>
public sealed record ResearchSymbolFilters
{
    public const string DefaultSourceBasis = "declared-snapshot-not-pit";

    public decimal TickSize { get; }

    public decimal StepSize { get; }

    public decimal MinQuantity { get; }

    public decimal MinNotional { get; }

    public string SourceBasis { get; }

    [JsonConstructor]
    public ResearchSymbolFilters(decimal tickSize, decimal stepSize, decimal minQuantity,
        decimal minNotional, string sourceBasis = DefaultSourceBasis)
    {
        if (tickSize <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(tickSize), tickSize,
                "Tick size must be positive.");
        }

        if (stepSize <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(stepSize), stepSize,
                "Step size must be positive.");
        }

        if (minQuantity <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(minQuantity), minQuantity,
                "Minimum quantity must be positive.");
        }

        if (minNotional <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(minNotional), minNotional,
                "Minimum notional must be positive.");
        }

        ContractGuard.RequireText(sourceBasis, nameof(sourceBasis));
        TickSize = tickSize;
        StepSize = stepSize;
        MinQuantity = minQuantity;
        MinNotional = minNotional;
        SourceBasis = sourceBasis;
    }

    public static bool IsBuySide(Direction direction, ResearchFillRole role)
    {
        ContractGuard.RequireDefined(direction, nameof(direction));
        ContractGuard.RequireDefined(role, nameof(role));
        return role == ResearchFillRole.Entry
            ? direction == Direction.Long
            : direction == Direction.Short;
    }

    public static decimal FloorQuantity(decimal value, decimal stepSize)
    {
        if (stepSize <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(stepSize), stepSize,
                "Step size must be positive.");
        }

        return checked(decimal.Floor(value / stepSize) * stepSize);
    }

    public static decimal ConservativePrice(Direction direction, ResearchFillRole role,
        decimal value, decimal tickSize)
    {
        if (tickSize <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(tickSize), tickSize,
                "Tick size must be positive.");
        }

        if (value <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value,
                "Price to quantize must be positive.");
        }

        bool buy = IsBuySide(direction, role);
        decimal units = value / tickSize;
        decimal rounded = buy ? decimal.Ceiling(units) : decimal.Floor(units);
        decimal result = checked(rounded * tickSize);
        return result > 0m
            ? result
            : throw new OverflowException("Price quantization produced a non-positive price.");
    }

    public decimal FloorQuantity(decimal value) => FloorQuantity(value, StepSize);

    public decimal ConservativePrice(Direction direction, ResearchFillRole role, decimal value) =>
        ConservativePrice(direction, role, value, TickSize);

    public bool MeetsMinimums(decimal quantity, decimal executionPrice) =>
        quantity >= MinQuantity && executionPrice > 0m
        && checked(quantity * executionPrice) >= MinNotional;
}

/// <summary>
/// Volatility-scaled slippage model: baseSlippageBps + volatilityMultiplier * (ATR / Price) * 10000.
/// Returns null (fail-closed Unknown) when causal ATR or price is unavailable.
/// </summary>
public sealed record ResearchVolatilitySlippageModel
{
    public decimal BaseSlippageBps { get; }

    public decimal VolatilityMultiplier { get; }

    [JsonConstructor]
    public ResearchVolatilitySlippageModel(decimal baseSlippageBps, decimal volatilityMultiplier)
    {
        if (baseSlippageBps < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(baseSlippageBps), baseSlippageBps,
                "Base slippage cannot be negative.");
        }

        if (volatilityMultiplier < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(volatilityMultiplier), volatilityMultiplier,
                "Volatility slippage multiplier cannot be negative.");
        }

        BaseSlippageBps = baseSlippageBps;
        VolatilityMultiplier = volatilityMultiplier;
    }

    public decimal? CalculateSlippageBps(decimal? causalAtr, decimal referencePrice)
    {
        if (causalAtr is not > 0m || referencePrice <= 0m)
        {
            return null;
        }

        return checked(BaseSlippageBps
            + VolatilityMultiplier * (causalAtr.Value / referencePrice) * 10_000m);
    }
}

/// <summary>
/// Explicit research execution-cost profile. Stress multipliers scale variable execution costs
/// (half-spread + volatility-scaled slippage) only; exchange fee rates and historical funding stay 1.0x.
/// </summary>
public sealed record ResearchExecutionCostProfile
{
    public string Version { get; }

    public decimal MakerFeeBps { get; }

    public decimal TakerFeeBps { get; }

    public decimal HalfSpreadBps { get; }

    public ResearchVolatilitySlippageModel Slippage { get; }

    public ResearchLiquidityRole EntryLiquidity { get; }

    public ResearchLiquidityRole TargetLiquidity { get; }

    public ResearchLiquidityRole StopLiquidity { get; }

    public decimal StressMultiplier { get; }

    [JsonConstructor]
    public ResearchExecutionCostProfile(string version, decimal makerFeeBps, decimal takerFeeBps,
        decimal halfSpreadBps, ResearchVolatilitySlippageModel slippage,
        ResearchLiquidityRole entryLiquidity, ResearchLiquidityRole targetLiquidity,
        ResearchLiquidityRole stopLiquidity, decimal stressMultiplier = 1.0m)
    {
        ContractGuard.RequireText(version, nameof(version));
        if (makerFeeBps < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(makerFeeBps), makerFeeBps,
                "Maker fee cannot be negative.");
        }

        if (takerFeeBps < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(takerFeeBps), takerFeeBps,
                "Taker fee cannot be negative.");
        }

        if (halfSpreadBps < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(halfSpreadBps), halfSpreadBps,
                "Half-spread cannot be negative.");
        }

        ArgumentNullException.ThrowIfNull(slippage);
        ContractGuard.RequireDefined(entryLiquidity, nameof(entryLiquidity));
        ContractGuard.RequireDefined(targetLiquidity, nameof(targetLiquidity));
        ContractGuard.RequireDefined(stopLiquidity, nameof(stopLiquidity));
        if (stressMultiplier <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(stressMultiplier), stressMultiplier,
                "Stress multiplier must be positive.");
        }

        Version = version;
        MakerFeeBps = makerFeeBps;
        TakerFeeBps = takerFeeBps;
        HalfSpreadBps = halfSpreadBps;
        Slippage = slippage;
        EntryLiquidity = entryLiquidity;
        TargetLiquidity = targetLiquidity;
        StopLiquidity = stopLiquidity;
        StressMultiplier = stressMultiplier;
    }

    public ResearchExecutionCostProfile WithStressMultiplier(decimal multiplier) =>
        new(Version, MakerFeeBps, TakerFeeBps, HalfSpreadBps, Slippage,
            EntryLiquidity, TargetLiquidity, StopLiquidity, multiplier);

    public ResearchLiquidityRole LiquidityFor(ResearchFillRole role)
    {
        ContractGuard.RequireDefined(role, nameof(role));
        return role switch
        {
            ResearchFillRole.Entry => EntryLiquidity,
            ResearchFillRole.Target => TargetLiquidity,
            ResearchFillRole.Stop => StopLiquidity,
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unsupported fill role.")
        };
    }

    public decimal FeeRateFor(ResearchFillRole role)
    {
        decimal bps = LiquidityFor(role) == ResearchLiquidityRole.Maker ? MakerFeeBps : TakerFeeBps;
        return bps / 10_000m;
    }

    public (decimal HalfSpreadRate, decimal SlippageRate)? VariableExecutionRatesFor(
        ResearchFillRole role, decimal? causalAtr, decimal referencePrice)
    {
        if (LiquidityFor(role) == ResearchLiquidityRole.Maker)
        {
            return (0m, 0m);
        }

        decimal? slippageBps = Slippage.CalculateSlippageBps(causalAtr, referencePrice);
        if (slippageBps is null)
        {
            return null;
        }

        decimal halfSpreadRate = checked(HalfSpreadBps * StressMultiplier / 10_000m);
        decimal slippageRate = checked(slippageBps.Value * StressMultiplier / 10_000m);
        return (halfSpreadRate, slippageRate);
    }
}

/// <summary>Fixed research position-sizing reference for deterministic net-PnL accounting.</summary>
public sealed record ResearchSizingPolicy
{
    public decimal InitialEquityUsdt { get; }

    public decimal PerTradeRiskFraction { get; }

    public decimal? MaximumNotionalUsdt { get; }

    public string Currency { get; }

    [JsonConstructor]
    public ResearchSizingPolicy(decimal initialEquityUsdt, decimal perTradeRiskFraction,
        decimal? maximumNotionalUsdt, string currency = "USDT")
    {
        if (initialEquityUsdt <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(initialEquityUsdt), initialEquityUsdt,
                "Initial equity must be positive.");
        }

        if (perTradeRiskFraction <= 0m || perTradeRiskFraction > 1m)
        {
            throw new ArgumentOutOfRangeException(nameof(perTradeRiskFraction), perTradeRiskFraction,
                "Per-trade risk fraction must be in (0, 1].");
        }

        if (maximumNotionalUsdt is <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumNotionalUsdt), maximumNotionalUsdt,
                "Maximum notional cap must be positive when specified.");
        }

        ContractGuard.RequireText(currency, nameof(currency));
        InitialEquityUsdt = initialEquityUsdt;
        PerTradeRiskFraction = perTradeRiskFraction;
        MaximumNotionalUsdt = maximumNotionalUsdt;
        Currency = currency;
    }
}

/// <summary>
/// One historical USD-M funding settlement observation. Preserves raw Binance calc_time
/// while normalizing millisecond jitter around UTC hour boundaries for causal interval matching.
/// </summary>
public sealed record ResearchFundingRateObservation
{
    public const long DefaultJitterToleranceMilliseconds = 5_000L;

    public string Symbol { get; }

    public long RawCalcTimeMilliseconds { get; }

    public UtcTimestamp SettlementTime { get; }

    public int FundingIntervalHours { get; }

    public decimal FundingRate { get; }

    [JsonConstructor]
    public ResearchFundingRateObservation(string symbol, long rawCalcTimeMilliseconds,
        UtcTimestamp settlementTime, int fundingIntervalHours, decimal fundingRate)
    {
        ContractGuard.RequireText(symbol, nameof(symbol));
        if (rawCalcTimeMilliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rawCalcTimeMilliseconds),
                rawCalcTimeMilliseconds, "Funding calc_time must be non-negative UTC milliseconds.");
        }

        ArgumentNullException.ThrowIfNull(settlementTime);
        if (fundingIntervalHours <= 0 || fundingIntervalHours > 24)
        {
            throw new ArgumentOutOfRangeException(nameof(fundingIntervalHours),
                fundingIntervalHours, "Funding interval hours must be between 1 and 24.");
        }

        Symbol = symbol;
        RawCalcTimeMilliseconds = rawCalcTimeMilliseconds;
        SettlementTime = settlementTime;
        FundingIntervalHours = fundingIntervalHours;
        FundingRate = fundingRate;
    }

    public static ResearchFundingRateObservation Create(string symbol, long rawCalcTimeMilliseconds,
        int fundingIntervalHours, decimal fundingRate,
        long jitterToleranceMilliseconds = DefaultJitterToleranceMilliseconds) =>
        new(symbol, rawCalcTimeMilliseconds,
            NormalizeSettlementTime(rawCalcTimeMilliseconds, jitterToleranceMilliseconds),
            fundingIntervalHours, fundingRate);

    public static UtcTimestamp NormalizeSettlementTime(long rawCalcTimeMilliseconds,
        long jitterToleranceMilliseconds = DefaultJitterToleranceMilliseconds)
    {
        if (rawCalcTimeMilliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rawCalcTimeMilliseconds),
                rawCalcTimeMilliseconds, "Funding calc_time must be non-negative UTC milliseconds.");
        }

        if (jitterToleranceMilliseconds < 0 || jitterToleranceMilliseconds >= 1_800_000L)
        {
            throw new ArgumentOutOfRangeException(nameof(jitterToleranceMilliseconds),
                jitterToleranceMilliseconds, "Jitter tolerance must be non-negative and less than 30 minutes.");
        }

        const long hourMilliseconds = 3_600_000L;
        long remainder = rawCalcTimeMilliseconds % hourMilliseconds;
        long normalized = remainder <= jitterToleranceMilliseconds
            ? rawCalcTimeMilliseconds - remainder
            : hourMilliseconds - remainder <= jitterToleranceMilliseconds
                ? checked(rawCalcTimeMilliseconds + (hourMilliseconds - remainder))
                : rawCalcTimeMilliseconds;
        return new UtcTimestamp(DateTimeOffset.FromUnixTimeMilliseconds(normalized));
    }
}

/// <summary>
/// Verified monthly funding archive coverage and chronologically ordered funding observations.
/// Any calendar month overlapping [enteredAt, exitedAt] that is not in VerifiedMonths fails closed.
/// </summary>
public sealed record ResearchFundingSeries
{
    public const string AccrualBasis = "close-proxy-not-mark-price";

    public string Symbol { get; }

    public ImmutableValueList<string> VerifiedMonths { get; }

    public ImmutableValueList<ResearchFundingRateObservation> Observations { get; }

    private readonly HashSet<string> _verifiedSet;

    [JsonConstructor]
    public ResearchFundingSeries(string symbol, ImmutableValueList<string> verifiedMonths,
        ImmutableValueList<ResearchFundingRateObservation> observations)
    {
        ContractGuard.RequireText(symbol, nameof(symbol));
        ArgumentNullException.ThrowIfNull(verifiedMonths);
        ArgumentNullException.ThrowIfNull(observations);

        HashSet<string> months = new(StringComparer.Ordinal);
        foreach (string month in verifiedMonths)
        {
            if (month is null || month.Length != 7 || month[4] != '-'
                || !int.TryParse(month.AsSpan(0, 4), out int year) || year < 2017 || year > 2100
                || !int.TryParse(month.AsSpan(5, 2), out int m) || m is < 1 or > 12)
            {
                throw new ArgumentException($"Invalid verified funding month '{month}'.", nameof(verifiedMonths));
            }

            months.Add(month);
        }

        List<ResearchFundingRateObservation> ordered = [];
        foreach (ResearchFundingRateObservation item in observations
            .OrderBy(static row => row.SettlementTime.Value)
            .ThenBy(static row => row.RawCalcTimeMilliseconds))
        {
            ArgumentNullException.ThrowIfNull(item);
            if (!StringComparer.Ordinal.Equals(item.Symbol, symbol))
            {
                throw new ArgumentException("Funding observation symbol mismatch.", nameof(observations));
            }

            if (ordered.Count > 0 && ordered[^1].SettlementTime == item.SettlementTime)
            {
                if (ordered[^1].FundingRate != item.FundingRate
                    || ordered[^1].FundingIntervalHours != item.FundingIntervalHours)
                {
                    throw new InvalidDataException("Conflicting duplicate funding settlement observation.");
                }

                continue;
            }

            ordered.Add(item);
        }

        Symbol = symbol;
        _verifiedSet = months;
        VerifiedMonths = new ImmutableValueList<string>(months.Order(StringComparer.Ordinal));
        Observations = new ImmutableValueList<ResearchFundingRateObservation>(ordered);
    }

    public bool CoversInterval(UtcTimestamp enteredAt, UtcTimestamp exitedAt)
    {
        ArgumentNullException.ThrowIfNull(enteredAt);
        ArgumentNullException.ThrowIfNull(exitedAt);
        if (exitedAt.Value < enteredAt.Value)
        {
            return false;
        }

        DateTimeOffset start = enteredAt.Value.ToUniversalTime();
        DateTimeOffset end = exitedAt.Value.ToUniversalTime();
        int year = start.Year;
        int month = start.Month;
        while (year < end.Year || (year == end.Year && month <= end.Month))
        {
            string key = $"{year:0000}-{month:00}";
            if (!_verifiedSet.Contains(key))
            {
                return false;
            }

            month++;
            if (month > 12)
            {
                month = 1;
                year++;
            }
        }

        return true;
    }
}
