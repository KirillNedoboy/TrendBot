using TradingBot.Core;

namespace TradingBot.Backtesting;

public static class ModeledEconomicReplayContract
{
    public const int CurrentFormatVersion = 1;
    public const string CurrentModelVersion = "modeled-economic-replay-v1";
}

public enum EconomicOrderType { Market, Limit }
public enum EconomicLiquidity { Maker, Taker }
public enum EconomicSpreadSource { ScenarioAssumption, ObservedBook }
public enum EconomicFundingMode { RequireObserved, AssumeNoPayment }
public enum EconomicSameTimestampOrdering { ExitsBeforeEntries, EntriesBeforeExits }
public enum EconomicObservationKind { Trade, Bar, Funding }
public enum EconomicFillRole { Entry, Target, Stop }
public enum EconomicPositionState { Pending, Closed, Open, Unknown, Ambiguous, Rejected }
public enum EconomicExitManagement { Fixed, PartialTargetTrailing13, Trailing13, Trailing21, Reverse55 }
public enum EconomicValueState { Known, Unknown }

public sealed record EconomicManagementPolicy
{
    public string Version { get; }
    public EconomicExitManagement Rule { get; }
    public decimal? PartialFraction { get; }

    public EconomicManagementPolicy(string version, EconomicExitManagement rule, decimal? partialFraction = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (!Enum.IsDefined(rule)) throw new ArgumentOutOfRangeException(nameof(rule));
        if (rule == EconomicExitManagement.PartialTargetTrailing13
            ? partialFraction is null or <= 0m or >= 1m : partialFraction is not null)
            throw new ArgumentException("Partial management requires an explicit fraction, other exits do not.", nameof(partialFraction));
        Version = version;
        Rule = rule;
        PartialFraction = partialFraction;
    }
}


public sealed record EconomicNetValue
{
    public EconomicValueState State { get; }
    public decimal? Amount { get; }
    public string Reason { get; }

    public EconomicNetValue(EconomicValueState state, decimal? amount, string reason)
    {
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if ((state == EconomicValueState.Known) != amount.HasValue)
            throw new ArgumentException("Known values require an amount and unknown values do not.", nameof(amount));
        State = state;
        Amount = amount;
        Reason = reason;
    }

    public static EconomicNetValue Known(decimal amount) => new(EconomicValueState.Known, amount, "modeled-scenario");
    public static EconomicNetValue Unknown(string reason) => new(EconomicValueState.Unknown, null, reason);
}

public sealed record EconomicInstrumentRules
{
    public Price TickSize { get; }
    public Quantity QuantityStep { get; }
    public Quantity MinimumQuantity { get; }
    public Money MinimumNotional { get; }

    public EconomicInstrumentRules(Price tickSize, Quantity quantityStep, Quantity minimumQuantity,
        Money minimumNotional)
    {
        ArgumentNullException.ThrowIfNull(tickSize);
        ArgumentNullException.ThrowIfNull(quantityStep);
        ArgumentNullException.ThrowIfNull(minimumQuantity);
        ArgumentNullException.ThrowIfNull(minimumNotional);
        if (tickSize.Value <= 0m || quantityStep.Value <= 0m || minimumQuantity.Value <= 0m
            || minimumNotional.Amount <= 0m)
            throw new ArgumentException("Tick, quantity, and minimum-notional rules must be positive.");
        TickSize = tickSize;
        QuantityStep = quantityStep;
        MinimumQuantity = minimumQuantity;
        MinimumNotional = minimumNotional;
    }
}

public sealed record EconomicCostPolicy
{
    public string Version { get; }
    public EconomicSpreadSource SpreadSource { get; }
    public decimal? ScenarioBidAskSpread { get; }
    public decimal? AdverseSlippagePerUnit { get; }
    public decimal? MakerFeeRate { get; }
    public decimal? TakerFeeRate { get; }

