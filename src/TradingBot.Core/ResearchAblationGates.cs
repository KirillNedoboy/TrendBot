namespace TradingBot.Core;

public enum AblationGateState
{
    Allowed,
    Rejected,
    Unknown
}

public sealed record AblationGateEvaluation(
    AblationGateState State,
    string Reason,
    decimal? ObservedValue = null);

/// <summary>Strictly causal, fail-closed gates for H1–H9 preregistered ablations (BCL-only).</summary>
public static class ResearchAblationGates
{
    public static AblationGateEvaluation EvaluateUtcVwapGate(
        IReadOnlyList<ScreenerBar> bars,
        int barIndex,
        Direction direction,
        AblationContextGateKind gateKind)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ContractGuard.RequireDefined(direction, nameof(direction));
        ContractGuard.RequireDefined(gateKind, nameof(gateKind));

        if (gateKind == AblationContextGateKind.None)
        {
            return new AblationGateEvaluation(AblationGateState.Allowed, "ablation-context-gate-disabled");
        }

        if (gateKind == AblationContextGateKind.ObservedLiquidation)
        {
            return new AblationGateEvaluation(AblationGateState.Unknown, "ablation-liquidation-archive-unavailable");
        }

        if (barIndex < 0 || barIndex >= bars.Count)
        {
            return new AblationGateEvaluation(AblationGateState.Unknown, "ablation-utc-vwap-bar-unavailable");
        }

        ScreenerBar current = bars[barIndex];
        DateTime utcDay = current.Bar.OpenTime.Value.UtcDateTime.Date;
        decimal sumQuote = 0m;
        decimal sumVolume = 0m;
        try
        {
            for (int index = barIndex; index >= 0; index--)
            {
                ScreenerBar bar = bars[index];
                if (bar.Bar.OpenTime.Value.UtcDateTime.Date != utcDay)
                {
                    break;
                }
                if (bar.QuoteVolume < 0m)
                {
                    return new AblationGateEvaluation(AblationGateState.Unknown, "ablation-utc-vwap-quote-volume-unavailable");
                }
                sumQuote = checked(sumQuote + bar.QuoteVolume);
                sumVolume = checked(sumVolume + bar.Bar.Volume.Value);
            }
        }
        catch (OverflowException)
        {
            return new AblationGateEvaluation(AblationGateState.Unknown, "ablation-utc-vwap-overflow");
        }

        if (sumVolume <= 0m || sumQuote <= 0m)
        {
            return new AblationGateEvaluation(AblationGateState.Unknown, "ablation-utc-vwap-zero-volume");
        }

        decimal vwap = sumQuote / sumVolume;
        decimal close = current.Close.Value;
        bool allowed = gateKind switch
        {
            AblationContextGateKind.UtcVwapDiscount => direction == Direction.Long ? close <= vwap : close >= vwap,
            AblationContextGateKind.UtcVwapAligned => direction == Direction.Long ? close >= vwap : close <= vwap,
            _ => false
        };

        string reason = allowed
            ? gateKind == AblationContextGateKind.UtcVwapDiscount
                ? "ablation-utc-vwap-discount-passed"
                : "ablation-utc-vwap-aligned-passed"
            : gateKind == AblationContextGateKind.UtcVwapDiscount
                ? "ablation-utc-vwap-discount-rejected"
                : "ablation-utc-vwap-aligned-rejected";
        return new AblationGateEvaluation(allowed ? AblationGateState.Allowed : AblationGateState.Rejected, reason, vwap);
    }

    public static AblationGateEvaluation EvaluateFundingCrowdingGate(
        ResearchFundingSeries? fundingSeries,
        DateTimeOffset decisionTimeUtc,
        Direction direction,
        decimal maxAdverseFundingRateBps)
    {
        ContractGuard.RequireDefined(direction, nameof(direction));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAdverseFundingRateBps);

        if (fundingSeries is null)
        {
            return new AblationGateEvaluation(AblationGateState.Unknown, "ablation-funding-coverage-unknown");
        }

        UtcTimestamp decisionTs = new(decisionTimeUtc);
        if (!fundingSeries.CoversInterval(decisionTs, decisionTs))
        {
            return new AblationGateEvaluation(AblationGateState.Unknown, "ablation-funding-coverage-unknown");
        }

        ResearchFundingRateObservation? latest = null;
        for (int index = 0; index < fundingSeries.Observations.Count; index++)
        {
            ResearchFundingRateObservation evt = fundingSeries.Observations[index];
            if (evt.SettlementTime.Value <= decisionTimeUtc
                && (latest is null || evt.SettlementTime.Value > latest.SettlementTime.Value))
            {
                latest = evt;
            }
        }

        if (latest is null)
        {
            return new AblationGateEvaluation(AblationGateState.Unknown, "ablation-funding-prior-event-unavailable");
        }

        decimal rateBps = checked(latest.FundingRate * 10_000m);
        bool adverse = direction == Direction.Long
            ? rateBps > maxAdverseFundingRateBps
            : rateBps < -maxAdverseFundingRateBps;
        return new AblationGateEvaluation(
            adverse ? AblationGateState.Rejected : AblationGateState.Allowed,
            adverse ? "ablation-funding-crowding-rejected" : "ablation-funding-crowding-passed",
            rateBps);
    }

    public static AblationGateEvaluation EvaluateLaneBCGate(AblationLaneBCMode mode, bool? historicalAllowed)
    {
        ContractGuard.RequireDefined(mode, nameof(mode));
        if (mode == AblationLaneBCMode.None)
        {
            return new AblationGateEvaluation(AblationGateState.Allowed, "ablation-lane-a-only");
        }

        if (historicalAllowed is null)
        {
            return mode == AblationLaneBCMode.Required
                ? new AblationGateEvaluation(AblationGateState.Unknown, "ablation-lane-bc-coverage-unavailable")
                : new AblationGateEvaluation(AblationGateState.Allowed, "ablation-lane-a-only-no-lane-bc-archive");
        }

        return historicalAllowed.Value
            ? new AblationGateEvaluation(AblationGateState.Allowed, "ablation-lane-bc-passed")
            : new AblationGateEvaluation(AblationGateState.Rejected, "ablation-lane-bc-rejected");
    }
}
