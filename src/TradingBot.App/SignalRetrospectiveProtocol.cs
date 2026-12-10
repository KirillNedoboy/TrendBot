using System.Text.Json.Serialization;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record SignalRetrospectiveNetCostPolicy(
    ResearchExecutionCostProfile CostProfile,
    ImmutableValueList<decimal> StressMultipliers,
    ResearchSizingPolicy Sizing,
    IntrabarCollisionPolicy IntrabarCollision,
    IReadOnlyDictionary<string, ResearchSymbolFilters> SymbolFilters,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExistingFundingArchiveDirectory = null);

public sealed record SignalResearchPeriod(string Name, DateTimeOffset ValidationStart, DateTimeOffset OutOfSampleStart);
public sealed record SignalRetrospectiveRequest(string Version, string BaselineConfiguration, string QualityPolicy,
    string DonchianConfiguration, int WarmupDays, int EntryHours, int FollowupHours,
    int MaximumCells, int MaximumObservations, MarketRegimePolicy Regime, ImmutableValueList<SignalResearchPeriod> Periods,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SignalRetrospectiveNetCostPolicy? NetCostPolicy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ResearchAblationMatrixManifest? AblationMatrix = null);
public sealed record SignalResearchTrial(string Version, SetupType Family, bool Baseline,
    RevisedSetupPolicy? Revised, DonchianResearchPolicy? Donchian);
public sealed record SignalResearchObservation(string Period, string Split, string Instrument, string SetupTimeframe,
    string ContextTimeframe, string Trial, SetupType Family, Direction Direction, string OpportunityId, bool Repeated,
    UtcTimestamp DetectedAt, UtcTimestamp ConfirmedAt, MarketRegime Regime, StructuralDirection HtfDirection,
    decimal EntryReference, decimal? StopLoss, decimal? TakeProfit, TradePlanState GeometryState,
    ImmutableValueList<string> Reasons, decimal? DirectionalCloseLocation, decimal? CandleRangeAtr,
    decimal? EntryFromDonchian55Atr, ImmutableValueList<ResearchHoldingOutcome> HoldingOutcomes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableValueList<ResearchNetHoldingOutcome>? NetHoldingOutcomes = null);

internal static class SignalRetrospectiveProtocol
{
    public static ImmutableValueList<SignalResearchTrial> Trials(SignalResearchStrategyPolicy source, SignalPriceLevelPolicy levels, decimal bodyFloor)
    {
        ImmutableValueList<string> tf = new(["15m", "30m", "1h"]);
        SignalResearchStrategyPolicy research = new(source.FormatVersion, source.PolicyVersion, tf, tf, tf, tf, tf, tf, tf, tf,
            source.StructuralMaximumAgeBars, source.FlowLookbackBars, source.FlowSmoothingBars, source.FlowLowerExtreme,
            source.FlowUpperExtreme, source.FlowAtrScale, source.CompressionLookbackBars);
        List<SignalResearchTrial> trials = [];
        foreach (SetupType family in Enum.GetValues<SetupType>())
        {
            trials.Add(new("baseline-" + family + "-v1", family, true, null, family == SetupType.DonchianFlowBreakout
                ? new("original-described-flow-wick-v1", DonchianTrendModel.LiquidityFlow, DonchianEntryTrigger.WickBreak, bodyFloor, 13) : null));
            if (family == SetupType.DonchianFlowBreakout) continue;
            bool flow = family is SetupType.FlowAtrRecovery or SetupType.FlowStochasticRecovery or SetupType.FlowRsiRecovery;
            Add("structural-" + family + "-v1", family, flow || family is SetupType.CenterRetest or SetupType.BreakoutRetestContinuation
                ? RevisedContextMode.TrendAligned : RevisedContextMode.RangeOrConfirmedReversal, RevisedFlowMode.TrendPullback, null);
            if (flow) Add("reversal-" + family + "-v1", family, RevisedContextMode.RangeOrConfirmedReversal, RevisedFlowMode.CounterTrendReversal, null);
        }
        DonchianResearchPolicy basis = new("described-flow-wick-v1", DonchianTrendModel.LiquidityFlow, DonchianEntryTrigger.WickBreak, bodyFloor, 13);
        AddDonchian("donchian-structural-space-v1", basis, RevisedContextMode.StructuralSpace);
        AddDonchian("donchian-price-wma-v1", basis with { Version = "price-wma-v1", TrendModel = DonchianTrendModel.PriceWma }, RevisedContextMode.StructuralSpace);
        AddDonchian("donchian-close-v1", basis with { Version = "closed-break-v1", Trigger = DonchianEntryTrigger.ClosedBreak }, RevisedContextMode.StructuralSpace);
        AddDonchian("donchian-retest-v1", basis with { Version = "retest-v1", Trigger = DonchianEntryTrigger.Retest }, RevisedContextMode.StructuralSpace);
        AddDonchian("donchian-htf-aligned-v1", basis, RevisedContextMode.TrendAligned);
        AddDonchian("donchian-floor-tenth-v1", basis with { Version = "floor-tenth-v1", BodyFloor = bodyFloor / 10m }, RevisedContextMode.StructuralSpace);
        AddDonchian("donchian-floor-tenfold-v1", basis with { Version = "floor-tenfold-v1", BodyFloor = checked(bodyFloor * 10m) }, RevisedContextMode.StructuralSpace);
        AddDonchian("donchian-stop21-v1", basis with { Version = "stop21-v1", StopChannelBars = 21 }, RevisedContextMode.StructuralSpace);
        AddDonchian("donchian-stop34-v1", basis with { Version = "stop34-v1", StopChannelBars = 34 }, RevisedContextMode.StructuralSpace);
        return new(trials);

        void AddDonchian(string version, DonchianResearchPolicy donchian, RevisedContextMode context) =>
            Add(version, SetupType.DonchianFlowBreakout, context, RevisedFlowMode.TrendPullback, donchian);
        void Add(string version, SetupType family, RevisedContextMode context, RevisedFlowMode flowMode, DonchianResearchPolicy? donchian) =>
            trials.Add(new(version, family, false, new(version, family, research,
                family == SetupType.DonchianFlowBreakout ? 0m : levels.ForFamily(family).WickBufferAtr, context, flowMode, donchian), donchian));
    }

    public static ImmutableValueList<ResearchHoldingPolicy> Exits(string timeframe) => new(Enum.GetValues<ResearchHoldingExit>()
        .Select(exit => new ResearchHoldingPolicy("ohlc-reference-" + exit + "-v1", exit,
            TimeSpan.FromHours(timeframe == "15m" ? 24 : timeframe == "30m" ? 48 : 96), 0.5m, null)));
}