    public EconomicCostPolicy(string version, EconomicSpreadSource spreadSource,
        decimal? scenarioBidAskSpread, decimal? adverseSlippagePerUnit,
        decimal? makerFeeRate, decimal? takerFeeRate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (!Enum.IsDefined(spreadSource)) throw new ArgumentOutOfRangeException(nameof(spreadSource));
        RequireNonNegative(scenarioBidAskSpread, nameof(scenarioBidAskSpread));
        RequireNonNegative(adverseSlippagePerUnit, nameof(adverseSlippagePerUnit));
        RequireNonNegative(makerFeeRate, nameof(makerFeeRate));
        RequireNonNegative(takerFeeRate, nameof(takerFeeRate));
        if (spreadSource == EconomicSpreadSource.ScenarioAssumption && scenarioBidAskSpread is null)
            throw new ArgumentException("A scenario spread is required for ScenarioAssumption.", nameof(scenarioBidAskSpread));
        if (spreadSource == EconomicSpreadSource.ObservedBook && scenarioBidAskSpread is not null)
            throw new ArgumentException("ObservedBook cannot carry a scenario spread.", nameof(scenarioBidAskSpread));
        Version = version;
        SpreadSource = spreadSource;
        ScenarioBidAskSpread = scenarioBidAskSpread;
        AdverseSlippagePerUnit = adverseSlippagePerUnit;
        MakerFeeRate = makerFeeRate;
        TakerFeeRate = takerFeeRate;
    }

    private static void RequireNonNegative(decimal? value, string name)
    {
        if (value < 0m) throw new ArgumentOutOfRangeException(name, value, "A cost rate cannot be negative.");
    }
}

public sealed record EconomicFundingPolicy
{
    public EconomicFundingMode Mode { get; }
    public UtcTimestamp? CoverageStart { get; }
    public UtcTimestamp? CoverageEndExclusive { get; }

    public EconomicFundingPolicy(EconomicFundingMode mode, UtcTimestamp? coverageStart = null, UtcTimestamp? coverageEndExclusive = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if ((coverageStart is null) != (coverageEndExclusive is null)
            || coverageStart is not null && coverageStart.Value >= coverageEndExclusive!.Value)
            throw new ArgumentException("Funding coverage must be an explicit increasing interval.");
        CoverageStart = coverageStart;
        CoverageEndExclusive = coverageEndExclusive;
        Mode = mode;
    }
}

public sealed record EconomicExecutionPolicy
{
    public EconomicOrderType OrderType { get; }
    public EconomicLiquidity Liquidity { get; }
    public Price? LimitPrice { get; }
    public decimal FillParticipation { get; }
    public TimeSpan EventTimeLatency { get; }

    public EconomicExecutionPolicy(EconomicOrderType orderType, EconomicLiquidity liquidity,
        Price? limitPrice, decimal fillParticipation, TimeSpan eventTimeLatency)
    {
        if (!Enum.IsDefined(orderType)) throw new ArgumentOutOfRangeException(nameof(orderType));
        if (!Enum.IsDefined(liquidity)) throw new ArgumentOutOfRangeException(nameof(liquidity));
        if (orderType == EconomicOrderType.Market && liquidity != EconomicLiquidity.Taker)
            throw new ArgumentException("Market orders must be modeled as taker liquidity.", nameof(liquidity));
        if ((orderType == EconomicOrderType.Limit) != (limitPrice is not null))
            throw new ArgumentException("Limit orders require exactly one limit price.", nameof(limitPrice));
        if (fillParticipation <= 0m || fillParticipation > 1m)
            throw new ArgumentOutOfRangeException(nameof(fillParticipation));
        if (orderType == EconomicOrderType.Market && fillParticipation != 1m)
            throw new ArgumentException("Market fills must use full participation.", nameof(fillParticipation));
        ArgumentOutOfRangeException.ThrowIfLessThan(eventTimeLatency, TimeSpan.Zero);
        OrderType = orderType;
        Liquidity = liquidity;
        LimitPrice = limitPrice;
        FillParticipation = fillParticipation;
        EventTimeLatency = eventTimeLatency;
    }
}

public sealed record EconomicReplayLimits
{
    public int MaximumObservations { get; }
    public int MaximumCandidates { get; }
    public int MaximumFillsPerPosition { get; }

    public EconomicReplayLimits(int maximumObservations, int maximumCandidates, int maximumFillsPerPosition)
    {
        if (maximumObservations <= 0 || maximumCandidates <= 0 || maximumFillsPerPosition <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumObservations), "Replay limits must be positive.");
        if (maximumObservations > 1_000_000 || maximumCandidates > 100_000 || maximumFillsPerPosition > 100_000)
            throw new ArgumentOutOfRangeException(nameof(maximumObservations), "Replay limits exceed the bounded model budget.");
        MaximumObservations = maximumObservations;
        MaximumCandidates = maximumCandidates;
        MaximumFillsPerPosition = maximumFillsPerPosition;
    }

    public static EconomicReplayLimits Default { get; } = new(100_000, 10_000, 10_000);
}

