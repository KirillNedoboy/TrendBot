using System.Globalization;

namespace TradingBot.Backtesting;

public enum PmSampleTier
{
    StrictLiveBase,
    StrictLiveNew,
    ReclassifiedLive20Coin,
    HistoryOnLiveBars,
    Recovery,
    BackfillHistory
}

public sealed record PmBar(
    long OpenMs,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume)
{
    public long CloseMs => OpenMs + 60_000L;
}

public sealed record PmSecondBar(
    long OpenMs,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close);

public sealed record PmFunding(long TimestampMs, decimal Rate);

public sealed record PmInstrumentSpec(string Symbol, decimal TickSize, decimal LotSize, decimal ContractVal);

public sealed record PmStopStep(DateTimeOffset AtUtc, decimal Price);

public sealed record PmExistingScenario(
    string SignalId,
    string SourceTable,
    string PolicyKey,
    string State,
    string Reason,
    decimal? EntryPrice,
    decimal? InitialStop,
    decimal? CurrentStop,
    decimal? Target,
    decimal? ExitPrice,
    decimal? GrossPercent,
    decimal? NetPercent,
    decimal? NetR,
    decimal? MfePercent,
    decimal? MaePercent,
    decimal? DurationHours);

public sealed record PmSignal(
    string SignalId,
    string SourceTable,
    string Symbol,
    string Strategy,
    string Family,
    string Timeframe,
    string Side,
    PmSampleTier Tier,
    string RawOrigin,
    string OriginProof,
    double? LagSeconds,
    string State,
    string Reason,
    string ExitPolicy,
    DateTimeOffset DecisionUtc,
    DateTimeOffset AvailableUtc,
    DateTimeOffset? ObservedUtc,
    DateTimeOffset? EntryUtc,
    DateTimeOffset? ExitUtc,
    decimal? EntryPrice,
    decimal? InitialStop,
    decimal? CurrentStop,
    decimal? Target,
    decimal? ExitPrice,
    decimal? JournalGrossPct,
    decimal? JournalNetPct,
    decimal? JournalNetR,
    decimal? JournalMfePct,
    decimal? JournalMaePct,
    bool IsNativeCore,
    bool InOutbox,
    string VenueLabel,
    IReadOnlyList<PmStopStep> Stops);

public sealed record PmHorizonMetric(
    string Label,
    bool Completed,
    decimal? CloseFavPct,
    decimal? MaxFavPct,
    decimal? MaxAdvPct,
    decimal? CloseFavR,
    decimal? MaxFavR,
    decimal? MaxAdvR);

public sealed record PmCompletedHorizonSummary(
    string Anchor, // FromEntry or FromStop
    string Label,
    int CompletedCount,
    int IncompleteCount,
    decimal AvgCloseFavPct,
    decimal AvgMaxFavPct,
    decimal AvgMaxAdvPct,
    decimal AvgCloseFavR,
    decimal AvgMaxFavR,
    decimal PctHit1R,
    decimal PctHit2R,
    decimal PctPositiveClose);

public sealed record PmPathMetrics(
    string SignalId,
    string Symbol,
    string Strategy,
    PmSampleTier Tier,
    string Side,
    DateTimeOffset AnchorUtc,
    bool HasEntry,
    bool HasStop,
    bool IsActiveInJournal,
    double AvailableHours,
    decimal EntryPrice,
    decimal InitialStop,
    decimal RiskPct,
    decimal Atr1h,
    decimal Mfe72Pct,
    decimal Mae72Pct,
    decimal Mfe72R,
    decimal Mae72R,
    decimal MfeToNowPct,
    decimal MaeToNowPct,
    double? TimeToMfeMin,
    double? TimeToBeMin,
    double? TimeToStopMin,
    double? TimeToTpMin,
    string TouchSequence,
    string TieBreakMethod,
    decimal CaptureNetRatio,
    bool HitR05,
    bool HitR1,
    bool HitR15,
    bool HitR2,
    bool HitR3,
    bool HitR5,
    IReadOnlyList<PmHorizonMetric> PostEntryHorizons,
    IReadOnlyList<PmHorizonMetric> PostStopHorizons,
    IReadOnlyList<PmHorizonMetric> PostExitHorizons);

public sealed record PmFillEvent(
    long TimeMs,
    string Kind, // Entry, Add, PartialTp, BeStop, Stop, HardCapStop, FinalExit, ReEntry
    decimal Price,
    decimal Weight,
    decimal AvgEntryAfter,
    decimal StopAfter,
    string Note);

public sealed record PmTradeOutcome(
    string SignalId,
    string Symbol,
    string Strategy,
    PmSampleTier Tier,
    string ModelId,
    string Side,
    bool Opened,
    bool Closed,
    bool Active,
    bool Skipped,
    string ExitReason,
    long? EntryMs,
    long? ExitMs,
    decimal InitialEntry,
    decimal AvgEntry,
    decimal InitialStop,
    decimal HardStop,
    decimal FinalStop,
    decimal? FinalExit,
    decimal TotalWeightFilled,
    // 6 distinct risk metrics
    decimal InitialPlannedRiskR,
    decimal CurrentStopRiskR,
    decimal MaxCumulativePositionRiskR,
    decimal FloatingProfitGivebackRiskR,
    decimal RealizedLossWithCostsR,
    // Strictly separated Realized vs Unrealized
    decimal RealizedGrossR,
    decimal RealizedNetR,
    decimal UnrealizedR,
    decimal TotalEquityR,
    // Cost decomposition
    decimal CommissionsR,
    decimal SlippageAndSpreadR,
    decimal FundingR,
    decimal TotalCostsR,
    decimal PeakFavR,
    decimal CapturePct,
    // Cleanly defined diagnostics
    bool WasStoppedInBaseline,
    bool SavedFromStop,
    bool TurnedLossIntoWin,
    bool TurnedLossIntoBe,
    bool ExitedAtBe,
    bool LostWinnerAfterBe,
    bool WorsenedLoss,
    int AddsCount,
    int ReEntriesCount,
    int PartialsCount,
    decimal? TrueBePrice,
    IReadOnlyList<PmFillEvent> Events);

public sealed record PmAggregateMetrics(
    string TierLabel,
    string Strategy,
    string Mode, // Individual or PortfolioSequential
    string Family,
    string ModelId,
    decimal CostMultiplier,
    int AvailableSignals,
    int Opened,
    int Closed,
    int Active,
    int Skipped,
    int AddsCount,
    int ReEntriesCount,
    decimal WinRatePct,          // STRICTLY Closed only
    decimal ProfitFactor,        // STRICTLY Closed RealizedNetR only
    decimal GrossR,              // RealizedGrossR (Closed + closed partial legs)
    decimal RealizedNetR,        // STRICTLY Closed (+ closed partial legs)
    decimal UnrealizedR,         // STRICTLY Active open MTM
    decimal TotalEquityR,        // RealizedNetR + UnrealizedR
    decimal AvgWinR,
    decimal AvgLossR,
    decimal ExpectancyR,         // STRICTLY Closed RealizedNetR / Closed
    decimal ClosedMaxDdR,        // MaxDD on Closed sequence only
    decimal MtmMaxDdR,           // MaxDD including Active UnrealizedR
    decimal WorstTradeR,
    decimal MaxPlannedRiskR,
    decimal MaxCumulativeRiskR,
    decimal MaxPortfolioRiskR,
    int MaxLossStreak,
    int SavedStops,
    int TurnedLossIntoWin,
    int TurnedLossIntoBe,
    int BeExits,
    int LostWinners,
    int WorsenedLosses,
    decimal CaptureRatioPct,     // Closed only
    decimal CommissionsR,
    decimal SlippageAndSpreadR,
    decimal FundingR,
    decimal TotalCostsR,
    decimal DeltaRealizedVsBaseR,
    decimal DeltaEquityVsBaseR);

public sealed record PmJournalParityRow(
    string SignalId,
    string Symbol,
    string Strategy,
    PmSampleTier Tier,
    string JournalState,
    decimal? JournalNetR,
    string ModelState,
    decimal ModelRealizedNetR,
    decimal ModelUnrealizedR,
    decimal DiffR,
    string Explanation);

public sealed record PmConcentrationRow(
    string TierLabel,
    string Mode,
    string ModelId,
    int ClosedCount,
    decimal TotalRealizedR,
    decimal ExTop1R,
    decimal ExTop3R,
    decimal ExTop5R,
    decimal Top1SignalR,
    string Top1SignalInfo);

public sealed record PmSymbolAttributionRow(
    string TierLabel,
    string ModelId,
    string Symbol,
    int ClosedCount,
    int ActiveCount,
    decimal RealizedNetR,
    decimal UnrealizedR,
    decimal WinRatePct);

public sealed record PmControlCaseDetail(
    string Key,
    string SignalId,
    string Symbol,
    string Strategy,
    string Side,
    PmSampleTier Tier,
    string RawOrigin,
    string OriginProof,
    DateTimeOffset DecisionUtc,
    DateTimeOffset? EntryUtc,
    DateTimeOffset? ExitUtc,
    decimal? EntryPrice,
    decimal? InitialStop,
    decimal? Target,
    decimal? ExitPrice,
    string State,
    string Reason,
    decimal? JournalNetR,
    PmPathMetrics? Path,
    IReadOnlyList<PmTradeOutcome> ModelComparisons,
    string Note);

public sealed record PmNearChainStep(
    DateTimeOffset DecisionUtc,
    string Strategy,
    string Side,
    PmSampleTier Tier,
    string RawOrigin,
    decimal? EntryPrice,
    decimal? InitialStop,
    decimal? Target,
    string State,
    decimal? JournalNetR,
    string RoleInUnifiedPosition);

public sealed record PmNearSimulationSummary(
    string ScopeLabel,
    string ModelId,
    int SignalsConsidered,
    int EntriesOpened,
    int AddsDone,
    int OppositeActions,
    decimal FinalAvgEntry,
    decimal FinalStop,
    decimal ProtectedProfitR,
    decimal RealizedNetR,
    decimal UnrealizedR,
    decimal TotalEquityR,
    decimal MaxDdR,
    decimal MaxRiskR,
    IReadOnlyList<PmFillEvent> Timeline);

public sealed record PmSolAaveSyncMinute(
    DateTimeOffset MinuteUtc,
    decimal? SolOpen,
    decimal? SolLow,
    decimal? SolHigh,
    decimal? SolClose,
    decimal? AaveOpen,
    decimal? AaveLow,
    decimal? AaveHigh,
    decimal? AaveClose,
    decimal? BtcOpen,
    decimal? BtcLow,
    decimal? BtcHigh,
    decimal? BtcClose);

public sealed record PmSolAaveSyncReport(
    DateTimeOffset? SolStop1mUtc,
    DateTimeOffset? AaveStop1mUtc,
    DateTimeOffset? SolStop1sUtc,
    DateTimeOffset? AaveStop1sUtc,
    decimal SolEntry,
    decimal SolSl,
    decimal AaveEntry,
    decimal AaveSl,
    string BtcIntraMinute1333,
    string BtcWindow1325To1333,
    decimal UncappedCombinedLossR,
    decimal CappedClusterHalfLossR,
    string OneSecondCoverageNote,
    IReadOnlyList<PmSolAaveSyncMinute> WindowMinutes);

public sealed record PmVisualModelOverlay(
    decimal RealizedNetR,
    decimal UnrealizedR,
    decimal TotalEquityR,
    decimal GrossR,
    decimal CommissionsR,
    decimal SlippageR,
    decimal FundingR,
    decimal AvgEntry,
    decimal HardStop,
    decimal FinalStop,
    decimal? TrueBePrice,
    decimal? FinalExit,
    string State,
    string ExitReason,
    decimal MaxCumRiskR,
    bool SavedStop,
    bool ExitedBe,
    bool LostWinner,
    IReadOnlyList<PmFillEvent> Events);

public sealed record PmVisualTrade(
    string SignalId,
    string Symbol,
    string Strategy,
    string Side,
    string Tier,
    string RawOrigin,
    string State,
    long AnchorMs,
    long? EntryMs,
    long? ExitMs,
    decimal EntryPrice,
    decimal InitialStop,
    decimal? Target,
    decimal? ExitPrice,
    decimal? JournalNetR,
    decimal MfeR,
    decimal MaeR,
    IReadOnlyList<long[]> Candles5m,
    IReadOnlyDictionary<string, PmVisualModelOverlay> Models);

public sealed record PmStudyInput(
    IReadOnlyList<PmSignal> Signals,
    IReadOnlyList<PmExistingScenario> ExistingScenarios,
    IReadOnlyDictionary<string, PmBar[]> MinutesBySymbol,
    IReadOnlyDictionary<string, PmFunding[]> FundingBySymbol,
    IReadOnlyDictionary<string, PmInstrumentSpec> SpecsBySymbol,
    IReadOnlyDictionary<string, IReadOnlyDictionary<long, PmSecondBar[]>> SecondsBySymbolMinute,
    DateTimeOffset BaseCutoffUtc,
    DateTimeOffset AsOfUtc);

public sealed record PmFullStudyResult(
    DateTimeOffset BaseCutoffUtc,
    DateTimeOffset AsOfUtc,
    IReadOnlyList<PmPathMetrics> PathMetrics,
    IReadOnlyList<PmCompletedHorizonSummary> CompletedHorizons,
    IReadOnlyList<PmJournalParityRow> JournalParity,
    IReadOnlyList<PmAggregateMetrics> IndividualResults,
    IReadOnlyList<PmAggregateMetrics> PortfolioResults,
    IReadOnlyList<PmAggregateMetrics> UnifiedManagerResults,
    IReadOnlyList<PmAggregateMetrics> CostSensitivityResults,
    IReadOnlyList<PmAggregateMetrics> PerStrategy13Results,
    IReadOnlyList<PmConcentrationRow> ConcentrationResults,
    IReadOnlyList<PmSymbolAttributionRow> SymbolAttributions,
    IReadOnlyList<PmControlCaseDetail> ControlCases,
    IReadOnlyList<PmNearChainStep> NearChain,
    IReadOnlyList<PmNearSimulationSummary> NearSimulations,
    PmSolAaveSyncReport SolAaveSync,
    IReadOnlyList<PmVisualTrade> VisualTrades);

public static class PositionManagementStudy
{
    public const decimal MakerFeeRate = 0.0002m;
    public const decimal TakerFeeRate = 0.0005m;
    public const decimal HalfSpreadRate = 0.00015m;
    public const decimal BaseMarketSlippageRate = 0.0002m;
    private const long MinuteMs = 60_000L;
    private const long HourMs = 3_600_000L;
    private const long Horizon72hMs = 72L * HourMs;

    public static readonly string[] AllThirteenStrategies =
    [
        "Original Donchian Flow",
        "Original Compression",
        "Prizrak C 1+3+4",
        "Retest",
        "accepted-close-breakout",
        "accepted-close-breakout-v2-core-be1.5",
        "failed-breakout-reversal-candidate",
        "confirmed-level-retest",
        "confirmed-ema34-pullback",
        "Confirm First / Limit",
        "Confirm First / Market Confirmation",
        "v4-fixed-box-breakout-boxstop",
        "v4-fixed-box-price-volume-retest"
    ];

