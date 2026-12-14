using TradingBot.Core;

namespace TradingBot.Backtesting;

public enum ResearchNetOutcomeState
{
    Closed,
    Censored,
    Ambiguous,
    Rejected,
    MissingPath,
    Unknown
}

public sealed record ResearchNetCostBreakdown
{
    public decimal Fees { get; }

    public decimal Spread { get; }

    public decimal Slippage { get; }

    public decimal Funding { get; }

    public decimal Total => checked(Fees + Spread + Slippage + Funding);

    public ResearchNetCostBreakdown(decimal fees, decimal spread, decimal slippage, decimal funding)
    {
        if (fees < 0m || spread < 0m || slippage < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(fees),
                "Fees, spread, and slippage costs cannot be negative.");
        }

        Fees = fees;
        Spread = spread;
        Slippage = slippage;
        Funding = funding;
    }

    public static ResearchNetCostBreakdown Zero { get; } = new(0m, 0m, 0m, 0m);
}

public sealed record ResearchNetHoldingOutcome(
    string PolicyVersion,
    string CostProfileVersion,
    decimal StressMultiplier,
    ResearchNetOutcomeState State,
    UtcTimestamp? EnteredAtUtc,
    UtcTimestamp? ExitedAtUtc,
    decimal? Quantity,
    decimal? EntryReference,
    decimal? EntryFillPrice,
    decimal? InitialQuantizedStop,
    decimal? LastStop,
    decimal? TargetPrice,
    decimal? EntryNotional,
    decimal? GrossQuotePnl,
    ResearchNetCostBreakdown Costs,
    decimal? NetQuotePnl,
    decimal? NetReturnOnNotional,
    decimal? NetReturnPercent,
    decimal? GrossReturnPercent,
    decimal? NetRMultiple,
    bool IntrabarCollisionOccurred,
    int FundingEventsApplied,
    string FundingAccrualBasis,
    string? VenueFilterSourceBasis,
    decimal? MaximumAdversePercent,
    decimal? MaximumFavorablePercent,
    decimal? DurationHours,
    string Reason)
{
    public bool ActualExecutionObserved { get; }
}

/// <summary>
/// Deterministic, research-only net-PnL holding evaluator.
/// Applies conservative tick/step/minNotional quantization, causal ATR volatility-scaled slippage,
/// role-specific taker/maker fees (maker strict-through), historical funding on close proxy,
/// and configurable pessimistic SL/TP intrabar collision resolution.
/// </summary>
public static class SignalNetHoldingEvaluator
{
    private readonly record struct ExitLeg(decimal Quantity, UtcTimestamp FilledAt);

    public static decimal?[] ComputeCausalRmaAtr(IReadOnlyList<ScreenerBar> bars, int period = 14)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(period);
        decimal?[] result = new decimal?[bars.Count];
        if (bars.Count == 0)
        {
            return result;
        }

        int segmentCount = 0;
        decimal seedSum = 0m;
        decimal previousRma = 0m;

        for (int index = 0; index < bars.Count; index++)
        {
            ScreenerBar current = bars[index];
            bool contiguous = index > 0
                && current.InstrumentId == bars[index - 1].InstrumentId
                && bars[index - 1].CloseTime.Value == current.Bar.OpenTime.Value
                && (current.CloseTime.Value - current.Bar.OpenTime.Value)
                    == (bars[index - 1].CloseTime.Value - bars[index - 1].Bar.OpenTime.Value);

            if (!contiguous)
            {
                segmentCount = 0;
                seedSum = 0m;
                previousRma = 0m;
            }

            decimal prevClose = contiguous ? bars[index - 1].Close.Value : current.Close.Value;
            decimal highLow = checked(current.Bar.High.Value - current.Bar.Low.Value);
            decimal highGap = Math.Abs(checked(current.Bar.High.Value - prevClose));
            decimal lowGap = Math.Abs(checked(current.Bar.Low.Value - prevClose));
            decimal tr = Math.Max(highLow, Math.Max(highGap, lowGap));

            if (segmentCount < period)
            {
                seedSum = checked(seedSum + tr);
                segmentCount++;
                if (segmentCount == period)
                {
                    previousRma = checked(seedSum / period);
                    result[index] = previousRma;
                }
            }
            else
            {
                previousRma = checked(previousRma + checked((tr - previousRma) / period));
                result[index] = previousRma;
            }
        }