public sealed record EconomicReplayPolicy
{
    public int FormatVersion { get; }
    public string DatasetId { get; }
    public string PolicyId { get; }
    public string Version { get; }
    public Money InitialCash { get; }
    public Money MaximumGrossNotional { get; }
    public int MaximumConcurrentPositions { get; }
    public Money MaximumLoss { get; }
    public Money MaximumDrawdown { get; }
    public EconomicInstrumentRules InstrumentRules { get; }
    public EconomicCostPolicy Costs { get; }
    public EconomicFundingPolicy Funding { get; }
    public EconomicSameTimestampOrdering SameTimestampOrdering { get; }
    public EconomicReplayLimits Limits { get; }

    public EconomicReplayPolicy(string datasetId, string policyId, string version, Money initialCash,
        Money maximumGrossNotional, int maximumConcurrentPositions, Money maximumLoss,
        Money maximumDrawdown, EconomicInstrumentRules instrumentRules, EconomicCostPolicy costs,
        EconomicFundingPolicy funding, EconomicSameTimestampOrdering sameTimestampOrdering,
        EconomicReplayLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetId);
        ArgumentException.ThrowIfNullOrWhiteSpace(policyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(initialCash);
        ArgumentNullException.ThrowIfNull(maximumGrossNotional);
        ArgumentNullException.ThrowIfNull(maximumLoss);
        ArgumentNullException.ThrowIfNull(maximumDrawdown);
        ArgumentNullException.ThrowIfNull(instrumentRules);
        ArgumentNullException.ThrowIfNull(costs);
        ArgumentNullException.ThrowIfNull(funding);
        if (initialCash.Amount <= 0m || maximumGrossNotional.Amount <= 0m
            || maximumLoss.Amount < 0m || maximumDrawdown.Amount < 0m)
            throw new ArgumentException("Portfolio cash and limits are invalid.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumConcurrentPositions);
        RequireCurrency(initialCash.Currency, maximumGrossNotional.Currency, nameof(maximumGrossNotional));
        RequireCurrency(initialCash.Currency, maximumLoss.Currency, nameof(maximumLoss));
        RequireCurrency(initialCash.Currency, maximumDrawdown.Currency, nameof(maximumDrawdown));
        RequireCurrency(initialCash.Currency, instrumentRules.MinimumNotional.Currency, "minimumNotional");
        if (!Enum.IsDefined(sameTimestampOrdering)) throw new ArgumentOutOfRangeException(nameof(sameTimestampOrdering));
        FormatVersion = ModeledEconomicReplayContract.CurrentFormatVersion;
        DatasetId = datasetId;
        PolicyId = policyId;
        Version = version;
        InitialCash = initialCash;
        MaximumGrossNotional = maximumGrossNotional;
        MaximumConcurrentPositions = maximumConcurrentPositions;
        MaximumLoss = maximumLoss;
        MaximumDrawdown = maximumDrawdown;
        InstrumentRules = instrumentRules;
        Costs = costs;
        Funding = funding;
        SameTimestampOrdering = sameTimestampOrdering;
        Limits = limits ?? EconomicReplayLimits.Default;
    }

    private static void RequireCurrency(string expected, string actual, string name)
    {
        if (!StringComparer.Ordinal.Equals(expected, actual))
            throw new ArgumentException("Portfolio monetary values must use one currency.", name);
    }
}

public sealed record EconomicPositionRequest
{
    public int FormatVersion { get; }
    public string PositionId { get; }
    public InstrumentId InstrumentId { get; }
    public Direction Direction { get; }
    public UtcTimestamp DecisionTime { get; }
    public long StableSequence { get; }
    public Quantity RequestedQuantity { get; }
    public Price ReferenceEntryPrice { get; }
    public Price StopPrice { get; }
    public Price? TargetPrice { get; }
    public EconomicExecutionPolicy Entry { get; }
    public EconomicExecutionPolicy Target { get; }
    public EconomicExecutionPolicy Stop { get; }
    public EconomicManagementPolicy Management { get; }