    private static readonly (string Label, long DurationMs)[] Horizons =
    [
        ("1h", 1L * HourMs),
        ("2h", 2L * HourMs),
        ("4h", 4L * HourMs),
        ("6h", 6L * HourMs),
        ("12h", 12L * HourMs),
        ("24h", 24L * HourMs),
        ("48h", 48L * HourMs),
        ("72h", 72L * HourMs)
    ];

    private sealed record ModelSpec(
        string Family,
        string Id,
        bool ExpandAtr050 = false,
        bool StructBe = false,
        string TrailMode = "none",        // none, trail21, atr, struct
        bool DropFixedTp = false,
        string PartialMode = "none",      // none, d_25_25_50, e_50_origtp
        int SoftCloseMinutes = 0,         // 0=intrabar, 5, 15, 30, 60 (always hard-capped at +0.50 ATR!)
        string ReEntryMode = "none",      // none, reclaim15m, struct1h, bot_repeat, other_strat
        bool ManagedScale50_25_25 = false,
        string PyrMode = "none",          // none, cap1r_25, cap1r_50, zero_25, zero_50
        bool IsAblation = false);

    private static readonly ModelSpec[] Models =
    [
        // Model 0: Exact Baseline
        new("M0_Baseline", "M0_baseline"),

        // Model A: Control (+0.50 ATR SL, resized to 1.0R, original TP kept)
        new("MA_Atr050", "MA_atr050", ExpandAtr050: true),

        // Model B: +0.50 ATR SL + Structural BE (true BE incl. costs) + original TP
        new("MB_StructBe", "MB_atr050_struct_be", ExpandAtr050: true, StructBe: true),

        // Model C: +0.50 ATR SL + No fixed TP + 3 trailing comparisons
        new("MC_Trail", "MC1_atr050_trail21", ExpandAtr050: true, TrailMode: "trail21", DropFixedTp: true),
        new("MC_Trail", "MC2_atr050_atr_trail", ExpandAtr050: true, TrailMode: "atr", DropFixedTp: true),
        new("MC_Trail", "MC3_atr050_struct_trail", ExpandAtr050: true, TrailMode: "struct", DropFixedTp: true),

        // Model D: +0.50 ATR + 25%@1R + 25%@2R + 50% struct trail + dynamic BE
        new("MD_PartialTrail", "MD_atr050_25_25_50_trail", ExpandAtr050: true, StructBe: true, TrailMode: "struct", DropFixedTp: true, PartialMode: "d_25_25_50"),

        // Model E: +0.50 ATR + 50%@origTP (fallback 1.5R) + 50% struct trail
        new("ME_PartialOrigTp", "ME_atr050_50_origtp_trail", ExpandAtr050: true, StructBe: true, TrailMode: "struct", DropFixedTp: true, PartialMode: "e_50_origtp"),

        // Model F: Soft stop confirmed by candle close + mandatory hard emergency stop (+0.50 ATR, sized from hard stop!)
        new("MF_SoftHard", "MF1_5m_hard_atr050", ExpandAtr050: true, SoftCloseMinutes: 5),
        new("MF_SoftHard", "MF2_15m_hard_atr050", ExpandAtr050: true, SoftCloseMinutes: 15),
        new("MF_SoftHard", "MF3_30m_hard_atr050", ExpandAtr050: true, SoftCloseMinutes: 30),
        new("MF_SoftHard", "MF4_1h_hard_atr050", ExpandAtr050: true, SoftCloseMinutes: 60),
        new("MF_SoftHard", "MF5_15m_hard_partial_trail", ExpandAtr050: true, StructBe: true, TrailMode: "struct", DropFixedTp: true, PartialMode: "d_25_25_50", SoftCloseMinutes: 15),

        // Model G: Bounded 1 re-entry using pre-reserved risk budget (0.60R attempt #1 + 0.40R attempt #2 = 1.0R max!)
        new("MG_ReEntry", "MG1_reentry_reclaim15m", ExpandAtr050: false, ReEntryMode: "reclaim15m"),
        new("MG_ReEntry", "MG2_reentry_struct1h", ExpandAtr050: false, ReEntryMode: "struct1h"),
        new("MG_ReEntry", "MG3_reentry_bot_repeat", ExpandAtr050: false, ReEntryMode: "bot_repeat"),
        new("MG_ReEntry", "MG4_reentry_other_strat", ExpandAtr050: false, ReEntryMode: "other_strat"),

        // Model H: Managed confirmed scaling (50% init + 25% on +0.5R confirm + 25% on pullback cont/repeat; NO loss averaging!)
        new("MH_ManagedScale", "MH_managed_50_25_25", ExpandAtr050: true, ManagedScale50_25_25: true),

        // Model I: Safe pyramiding ONLY into profit with strict risk cap
        new("MI_SafePyr", "MI1_safe_pyr_25_cap1r", ExpandAtr050: true, TrailMode: "struct", DropFixedTp: true, PyrMode: "cap1r_25"),
        new("MI_SafePyr", "MI2_safe_pyr_50_cap1r", ExpandAtr050: true, TrailMode: "struct", DropFixedTp: true, PyrMode: "cap1r_50"),
        new("MI_SafePyr", "MI3_zero_risk_pyr_25", ExpandAtr050: true, TrailMode: "struct", DropFixedTp: true, PyrMode: "zero_25"),
        new("MI_SafePyr", "MI4_zero_risk_pyr_50", ExpandAtr050: true, TrailMode: "struct", DropFixedTp: true, PyrMode: "zero_50"),

        // Model K: Combined Management + Step-by-Step Ablation
        new("MK_Combined", "MK_step1_atr050", ExpandAtr050: true, IsAblation: true),
        new("MK_Combined", "MK_step2_plus_struct_be", ExpandAtr050: true, StructBe: true, IsAblation: true),
        new("MK_Combined", "MK_step3_plus_partial", ExpandAtr050: true, StructBe: true, PartialMode: "d_25_25_50", DropFixedTp: true, IsAblation: true),
        new("MK_Combined", "MK_step4_plus_struct_trail", ExpandAtr050: true, StructBe: true, PartialMode: "d_25_25_50", TrailMode: "struct", DropFixedTp: true, IsAblation: true),
        new("MK_Combined", "MK_full_safe_add", ExpandAtr050: true, StructBe: true, PartialMode: "d_25_25_50", TrailMode: "struct", DropFixedTp: true, PyrMode: "zero_25", IsAblation: true)
    ];

    private static readonly string[] VisualModelIds =
    [
        "M0_baseline",
        "MA_atr050",
        "MB_atr050_struct_be",
        "MC1_atr050_trail21",
        "MC2_atr050_atr_trail",
        "MC3_atr050_struct_trail",
        "MD_atr050_25_25_50_trail",
        "ME_atr050_50_origtp_trail",
        "MF2_15m_hard_atr050",
        "MF5_15m_hard_partial_trail",
        "MG3_reentry_bot_repeat",
        "MH_managed_50_25_25",
        "MI3_zero_risk_pyr_25",
        "MK_full_safe_add"
    ];

    public static PmFullStudyResult Run(PmStudyInput input, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ct.ThrowIfCancellationRequested();

        var symCtx = new Dictionary<string, SymbolContext>(StringComparer.Ordinal);
        foreach (var (sym, mins) in input.MinutesBySymbol)
        {
            var spec = input.SpecsBySymbol.TryGetValue(sym, out var sp)
                ? sp : new PmInstrumentSpec(sym, InferTick(mins), 1m, 1m);
            var fund = input.FundingBySymbol.TryGetValue(sym, out var f) ? f : [];
            var secs = input.SecondsBySymbolMinute.TryGetValue(sym, out var s) ? s : null;
            symCtx[sym] = SymbolContext.Build(sym, mins, fund, spec, secs);
        }

        var ordered = input.Signals
            .OrderBy(s => s.DecisionUtc)
            .ThenBy(s => s.Symbol, StringComparer.Ordinal)
            .ThenBy(s => s.Strategy, StringComparer.Ordinal)
            .ThenBy(s => s.SignalId, StringComparer.Ordinal)
            .ToArray();

        var peersBySym = ordered
            .Where(s => s.EntryPrice is > 0 && s.InitialStop is > 0)
            .GroupBy(s => s.Symbol, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.DecisionUtc).ToArray(), StringComparer.Ordinal);

        // Path metrics (all signals with reference price)
        var pathList = new List<PmPathMetrics>(ordered.Length);
        var pathMap = new Dictionary<string, PmPathMetrics>(StringComparer.Ordinal);
        foreach (var sig in ordered)
        {
            ct.ThrowIfCancellationRequested();
            if (!symCtx.TryGetValue(sig.Symbol, out var ctx) || ctx.Minutes.Length == 0) continue;
            var pm = ComputePathMetrics(sig, ctx, input.AsOfUtc);
            if (pm is not null) { pathList.Add(pm); pathMap[sig.SignalId] = pm; }
        }

        // Baseline outcomes @ 1.0x cost
        var baseModel = Models[0];
        var base1x = new Dictionary<string, PmTradeOutcome>(StringComparer.Ordinal);
        foreach (var sig in ordered)
        {
            if (!CanSimulate(sig, symCtx, out var ctx)) continue;
            base1x[sig.SignalId] = SimulateSingle(sig, baseModel, ctx, peersBySym[sig.Symbol], 1.0m, null);
        }

        // Journal parity rows (StrictLiveBase + StrictLiveNew)
        var parityRows = BuildJournalParity(ordered.Where(s => s.Tier is PmSampleTier.StrictLiveBase or PmSampleTier.StrictLiveNew).ToArray(), base1x);

        // Precompute outcomes @ 1.0x cost for all models
        var cache1x = new Dictionary<(string ModelId, string SigId), PmTradeOutcome>();
        foreach (var sig in ordered)
        {
            ct.ThrowIfCancellationRequested();
            if (!CanSimulate(sig, symCtx, out var ctx)) continue;
            var b = base1x[sig.SignalId];
            var peers = peersBySym[sig.Symbol];
            foreach (var model in Models)
            {
                cache1x[(model.Id, sig.SignalId)] = model.Id == baseModel.Id
                    ? b
                    : SimulateSingle(sig, model, ctx, peers, 1.0m, b);
            }
        }

        // Tier slices (strictly separated!)
        var tierGroups = new (string Label, Func<PmSignal, bool> Pred)[]
        {
            ("StrictLiveBase", s => s.Tier == PmSampleTier.StrictLiveBase),
            ("StrictLiveNew", s => s.Tier == PmSampleTier.StrictLiveNew),
            ("StrictLiveAll", s => s.Tier is PmSampleTier.StrictLiveBase or PmSampleTier.StrictLiveNew),
            ("ReclassifiedLive20Coin", s => s.Tier == PmSampleTier.ReclassifiedLive20Coin),
            ("HistoryOnLiveBars", s => s.Tier == PmSampleTier.HistoryOnLiveBars),
            ("Recovery", s => s.Tier == PmSampleTier.Recovery),
            ("BackfillHistory", s => s.Tier == PmSampleTier.BackfillHistory)
        };

        var indAgg = new List<PmAggregateMetrics>();
        var portAgg = new List<PmAggregateMetrics>();
        var perStrat13 = new List<PmAggregateMetrics>();
        var concRows = new List<PmConcentrationRow>();
        var symAttrRows = new List<PmSymbolAttributionRow>();

        foreach (var (tierLabel, pred) in tierGroups)
        {
            var tierSigs = ordered.Where(pred).ToArray();
            if (tierSigs.Length == 0) continue;

            // ALL combined
            decimal baseIndReal = 0m, baseIndEq = 0m, basePortReal = 0m, basePortEq = 0m;
            foreach (var model in Models)
            {
                var indOcs = tierSigs.Select(s => cache1x.TryGetValue((model.Id, s.SignalId), out var o) ? o : SkippedOutcome(s, model.Id, "unfilled-or-no-stop")).ToArray();
                var portOcs = ApplySequentialPortfolio(tierSigs, indOcs, applyCorrCap3R: model.Id == "MK_full_safe_add");
                var ai = Aggregate(tierLabel, "ALL", "Individual", model.Family, model.Id, 1.0m, tierSigs.Length, indOcs, model.Id == baseModel.Id ? 0m : baseIndReal, model.Id == baseModel.Id ? 0m : baseIndEq);
                var ap = Aggregate(tierLabel, "ALL", "PortfolioSequential", model.Family, model.Id, 1.0m, tierSigs.Length, portOcs, model.Id == baseModel.Id ? 0m : basePortReal, model.Id == baseModel.Id ? 0m : basePortEq);
                if (model.Id == baseModel.Id)
                {
                    baseIndReal = ai.RealizedNetR; baseIndEq = ai.TotalEquityR;
                    basePortReal = ap.RealizedNetR; basePortEq = ap.TotalEquityR;
                    ai = ai with { DeltaRealizedVsBaseR = 0m, DeltaEquityVsBaseR = 0m };
                    ap = ap with { DeltaRealizedVsBaseR = 0m, DeltaEquityVsBaseR = 0m };
                }
                indAgg.Add(ai);
                portAgg.Add(ap);

                if (tierLabel is "StrictLiveBase" or "StrictLiveAll" or "ReclassifiedLive20Coin" or "BackfillHistory"
                    && model.Id is "M0_baseline" or "MA_atr050" or "MB_atr050_struct_be" or "MC3_atr050_struct_trail" or "MD_atr050_25_25_50_trail" or "MF2_15m_hard_atr050" or "MK_full_safe_add")
                {
                    concRows.Add(ComputeConcentration(tierLabel, "Individual", model.Id, indOcs));
                    concRows.Add(ComputeConcentration(tierLabel, "PortfolioSequential", model.Id, portOcs));
                    if (tierLabel is "StrictLiveBase" or "StrictLiveAll")
                    {
                        foreach (var grp in indOcs.Where(o => o.Opened).GroupBy(o => o.Symbol, StringComparer.Ordinal).OrderBy(g => g.Key))
                        {
                            var cl = grp.Where(x => x.Closed).ToArray();
                            int w = cl.Count(x => x.RealizedNetR > 0m);
                            symAttrRows.Add(new PmSymbolAttributionRow(
                                tierLabel, model.Id, grp.Key, cl.Length, grp.Count(x => x.Active),
                                Math.Round(cl.Sum(x => x.RealizedNetR), 4),
                                Math.Round(grp.Where(x => x.Active).Sum(x => x.UnrealizedR), 4),
                                cl.Length > 0 ? Math.Round(100m * w / cl.Length, 2) : 0m));
                        }
                    }
                }
            }

            // Per-strategy (explicitly all 13 strategies for StrictLiveBase/All/ReclassifiedLive20Coin/BackfillHistory!)
            var stratList = tierLabel is "StrictLiveBase" or "StrictLiveNew" or "StrictLiveAll" or "ReclassifiedLive20Coin" or "BackfillHistory"
                ? AllThirteenStrategies
                : tierSigs.Select(s => s.Strategy).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

            foreach (var strat in stratList)
            {
                var subSigs = tierSigs.Where(s => s.Strategy == strat).ToArray();
                if (subSigs.Length == 0)
                {
                    if (tierLabel is "StrictLiveBase" or "StrictLiveAll")
                    {
                        perStrat13.Add(Aggregate(tierLabel, strat, "Individual", "M0_Baseline", "M0_baseline", 1.0m, 0, [], 0m, 0m));
                    }
                    continue;
                }
                decimal sbR = 0m, sbE = 0m;
                foreach (var model in Models)
                {
                    var ocs = subSigs.Select(s => cache1x.TryGetValue((model.Id, s.SignalId), out var o) ? o : SkippedOutcome(s, model.Id, "unfilled-or-no-stop")).ToArray();
                    var agg = Aggregate(tierLabel, strat, "Individual", model.Family, model.Id, 1.0m, subSigs.Length, ocs, model.Id == baseModel.Id ? 0m : sbR, model.Id == baseModel.Id ? 0m : sbE);
                    if (model.Id == baseModel.Id)
                    {
                        sbR = agg.RealizedNetR; sbE = agg.TotalEquityR;
                        agg = agg with { DeltaRealizedVsBaseR = 0m, DeltaEquityVsBaseR = 0m };
                    }
                    indAgg.Add(agg);
                    perStrat13.Add(agg);
                }
            }
        }