        return result;
    }

    public static ResearchNetHoldingOutcome Evaluate(
        Direction direction,
        UtcTimestamp confirmedAt,
        decimal initialStop,
        decimal? target,
        IReadOnlyList<ScreenerBar> bars,
        IReadOnlyList<decimal?> causalAtrByBarIndex,
        ResearchHoldingPolicy policy,
        ResearchExecutionCostProfile costProfile,
        ResearchSymbolFilters? symbolFilters,
        ResearchSizingPolicy sizingPolicy,
        ResearchFundingSeries? fundingSeries,
        IntrabarCollisionPolicy collisionPolicy)
    {
        ArgumentNullException.ThrowIfNull(confirmedAt);
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(causalAtrByBarIndex);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(costProfile);
        ArgumentNullException.ThrowIfNull(sizingPolicy);
        BacktestingContractGuard.RequireDefined(direction, nameof(direction));
        BacktestingContractGuard.RequireDefined(policy.Exit, nameof(policy));
        BacktestingContractGuard.RequireDefined(collisionPolicy, nameof(collisionPolicy));

        if (causalAtrByBarIndex.Count != bars.Count)
        {
            throw new ArgumentException("Causal ATR series length must match bar series length.",
                nameof(causalAtrByBarIndex));
        }

        if (string.IsNullOrWhiteSpace(policy.Version) || policy.MaximumHold <= TimeSpan.Zero
            || policy.PartialFraction is <= 0m or >= 1m)
        {
            throw new ArgumentException("Explicit valid holding policy required.", nameof(policy));
        }

        bool longSide = direction == Direction.Long;
        string? filterBasis = symbolFilters?.SourceBasis;
        decimal? mae = null, mfe = null;
        UtcTimestamp? entered = null, exited = null;
        decimal? entryRef = null, entryFill = null, initialQuantizedStop = null, stop = null, activeTarget = null;
        decimal? qty = null, entryNotional = null;
        bool intrabarCollision = false;

        int first = -1;
        for (int i = 0; i < bars.Count; i++)
        {
            if (bars[i].Bar.OpenTime.Value >= confirmedAt.Value)
            {
                first = i;
                break;
            }
        }

        if (first < 0)
        {
            return Incomplete(ResearchNetOutcomeState.Censored, "no-next-open");
        }

        ScreenerBar opening = bars[first];
        if (opening.Bar.OpenTime.Value != confirmedAt.Value)
        {
            return Incomplete(ResearchNetOutcomeState.MissingPath,
                "immediate-next-open-missing-under-zero-modeled-latency");
        }

        if (symbolFilters is null)
        {
            return Incomplete(ResearchNetOutcomeState.Unknown, "venue-filters-unavailable");
        }

        decimal? entryCausalAtr = first > 0 && bars[first - 1].CloseTime.Value == confirmedAt.Value
            ? causalAtrByBarIndex[first - 1]
            : null;

        entryRef = opening.Bar.Open.Value;
        entered = opening.Bar.OpenTime;

        var entryVarRates = costProfile.VariableExecutionRatesFor(
            ResearchFillRole.Entry, entryCausalAtr, entryRef.Value);
        if (entryVarRates is null)
        {
            return Incomplete(ResearchNetOutcomeState.Unknown, "entry-causal-atr-unavailable");
        }

        if (initialStop <= 0m)
        {
            return Incomplete(ResearchNetOutcomeState.Rejected, "invalid-initial-stop");
        }

        decimal entrySpreadPrice = checked(entryRef.Value * entryVarRates.Value.HalfSpreadRate);
        decimal entrySlipRaw = checked(entryRef.Value * entryVarRates.Value.SlippageRate);
        decimal entryAdverseSign = longSide ? 1m : -1m;
        decimal rawEntryFill = checked(entryRef.Value + entryAdverseSign * (entrySpreadPrice + entrySlipRaw));
        if (rawEntryFill <= 0m)
        {
            return Incomplete(ResearchNetOutcomeState.Rejected, "entry-execution-price-nonpositive");
        }

        entryFill = symbolFilters.ConservativePrice(direction, ResearchFillRole.Entry, rawEntryFill);
        decimal entrySlipActual = Math.Max(0m, checked(entryAdverseSign * (entryFill.Value - entryRef.Value) - entrySpreadPrice));

        stop = symbolFilters.ConservativePrice(direction, ResearchFillRole.Stop, initialStop);
        initialQuantizedStop = stop;
        activeTarget = target is { } rawTarget && rawTarget > 0m
            ? symbolFilters.ConservativePrice(direction, ResearchFillRole.Target, rawTarget)
            : null;

        if (Signed(entryRef.Value - stop.Value) <= 0m
            || Signed(entryFill.Value - stop.Value) <= 0m
            || (activeTarget is { } goal && (Signed(goal - entryRef.Value) <= 0m || Signed(goal - entryFill.Value) <= 0m)))
        {
            return Incomplete(ResearchNetOutcomeState.Rejected, "quantized-next-open-invalidates-geometry");
        }

        if (policy.Exit is ResearchHoldingExit.FixedTarget or ResearchHoldingExit.PartialTargetTrailing13
            && activeTarget is null)
        {
            return Incomplete(ResearchNetOutcomeState.Rejected, "fixed-structural-target-unavailable");
        }

        decimal entryFeeRate = costProfile.FeeRateFor(ResearchFillRole.Entry);
        decimal stopFeeRate = costProfile.FeeRateFor(ResearchFillRole.Stop);
        var plannedStopVarRates = costProfile.VariableExecutionRatesFor(
            ResearchFillRole.Stop, entryCausalAtr, stop.Value);
        decimal plannedStopSlippagePerUnit = plannedStopVarRates is { } stopRates
            ? checked(stop.Value * (stopRates.HalfSpreadRate + stopRates.SlippageRate))
            : 0m;
        decimal plannedFeePerUnit = checked(entryFill.Value * entryFeeRate + stop.Value * stopFeeRate);

        RiskMathResult riskResult;
        try
        {
            riskResult = new LinearPerpetualRiskMathCalculator().Calculate(new RiskMathInput(
                opening.InstrumentId,
                direction,
                new Money(sizingPolicy.InitialEquityUsdt, sizingPolicy.Currency),
                sizingPolicy.PerTradeRiskFraction,
                new Price(entryFill.Value),
                new Price(stop.Value),
                new MoneyPerQuantityUnit(plannedFeePerUnit, sizingPolicy.Currency),
                new MoneyPerQuantityUnit(plannedStopSlippagePerUnit, sizingPolicy.Currency)));
        }
        catch (ArithmeticException)
        {
            return Incomplete(ResearchNetOutcomeState.Rejected, "risk-sizing-arithmetic-invalid");
        }

        decimal rawQty = riskResult.RawQuantity.Value;
        if (sizingPolicy.MaximumNotionalUsdt is { } maxNotional)
        {
            rawQty = Math.Min(rawQty, maxNotional / entryFill.Value);
        }

        qty = symbolFilters.FloorQuantity(rawQty);
        if (!symbolFilters.MeetsMinimums(qty.Value, entryFill.Value))
        {
            return Incomplete(ResearchNetOutcomeState.Rejected, "quantity-or-notional-below-venue-minimum");
        }

        entryNotional = checked(qty.Value * entryFill.Value);
        decimal initialRiskQuote = checked(Math.Abs(entryFill.Value - stop.Value) * qty.Value);

        decimal totalFees = checked(entryNotional.Value * entryFeeRate);
        decimal totalSpread = checked(qty.Value * entrySpreadPrice);
        decimal totalSlippage = checked(qty.Value * entrySlipActual);
        decimal grossQuotePnl = 0m;
        decimal remainingQty = qty.Value;
        List<ExitLeg> exitLegs = [];

        UtcTimestamp? reverseAvailableAt = null;
        mae = 0m;
        mfe = 0m;

        for (int index = first; index < bars.Count; index++)
        {
            ScreenerBar bar = bars[index];
            if (bar.InstrumentId != opening.InstrumentId
                || bar.CloseTime.Value - bar.Bar.OpenTime.Value != opening.CloseTime.Value - opening.Bar.OpenTime.Value
                || (index > first && bars[index - 1].CloseTime.Value != bar.Bar.OpenTime.Value))
            {
                return Incomplete(ResearchNetOutcomeState.MissingPath, "gap-or-partition-change");
            }

            // Strictly causal exit ATR: last bar closed BEFORE this bar opened (never lookahead, never stale entry ATR)
            decimal? exitCausalAtr = index > 0 ? causalAtrByBarIndex[index - 1] : null;

            decimal openReturn = Signed(bar.Bar.Open.Value - entryRef.Value) / entryRef.Value * 100m;
            mae = decimal.Min(mae.Value, openReturn);
            mfe = decimal.Max(mfe.Value, openReturn);

            bool reverseAtThisOpen = reverseAvailableAt is not null
                && bar.Bar.OpenTime.Value >= reverseAvailableAt.Value;
            if (bar.Bar.OpenTime.Value >= entered.Value + policy.MaximumHold || reverseAtThisOpen)
            {
                exited = bar.Bar.OpenTime;
                return FinalizeClose(remainingQty, bar.Bar.Open.Value, ResearchFillRole.Stop,
                    exitCausalAtr, exited,
                    reverseAtThisOpen ? "reverse-55-next-open" : "declared-time-exit-next-open");
            }

            // Trailing stop update strictly from previous closed bar
            if (index > first
                && policy.Exit is ResearchHoldingExit.Trailing13 or ResearchHoldingExit.Trailing21
                    or ResearchHoldingExit.PartialTargetTrailing13)
            {
                int period = policy.Exit == ResearchHoldingExit.Trailing21 ? 21 : 13;
                ScreenerBar previous = bars[index - 1];
                (decimal? lower, decimal? upper) = DonchianFlowSignalEvaluator.PriorChannel(
                    bars, index, period, new(bar.Bar.OpenTime, previous.StableSequence));
                decimal? update = longSide ? lower : upper;
                if (update is > 0m)
                {
                    decimal quantizedUpdate = symbolFilters.ConservativePrice(direction, ResearchFillRole.Stop, update.Value);
                    stop = longSide
                        ? decimal.Max(stop.Value, quantizedUpdate)
                        : decimal.Min(stop.Value, quantizedUpdate);
                }
            }

            decimal open = bar.Bar.Open.Value;
            bool openStop = longSide ? open <= stop.Value : open >= stop.Value;
            if (openStop)
            {
                exited = bar.Bar.OpenTime;
                return FinalizeClose(remainingQty, open, ResearchFillRole.Stop,
                    exitCausalAtr, exited, "gap-through-stop-open-reference");
            }

            bool targetMaker = costProfile.LiquidityFor(ResearchFillRole.Target) == ResearchLiquidityRole.Maker;
            bool openTarget = activeTarget is { } tOpen
                && policy.Exit is ResearchHoldingExit.FixedTarget or ResearchHoldingExit.PartialTargetTrailing13
                && (targetMaker
                    ? (longSide ? open > tOpen : open < tOpen)
                    : (longSide ? open >= tOpen : open <= tOpen));
            if (openTarget)
            {
                if (policy.Exit == ResearchHoldingExit.FixedTarget)
                {
                    exited = bar.Bar.OpenTime;
                    return FinalizeClose(remainingQty, activeTarget!.Value, ResearchFillRole.Target,
                        exitCausalAtr, exited, "target-open-conservative-reference");
                }

                if (!TryApplyPartialOrClose(activeTarget!.Value, exitCausalAtr, bar.Bar.OpenTime,
                    out ResearchNetHoldingOutcome? earlyOutcome))
                {
                    return earlyOutcome!;
                }

                if (remainingQty == 0m)
                {
                    return earlyOutcome!;
                }
            }

            decimal adverse = Signed((longSide ? bar.Bar.Low.Value : bar.Bar.High.Value) - entryRef.Value) / entryRef.Value * 100m;
            decimal favorable = Signed((longSide ? bar.Bar.High.Value : bar.Bar.Low.Value) - entryRef.Value) / entryRef.Value * 100m;
            mae = decimal.Min(mae.Value, adverse);
            mfe = decimal.Max(mfe.Value, favorable);

            bool stopHit = longSide ? bar.Bar.Low.Value <= stop.Value : bar.Bar.High.Value >= stop.Value;
            bool targetHit = activeTarget is { } take
                && policy.Exit is ResearchHoldingExit.FixedTarget or ResearchHoldingExit.PartialTargetTrailing13
                && (targetMaker
                    ? (longSide ? bar.Bar.High.Value > take : bar.Bar.Low.Value < take)
                    : (longSide ? bar.Bar.High.Value >= take : bar.Bar.Low.Value <= take));

            if (stopHit && targetHit)
            {
                intrabarCollision = true;
                exited = bar.CloseTime;
                if (collisionPolicy == IntrabarCollisionPolicy.AmbiguousUnknown)
                {
                    return Incomplete(ResearchNetOutcomeState.Ambiguous, "same-bar-stop-target-order-unknown");
                }

                return FinalizeClose(remainingQty, stop.Value, ResearchFillRole.Stop,
                    exitCausalAtr, exited, "intrabar-collision-resolved-pessimistic-stop");
            }

            if (stopHit)
            {
                exited = bar.CloseTime;
                return FinalizeClose(remainingQty, stop.Value, ResearchFillRole.Stop,
                    exitCausalAtr, exited, "intrabar-stop-price-reference-time-bounded-by-bar");
            }

            if (targetHit)
            {
                if (policy.Exit == ResearchHoldingExit.FixedTarget)
                {
                    exited = bar.CloseTime;
                    return FinalizeClose(remainingQty, activeTarget!.Value, ResearchFillRole.Target,
                        exitCausalAtr, exited, "intrabar-target-price-reference-time-bounded-by-bar");
                }

                if (!TryApplyPartialOrClose(activeTarget!.Value, exitCausalAtr, bar.CloseTime,
                    out ResearchNetHoldingOutcome? partialOutcome))
                {
                    return partialOutcome!;
                }

                if (remainingQty == 0m)
                {
                    return partialOutcome!;
                }
            }

            if (policy.Exit == ResearchHoldingExit.Reverse55)
            {
                (decimal? lower, decimal? upper) = DonchianFlowSignalEvaluator.PriorChannel(
                    bars, index, 55, new(bar.ClosedValueAvailableAt, bar.StableSequence));
                if (longSide ? lower is { } l && bar.Bar.Low.Value < l : upper is { } u && bar.Bar.High.Value > u)
                {
                    reverseAvailableAt ??= bar.ClosedValueAvailableAt;
                }
            }
        }

        exited = bars[^1].CloseTime;
        return Incomplete(ResearchNetOutcomeState.Censored,
            remainingQty < qty.Value ? "partial-realization-with-open-remainder" : "follow-up-ended-before-exit");

        decimal Signed(decimal value) => longSide ? value : -value;

        bool TryExecuteExitLeg(decimal legQty, decimal referencePrice, ResearchFillRole role,
            decimal? causalAtr, UtcTimestamp filledAt, out string? failReason)
        {
            var varRates = costProfile.VariableExecutionRatesFor(role, causalAtr, referencePrice);
            if (varRates is null)
            {
                failReason = "exit-causal-atr-unavailable";
                return false;
            }

            decimal spreadPrice = checked(referencePrice * varRates.Value.HalfSpreadRate);
            decimal slipRaw = checked(referencePrice * varRates.Value.SlippageRate);
            // Exit adverse direction is opposite to entry: Long exits by selling (lower price), Short exits by buying (higher price)
            decimal exitAdverseSign = longSide ? -1m : 1m;
            decimal rawExitFill = checked(referencePrice + exitAdverseSign * (spreadPrice + slipRaw));
            if (rawExitFill <= 0m)
            {
                failReason = "exit-execution-price-nonpositive";
                return false;
            }

            decimal exitFill = symbolFilters!.ConservativePrice(direction, role, rawExitFill);
            decimal exitSlipActual = Math.Max(0m, checked(Signed(referencePrice - exitFill) - spreadPrice));
            decimal exitFee = checked(legQty * exitFill * costProfile.FeeRateFor(role));

            grossQuotePnl = checked(grossQuotePnl + checked(legQty * Signed(referencePrice - entryRef!.Value)));
            totalFees = checked(totalFees + exitFee);
            totalSpread = checked(totalSpread + checked(legQty * spreadPrice));
            totalSlippage = checked(totalSlippage + checked(legQty * exitSlipActual));
            remainingQty = checked(remainingQty - legQty);
            exitLegs.Add(new ExitLeg(legQty, filledAt));
            failReason = null;
            return true;
        }

        bool TryApplyPartialOrClose(decimal targetRef, decimal? causalAtr, UtcTimestamp filledAt,
            out ResearchNetHoldingOutcome? outcome)
        {
            decimal partialQty = symbolFilters!.FloorQuantity(checked(remainingQty * policy.PartialFraction));
            decimal remainder = checked(remainingQty - partialQty);
            if (partialQty < symbolFilters.MinQuantity || remainder < symbolFilters.MinQuantity)
            {
                exited = filledAt;
                outcome = FinalizeClose(remainingQty, targetRef, ResearchFillRole.Target,
                    causalAtr, filledAt, "partial-target-closed-full-due-to-step-minimum");
                return true;
            }

            if (!TryExecuteExitLeg(partialQty, targetRef, ResearchFillRole.Target, causalAtr, filledAt, out string? fail))
            {
                exited = filledAt;
                outcome = Incomplete(ResearchNetOutcomeState.Unknown, fail!);
                return false;
            }

            activeTarget = null;
            outcome = null;
            return true;
        }

        ResearchNetHoldingOutcome FinalizeClose(decimal legQty, decimal referencePrice, ResearchFillRole role,
            decimal? causalAtr, UtcTimestamp closeAt, string closeReason)
        {
            if (!TryExecuteExitLeg(legQty, referencePrice, role, causalAtr, closeAt, out string? failReason))
            {
                return Incomplete(ResearchNetOutcomeState.Unknown, failReason!);
            }

            if (fundingSeries is null || !fundingSeries.CoversInterval(entered!, closeAt))
            {
                return Incomplete(ResearchNetOutcomeState.Unknown, "funding-coverage-unknown");
            }

            decimal totalFunding = 0m;
            int fundingEvents = 0;
            foreach (ResearchFundingRateObservation obs in fundingSeries.Observations)
            {
                if (obs.SettlementTime.Value <= entered!.Value)
                {
                    continue;
                }

                if (obs.SettlementTime.Value > closeAt.Value)
                {
                    break;
                }

                decimal openAtSettlement = qty!.Value;
                foreach (ExitLeg leg in exitLegs)
                {
                    if (leg.FilledAt.Value < obs.SettlementTime.Value)
                    {
                        openAtSettlement = checked(openAtSettlement - leg.Quantity);
                    }
                }

                if (openAtSettlement <= 0m)
                {
                    continue;
                }

                decimal? closeProxy = FindCloseAtFundingBar(bars, obs.SettlementTime);
                if (closeProxy is not > 0m)
                {
                    return Incomplete(ResearchNetOutcomeState.Unknown, "funding-bar-close-unavailable");
                }

                decimal payment = checked((longSide ? 1m : -1m) * openAtSettlement * closeProxy.Value * obs.FundingRate);
                totalFunding = checked(totalFunding + payment);
                fundingEvents++;
            }

            ResearchNetCostBreakdown costs = new(totalFees, totalSpread, totalSlippage, totalFunding);
            decimal netQuotePnl = checked(grossQuotePnl - costs.Total);
            decimal netReturnOnNotional = checked(netQuotePnl / entryNotional!.Value);
            decimal netReturnPercent = checked(netReturnOnNotional * 100m);
            decimal grossReturnPercent = checked(grossQuotePnl / checked(qty!.Value * entryRef!.Value) * 100m);
            decimal netR = checked(netQuotePnl / initialRiskQuote);

            return new ResearchNetHoldingOutcome(
                policy.Version,
                costProfile.Version,
                costProfile.StressMultiplier,
                ResearchNetOutcomeState.Closed,
                entered,
                closeAt,
                qty,
                entryRef,
                entryFill,
                initialQuantizedStop,
                stop,
                activeTarget ?? target,
                entryNotional,
                grossQuotePnl,
                costs,
                netQuotePnl,
                netReturnOnNotional,
                netReturnPercent,
                grossReturnPercent,
                netR,
                intrabarCollision,
                fundingEvents,
                ResearchFundingSeries.AccrualBasis,
                filterBasis,
                mae,
                mfe,
                (decimal)(closeAt.Value - entered!.Value).TotalHours,
                closeReason);
        }

        ResearchNetHoldingOutcome Incomplete(ResearchNetOutcomeState state, string reason) =>
            new(
                policy.Version,
                costProfile.Version,
                costProfile.StressMultiplier,
                state,
                entered,
                exited,
                qty,
                entryRef,
                entryFill,
                initialQuantizedStop,
                stop,
                activeTarget ?? target,
                entryNotional,
                null,
                ResearchNetCostBreakdown.Zero,
                null,
                null,
                null,
                null,
                null,
                intrabarCollision,
                0,
                ResearchFundingSeries.AccrualBasis,
                filterBasis,
                mae,
                mfe,
                entered is not null && exited is not null ? (decimal)(exited.Value - entered.Value).TotalHours : null,
                reason);
    }

    private static decimal? FindCloseAtFundingBar(IReadOnlyList<ScreenerBar> bars, UtcTimestamp settlementTime)
    {
        decimal? latestClose = null;
        for (int i = 0; i < bars.Count; i++)
        {
            if (bars[i].CloseTime.Value <= settlementTime.Value)
            {
                latestClose = bars[i].Close.Value;
            }
            else
            {
                break;
            }
        }

        return latestClose;
    }
}