    public EconomicPositionRequest(string positionId, InstrumentId instrumentId, Direction direction,
        UtcTimestamp decisionTime, long stableSequence, Quantity requestedQuantity,
        Price referenceEntryPrice, Price stopPrice, Price? targetPrice,
        EconomicExecutionPolicy entry, EconomicExecutionPolicy target, EconomicExecutionPolicy stop,
        EconomicManagementPolicy management)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(positionId);
        ArgumentNullException.ThrowIfNull(instrumentId);
        if (!Enum.IsDefined(direction)) throw new ArgumentOutOfRangeException(nameof(direction));
        ArgumentNullException.ThrowIfNull(decisionTime);
        ArgumentOutOfRangeException.ThrowIfNegative(stableSequence);
        ArgumentNullException.ThrowIfNull(requestedQuantity);
        ArgumentNullException.ThrowIfNull(referenceEntryPrice);
        ArgumentNullException.ThrowIfNull(stopPrice);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(stop);
        ArgumentNullException.ThrowIfNull(management);
        if (requestedQuantity.Value <= 0m) throw new ArgumentOutOfRangeException(nameof(requestedQuantity));
        if (!IsProtectiveGeometry(direction, referenceEntryPrice.Value, stopPrice.Value, targetPrice?.Value))
            throw new ArgumentException("Reference entry, stop, and target geometry is invalid.");
        if (targetPrice is not null && target.OrderType == EconomicOrderType.Limit
            && target.LimitPrice!.Value != targetPrice.Value)
            throw new ArgumentException("The target limit price must match the target level.", nameof(target));
        if (stop.OrderType == EconomicOrderType.Limit
            && stop.LimitPrice!.Value != stopPrice.Value)
            throw new ArgumentException("The stop limit price must match the stop level.", nameof(stop));
        FormatVersion = ModeledEconomicReplayContract.CurrentFormatVersion;
        PositionId = positionId;
        InstrumentId = instrumentId;
        Direction = direction;
        DecisionTime = decisionTime;
        StableSequence = stableSequence;
        RequestedQuantity = requestedQuantity;
        ReferenceEntryPrice = referenceEntryPrice;
        StopPrice = stopPrice;
        TargetPrice = targetPrice;
        Stop = stop;
        Management = management;
        Entry = entry;
        Target = target;
    }

    private static bool IsProtectiveGeometry(Direction direction, decimal entry, decimal stop, decimal? target) =>
        direction == Direction.Long
            ? stop < entry && (target is null || target > entry)
            : stop > entry && (target is null || target < entry);
}

public abstract record EconomicReplayObservation
{
    public int FormatVersion { get; }
    public string ObservationId { get; }
    public InstrumentId InstrumentId { get; }
    public UtcTimestamp EventTime { get; }
    public UtcTimestamp AvailableAt { get; }
    public long StableSequence { get; }
    public abstract EconomicObservationKind Kind { get; }
    public abstract Price? MarkPrice { get; }
    public abstract Price? Bid { get; }
    public abstract Price? Ask { get; }

    protected EconomicReplayObservation(string observationId, InstrumentId instrumentId,
        UtcTimestamp eventTime, UtcTimestamp availableAt, long stableSequence)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(observationId);
        ArgumentNullException.ThrowIfNull(instrumentId);
        ArgumentNullException.ThrowIfNull(eventTime);
        ArgumentNullException.ThrowIfNull(availableAt);
        if (availableAt.Value < eventTime.Value) throw new ArgumentException("Availability cannot precede event time.");
        ArgumentOutOfRangeException.ThrowIfNegative(stableSequence);
        FormatVersion = ModeledEconomicReplayContract.CurrentFormatVersion;
        ObservationId = observationId;
        InstrumentId = instrumentId;
        EventTime = eventTime;
        AvailableAt = availableAt;
        StableSequence = stableSequence;
    }
}

public sealed record EconomicTradeObservation : EconomicReplayObservation
{
    public Price Price { get; }
    public Quantity Quantity { get; }
    public override EconomicObservationKind Kind => EconomicObservationKind.Trade;
    public override Price MarkPrice => Price;
    public override Price? Bid { get; }
    public override Price? Ask { get; }