        // Model J: Unified Position Manager (with +0.50 ATR SL + structural trailing so NO immortal hanging open trades!)
        var unifiedAgg = new List<PmAggregateMetrics>();
        foreach (var (tierLabel, pred) in tierGroups)
        {
            var tierSigs = ordered.Where(pred).ToArray();
            if (tierSigs.Length == 0) continue;
            unifiedAgg.AddRange(RunUnifiedPositionManager(tierLabel, tierSigs, symCtx, base1x));
        }

        // Cost sensitivity @ 1.5x and 2.0x on StrictLiveBase, StrictLiveNew, StrictLiveAll, ReclassifiedLive20Coin, BackfillHistory
        var costSens = new List<PmAggregateMetrics>();
        foreach (var mult in new[] { 1.0m, 1.5m, 2.0m })
        {
            foreach (var (tierLabel, pred) in tierGroups.Where(t => t.Label is "StrictLiveBase" or "StrictLiveNew" or "StrictLiveAll" or "ReclassifiedLive20Coin" or "BackfillHistory"))
            {
                var tierSigs = ordered.Where(pred).ToArray();
                if (tierSigs.Length == 0) continue;
                decimal bReal = 0m, bEq = 0m;
                foreach (var model in Models)
                {
                    var ocs = tierSigs.Select(s =>
                    {
                        if (!CanSimulate(s, symCtx, out var ctx)) return SkippedOutcome(s, model.Id, "unfilled");
                        if (mult == 1.0m && cache1x.TryGetValue((model.Id, s.SignalId), out var cached)) return cached;
                        return SimulateSingle(s, model, ctx, peersBySym[s.Symbol], mult, mult == 1.0m ? base1x[s.SignalId] : null);
                    }).ToArray();
                    var portOcs = ApplySequentialPortfolio(tierSigs, ocs, applyCorrCap3R: model.Id == "MK_full_safe_add");
                    var ap = Aggregate(tierLabel, "ALL", "PortfolioSequential", model.Family, model.Id, mult, tierSigs.Length, portOcs, model.Id == baseModel.Id ? 0m : bReal, model.Id == baseModel.Id ? 0m : bEq);
                    if (model.Id == baseModel.Id) { bReal = ap.RealizedNetR; bEq = ap.TotalEquityR; ap = ap with { DeltaRealizedVsBaseR = 0m, DeltaEquityVsBaseR = 0m }; }
                    costSens.Add(ap);
                }
            }
        }

        // Completed horizons strictly excluding incomplete observations
        var completedHorizons = BuildCompletedHorizons(pathList);

        // Control cases + NEARUSDT detailed chain/simulations + SOL/AAVE sync (with exact BTC -1.00% vs -1.28%!)
        var controlCases = BuildControlCases(ordered, pathMap, cache1x);
        var nearChain = BuildNearChain(ordered);
        var nearSims = BuildNearSimulations(ordered, symCtx);
        var solAaveSync = BuildSolAaveSync(ordered, base1x, symCtx);

        // Visual traces for StrictLiveBase + StrictLiveNew + ReclassifiedLive20Coin + Recovery + control cases
        var visualSigs = ordered
            .Where(s => s.Tier is PmSampleTier.StrictLiveBase or PmSampleTier.StrictLiveNew or PmSampleTier.ReclassifiedLive20Coin or PmSampleTier.Recovery
                || controlCases.Any(c => c.SignalId == s.SignalId))
            .GroupBy(s => s.SignalId, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderByDescending(s => s.DecisionUtc)
            .ToArray();

        var visualTrades = new List<PmVisualTrade>(visualSigs.Length);
        foreach (var sig in visualSigs)
        {
            if (!symCtx.TryGetValue(sig.Symbol, out var ctx) || sig.EntryPrice is not > 0 || sig.InitialStop is not > 0) continue;
            long anchorMs = (sig.EntryUtc ?? sig.DecisionUtc).ToUnixTimeMilliseconds();
            var c5 = SliceCandles5m(ctx.Minutes, anchorMs - 24L * HourMs, Math.Min(anchorMs + Horizon72hMs, input.AsOfUtc.ToUnixTimeMilliseconds()));
            var dict = new Dictionary<string, PmVisualModelOverlay>(StringComparer.Ordinal);
            foreach (var mid in VisualModelIds)
            {
                if (!cache1x.TryGetValue((mid, sig.SignalId), out var o)) continue;
                dict[mid] = new PmVisualModelOverlay(
                    o.RealizedNetR, o.UnrealizedR, o.TotalEquityR, o.RealizedGrossR,
                    o.CommissionsR, o.SlippageAndSpreadR, o.FundingR,
                    o.AvgEntry, o.HardStop, o.FinalStop, o.TrueBePrice, o.FinalExit,
                    o.Closed ? "Closed" : (o.Active ? "Active" : "Skipped"),
                    o.ExitReason, o.MaxCumulativePositionRiskR,
                    o.SavedFromStop, o.ExitedAtBe, o.LostWinnerAfterBe, o.Events);
            }
            pathMap.TryGetValue(sig.SignalId, out var pm);
            visualTrades.Add(new PmVisualTrade(
                sig.SignalId, sig.Symbol, sig.Strategy, sig.Side, sig.Tier.ToString(), sig.RawOrigin, sig.State,
                anchorMs, sig.EntryUtc?.ToUnixTimeMilliseconds(), sig.ExitUtc?.ToUnixTimeMilliseconds(),
                sig.EntryPrice.Value, sig.InitialStop.Value, sig.Target, sig.ExitPrice, sig.JournalNetR,
                pm?.Mfe72R ?? 0m, pm?.Mae72R ?? 0m, c5, dict));
        }

        return new PmFullStudyResult(
            input.BaseCutoffUtc, input.AsOfUtc, pathList, completedHorizons, parityRows,
            indAgg, portAgg, unifiedAgg, costSens, perStrat13, concRows, symAttrRows,
            controlCases, nearChain, nearSims, solAaveSync, visualTrades);
    }

    private static bool CanSimulate(PmSignal sig, Dictionary<string, SymbolContext> symCtx, out SymbolContext ctx)
    {
        if (sig.EntryPrice is > 0 && sig.InitialStop is > 0 && sig.EntryUtc.HasValue
            && symCtx.TryGetValue(sig.Symbol, out var c) && c.Minutes.Length > 0)
        {
            bool dirOk = sig.Side == "Long" ? sig.InitialStop.Value < sig.EntryPrice.Value : sig.InitialStop.Value > sig.EntryPrice.Value;
            if (dirOk) { ctx = c; return true; }
        }
        ctx = null!;
        return false;
    }