    public EconomicTradeObservation(string observationId, InstrumentId instrumentId, UtcTimestamp eventTime,
        UtcTimestamp availableAt, long stableSequence, Price price, Quantity quantity,
        Price? bid = null, Price? ask = null)
        : base(observationId, instrumentId, eventTime, availableAt, stableSequence)
    {
        ArgumentNullException.ThrowIfNull(price);
        ArgumentNullException.ThrowIfNull(quantity);
        if (quantity.Value <= 0m) throw new ArgumentOutOfRangeException(nameof(quantity));
        ValidateBook(bid, ask);
        Price = price;
        Quantity = quantity;
        Bid = bid;
        Ask = ask;
    }

    private static void ValidateBook(Price? bid, Price? ask)
    {
        if (bid is null != (ask is null) || bid is not null && bid.Value >= ask!.Value)
            throw new ArgumentException("Bid and ask must be supplied together with bid below ask.");
    }
}

public sealed record EconomicBarObservation : EconomicReplayObservation
{
    public UtcTimestamp OpenTime { get; }
    public Price Open { get; }
    public Price High { get; }
    public Price Low { get; }
    public Price Close { get; }
    public override EconomicObservationKind Kind => EconomicObservationKind.Bar;
    public override Price MarkPrice => Close;
    public override Price? Bid { get; }
    public override Price? Ask { get; }
    public bool HasCompleteTradeCoverage { get; }

    public EconomicBarObservation(string observationId, InstrumentId instrumentId, UtcTimestamp openTime,
        UtcTimestamp closeTime, UtcTimestamp availableAt, long stableSequence, Price open, Price high,
        Price low, Price close, Price? bid = null, Price? ask = null, bool hasCompleteTradeCoverage = false)
        : base(observationId, instrumentId, closeTime, availableAt, stableSequence)
    {
        ArgumentNullException.ThrowIfNull(openTime);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(high);
        ArgumentNullException.ThrowIfNull(low);
        ArgumentNullException.ThrowIfNull(close);
        if (openTime.Value >= closeTime.Value || low.Value > high.Value
            || open.Value < low.Value || open.Value > high.Value
            || close.Value < low.Value || close.Value > high.Value)
            throw new ArgumentException("OHLC geometry is invalid.");
        if (bid is null != (ask is null) || bid is not null && bid.Value >= ask!.Value)
            throw new ArgumentException("Bid and ask must be supplied together with bid below ask.");
        OpenTime = openTime;
        Open = open;
        High = high;
        Low = low;
        Close = close;
        Bid = bid;
        Ask = ask;
        HasCompleteTradeCoverage = hasCompleteTradeCoverage;
    }
}

public sealed record EconomicFundingObservation : EconomicReplayObservation
{
    public decimal Rate { get; }
    public Price FundingMarkPrice { get; }
    public override EconomicObservationKind Kind => EconomicObservationKind.Funding;
    public override Price MarkPrice => FundingMarkPrice;
    public override Price? Bid => null;
    public override Price? Ask => null;

    public EconomicFundingObservation(string observationId, InstrumentId instrumentId, UtcTimestamp eventTime,
        UtcTimestamp availableAt, long stableSequence, decimal rate, Price fundingMarkPrice)
        : base(observationId, instrumentId, eventTime, availableAt, stableSequence)
    {
        ArgumentNullException.ThrowIfNull(fundingMarkPrice);
        FundingMarkPrice = fundingMarkPrice;
        Rate = rate;
    }
}

public sealed record EconomicCostAttribution
{
    public decimal Fees { get; }
    public decimal Spread { get; }
    public decimal AdverseSlippage { get; }
    public decimal Funding { get; }
    public decimal Total => checked(Fees + Spread + AdverseSlippage + Funding);

    public EconomicCostAttribution(decimal fees, decimal spread, decimal adverseSlippage, decimal funding)
    {
        if (fees < 0m || spread < 0m || adverseSlippage < 0m)
            throw new ArgumentOutOfRangeException(nameof(fees), "Execution costs cannot be negative.");
        Fees = fees;
        Spread = spread;
        AdverseSlippage = adverseSlippage;
        Funding = funding;
    }

    public static EconomicCostAttribution Zero { get; } = new(0m, 0m, 0m, 0m);
}