    private static PmTradeOutcome SimulateSingle(
        PmSignal sig,
        ModelSpec model,
        SymbolContext ctx,
        PmSignal[] sameSymbolPeers,
        decimal costMult,
        PmTradeOutcome? baseline)
    {
        int sign = sig.Side == "Long" ? 1 : -1;
        decimal baseEntry = sig.EntryPrice!.Value;
        decimal origSl = sig.InitialStop!.Value;
        decimal baseRiskDist = Math.Abs(baseEntry - origSl);
        if (baseRiskDist <= 0) return SkippedOutcome(sig, model.Id, "zero-risk-dist");

        decimal tick = ctx.Spec.TickSize > 0 ? ctx.Spec.TickSize : 0.0001m;
        long entryMs = sig.EntryUtc!.Value.ToUnixTimeMilliseconds();
        int startIdx = ctx.LowerBound(entryMs);
        if (startIdx >= ctx.Minutes.Length) return SkippedOutcome(sig, model.Id, "no-future-1m-bars");

        decimal atr = ctx.AtrAtOrBefore(entryMs);
        if (atr <= 0) atr = baseRiskDist;

        // Hard emergency stop (used for BOTH initial sizing AND catastrophic cap!)
        decimal hardStop = model.ExpandAtr050
            ? RoundTick(origSl - sign * 0.50m * atr, tick, sign < 0)
            : origSl;
        decimal softStop = model.SoftCloseMinutes > 0 ? origSl : hardStop;
        decimal effRiskDist = Math.Abs(baseEntry - hardStop);
        if (effRiskDist <= 0) effRiskDist = baseRiskDist;

        // Strict risk budget = 1.0R (= baseRiskDist * 1.0 unit)!
        // For MG (Re-Entry): reserve 0.60R for attempt #1 and 0.40R for attempt #2 → ALWAYS <= 1.0R total!
        decimal maxIdeaRiskUnits = baseRiskDist;
        decimal fullQty = (model.ReEntryMode != "none" ? 0.60m : 1.0m) * (baseRiskDist / effRiskDist);
        decimal reentryQty = model.ReEntryMode != "none" ? 0.40m * (baseRiskDist / effRiskDist) : 0m;
        decimal initQty = model.ManagedScale50_25_25 ? fullQty * 0.50m : fullQty;

        bool isBe15PctBaseline = !model.StructBe && sig.ExitPolicy.Contains("be1.5", StringComparison.OrdinalIgnoreCase);

        decimal? fixedTp = model.DropFixedTp ? null : sig.Target;
        if (model.PartialMode != "none") fixedTp = null; // partial legs handle targets
        if (fixedTp.HasValue && (sign > 0 ? fixedTp <= baseEntry : fixedTp >= baseEntry)) fixedTp = null;

        // Partial TP legs (R measured in effective risk unit from entry to hardStop!)
        var partialLegs = BuildPartialLegs(model, baseEntry, effRiskDist, sign, sig.Target, tick);
        bool[] partialDone = new bool[partialLegs.Length];

        // Accounting strictly separated: realized vs unrealized, commissions vs slippage vs funding
        decimal openQty = initQty;
        decimal totalFilledQty = initQty;
        decimal avgEntry = baseEntry;
        decimal sl = hardStop;

        decimal initPlannedRiskR = Math.Min(1.0m, Math.Abs(avgEntry - hardStop) * openQty / maxIdeaRiskUnits);
        decimal maxCumRiskR = initPlannedRiskR;
        decimal floatGivebackRiskR = 0m;

        decimal realizedGrossUnits = 0m;
        decimal commUnits = EntryCommUnits(baseEntry, initQty, false, costMult);
        decimal slipUnits = EntrySlipUnits(baseEntry, initQty, false, costMult);
        decimal fundingUnits = 0m;
        int fundIdx = ctx.FundingLowerBound(entryMs);

        decimal peakFavR = 0m;
        decimal lastClose = baseEntry;
        decimal? finalExit = null;
        long? exitMs = null;
        string exitReason = "open";
        decimal? attempt1Exit = null;
        long? attempt1ExitMs = null;
        string? attempt1Reason = null;

        bool beMovedExplicitly = false;
        decimal? bePriceRecorded = null;
        bool hitBeZoneExit = false;
        bool lostWinner = false;
        bool dipped = false;
        bool scaledAdd1 = false, scaledAdd2 = false, pyrDone = false, reentryDone = false, waitingReentry = false;
        int addsCount = 0, reEntriesCount = 0, partialsCount = 0;

        var events = new List<PmFillEvent>(8)
        {
            new(entryMs, "Entry", baseEntry, Math.Round(openQty, 4), baseEntry, sl,
                model.SoftCloseMinutes > 0 ? $"soft={softStop},hard={hardStop}" : model.Id)
        };

        var repeatPeers = model.ReEntryMode == "bot_repeat"
            ? sameSymbolPeers.Where(p => p.SignalId != sig.SignalId && p.Side == sig.Side && p.Strategy == sig.Strategy && p.DecisionUtc > sig.DecisionUtc).ToArray()
            : model.ReEntryMode == "other_strat"
                ? sameSymbolPeers.Where(p => p.SignalId != sig.SignalId && p.Side == sig.Side && p.Strategy != sig.Strategy && p.DecisionUtc > sig.DecisionUtc).ToArray()
                : [];

        long lastProcessedHour = (entryMs / HourMs) * HourMs;
        decimal runningExtreme = baseEntry;
        decimal? ema21Prev = ctx.Ema21AtOrBefore(lastProcessedHour);

        for (int i = startIdx; i < ctx.Minutes.Length; i++)
        {
            var b = ctx.Minutes[i];
            lastClose = b.Close;

            // Funding settlements
            while (fundIdx < ctx.Funding.Length && ctx.Funding[fundIdx].TimestampMs <= b.CloseMs)
            {
                if (openQty > 0)
                    fundingUnits += -sign * openQty * b.Close * ctx.Funding[fundIdx].Rate;
                fundIdx++;
            }

            // Re-entry waiting state (only 1 allowed attempt, strictly capped within remaining 1.0R budget!)
            if (waitingReentry)
            {
                bool reTrig = model.ReEntryMode switch
                {
                    "reclaim15m" => b.CloseMs % (15L * MinuteMs) == 0 && (sign > 0 ? b.Close > origSl && b.Close > b.Open : b.Close < origSl && b.Close < b.Open),
                    "struct1h" => b.CloseMs % HourMs == 0 && ctx.ConfirmedHigherLowOrLowerHigh(b.CloseMs, sign, origSl),
                    "bot_repeat" or "other_strat" => repeatPeers.Any(p => p.DecisionUtc.ToUnixTimeMilliseconds() <= b.CloseMs && p.DecisionUtc.ToUnixTimeMilliseconds() > (exitMs ?? entryMs)),
                    _ => false
                };
                if (reTrig)
                {
                    waitingReentry = false;
                    reentryDone = true;
                    decimal rePrice = RoundTick(b.Close + sign * b.Close * (HalfSpreadRate + BaseMarketSlippageRate) * costMult, tick, sign > 0);
                    decimal reHardSl = RoundTick(origSl - sign * 0.50m * atr, tick, sign < 0);
                    decimal reDist = Math.Abs(rePrice - reHardSl);
                    decimal alreadyLost = Math.Max(0m, -realizedGrossUnits + commUnits + slipUnits - fundingUnits);
                    decimal remainingBudget = maxIdeaRiskUnits - alreadyLost;
                    decimal estCostPerUnit = rePrice * (TakerFeeRate + HalfSpreadRate + BaseMarketSlippageRate) * costMult * 2m;
                    decimal maxBudgetForAttempt2 = Math.Min(0.40m * maxIdeaRiskUnits, remainingBudget);
                    decimal safeQty = (remainingBudget > 0.05m * maxIdeaRiskUnits && reDist + estCostPerUnit > 0)
                        ? Math.Min(reentryQty, maxBudgetForAttempt2 / (reDist + estCostPerUnit))
                        : 0m;
                    decimal prospComm = commUnits + EntryCommUnits(rePrice, safeQty, false, costMult);
                    decimal prospSlip = slipUnits + EntrySlipUnits(rePrice, safeQty, false, costMult);
                    decimal newCumRisk = safeQty > 0
                        ? Math.Max(0m, (-realizedGrossUnits + prospComm + prospSlip - fundingUnits) + Math.Max(0m, sign * (rePrice - reHardSl) * safeQty)) / maxIdeaRiskUnits
                        : 99m;
                    if (safeQty > 0m && reDist > 0m && newCumRisk <= 1.005m)
                    {
                        reEntriesCount++;
                        openQty = safeQty;
                        totalFilledQty += safeQty;
                        avgEntry = rePrice;
                        sl = reHardSl;
                        hardStop = reHardSl;
                        softStop = reHardSl;
                        beMovedExplicitly = false;
                        commUnits = prospComm;
                        slipUnits = prospSlip;
                        if (newCumRisk > maxCumRiskR) maxCumRiskR = newCumRisk;
                        events.Add(new(b.CloseMs, "ReEntry", rePrice, Math.Round(safeQty, 4), avgEntry, sl, model.ReEntryMode));
                    }
                    else
                    {
                        finalExit = attempt1Exit;
                        exitMs = attempt1ExitMs;
                        exitReason = (attempt1Reason ?? "stop") + "-no-reentry";
                        break;
                    }
                }
                else if (b.CloseMs > entryMs + Horizon72hMs)
                {
                    waitingReentry = false;
                    finalExit = attempt1Exit;
                    exitMs = attempt1ExitMs;
                    exitReason = (attempt1Reason ?? "stop") + "-no-reentry";
                    break;
                }
                continue;
            }

            if (openQty <= 0) break;

            decimal favExtreme = sign > 0 ? b.High : b.Low;
            if (sign > 0 ? favExtreme > runningExtreme : favExtreme < runningExtreme) runningExtreme = favExtreme;
            decimal favPrice = sign > 0 ? (b.High - baseEntry) : (baseEntry - b.Low);
            decimal favR = favPrice / maxIdeaRiskUnits;
            decimal favPct = 100m * favPrice / baseEntry;
            if (favR > peakFavR) peakFavR = favR;
            if (sign > 0 ? b.Low < baseEntry - 0.10m * atr : b.High > baseEntry + 0.10m * atr) dipped = true;

            // Model H: Managed confirmed scaling (50% + 25% + 25%, NO averaging down into loss!)
            if (model.ManagedScale50_25_25)
            {
                if (!scaledAdd1 && favR >= 0.50m && b.CloseMs % (15L * MinuteMs) == 0 && (sign > 0 ? b.Close > b.Open : b.Close < b.Open))
                {
                    decimal addQ = fullQty * 0.25m;
                    decimal addP = RoundTick(b.Close, tick, sign > 0);
                    TryAddWithinRiskCap(addQ, addP, sl, 1.00m, tick, ref openQty, ref totalFilledQty, ref avgEntry, ref commUnits, ref slipUnits, ref maxCumRiskR, ref addsCount, maxIdeaRiskUnits, realizedGrossUnits, costMult, sign, b.CloseMs, "scale-confirm-25%", events);
                    scaledAdd1 = true;
                }
                else if (scaledAdd1 && !scaledAdd2 && dipped && favR >= 0.75m && b.CloseMs % (15L * MinuteMs) == 0 && (sign > 0 ? b.Close > b.Open : b.Close < b.Open))
                {
                    decimal addQ = fullQty * 0.25m;
                    decimal addP = RoundTick(b.Close, tick, sign > 0);
                    TryAddWithinRiskCap(addQ, addP, sl, 1.00m, tick, ref openQty, ref totalFilledQty, ref avgEntry, ref commUnits, ref slipUnits, ref maxCumRiskR, ref addsCount, maxIdeaRiskUnits, realizedGrossUnits, costMult, sign, b.CloseMs, "scale-pullback-25%", events);
                    scaledAdd2 = true;
                }
            }

            // Model I / MK: Safe pyramiding ONLY into profit with strict cap (1.0R or 0.0R zero-risk after costs!)
            if (model.PyrMode != "none" && !pyrDone && favR >= 1.0m && b.CloseMs % (15L * MinuteMs) == 0 && (sign > 0 ? b.Close > b.Open : b.Close < b.Open))
            {
                decimal addFrac = model.PyrMode is "cap1r_50" or "zero_50" ? 0.50m : 0.25m;
                bool zeroRisk = model.PyrMode.StartsWith("zero_", StringComparison.Ordinal);
                decimal addQ = fullQty * addFrac;
                decimal addP = RoundTick(b.Close, tick, sign > 0);
                decimal newQ = openQty + addQ;
                decimal newAvg = (avgEntry * openQty + addP * addQ) / newQ;
                decimal estAllCosts = commUnits + slipUnits + EntryCommUnits(addP, addQ, false, costMult) + EntrySlipUnits(addP, addQ, false, costMult)
                    + ExitCommUnits(b.Close, newQ, false, costMult) + ExitSlipUnits(b.Close, newQ, false, costMult) - fundingUnits;
                decimal capUnits = zeroRisk ? -estAllCosts : (1.00m * maxIdeaRiskUnits - estAllCosts);
                // Solve for required SL such that (realizedGross + sign*(reqSl - newAvg)*newQ) >= -capUnits
                decimal reqSl = newAvg - sign * ((capUnits + realizedGrossUnits) / newQ);
                reqSl = RoundTick(reqSl, tick, sign > 0);
                bool validSl = sign > 0 ? reqSl < b.Close - tick * 2m && reqSl >= sl : reqSl > b.Close + tick * 2m && reqSl <= sl;
                if (validSl)
                {
                    decimal newStopRisk = Math.Max(0m, -(realizedGrossUnits + sign * (reqSl - newAvg) * newQ)) / maxIdeaRiskUnits;
                    if (newStopRisk <= (zeroRisk ? 0.005m : 1.005m))
                    {
                        sl = reqSl;
                        avgEntry = newAvg;
                        openQty = newQ;
                        totalFilledQty += addQ;
                        commUnits += EntryCommUnits(addP, addQ, false, costMult);
                        slipUnits += EntrySlipUnits(addP, addQ, false, costMult);
                        pyrDone = true;
                        addsCount++;
                        if (newStopRisk > maxCumRiskR) maxCumRiskR = newStopRisk;
                        decimal giveback = Math.Max(0m, sign * (b.Close - reqSl) * newQ) / maxIdeaRiskUnits;
                        if (giveback > floatGivebackRiskR) floatGivebackRiskR = giveback;
                        events.Add(new(b.CloseMs, "Add", addP, Math.Round(addQ, 4), avgEntry, sl, $"pyr-{model.PyrMode}"));
                    }
                }
            }

            // Explicit Structural BE / Baseline be1.5%
            decimal trueBe = ComputeTrueBePrice(avgEntry, sign, openQty, commUnits + slipUnits, fundingUnits, realizedGrossUnits, costMult, tick);
            if (!beMovedExplicitly)
            {
                bool trigBe = (isBe15PctBaseline && favPct >= 1.5m)
                    || (model.StructBe && b.CloseMs % HourMs == 0 && ctx.ConfirmedHigherLowOrLowerHigh(b.CloseMs, sign, avgEntry));
                if (trigBe && (sign > 0 ? trueBe > sl && trueBe < b.Close : trueBe < sl && trueBe > b.Close))
                {
                    sl = trueBe;
                    beMovedExplicitly = true;
                    bePriceRecorded = trueBe;
                    events.Add(new(b.CloseMs, "BeStop", trueBe, 0m, avgEntry, sl, isBe15PctBaseline ? "be1.5pct" : "struct-true-be"));
                }
            }

            // Check partial TP legs
            bool hitHardSlRaw = sign > 0 ? b.Low <= sl : b.High >= sl;
            if (partialLegs.Length > 0 && openQty > 0)
            {
                for (int p = 0; p < partialLegs.Length; p++)
                {
                    if (partialDone[p]) continue;
                    decimal legTp = partialLegs[p].Price;
                    bool hitLeg = sign > 0 ? b.High >= legTp : b.Low <= legTp;
                    if (hitLeg && !hitHardSlRaw)
                    {
                        decimal closeQ = Math.Min(openQty, fullQty * partialLegs[p].Frac);
                        if (closeQ > 0)
                        {
                            realizedGrossUnits += sign * (legTp - avgEntry) * closeQ;
                            commUnits += ExitCommUnits(legTp, closeQ, true, costMult);
                            openQty -= closeQ;
                            partialDone[p] = true;
                            partialsCount++;
                            events.Add(new(b.OpenMs, "PartialTp", legTp, Math.Round(closeQ, 4), avgEntry, sl, partialLegs[p].Label));
                            // Move remaining stop to true BE after first partial profit lock
                            if (p == 0 && openQty > 0.0001m && !beMovedExplicitly)
                            {
                                decimal postBe = ComputeTrueBePrice(avgEntry, sign, openQty, commUnits + slipUnits, fundingUnits, realizedGrossUnits, costMult, tick);
                                if (sign > 0 ? postBe > sl && postBe < legTp : postBe < sl && postBe > legTp)
                                {
                                    sl = postBe; beMovedExplicitly = true; bePriceRecorded = postBe;
                                    events.Add(new(b.OpenMs, "BeStop", postBe, 0m, avgEntry, sl, "true-be-after-tp1"));
                                }
                            }
                            if (openQty <= 0.0001m)
                            {
                                finalExit = legTp; exitMs = b.OpenMs; exitReason = "partial-completed";
                                break;
                            }
                        }
                    }
                }
                if (finalExit.HasValue) break;
            }

            // Stop checks (soft close + mandatory hard emergency cap!)
            bool stopFired = false;
            decimal stopFill = sl;
            bool stopRaisedAboveSoft = sign > 0 ? sl > softStop : sl < softStop;
            if (model.SoftCloseMinutes > 0 && !beMovedExplicitly && !stopRaisedAboveSoft)
            {
                if (sign > 0 ? b.Low <= hardStop : b.High >= hardStop)
                {
                    stopFired = true; stopFill = hardStop; exitReason = "hard-cap-stop";
                }
                else if (b.CloseMs % (model.SoftCloseMinutes * MinuteMs) == 0
                    && (sign > 0 ? b.Close <= softStop : b.Close >= softStop))
                {
                    // First available executable price = close/next open of confirming bar
                    stopFired = true;
                    stopFill = i + 1 < ctx.Minutes.Length ? ctx.Minutes[i + 1].Open : b.Close;
                    exitReason = $"soft-close-{model.SoftCloseMinutes}m";
                }
            }
            else if (hitHardSlRaw)
            {
                if (fixedTp.HasValue && (sign > 0 ? b.High >= fixedTp.Value : b.Low <= fixedTp.Value))
                {
                    var (slFirst, _) = ResolveTieBreak(ctx, b.OpenMs, sign, sl, fixedTp.Value);
                    if (slFirst) { stopFired = true; exitReason = beMovedExplicitly ? "breakeven-stop" : "intrabar-stop"; }
                }
                else
                {
                    stopFired = true;
                    exitReason = beMovedExplicitly ? "breakeven-stop" : "intrabar-stop";
                }
            }

            if (stopFired)
            {
                decimal slip = stopFill * (HalfSpreadRate + BaseMarketSlippageRate) * costMult;
                decimal execP = RoundTick(stopFill - sign * slip, tick, sign < 0);
                realizedGrossUnits += sign * (execP - avgEntry) * openQty;
                commUnits += ExitCommUnits(execP, openQty, false, costMult);
                slipUnits += slip * openQty;
                events.Add(new(b.OpenMs, beMovedExplicitly ? "BeStop" : (exitReason == "hard-cap-stop" ? "HardCapStop" : "Stop"), execP, Math.Round(openQty, 4), avgEntry, sl, exitReason));
                openQty = 0m;
                exitMs = b.OpenMs;

                decimal totalNetNow = (realizedGrossUnits - commUnits - slipUnits + fundingUnits) / maxIdeaRiskUnits;
                if (beMovedExplicitly && Math.Abs(totalNetNow) <= 0.15m)
                {
                    hitBeZoneExit = true;
                    // Check if price hit >= 2R before hitting original SL after BE stop
                    for (int j = i + 1; j < ctx.Minutes.Length && ctx.Minutes[j].OpenMs <= entryMs + Horizon72hMs; j++)
                    {
                        if (sign > 0 ? ctx.Minutes[j].Low <= origSl : ctx.Minutes[j].High >= origSl) break;
                        decimal af = sign > 0 ? (ctx.Minutes[j].High - baseEntry) : (baseEntry - ctx.Minutes[j].Low);
                        if (af / maxIdeaRiskUnits >= 2.0m) { lostWinner = true; break; }
                    }
                }

                if (model.ReEntryMode != "none" && !reentryDone && totalNetNow < -0.1m)
                {
                    attempt1Exit = execP;
                    attempt1ExitMs = b.OpenMs;
                    attempt1Reason = exitReason;
                    waitingReentry = true;
                    continue;
                }

                finalExit = execP;
                break;
            }

            // Full fixed TP
            if (fixedTp.HasValue && (sign > 0 ? b.High >= fixedTp.Value : b.Low <= fixedTp.Value))
            {
                decimal tpExec = fixedTp.Value;
                realizedGrossUnits += sign * (tpExec - avgEntry) * openQty;
                commUnits += ExitCommUnits(tpExec, openQty, true, costMult);
                events.Add(new(b.OpenMs, "FinalExit", tpExec, Math.Round(openQty, 4), avgEntry, sl, "fixed-target"));
                openQty = 0m; finalExit = tpExec; exitMs = b.OpenMs; exitReason = "fixed-target";
                break;
            }

            // Causal hourly trailing update (only moves SL in risk-reducing direction!)
            long curHour = (b.CloseMs / HourMs) * HourMs;
            string effectiveTrail = model.TrailMode != "none"
                ? model.TrailMode
                : (fixedTp is null ? "trail21" : "none");
            if (effectiveTrail != "none" && b.CloseMs == curHour && curHour > lastProcessedHour)
            {
                lastProcessedHour = curHour;
                decimal hAtr = ctx.AtrAtOrBefore(curHour);
                decimal? cand = null;
                if (effectiveTrail == "trail21")
                {
                    decimal? ema = ctx.Ema21AtOrBefore(curHour);
                    if (ema.HasValue && hAtr > 0) cand = ema.Value - sign * 0.50m * hAtr;
                }
                else if (effectiveTrail == "atr" && hAtr > 0)
                {
                    cand = runningExtreme - sign * 2.0m * hAtr;
                }
                else if (effectiveTrail == "struct")
                {
                    cand = ctx.LastCausalSwing(curHour, sign);
                }
                if (cand.HasValue)
                {
                    decimal rCand = RoundTick(cand.Value, tick, sign < 0);
                    if (sign > 0 ? rCand > sl && rCand < b.Close - tick * 2m : rCand < sl && rCand > b.Close + tick * 2m)
                    {
                        sl = rCand;
                        // Moving trailing stop into profit is NOT a BE move!
                        if (sign > 0 ? sl > avgEntry : sl < avgEntry)
                        {
                            decimal gb = Math.Max(0m, sign * (b.Close - sl) * openQty) / maxIdeaRiskUnits;
                            if (gb > floatGivebackRiskR) floatGivebackRiskR = gb;
                        }
                    }
                }
                ema21Prev = ctx.Ema21AtOrBefore(curHour);
            }
        }
        _ = ema21Prev;

        if (waitingReentry && openQty <= 0.0001m && attempt1Exit.HasValue)
        {
            finalExit = attempt1Exit;
            exitMs = attempt1ExitMs;
            exitReason = (attempt1Reason ?? "stop") + "-no-reentry";
        }

        bool closed = finalExit.HasValue && openQty <= 0.0001m;
        decimal unrealizedUnits = (!closed && openQty > 0) ? sign * (lastClose - avgEntry) * openQty : 0m;
        decimal realGrossR = realizedGrossUnits / maxIdeaRiskUnits;
        decimal commR = commUnits / maxIdeaRiskUnits;
        decimal slipR = slipUnits / maxIdeaRiskUnits;
        decimal fundR = fundingUnits / maxIdeaRiskUnits;
        decimal totCostsR = commR + slipR;
        // For strictly closed trades RealizedNetR includes full trade P&L; for active trades RealizedNetR only counts closed partial legs minus incurred costs!
        decimal realNetR = (realizedGrossUnits - commUnits - slipUnits + fundingUnits) / maxIdeaRiskUnits;
        decimal unrealR = unrealizedUnits / maxIdeaRiskUnits;
        decimal totalEqR = realNetR + unrealR;

        decimal curStopRiskR = openQty > 0 ? Math.Max(0m, -(realizedGrossUnits + sign * (sl - avgEntry) * openQty)) / maxIdeaRiskUnits : 0m;
        decimal realLossWithCosts = (closed && realNetR < 0m) ? Math.Abs(realNetR) : 0m;
        decimal capPct = (closed && peakFavR > 0.05m) ? Math.Round(100m * realNetR / peakFavR, 2) : 0m;

        // Clean diagnostics vs baseline (baseline vs baseline MUST be 0/0/0!)
        bool isSelfBase = baseline is null;
        bool wasBaseStop = !isSelfBase && baseline!.Closed && baseline.RealizedNetR < -0.50m;
        bool savedStop = wasBaseStop && closed && realNetR > baseline!.RealizedNetR + 0.35m;
        bool turnedWin = !isSelfBase && baseline!.Closed && baseline.RealizedNetR < -0.10m && closed && realNetR > 0.05m;
        bool turnedBe = !isSelfBase && baseline!.Closed && baseline.RealizedNetR < -0.10m && closed && realNetR >= -0.10m && realNetR <= 0.05m;
        bool worsened = !isSelfBase && baseline!.Closed && baseline.RealizedNetR < 0m && closed && realNetR < baseline.RealizedNetR - 0.15m;
        if (!isSelfBase && hitBeZoneExit && baseline!.Closed && baseline.RealizedNetR > 0.35m) lostWinner = true;

        return new PmTradeOutcome(
            sig.SignalId, sig.Symbol, sig.Strategy, sig.Tier, model.Id, sig.Side,
            Opened: true, Closed: closed, Active: !closed, Skipped: false,
            exitReason, entryMs, exitMs,
            baseEntry, Math.Round(avgEntry, 8), origSl, hardStop, Math.Round(sl, 8), finalExit,
            Math.Round(totalFilledQty, 4),
            Math.Round(initPlannedRiskR, 4), Math.Round(curStopRiskR, 4), Math.Round(maxCumRiskR, 4),
            Math.Round(floatGivebackRiskR, 4), Math.Round(realLossWithCosts, 4),
            Math.Round(realGrossR, 4), Math.Round(realNetR, 4), Math.Round(unrealR, 4), Math.Round(totalEqR, 4),
            Math.Round(commR, 4), Math.Round(slipR, 4), Math.Round(fundR, 4), Math.Round(totCostsR, 4),
            Math.Round(peakFavR, 3), capPct,
            wasBaseStop, savedStop, turnedWin, turnedBe, hitBeZoneExit, lostWinner, worsened,
            addsCount, reEntriesCount, partialsCount, bePriceRecorded, events);
    }

    private static void TryAddWithinRiskCap(
        decimal addQty, decimal addPrice, decimal sl, decimal maxRiskR, decimal tick,
        ref decimal openQty, ref decimal totalFilledQty, ref decimal avgEntry,
        ref decimal commUnits, ref decimal slipUnits, ref decimal maxCumRiskR, ref int addsCount,
        decimal maxIdeaRiskUnits, decimal realizedGrossUnits, decimal costMult, int sign, long tsMs, string note, List<PmFillEvent> events)
    {
        _ = tick;
        decimal newQ = openQty + addQty;
        decimal newAvg = (avgEntry * openQty + addPrice * addQty) / newQ;
        decimal newCumRisk = Math.Max(0m, -(realizedGrossUnits + sign * (sl - newAvg) * newQ)) / maxIdeaRiskUnits;
        if (newCumRisk > maxRiskR + 0.005m) return;
        openQty = newQ;
        totalFilledQty += addQty;
        avgEntry = newAvg;
        commUnits += EntryCommUnits(addPrice, addQty, false, costMult);
        slipUnits += EntrySlipUnits(addPrice, addQty, false, costMult);
        addsCount++;
        if (newCumRisk > maxCumRiskR) maxCumRiskR = newCumRisk;
        events.Add(new(tsMs, "Add", addPrice, Math.Round(addQty, 4), avgEntry, sl, note));
    }

    private static (decimal Price, decimal Frac, string Label)[] BuildPartialLegs(
        ModelSpec model, decimal entry, decimal effRiskDist, int sign, decimal? origTp, decimal tick)
    {
        decimal P(decimal dist) => RoundTick(entry + sign * dist, tick, sign > 0);
        return model.PartialMode switch
        {
            "d_25_25_50" => [(P(1.0m * effRiskDist), 0.25m, "tp-1R-25%"), (P(2.0m * effRiskDist), 0.25m, "tp-2R-25%")],
            "e_50_origtp" => origTp.HasValue && (sign > 0 ? origTp > entry : origTp < entry)
                ? [(origTp.Value, 0.50m, "tp-orig-50%")]
                : [(P(1.5m * effRiskDist), 0.50m, "tp-fallback-1.5R-50%")],
            _ => []
        };
    }

    private static decimal ComputeTrueBePrice(
        decimal avgEntry, int sign, decimal openQty, decimal costsIncurred, decimal fundingUnits, decimal realizedGross, decimal costMult, decimal tick)
    {
        if (openQty <= 0) return avgEntry;
        decimal estExitCost = openQty * avgEntry * (TakerFeeRate + HalfSpreadRate + BaseMarketSlippageRate) * costMult;
        decimal needed = (costsIncurred + estExitCost - fundingUnits - realizedGross) / openQty;
        return RoundTick(avgEntry + sign * Math.Max(0m, needed), tick, sign > 0);
    }

    private static decimal EntryCommUnits(decimal p, decimal q, bool maker, decimal mult) => p * q * (maker ? MakerFeeRate : TakerFeeRate) * mult;
    private static decimal EntrySlipUnits(decimal p, decimal q, bool maker, decimal mult) => maker ? 0m : p * q * (HalfSpreadRate + BaseMarketSlippageRate) * mult;
    private static decimal ExitCommUnits(decimal p, decimal q, bool maker, decimal mult) => p * q * (maker ? MakerFeeRate : TakerFeeRate) * mult;
    private static decimal ExitSlipUnits(decimal p, decimal q, bool maker, decimal mult) => maker ? 0m : p * q * (HalfSpreadRate + BaseMarketSlippageRate) * mult;

    private static PmTradeOutcome SkippedOutcome(PmSignal sig, string modelId, string reason) =>
        new(sig.SignalId, sig.Symbol, sig.Strategy, sig.Tier, modelId, sig.Side,
            false, false, false, true, reason, null, null,
            sig.EntryPrice ?? 0m, sig.EntryPrice ?? 0m, sig.InitialStop ?? 0m, sig.InitialStop ?? 0m, sig.InitialStop ?? 0m, null,
            0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m,
            false, false, false, false, false, false, false, 0, 0, 0, null, []);

    private static PmTradeOutcome[] ApplySequentialPortfolio(PmSignal[] sigs, PmTradeOutcome[] outcomes, bool applyCorrCap3R)
    {
        var occupied = new Dictionary<string, long>(StringComparer.Ordinal);
        var activeSideEnd = new List<(string Side, long ExitMs, decimal RiskR)>();
        var result = new PmTradeOutcome[outcomes.Length];
        for (int i = 0; i < sigs.Length; i++)
        {
            var o = outcomes[i];
            if (!o.Opened || !o.EntryMs.HasValue) { result[i] = o; continue; }
            long en = o.EntryMs.Value;
            activeSideEnd.RemoveAll(a => a.ExitMs <= en);
            string key = $"{sigs[i].Strategy}|{sigs[i].Symbol}";
            if (occupied.TryGetValue(key, out long until) && en <= until)
            {
                result[i] = SkippedOutcome(sigs[i], o.ModelId, "skipped-occupied");
                continue;
            }
            if (applyCorrCap3R)
            {
                decimal sameSideRisk = activeSideEnd.Where(a => a.Side == sigs[i].Side).Sum(a => a.RiskR);
                if (sameSideRisk + o.InitialPlannedRiskR > 3.001m)
                {
                    result[i] = SkippedOutcome(sigs[i], o.ModelId, "skipped-corr-cap-3R");
                    continue;
                }
            }
            result[i] = o;
            long ex = o.ExitMs ?? long.MaxValue;
            occupied[key] = ex;
            activeSideEnd.Add((sigs[i].Side, ex, o.InitialPlannedRiskR));
        }
        return result;
    }