public sealed record ModeledEconomicFill
{
    public string FillId { get; }
    public string PositionId { get; }
    public EconomicFillRole Role { get; }
    public EconomicOrderType OrderType { get; }
    public EconomicLiquidity Liquidity { get; }
    public Quantity Quantity { get; }
    public Price ReferencePrice { get; }
    public Price ExecutionPrice { get; }
    public Money Notional { get; }
    public Money Fee { get; }
    public Money SpreadCost { get; }
    public Money AdverseSlippageCost { get; }
    public UtcTimestamp FilledAt { get; }
    public string SourceObservationId { get; }
    public long StableSequence { get; }

    internal ModeledEconomicFill(string fillId, string positionId, EconomicFillRole role,
        EconomicExecutionPolicy policy, decimal quantity, decimal referencePrice, decimal executionPrice,
        decimal fee, decimal spread, decimal slippage, string currency, EconomicReplayObservation source,
        UtcTimestamp? filledAt = null)
    {
        FillId = fillId;
        PositionId = positionId;
        Role = role;
        OrderType = policy.OrderType;
        Liquidity = policy.Liquidity;
        Quantity = new Quantity(quantity);
        ReferencePrice = new Price(referencePrice);
        ExecutionPrice = new Price(executionPrice);
        Notional = new Money(checked(executionPrice * quantity), currency);
        Fee = new Money(fee, currency);
        SpreadCost = new Money(spread, currency);
        AdverseSlippageCost = new Money(slippage, currency);
        FilledAt = filledAt ?? source.EventTime;
        SourceObservationId = source.ObservationId;
        StableSequence = source.StableSequence;
    }
}

public enum EconomicLedgerEntryKind { Fill, Funding }

public sealed record EconomicLedgerEntry
{
    public string EntryId { get; }
    public string PositionId { get; }
    public EconomicLedgerEntryKind Kind { get; }
    public UtcTimestamp At { get; }
    public decimal GrossPnl { get; }
    public EconomicCostAttribution Costs { get; }
    public decimal NetCashFlow { get; }
    public string SourceObservationId { get; }

    internal EconomicLedgerEntry(string entryId, string positionId, EconomicLedgerEntryKind kind,
        UtcTimestamp at, decimal grossPnl, EconomicCostAttribution costs, decimal netCashFlow,
        string sourceObservationId)
    {
        EntryId = entryId;
        PositionId = positionId;
        Kind = kind;
        At = at;
        GrossPnl = grossPnl;
        Costs = costs;
        NetCashFlow = netCashFlow;
        SourceObservationId = sourceObservationId;
    }
}

public sealed record EconomicStopAmendment(string SourceObservationId, UtcTimestamp EvidenceAvailableAt,
    UtcTimestamp EffectiveAt, decimal PreviousStop, decimal NextStop);

public sealed record ModeledEconomicPositionResult
{
    public string PositionId { get; }
    public EconomicPositionState State { get; }
    public Quantity RequestedQuantity { get; }
    public Quantity ModeledQuantity { get; }
    public Quantity OpenQuantity { get; }
    public IReadOnlyList<ModeledEconomicFill> Fills { get; }
    public IReadOnlyList<EconomicStopAmendment> StopAmendments { get; }
    public decimal? GrossPnl { get; }
    public EconomicCostAttribution Costs { get; }
    public EconomicNetValue ModeledNet { get; }
    public EconomicNetValue ActualHistoricalNet { get; }
    public UtcTimestamp? EnteredAt { get; }
    public UtcTimestamp? ExitedAt { get; }
    public string Reason { get; }

    internal ModeledEconomicPositionResult(string positionId, EconomicPositionState state,
        decimal requestedQuantity, decimal modeledQuantity, decimal openQuantity,
        IReadOnlyList<ModeledEconomicFill> fills, decimal? grossPnl, EconomicCostAttribution costs,
        EconomicNetValue modeledNet, string reason, UtcTimestamp? enteredAt, UtcTimestamp? exitedAt,
        IReadOnlyList<EconomicStopAmendment> stopAmendments)
    {
        PositionId = positionId;
        State = state;
        RequestedQuantity = new Quantity(requestedQuantity);
        ModeledQuantity = new Quantity(modeledQuantity);
        OpenQuantity = new Quantity(openQuantity);
        Fills = fills;
        GrossPnl = grossPnl;
        Costs = costs;
        ModeledNet = modeledNet;
        ActualHistoricalNet = EconomicNetValue.Unknown("actual-execution-costs-not-observed");
        Reason = reason;
        EnteredAt = enteredAt;
        ExitedAt = exitedAt;
        StopAmendments = stopAmendments;
    }
}