    private static List<PmAggregateMetrics> RunUnifiedPositionManager(
        string tierLabel, PmSignal[] tierSigs, Dictionary<string, SymbolContext> symCtx, Dictionary<string, PmTradeOutcome> base1x)
    {
        var ordered = tierSigs
            .Where(s => s.EntryPrice is > 0 && s.InitialStop is > 0 && s.EntryUtc.HasValue && symCtx.ContainsKey(s.Symbol))
            .OrderBy(s => s.EntryUtc!.Value).ThenBy(s => s.Symbol, StringComparer.Ordinal).ToArray();
        if (ordered.Length == 0) return [];

        var portBaseOcs = ApplySequentialPortfolio(ordered, ordered.Select(s => base1x[s.SignalId]).ToArray(), false);
        var baseAgg = Aggregate(tierLabel, "ALL", "PortfolioSequential", "MJ_Unified", "MJ0_port_baseline_ref", 1.0m, ordered.Length, portBaseOcs, 0m, 0m);
        var results = new List<PmAggregateMetrics> { baseAgg with { DeltaRealizedVsBaseR = 0m, DeltaEquityVsBaseR = 0m } };

        foreach (var (id, oppPolicy) in new[] { ("MJ1_unified_opp_ignore", "ignore"), ("MJ2_unified_opp_be", "be"), ("MJ3_unified_opp_half", "half"), ("MJ4_unified_opp_close", "close") })
        {
            var outcomes = new List<PmTradeOutcome>();
            foreach (var grp in ordered.GroupBy(s => s.Symbol, StringComparer.Ordinal))
            {
                var ctx = symCtx[grp.Key];
                var tick = ctx.Spec.TickSize > 0 ? ctx.Spec.TickSize : 0.0001m;
                PmSignal? lead = null;
                int sign = 0;
                decimal qty = 0m, avg = 0m, sl = 0m, hardSl = 0m, riskUnit = 0m, realGross = 0m, comm = 0m, slip = 0m, fund = 0m, peakFav = 0m;
                long lastMs = 0, lastHour = 0;
                int fIdx = 0, adds = 0, parts = 0;
                decimal lastClose = 0m;
                var events = new List<PmFillEvent>();

                void Flush(bool closed, long? exMs, decimal? exPrice, string reason)
                {
                    if (lead is null) return;
                    decimal unreal = (!closed && qty > 0) ? sign * (lastClose - avg) * qty : 0m;
                    decimal rg = riskUnit > 0 ? realGross / riskUnit : 0m;
                    decimal cr = riskUnit > 0 ? comm / riskUnit : 0m;
                    decimal sr = riskUnit > 0 ? slip / riskUnit : 0m;
                    decimal fr = riskUnit > 0 ? fund / riskUnit : 0m;
                    decimal rn = rg - cr - sr + fr;
                    decimal ur = riskUnit > 0 ? unreal / riskUnit : 0m;
                    outcomes.Add(new PmTradeOutcome(
                        lead.SignalId, lead.Symbol, "UNIFIED", lead.Tier, id, lead.Side,
                        true, closed, !closed, false, reason,
                        lead.EntryUtc!.Value.ToUnixTimeMilliseconds(), exMs,
                        lead.EntryPrice!.Value, avg, lead.InitialStop!.Value, hardSl, sl, exPrice,
                        1m + adds * 0.25m, 1m, qty > 0 ? Math.Max(0m, -(realGross + sign * (sl - avg) * qty)) / riskUnit : 0m, 1m, 0m,
                        closed && rn < 0 ? Math.Abs(rn) : 0m,
                        Math.Round(rg, 4), Math.Round(rn, 4), Math.Round(ur, 4), Math.Round(rn + ur, 4),
                        Math.Round(cr, 4), Math.Round(sr, 4), Math.Round(fr, 4), Math.Round(cr + sr, 4),
                        Math.Round(peakFav, 3), closed && peakFav > 0.05m ? Math.Round(100m * rn / peakFav, 2) : 0m,
                        false, false, false, false, false, false, false, adds, 0, parts, null, events.ToArray()));
                    lead = null;
                }

                void AdvanceTo(long targetMs)
                {
                    if (lead is null || targetMs <= lastMs) return;
                    int idx = ctx.LowerBound(lastMs + 1);
                    while (idx < ctx.Minutes.Length && ctx.Minutes[idx].OpenMs <= targetMs)
                    {
                        var b = ctx.Minutes[idx];
                        lastClose = b.Close;
                        while (fIdx < ctx.Funding.Length && ctx.Funding[fIdx].TimestampMs <= b.CloseMs)
                        {
                            if (qty > 0) fund += -sign * qty * b.Close * ctx.Funding[fIdx].Rate;
                            fIdx++;
                        }
                        decimal fav = sign > 0 ? (b.High - lead.EntryPrice!.Value) : (lead.EntryPrice!.Value - b.Low);
                        if (fav / riskUnit > peakFav) peakFav = fav / riskUnit;
                        if (sign > 0 ? b.Low <= sl : b.High >= sl)
                        {
                            decimal sAmt = sl * (HalfSpreadRate + BaseMarketSlippageRate);
                            decimal exec = RoundTick(sl - sign * sAmt, tick, sign < 0);
                            realGross += sign * (exec - avg) * qty;
                            comm += ExitCommUnits(exec, qty, false, 1.0m);
                            slip += sAmt * qty;
                            events.Add(new(b.OpenMs, "Stop", exec, qty, avg, sl, "unified-struct-stop"));
                            qty = 0m;
                            Flush(true, b.OpenMs, exec, "unified-struct-stop");
                            return;
                        }
                        // Causal 1H structural trailing (so NO immortal hanging open positions!)
                        long ch = (b.CloseMs / HourMs) * HourMs;
                        if (b.CloseMs == ch && ch > lastHour)
                        {
                            lastHour = ch;
                            decimal? sw = ctx.LastCausalSwing(ch, sign);
                            if (sw.HasValue)
                            {
                                decimal rs = RoundTick(sw.Value, tick, sign < 0);
                                if (sign > 0 ? rs > sl && rs < b.Close - tick * 2m : rs < sl && rs > b.Close + tick * 2m) sl = rs;
                            }
                        }
                        lastMs = b.OpenMs;
                        idx++;
                    }
                }

                foreach (var sig in grp.OrderBy(x => x.EntryUtc!.Value))
                {
                    long sMs = sig.EntryUtc!.Value.ToUnixTimeMilliseconds();
                    AdvanceTo(sMs);
                    int sSign = sig.Side == "Long" ? 1 : -1;
                    decimal sEntry = sig.EntryPrice!.Value;
                    decimal sSl = sig.InitialStop!.Value;
                    if (sSign > 0 ? sSl >= sEntry : sSl <= sEntry) continue;

                    if (lead is null)
                    {
                        decimal atr = ctx.AtrAtOrBefore(sMs);
                        if (atr <= 0) atr = Math.Abs(sEntry - sSl);
                        hardSl = RoundTick(sSl - sSign * 0.50m * atr, tick, sSign < 0);
                        riskUnit = Math.Abs(sEntry - sSl);
                        qty = riskUnit / Math.Abs(sEntry - hardSl);
                        lead = sig; sign = sSign; avg = sEntry; sl = hardSl;
                        realGross = 0m; comm = EntryCommUnits(sEntry, qty, false, 1m); slip = EntrySlipUnits(sEntry, qty, false, 1m); fund = 0m; peakFav = 0m;
                        lastMs = sMs; lastHour = (sMs / HourMs) * HourMs; lastClose = sEntry; fIdx = ctx.FundingLowerBound(sMs);
                        adds = 0; parts = 0;
                        events = [new(sMs, "Entry", sEntry, Math.Round(qty, 4), avg, sl, sig.Strategy)];
                        continue;
                    }

                    if (sSign == sign)
                    {
                        // Confirming signal in same direction: only add 25% if risk stays <= 1.0R
                        decimal addQ = 0.25m;
                        decimal newQ = qty + addQ;
                        decimal newAvg = (avg * qty + sEntry * addQ) / newQ;
                        decimal estRisk = Math.Max(0m, -(realGross + sign * (sl - newAvg) * newQ)) / riskUnit;
                        if (estRisk <= 1.005m)
                        {
                            qty = newQ; avg = newAvg;
                            comm += EntryCommUnits(sEntry, addQ, false, 1m);
                            slip += EntrySlipUnits(sEntry, addQ, false, 1m);
                            adds++;
                            events.Add(new(sMs, "Add", sEntry, addQ, avg, sl, $"confirm:{sig.Strategy}"));
                        }
                        outcomes.Add(SkippedOutcome(sig, id, "dedup-unified"));
                    }
                    else
                    {
                        if (oppPolicy == "close")
                        {
                            decimal sAmt = sEntry * (HalfSpreadRate + BaseMarketSlippageRate);
                            decimal exec = RoundTick(sEntry - sign * sAmt, tick, sign < 0);
                            realGross += sign * (exec - avg) * qty;
                            comm += ExitCommUnits(exec, qty, false, 1m);
                            slip += sAmt * qty;
                            events.Add(new(sMs, "FinalExit", exec, Math.Round(qty, 4), avg, sl, $"opp-close:{sig.Strategy}"));
                            qty = 0m;
                            Flush(true, sMs, exec, $"opp-close:{sig.Strategy}");
                        }
                        else if (oppPolicy == "half" && qty > 0.25m)
                        {
                            decimal cut = qty * 0.5m;
                            realGross += sign * (sEntry - avg) * cut;
                            comm += ExitCommUnits(sEntry, cut, false, 1m);
                            qty -= cut; parts++;
                            events.Add(new(sMs, "PartialTp", sEntry, Math.Round(cut, 4), avg, sl, $"opp-half:{sig.Strategy}"));
                        }
                        else if (oppPolicy == "be")
                        {
                            decimal be = ComputeTrueBePrice(avg, sign, qty, comm + slip, fund, realGross, 1m, tick);
                            if (sign > 0 ? be > sl && be < sEntry : be < sl && be > sEntry)
                            {
                                sl = be;
                                events.Add(new(sMs, "BeStop", be, 0m, avg, sl, $"opp-be:{sig.Strategy}"));
                            }
                        }
                        outcomes.Add(SkippedOutcome(sig, id, $"opp-{oppPolicy}"));
                    }
                }

                if (lead is not null)
                {
                    AdvanceTo(ctx.Minutes[^1].OpenMs);
                    if (lead is not null) Flush(false, null, null, "open");
                }
            }
            results.Add(Aggregate(tierLabel, "ALL", "PortfolioSequential", "MJ_Unified", id, 1.0m, ordered.Length, outcomes.ToArray(), baseAgg.RealizedNetR, baseAgg.TotalEquityR));
        }

        return results;
    }

    private static PmAggregateMetrics Aggregate(
        string tierLabel, string strategy, string mode, string family, string modelId, decimal costMult,
        int availSignals, PmTradeOutcome[] outcomes, decimal baseRealizedR, decimal baseEquityR)
    {
        int opened = 0, closed = 0, active = 0, skipped = 0, adds = 0, reEnt = 0;
        int wins = 0, savedStops = 0, turnedWin = 0, turnedBe = 0, beExits = 0, lostW = 0, worsened = 0;
        decimal winSum = 0m, lossSum = 0m, realGross = 0m, realNet = 0m, unreal = 0m, comm = 0m, slip = 0m, fund = 0m;
        decimal maxPlanned = 0m, maxCum = 0m, worst = 0m, capSum = 0m; int capN = 0;
        int curLossStreak = 0, maxLossStreak = 0;

        // Strictly separate Closed DD vs MTM DD
        decimal eqClosed = 0m, peakClosed = 0m, ddClosed = 0m;
        decimal eqMtm = 0m, peakMtm = 0m, ddMtm = 0m;

        // Peak concurrent portfolio risk
        var riskEvents = new List<(long Ts, decimal Delta)>();

        foreach (var o in outcomes.OrderBy(x => x.EntryMs ?? long.MaxValue).ThenBy(x => x.SignalId, StringComparer.Ordinal))
        {
            if (o.Skipped || !o.Opened) { skipped++; continue; }
            opened++;
            adds += o.AddsCount;
            reEnt += o.ReEntriesCount;
            realGross += o.RealizedGrossR;
            realNet += o.RealizedNetR;
            unreal += o.UnrealizedR;
            comm += o.CommissionsR;
            slip += o.SlippageAndSpreadR;
            fund += o.FundingR;
            if (o.InitialPlannedRiskR > maxPlanned) maxPlanned = o.InitialPlannedRiskR;
            if (o.MaxCumulativePositionRiskR > maxCum) maxCum = o.MaxCumulativePositionRiskR;
            if (o.SavedFromStop) savedStops++;
            if (o.TurnedLossIntoWin) turnedWin++;
            if (o.TurnedLossIntoBe) turnedBe++;
            if (o.ExitedAtBe) beExits++;
            if (o.LostWinnerAfterBe) lostW++;
            if (o.WorsenedLoss) worsened++;

            if (o.EntryMs.HasValue)
            {
                riskEvents.Add((o.EntryMs.Value, o.InitialPlannedRiskR));
                if (o.ExitMs.HasValue) riskEvents.Add((o.ExitMs.Value, -o.InitialPlannedRiskR));
            }

            if (o.Closed)
            {
                closed++;
                if (o.RealizedNetR < worst) worst = o.RealizedNetR;
                if (o.RealizedNetR > 0m) { wins++; winSum += o.RealizedNetR; curLossStreak = 0; }
                else { lossSum += Math.Abs(o.RealizedNetR); curLossStreak++; if (curLossStreak > maxLossStreak) maxLossStreak = curLossStreak; }
                if (o.PeakFavR > 0.05m) { capSum += o.CapturePct; capN++; }
                eqClosed += o.RealizedNetR;
                if (eqClosed > peakClosed) peakClosed = eqClosed;
                decimal ddc = peakClosed - eqClosed;
                if (ddc > ddClosed) ddClosed = ddc;
            }
            else
            {
                active++;
            }

            eqMtm += o.TotalEquityR;
            if (eqMtm > peakMtm) peakMtm = eqMtm;
            decimal ddm = peakMtm - eqMtm;
            if (ddm > ddMtm) ddMtm = ddm;
        }

        decimal curPortRisk = 0m, maxPortRisk = 0m;
        foreach (var (_, delta) in riskEvents.OrderBy(e => e.Ts).ThenBy(e => e.Delta))
        {
            curPortRisk += delta;
            if (curPortRisk > maxPortRisk) maxPortRisk = curPortRisk;
        }

        int lossN = Math.Max(0, closed - wins);
        decimal wr = closed > 0 ? Math.Round(100m * wins / closed, 2) : 0m;
        decimal pf = lossSum > 0m ? Math.Round(winSum / lossSum, 3) : (winSum > 0m ? 99.999m : 0m);
        decimal avgWin = wins > 0 ? Math.Round(winSum / wins, 4) : 0m;
        decimal avgLoss = lossN > 0 ? Math.Round(-lossSum / lossN, 4) : 0m;
        decimal exp = closed > 0 ? Math.Round(outcomes.Where(x => x.Closed).Sum(x => x.RealizedNetR) / closed, 4) : 0m;
        decimal cap = capN > 0 ? Math.Round(capSum / capN, 2) : 0m;
        decimal totEq = realNet + unreal;

        return new PmAggregateMetrics(
            tierLabel, strategy, mode, family, modelId, costMult,
            availSignals, opened, closed, active, skipped, adds, reEnt,
            wr, pf, Math.Round(realGross, 4), Math.Round(realNet, 4), Math.Round(unreal, 4), Math.Round(totEq, 4),
            avgWin, avgLoss, exp, Math.Round(ddClosed, 4), Math.Round(ddMtm, 4), Math.Round(worst, 4),
            Math.Round(maxPlanned, 4), Math.Round(maxCum, 4), Math.Round(maxPortRisk, 4), maxLossStreak,
            savedStops, turnedWin, turnedBe, beExits, lostW, worsened, cap,
            Math.Round(comm, 4), Math.Round(slip, 4), Math.Round(fund, 4), Math.Round(comm + slip, 4),
            Math.Round(realNet - baseRealizedR, 4), Math.Round(totEq - baseEquityR, 4));
    }

    private static PmConcentrationRow ComputeConcentration(string tier, string mode, string modelId, PmTradeOutcome[] ocs)
    {
        var closed = ocs.Where(x => x.Closed).OrderByDescending(x => x.RealizedNetR).ToArray();
        decimal total = closed.Sum(x => x.RealizedNetR);
        decimal ex1 = closed.Skip(1).Sum(x => x.RealizedNetR);
        decimal ex3 = closed.Skip(3).Sum(x => x.RealizedNetR);
        decimal ex5 = closed.Skip(5).Sum(x => x.RealizedNetR);
        string top1 = closed.Length > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{closed[0].Symbol} {closed[0].Strategy} {closed[0].RealizedNetR:0.00}R")
            : "none";
        return new PmConcentrationRow(tier, mode, modelId, closed.Length, Math.Round(total, 4), Math.Round(ex1, 4), Math.Round(ex3, 4), Math.Round(ex5, 4), closed.Length > 0 ? closed[0].RealizedNetR : 0m, top1);
    }

    private static List<PmJournalParityRow> BuildJournalParity(PmSignal[] sigs, Dictionary<string, PmTradeOutcome> base1x)
    {
        var list = new List<PmJournalParityRow>(sigs.Length);
        foreach (var s in sigs)
        {
            base1x.TryGetValue(s.SignalId, out var m);
            decimal jR = s.JournalNetR ?? 0m;
            decimal mR = m?.RealizedNetR ?? 0m;
            decimal diff = s.JournalNetR.HasValue && m is not null && m.Closed ? Math.Round(mR - jR, 4) : 0m;
            string expl = m is null ? "no-entry-or-stop"
                : (s.State != (m.Closed ? "Closed" : "Active") ? $"state-diff:{s.State}->{(m.Closed ? "Closed" : "Active")} (1m intrabar/EMA21 vs journal)"
                : (Math.Abs(diff) <= 0.12m ? "ok-1m-vs-1h-rounding" : "1m-fill/slippage/funding-diff"));
            string shortId = s.SignalId.Length > 12 ? s.SignalId[..12] : s.SignalId;
            list.Add(new PmJournalParityRow(shortId, s.Symbol, s.Strategy, s.Tier, s.State, s.JournalNetR, m is null ? "Skipped" : (m.Closed ? "Closed" : "Active"), mR, m?.UnrealizedR ?? 0m, diff, expl));
        }
        return list;
    }

    private static PmPathMetrics? ComputePathMetrics(PmSignal sig, SymbolContext ctx, DateTimeOffset asOfUtc)
    {
        _ = asOfUtc;
        bool hasEntry = sig.EntryPrice is > 0 && sig.EntryUtc.HasValue;
        decimal refP = hasEntry ? sig.EntryPrice!.Value : (sig.EntryPrice ?? ctx.CloseAtOrBefore(sig.DecisionUtc.ToUnixTimeMilliseconds()));
        if (refP <= 0) return null;
        decimal sl = sig.InitialStop ?? 0m;
        bool hasStop = sl > 0 && (sig.Side == "Long" ? sl < refP : sl > refP);
        decimal riskDist = hasStop ? Math.Abs(refP - sl) : refP * 0.01m;
        decimal riskPct = 100m * riskDist / refP;
        int sign = sig.Side == "Long" ? 1 : -1;
        long anchorMs = (sig.EntryUtc ?? sig.DecisionUtc).ToUnixTimeMilliseconds();
        long end72Ms = anchorMs + Horizon72hMs;
        long lastAvailMs = ctx.Minutes[^1].OpenMs;
        double availH = Math.Max(0.0, (lastAvailMs - anchorMs) / (double)HourMs);
        decimal atr = ctx.AtrAtOrBefore(anchorMs);
        if (atr <= 0) atr = riskDist;

        int startIdx = ctx.LowerBound(anchorMs);
        if (startIdx >= ctx.Minutes.Length) return null;

        decimal mfe72 = 0m, mae72 = 0m, mfeNow = 0m, maeNow = 0m;
        double? tMfe = null, tBe = null, tSl = null, tTp = null;
        bool dipped = false, beHit = false;
        decimal tp = sig.Target ?? 0m;
        bool hasTp = tp > 0 && (sign > 0 ? tp > refP : tp < refP);
        var touches = new List<string>(4);
        string tie = "none";
        bool[] hitR = new bool[6];
        decimal[] rLvls = [0.5m, 1m, 1.5m, 2m, 3m, 5m];

        for (int i = startIdx; i < ctx.Minutes.Length; i++)
        {
            var b = ctx.Minutes[i];
            decimal fP = 100m * (sign > 0 ? b.High - refP : refP - b.Low) / refP;
            decimal aP = 100m * (sign > 0 ? b.Low - refP : refP - b.High) / refP;
            if (fP > mfeNow) mfeNow = fP;
            if (aP < maeNow) maeNow = aP;
            if (b.OpenMs > end72Ms) continue;

            if (fP > mfe72) { mfe72 = fP; tMfe = (b.OpenMs - anchorMs) / 60_000.0; }
            if (aP < mae72) mae72 = aP;
            if (aP < -0.1m) dipped = true;
            if (dipped && !beHit && fP >= 0.14m) { beHit = true; tBe = (b.OpenMs - anchorMs) / 60_000.0; }

            decimal fR = (sign > 0 ? b.High - refP : refP - b.Low) / riskDist;
            for (int k = 0; k < rLvls.Length; k++) if (!hitR[k] && fR >= rLvls[k]) hitR[k] = true;

            bool hS = hasStop && (sign > 0 ? b.Low <= sl : b.High >= sl);
            bool hT = hasTp && (sign > 0 ? b.High >= tp : b.Low <= tp);
            if (hS && hT && (tSl is null || tTp is null))
            {
                var (slFirst, used) = ResolveTieBreak(ctx, b.OpenMs, sign, sl, tp);
                tie = used;
                if (slFirst) { if (tSl is null) { tSl = (b.OpenMs - anchorMs) / 60_000.0; touches.Add("SL"); } if (tTp is null) { tTp = (b.OpenMs - anchorMs) / 60_000.0; touches.Add("TP"); } }
                else { if (tTp is null) { tTp = (b.OpenMs - anchorMs) / 60_000.0; touches.Add("TP"); } if (tSl is null) { tSl = (b.OpenMs - anchorMs) / 60_000.0; touches.Add("SL"); } }
            }
            else
            {
                if (hS && tSl is null) { tSl = (b.OpenMs - anchorMs) / 60_000.0; touches.Add("SL"); }
                if (hT && tTp is null) { tTp = (b.OpenMs - anchorMs) / 60_000.0; touches.Add("TP"); }
            }
        }

        decimal mfe72R = riskPct > 0 ? mfe72 / riskPct : 0m;
        decimal mae72R = riskPct > 0 ? mae72 / riskPct : 0m;
        decimal capNet = (sig.JournalNetR is { } jnr && mfe72R > 0.05m) ? Math.Round(100m * jnr / mfe72R, 2) : 0m;

        var postEntry = ComputeHorizons(ctx, anchorMs, refP, sign, riskDist, lastAvailMs);
        List<PmHorizonMetric> postStop = tSl.HasValue ? ComputeHorizons(ctx, anchorMs + (long)(tSl.Value * 60_000.0), refP, sign, riskDist, lastAvailMs) : [];
        List<PmHorizonMetric> postExit = sig.ExitUtc.HasValue ? ComputeHorizons(ctx, sig.ExitUtc.Value.ToUnixTimeMilliseconds(), refP, sign, riskDist, lastAvailMs) : [];

        return new PmPathMetrics(
            sig.SignalId, sig.Symbol, sig.Strategy, sig.Tier, sig.Side, sig.EntryUtc ?? sig.DecisionUtc,
            hasEntry, hasStop, sig.State == "Active", Math.Round(availH, 2),
            refP, sl, Math.Round(riskPct, 4), atr,
            Math.Round(mfe72, 3), Math.Round(mae72, 3), Math.Round(mfe72R, 3), Math.Round(mae72R, 3),
            Math.Round(mfeNow, 3), Math.Round(maeNow, 3),
            tMfe, tBe, tSl, tTp, touches.Count == 0 ? "none" : string.Join("->", touches), tie, capNet,
            hitR[0], hitR[1], hitR[2], hitR[3], hitR[4], hitR[5], postEntry, postStop, postExit);
    }

    private static List<PmCompletedHorizonSummary> BuildCompletedHorizons(List<PmPathMetrics> paths)
    {
        var list = new List<PmCompletedHorizonSummary>();
        foreach (var (anchorName, getter) in new (string, Func<PmPathMetrics, IReadOnlyList<PmHorizonMetric>>)[]
        {
            ("FromEntry", p => p.PostEntryHorizons),
            ("FromStop", p => p.PostStopHorizons)
        })
        {
            foreach (var (label, _) in Horizons)
            {
                var all = paths.Select(p => getter(p).FirstOrDefault(h => h.Label == label)).Where(h => h is not null).ToArray();
                var comp = all.Where(h => h!.Completed).ToArray();
                int inc = all.Length - comp.Length;
                if (comp.Length == 0)
                {
                    list.Add(new PmCompletedHorizonSummary(anchorName, label, 0, inc, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m));
                    continue;
                }
                list.Add(new PmCompletedHorizonSummary(
                    anchorName, label, comp.Length, inc,
                    Math.Round(comp.Average(h => h!.CloseFavPct ?? 0m), 3),
                    Math.Round(comp.Average(h => h!.MaxFavPct ?? 0m), 3),
                    Math.Round(comp.Average(h => h!.MaxAdvPct ?? 0m), 3),
                    Math.Round(comp.Average(h => h!.CloseFavR ?? 0m), 3),
                    Math.Round(comp.Average(h => h!.MaxFavR ?? 0m), 3),
                    Math.Round(100m * comp.Count(h => (h!.MaxFavR ?? 0m) >= 1.0m) / comp.Length, 2),
                    Math.Round(100m * comp.Count(h => (h!.MaxFavR ?? 0m) >= 2.0m) / comp.Length, 2),
                    Math.Round(100m * comp.Count(h => (h!.CloseFavPct ?? 0m) > 0m) / comp.Length, 2)));
            }
        }
        return list;
    }

    private static List<PmHorizonMetric> ComputeHorizons(
        SymbolContext ctx, long fromMs, decimal refPrice, int sign, decimal riskDist, long lastAvailMs)
    {
        var list = new List<PmHorizonMetric>(Horizons.Length + 1);
        int startIdx = ctx.LowerBound(fromMs);
        if (startIdx >= ctx.Minutes.Length) return list;
        decimal runFav = 0m, runAdv = 0m;
        int cur = startIdx;
        foreach (var (label, dur) in Horizons)
        {
            long tMs = fromMs + dur;
            if (tMs > lastAvailMs) { list.Add(new PmHorizonMetric(label, false, null, null, null, null, null, null)); continue; }
            while (cur < ctx.Minutes.Length && ctx.Minutes[cur].OpenMs <= tMs)
            {
                var b = ctx.Minutes[cur];
                decimal f = sign > 0 ? (b.High - refPrice) : (refPrice - b.Low);
                decimal a = sign > 0 ? (b.Low - refPrice) : (refPrice - b.High);
                if (f > runFav) runFav = f;
                if (a < runAdv) runAdv = a;
                cur++;
            }
            var endB = ctx.Minutes[Math.Max(startIdx, cur - 1)];
            decimal cf = sign > 0 ? (endB.Close - refPrice) : (refPrice - endB.Close);
            list.Add(new PmHorizonMetric(label, true, Math.Round(100m * cf / refPrice, 3), Math.Round(100m * runFav / refPrice, 3), Math.Round(100m * runAdv / refPrice, 3), Math.Round(cf / riskDist, 3), Math.Round(runFav / riskDist, 3), Math.Round(runAdv / riskDist, 3)));
        }
        while (cur < ctx.Minutes.Length)
        {
            var b = ctx.Minutes[cur];
            decimal f = sign > 0 ? (b.High - refPrice) : (refPrice - b.Low);
            decimal a = sign > 0 ? (b.Low - refPrice) : (refPrice - b.High);
            if (f > runFav) runFav = f;
            if (a < runAdv) runAdv = a;
            cur++;
        }
        decimal lcf = sign > 0 ? (ctx.Minutes[^1].Close - refPrice) : (refPrice - ctx.Minutes[^1].Close);
        list.Add(new PmHorizonMetric("ToNow", true, Math.Round(100m * lcf / refPrice, 3), Math.Round(100m * runFav / refPrice, 3), Math.Round(100m * runAdv / refPrice, 3), Math.Round(lcf / riskDist, 3), Math.Round(runFav / riskDist, 3), Math.Round(runAdv / riskDist, 3)));
        return list;
    }

    private static (bool Level1First, string Method) ResolveTieBreak(SymbolContext ctx, long minOpenMs, int sign, decimal sl, decimal tp)
    {
        if (ctx.SecondsByMinute is not null && ctx.SecondsByMinute.TryGetValue(minOpenMs, out var secs) && secs.Length > 0)
        {
            foreach (var s in secs)
            {
                bool h1 = sign > 0 ? s.Low <= sl : s.High >= sl;
                bool h2 = sign > 0 ? s.High >= tp : s.Low <= tp;
                if (h1 && !h2) return (true, "1s");
                if (h2 && !h1) return (false, "1s");
                if (h1 && h2) return (true, "1s-tie-adverse");
            }
        }
        return (true, "conservative-adverse");
    }

    private static List<PmControlCaseDetail> BuildControlCases(
        PmSignal[] ordered, Dictionary<string, PmPathMetrics> pathMap, Dictionary<(string ModelId, string SigId), PmTradeOutcome> cache1x)
    {
        var specs = new (string Key, string Symbol, string TimePrefix, string Hint, string Note)[]
        {
            ("SOL_27_09_Comp", "SOLUSDT", "2026-12-27T09:00", "Compression", "Original Compression LONG — sync stop 13:33:33Z"),
            ("AAVE_27_07_Comp", "AAVEUSDT", "2026-12-27T07:00", "Compression", "Original Compression LONG — sync stop 13:33:35Z"),
            ("APT_27_03_Donch", "APTUSDT", "2026-12-27T03:00", "Donchian", "Original Donchian Flow SHORT"),
            ("SUI_28_00_Donch", "SUIUSDT", "2026-12-28T00:00", "Donchian", "Original Donchian Flow SHORT"),
            ("DOGE_28_08_Donch", "DOGEUSDT", "2026-12-28T08:00", "Donchian", "Original Donchian Flow SHORT"),
            ("NEAR_29_18_Donch", "NEARUSDT", "2026-12-29T18:00", "Donchian", "Original Donchian Flow LONG"),
            ("NEAR_30_07_Donch", "NEARUSDT", "2026-12-30T07:00", "Donchian", "Original Donchian Flow LONG (1R=2.421 NOT hit before 09:30Z!)"),
            ("ETC_28_17_FBR", "ETCUSDT", "2026-12-28T17:00", "failed-breakout", "failed-breakout-reversal-candidate LONG"),
            ("NEAR_28_09_FBR", "NEARUSDT", "2026-12-28T09:00", "failed-breakout", "failed-breakout-reversal-candidate LONG (ReclassifiedLive20Coin)"),
            ("APT_28_09_FBR", "APTUSDT", "2026-12-28T09:00", "failed-breakout", "failed-breakout-reversal-candidate LONG (Active MTM separated!)"),
            ("AAVE_29_01_FBR", "AAVEUSDT", "2026-12-29T01:00", "failed-breakout", "StrictLive SHORT #1"),
            ("AAVE_29_03_FBR", "AAVEUSDT", "2026-12-29T03:00", "failed-breakout", "StrictLive SHORT #2"),
            ("UNI_29_04_ACB", "UNIUSDT", "2026-12-29T04:00", "accepted-close", "StrictLive LONG accepted-close-breakout")
        };

        var list = new List<PmControlCaseDetail>();
        foreach (var (key, sym, ts, hint, note) in specs)
        {
            var m = ordered.FirstOrDefault(s => s.Symbol == sym
                && s.DecisionUtc.ToString("O", CultureInfo.InvariantCulture).StartsWith(ts, StringComparison.Ordinal)
                && s.Strategy.Contains(hint, StringComparison.OrdinalIgnoreCase));
            if (m is null) continue;
            pathMap.TryGetValue(m.SignalId, out var pm);
            var comps = VisualModelIds.Where(id => cache1x.ContainsKey((id, m.SignalId))).Select(id => cache1x[(id, m.SignalId)]).ToArray();
            list.Add(new PmControlCaseDetail(key, m.SignalId, m.Symbol, m.Strategy, m.Side, m.Tier, m.RawOrigin, m.OriginProof,
                m.DecisionUtc, m.EntryUtc, m.ExitUtc, m.EntryPrice, m.InitialStop, m.Target, m.ExitPrice, m.State, m.Reason, m.JournalNetR, pm, comps, note));
        }
        return list;
    }