public sealed record EconomicPortfolioSample
{
    public string ObservationId { get; }
    public UtcTimestamp At { get; }
    public long StableSequence { get; }
    public Money Cash { get; }
    public Money ReservedNotional { get; }
    public Money Equity { get; }
    public Money GrossExposure { get; }
    public Money NetExposure { get; }
    public Money Drawdown { get; }
    public int OpenPositions { get; }

    internal EconomicPortfolioSample(string observationId, EconomicReplayObservation observation,
        decimal cash, decimal reserved, decimal equity, decimal grossExposure, decimal netExposure,
        decimal drawdown, int openPositions, string currency)
    {
        ObservationId = observationId;
        At = observation.AvailableAt;
        StableSequence = observation.StableSequence;
        Cash = new Money(cash, currency);
        ReservedNotional = new Money(reserved, currency);
        Equity = new Money(equity, currency);
        GrossExposure = new Money(grossExposure, currency);
        NetExposure = new Money(netExposure, currency);
        Drawdown = new Money(drawdown, currency);
        OpenPositions = openPositions;
    }
}

public sealed record ModeledEconomicReplayResult
{
    public int FormatVersion { get; }
    public string ModelVersion { get; }
    public string DatasetId { get; }
    public string PolicyId { get; }
    public bool AutomaticExecutionAllowed { get; }
    public IReadOnlyList<ModeledEconomicPositionResult> Positions { get; }
    public IReadOnlyList<EconomicLedgerEntry> Ledger { get; }
    public IReadOnlyList<EconomicPortfolioSample> PortfolioSamples { get; }
    public EconomicNetValue ModeledNet { get; }
    public EconomicNetValue ActualHistoricalNet { get; }
    public Money FinalCash { get; }
    public Money FinalEquity { get; }
    public Money MaximumDrawdown { get; }
    public IReadOnlyList<string> Diagnostics { get; }

    internal ModeledEconomicReplayResult(EconomicReplayPolicy policy,
        IReadOnlyList<ModeledEconomicPositionResult> positions,
        IReadOnlyList<EconomicLedgerEntry> ledger,
        IReadOnlyList<EconomicPortfolioSample> samples, EconomicNetValue modeledNet,
        decimal finalCash, decimal finalEquity, decimal maximumDrawdown,
        IReadOnlyList<string> diagnostics)
    {
        FormatVersion = policy.FormatVersion;
        ModelVersion = ModeledEconomicReplayContract.CurrentModelVersion;
        DatasetId = policy.DatasetId;
        PolicyId = policy.PolicyId;
        Positions = positions;
        Ledger = ledger;
        PortfolioSamples = samples;
        ModeledNet = modeledNet;
        ActualHistoricalNet = EconomicNetValue.Unknown("actual-historical-costs-and-fills-unknown");
        FinalCash = new Money(finalCash, policy.InitialCash.Currency);
        FinalEquity = new Money(finalEquity, policy.InitialCash.Currency);
        MaximumDrawdown = new Money(maximumDrawdown, policy.InitialCash.Currency);
        Diagnostics = diagnostics;
    }
}

public static class EconomicQuantizer
{
    public static decimal FloorQuantity(decimal value, EconomicInstrumentRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return ResearchSymbolFilters.FloorQuantity(value, rules.QuantityStep.Value);
    }

    public static decimal ConservativePrice(Direction direction, EconomicFillRole role,
        decimal value, EconomicInstrumentRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        return ResearchSymbolFilters.ConservativePrice(direction, MapRole(role), value, rules.TickSize.Value);
    }

    internal static bool IsBuy(Direction direction, EconomicFillRole role) =>
        ResearchSymbolFilters.IsBuySide(direction, MapRole(role));

    private static ResearchFillRole MapRole(EconomicFillRole role) => role switch
    {
        EconomicFillRole.Entry => ResearchFillRole.Entry,
        EconomicFillRole.Target => ResearchFillRole.Target,
        EconomicFillRole.Stop => ResearchFillRole.Stop,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unsupported economic fill role.")
    };
}