    private static List<PmNearChainStep> BuildNearChain(PmSignal[] ordered) =>
        ordered.Where(s => s.Symbol == "NEARUSDT" && s.DecisionUtc >= new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero))
            .OrderBy(s => s.DecisionUtc)
            .Select(s => new PmNearChainStep(s.DecisionUtc, s.Strategy, s.Side, s.Tier, s.RawOrigin, s.EntryPrice, s.InitialStop, s.Target, s.State, s.JournalNetR,
                s.Side == "Long" ? (s.Tier is PmSampleTier.StrictLiveBase or PmSampleTier.StrictLiveNew ? "StrictLive Long" : "Reclassified/History Long") : "Opposite Short"))
            .ToList();

    private static List<PmNearSimulationSummary> BuildNearSimulations(PmSignal[] ordered, Dictionary<string, SymbolContext> symCtx)
    {
        var results = new List<PmNearSimulationSummary>();
        if (!symCtx.TryGetValue("NEARUSDT", out var ctx)) return results;
        var baseMap = new Dictionary<string, PmTradeOutcome>(StringComparer.Ordinal);
        foreach (var s in ordered.Where(x => x.Symbol == "NEARUSDT" && x.DecisionUtc >= new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero)))
            if (CanSimulate(s, symCtx, out var c)) baseMap[s.SignalId] = SimulateSingle(s, Models[0], c, [s], 1m, null);

        foreach (var (label, pred) in new (string, Func<PmSignal, bool>)[]
        {
            ("StrictLive_Only", s => s.Tier is PmSampleTier.StrictLiveBase or PmSampleTier.StrictLiveNew),
            ("StrictLive_Plus_Reclassified20Coin", s => s.Tier is PmSampleTier.StrictLiveBase or PmSampleTier.StrictLiveNew or PmSampleTier.ReclassifiedLive20Coin)
        })
        {
            var sigs = ordered.Where(x => x.Symbol == "NEARUSDT" && x.DecisionUtc >= new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero) && pred(x)).OrderBy(x => x.DecisionUtc).ToArray();
            var um = RunUnifiedPositionManager(label, sigs, symCtx, baseMap);
            foreach (var row in um)
            {
                results.Add(new PmNearSimulationSummary(label, row.ModelId, sigs.Length, row.Opened, row.AddsCount, row.Skipped,
                    0m, 0m, 0m, row.RealizedNetR, row.UnrealizedR, row.TotalEquityR, row.MtmMaxDdR, row.MaxCumulativeRiskR, []));
            }
        }
        _ = ctx;
        return results;
    }

    private static PmSolAaveSyncReport BuildSolAaveSync(
        PmSignal[] ordered,
        Dictionary<string, PmTradeOutcome> base1x,
        Dictionary<string, SymbolContext> symCtx)
    {
        long startMs = new DateTimeOffset(2026, 12, 27, 13, 25, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        long endMs = new DateTimeOffset(2026, 12, 27, 13, 45, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var solSig = ordered.FirstOrDefault(s =>
            s.Symbol == "SOLUSDT" && s.Strategy == "Original Compression" && s.Side == "Long"
            && s.DecisionUtc.UtcDateTime.Date == new DateTime(2026, 12, 27));
        var aaveSig = ordered.FirstOrDefault(s =>
            s.Symbol == "AAVEUSDT" && s.Strategy == "Original Compression" && s.Side == "Long"
            && s.DecisionUtc.UtcDateTime.Date == new DateTime(2026, 12, 27));
        decimal solEntry = solSig?.EntryPrice ?? 60.46m;
        decimal solSl = solSig?.InitialStop ?? 59.69365593298623m;
        decimal aaveEntry = aaveSig?.EntryPrice ?? 95.27m;
        decimal aaveSl = aaveSig?.InitialStop ?? 93.76142575861702m;
        PmTradeOutcome? solOut = solSig is not null && base1x.TryGetValue(solSig.SignalId, out var so) ? so : null;
        PmTradeOutcome? aaveOut = aaveSig is not null && base1x.TryGetValue(aaveSig.SignalId, out var ao) ? ao : null;
        decimal uncapped = Math.Round((solOut?.RealizedNetR ?? 0m) + (aaveOut?.RealizedNetR ?? 0m), 4);
        decimal capped = Math.Round(uncapped / 2m, 4);
        DateTimeOffset? sol1m = null, aave1m = null, sol1s = null, aave1s = null;
        var rows = new List<PmSolAaveSyncMinute>();
        symCtx.TryGetValue("SOLUSDT", out var solCtx);
        symCtx.TryGetValue("AAVEUSDT", out var aaveCtx);
        symCtx.TryGetValue("BTCUSDT", out var btcCtx);

        decimal? btcWinStart = null, btcMin = null, btc1333H = null, btc1333L = null;
        for (long t = startMs; t <= endMs; t += MinuteMs)
        {
            var sb = solCtx?.BarAt(t);
            var ab = aaveCtx?.BarAt(t);
            var bb = btcCtx?.BarAt(t);
            if (sb is not null && sol1m is null && sb.Low <= solSl) sol1m = DateTimeOffset.FromUnixTimeMilliseconds(t);
            if (ab is not null && aave1m is null && ab.Low <= aaveSl) aave1m = DateTimeOffset.FromUnixTimeMilliseconds(t);
            if (bb is not null)
            {
                btcWinStart ??= bb.Open;
                if (t <= new DateTimeOffset(2026, 12, 27, 13, 33, 0, TimeSpan.Zero).ToUnixTimeMilliseconds())
                    btcMin = btcMin.HasValue ? Math.Min(btcMin.Value, bb.Low) : bb.Low;
                if (t == new DateTimeOffset(2026, 12, 27, 13, 33, 0, TimeSpan.Zero).ToUnixTimeMilliseconds())
                { btc1333H = bb.High; btc1333L = bb.Low; }
            }
            rows.Add(new PmSolAaveSyncMinute(DateTimeOffset.FromUnixTimeMilliseconds(t), sb?.Open, sb?.Low, sb?.High, sb?.Close, ab?.Open, ab?.Low, ab?.High, ab?.Close, bb?.Open, bb?.Low, bb?.High, bb?.Close));
        }

        if (solCtx?.SecondsByMinute is not null && sol1m.HasValue && solCtx.SecondsByMinute.TryGetValue(sol1m.Value.ToUnixTimeMilliseconds(), out var ss))
            foreach (var s in ss) if (s.Low <= solSl) { sol1s = DateTimeOffset.FromUnixTimeMilliseconds(s.OpenMs); break; }
        if (aaveCtx?.SecondsByMinute is not null && aave1m.HasValue && aaveCtx.SecondsByMinute.TryGetValue(aave1m.Value.ToUnixTimeMilliseconds(), out var aa))
            foreach (var s in aa) if (s.Low <= aaveSl) { aave1s = DateTimeOffset.FromUnixTimeMilliseconds(s.OpenMs); break; }

        string btcIntra = (btc1333H is > 0 && btc1333L.HasValue)
            ? string.Create(CultureInfo.InvariantCulture, $"13:33Z intra-minute: {btc1333H:0.#} -> {btc1333L:0.#} ({100m * (btc1333L.Value - btc1333H.Value) / btc1333H.Value:0.00}%)")
            : "unavailable";
        string btcWin = (btcWinStart is > 0 && btcMin.HasValue)
            ? string.Create(CultureInfo.InvariantCulture, $"13:25..13:33Z window: {btcWinStart:0.#} -> {btcMin:0.#} ({100m * (btcMin.Value - btcWinStart.Value) / btcWinStart.Value:0.00}%)")
            : "unavailable";
        string note = (sol1s.HasValue && aave1s.HasValue)
            ? string.Create(CultureInfo.InvariantCulture, $"Resolved via OKX 1s: SOL {sol1s:HH:mm:ss}Z, AAVE {aave1s:HH:mm:ss}Z (Δ = {(aave1s.Value - sol1s.Value).TotalSeconds:0}s).")
            : "Partial/unavailable OKX 1s candles; fell back to 1m.";

        return new PmSolAaveSyncReport(sol1m, aave1m, sol1s, aave1s, solEntry, solSl, aaveEntry, aaveSl, btcIntra, btcWin, uncapped, capped, note, rows);
    }

    private static List<long[]> SliceCandles5m(PmBar[] mins, long fromMs, long toMs)
    {
        const decimal Scale = 1_000_000m;
        var res = new List<long[]>();
        int idx = LowerBound(mins, fromMs);
        long curB = -1; decimal o = 0m, h = 0m, l = 0m, c = 0m;
        for (int i = idx; i < mins.Length && mins[i].OpenMs <= toMs; i++)
        {
            var b = mins[i]; long bk = (b.OpenMs / (5L * MinuteMs)) * (5L * MinuteMs);
            if (bk != curB)
            {
                if (curB >= 0) res.Add([curB, (long)Math.Round(o * Scale), (long)Math.Round(h * Scale), (long)Math.Round(l * Scale), (long)Math.Round(c * Scale)]);
                curB = bk; o = b.Open; h = b.High; l = b.Low; c = b.Close;
            }
            else { if (b.High > h) h = b.High; if (b.Low < l) l = b.Low; c = b.Close; }
        }
        if (curB >= 0) res.Add([curB, (long)Math.Round(o * Scale), (long)Math.Round(h * Scale), (long)Math.Round(l * Scale), (long)Math.Round(c * Scale)]);
        return res;
    }

    private static decimal RoundTick(decimal price, decimal tick, bool roundUp) =>
        tick <= 0m ? price : (roundUp ? Math.Ceiling(price / tick) : Math.Floor(price / tick)) * tick;

    private static decimal InferTick(PmBar[] mins)
    {
        if (mins.Length == 0) return 0.0001m;
        decimal p = mins[^1].Close;
        return p >= 10000m ? 0.1m : p >= 100m ? 0.01m : p >= 10m ? 0.01m : p >= 1m ? 0.001m : 0.00001m;
    }

    private static int LowerBound(PmBar[] arr, long ms)
    {
        int lo = 0, hi = arr.Length;
        while (lo < hi) { int mid = lo + ((hi - lo) >> 1); if (arr[mid].OpenMs < ms) lo = mid + 1; else hi = mid; }
        return lo;
    }

    private sealed class SymbolContext
    {
        public string Symbol { get; init; } = string.Empty;
        public PmBar[] Minutes { get; init; } = [];
        public PmFunding[] Funding { get; init; } = [];
        public PmInstrumentSpec Spec { get; init; } = new("", 0.0001m, 1m, 1m);
        public IReadOnlyDictionary<long, PmSecondBar[]>? SecondsByMinute { get; init; }
        private readonly Dictionary<long, int> _barIdx = [];
        private readonly long[] _hourMs;
        private readonly decimal[] _hourHigh, _hourLow, _hourAtr, _hourEma21;

        private SymbolContext(long[] hm, decimal[] hh, decimal[] hl, decimal[] atr, decimal[] ema21)
        { _hourMs = hm; _hourHigh = hh; _hourLow = hl; _hourAtr = atr; _hourEma21 = ema21; }

        public static SymbolContext Build(string sym, PmBar[] mins, PmFunding[] fund, PmInstrumentSpec spec, IReadOnlyDictionary<long, PmSecondBar[]>? secs)
        {
            var sm = mins.OrderBy(m => m.OpenMs).ToArray();
            var sf = fund.OrderBy(f => f.TimestampMs).ToArray();
            var hours = new List<(long Ms, decimal H, decimal L, decimal C)>();
            long curH = -1; decimal h = 0m, l = 0m, c = 0m;
            foreach (var b in sm)
            {
                long hb = (b.OpenMs / HourMs) * HourMs;
                if (hb != curH) { if (curH >= 0) hours.Add((curH + HourMs, h, l, c)); curH = hb; h = b.High; l = b.Low; c = b.Close; }
                else { if (b.High > h) h = b.High; if (b.Low < l) l = b.Low; c = b.Close; }
            }
            if (curH >= 0) hours.Add((curH + HourMs, h, l, c));
            int n = hours.Count;
            var hm = new long[n]; var hh = new decimal[n]; var hl = new decimal[n]; var hc = new decimal[n];
            var atr = new decimal[n]; var ema = new decimal[n]; decimal k21 = 2m / 22m;
            for (int i = 0; i < n; i++)
            {
                hm[i] = hours[i].Ms; hh[i] = hours[i].H; hl[i] = hours[i].L; hc[i] = hours[i].C;
                decimal tr = i == 0 ? hh[i] - hl[i] : Math.Max(hh[i] - hl[i], Math.Max(Math.Abs(hh[i] - hc[i - 1]), Math.Abs(hl[i] - hc[i - 1])));
                atr[i] = i == 0 ? tr : ((atr[i - 1] * 13m) + tr) / 14m;
                ema[i] = i == 0 ? hc[i] : (hc[i] - ema[i - 1]) * k21 + ema[i - 1];
            }
            var ctx = new SymbolContext(hm, hh, hl, atr, ema) { Symbol = sym, Minutes = sm, Funding = sf, Spec = spec, SecondsByMinute = secs };
            for (int i = 0; i < sm.Length; i++) ctx._barIdx[sm[i].OpenMs] = i;
            return ctx;
        }

        public int LowerBound(long ms) => PositionManagementStudy.LowerBound(Minutes, ms);
        public PmBar? BarAt(long openMs) => _barIdx.TryGetValue(openMs, out int i) ? Minutes[i] : null;
        public decimal CloseAtOrBefore(long ms) => Minutes.Length == 0 ? 0m : Minutes[Math.Min(LowerBound(ms), Minutes.Length - 1)].Close;
        public int FundingLowerBound(long ms) { int lo = 0, hi = Funding.Length; while (lo < hi) { int m = lo + ((hi - lo) >> 1); if (Funding[m].TimestampMs < ms) lo = m + 1; else hi = m; } return lo; }
        private int HourIdxAtOrBefore(long ms) { int lo = 0, hi = _hourMs.Length; while (lo < hi) { int m = lo + ((hi - lo) >> 1); if (_hourMs[m] <= ms) lo = m + 1; else hi = m; } return lo - 1; }
        public decimal AtrAtOrBefore(long ms) { int i = HourIdxAtOrBefore(ms); return i >= 0 ? _hourAtr[i] : 0m; }
        public decimal? Ema21AtOrBefore(long ms) { int i = HourIdxAtOrBefore(ms); return i >= 20 ? _hourEma21[i] : null; }
        public decimal? LastCausalSwing(long ms, int sign)
        {
            int end = HourIdxAtOrBefore(ms);
            for (int i = end - 2; i >= 2 && i >= end - 60; i--)
            {
                if (sign > 0 && _hourLow[i] <= _hourLow[i - 1] && _hourLow[i] <= _hourLow[i - 2] && _hourLow[i] <= _hourLow[i + 1] && _hourLow[i] <= _hourLow[i + 2]) return _hourLow[i];
                if (sign < 0 && _hourHigh[i] >= _hourHigh[i - 1] && _hourHigh[i] >= _hourHigh[i - 2] && _hourHigh[i] >= _hourHigh[i + 1] && _hourHigh[i] >= _hourHigh[i + 2]) return _hourHigh[i];
            }
            return null;
        }
        public bool ConfirmedHigherLowOrLowerHigh(long ms, int sign, decimal level)
        {
            decimal? sw = LastCausalSwing(ms, sign);
            return sw.HasValue && (sign > 0 ? sw.Value > level : sw.Value < level);
        }
    }
}
