using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>
/// Pure, deterministic model-trade engine for the 9 approved research variants (plus shared
/// Prizrak level+EMA coincidence) on closed 1H/4H OKX candles. No I/O, orders, or funding.
/// </summary>
public static class UnifiedVariantModelEngine
{
    public const string ModelVersion = "unified-variant-models-v1";
    public const string AcceptedBreakoutV2CoreBe15Variant = "accepted-close-breakout-v2-core-be1.5";
    public const string AcceptedBreakoutV2DisableEnvVar = "TRADINGBOT_DISABLE_ACCEPTED_BREAKOUT_V2";
    private static readonly int[] PercentLevels = [1, 2, 3, 5];

    private static readonly PriceContextFeatureConfiguration DonchianV2HtfContext = new(
        "1h", "4h",
        new(PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion),
        2, 2, 14, PriceContextAtrMode.Rma,
        PriceContextChannelCenterKind.Ema, 20, null,
        PriceContextChannelWidthKind.Atr, 14, 1m, 1m, 9, 21,
        PriceContextMovingAverageKind.Ema, 2, null, null, null);

    private static readonly PriceContextFeatureConfiguration CompressionContext = new(
        "1h", "4h",
        new(PriceContextFeatureCalculator.CurrentAlgorithmVersion),
        2, 2, 14, PriceContextAtrMode.Rma,
        PriceContextChannelCenterKind.Ema, 20, null,
        PriceContextChannelWidthKind.Atr, 14, 1m, 1m, 9, 21,
        PriceContextMovingAverageKind.Ema, 2, null, null, null);

    private static readonly (string Name, ResearchCompressionPolicy Policy)[] CompressionArms =
    [
        ("fixed-box-breakout", new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral)),
        ("fixed-box-first-retest", new(3, 6, ResearchCompressionEntry.FirstRetest, ResearchCompressionHtfFilter.AlignedOrNeutral)),
        ("fixed-box-price-volume-retest", new(3, 6, ResearchCompressionEntry.PriceVolumeRetest,
            ResearchCompressionHtfFilter.AlignedOrNeutral, VolumeMultiplier: 1m))
    ];

    public static IReadOnlyList<UnifiedVariantTrade> Evaluate(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        DateTimeOffset observed,
        CancellationToken cancellationToken) =>
        Evaluate(symbol, hourly, observed, enableAcceptedBreakoutV2: true, cancellationToken);

    public static IReadOnlyList<UnifiedVariantTrade> Evaluate(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        DateTimeOffset observed,
        bool enableAcceptedBreakoutV2,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(hourly);
        cancellationToken.ThrowIfCancellationRequested();
        if (hourly.Count == 0) return [];
        if (hourly[0].InstrumentId.Value != symbol)
            throw new ArgumentException("Instrument does not match the requested symbol.", nameof(hourly));

        ResearchSymbolFilters filters = FourHourSignalEngine.GetFilters(symbol);
        decimal tickSize = filters.TickSize;
        decimal?[] atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
        var byClose = new Dictionary<DateTimeOffset, int>(hourly.Count);
        for (int i = 0; i < hourly.Count; i++)
            byClose[hourly[i].CloseTime.Value] = i;

        var results = new List<UnifiedVariantTrade>();
        var occupiedUntil = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        void TryAdd(UnifiedVariantTrade trade, DateTimeOffset? terminalBarCloseUtc = null)
        {
            if (occupiedUntil.TryGetValue(trade.Variant, out DateTimeOffset until)
                && trade.DecisionUtc <= until)
            {
                return;
            }
            results.Add(trade);
            if (trade.State == "Closed" && trade.ExitUtc.HasValue)
                occupiedUntil[trade.Variant] = trade.ExitUtc.Value;
            else if (trade.State == "Ambiguous" && terminalBarCloseUtc.HasValue)
                occupiedUntil[trade.Variant] = terminalBarCloseUtc.Value;
            else if (trade.State is "Active" or "Pending" or "Ambiguous")
                occupiedUntil[trade.Variant] = DateTimeOffset.MaxValue;
            else if (trade.State == "Expired")
                occupiedUntil[trade.Variant] = trade.ExpiresUtc;
        }

        EvaluateDonchian(symbol, hourly, atr, filters, tickSize, observed, enableAcceptedBreakoutV2, TryAdd, cancellationToken);
        EvaluateCompression(symbol, hourly, atr, filters, tickSize, observed, TryAdd, cancellationToken);
        EvaluateFourHourVariants(symbol, hourly, byClose, atr, filters, tickSize, observed, TryAdd, cancellationToken);

        return results
            .OrderBy(static t => t.DecisionUtc)
            .ThenBy(static t => t.Variant, StringComparer.Ordinal)
            .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
            .ToArray();
    }

    private static void EvaluateDonchian(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        decimal?[] atr,
        ResearchSymbolFilters filters,
        decimal tickSize,
        DateTimeOffset observed,
        bool enableAcceptedBreakoutV2,
        Action<UnifiedVariantTrade, DateTimeOffset?> add,
        CancellationToken cancellationToken)
    {
        if (hourly.Count <= ResearchDonchian.Lookback) return;

        ScreenerBar[] fourHour = [];
        int higherCount = 0;
        int computedHigher = 0;
        PriceContextHtfRegime? coreRegime = null;
        bool coreReady = false;
        if (enableAcceptedBreakoutV2)
        {
            ScreenerBar first = hourly[0];
            fourHour = ConfirmedBreakoutStrategy.AggregateFourHour(hourly)
                .Select(b => new ScreenerBar(first.SourceId, b.Bar, b.QuoteVolume, b.ReceiveTime, b.AvailabilityTime, b.StableSequence))
                .ToArray();
        }

        for (int i = ResearchDonchian.Lookback; i < hourly.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScreenerBar bar = hourly[i];
            var cut = new CausalEventCursor(bar.ClosedValueAvailableAt, bar.StableSequence);

            if (enableAcceptedBreakoutV2 && fourHour.Length > 0)
            {
                while (higherCount < fourHour.Length
                    && fourHour[higherCount].CloseTime.Value <= bar.CloseTime.Value
                    && fourHour[higherCount].IsEligible(cut))
                {
                    higherCount++;
                }
            }

            DonchianResearchCut detected = ResearchDonchian.Detect(hourly, cut, i);
            if (detected.Status != DonchianResearchStatus.Ready || detected.Events.Count != 1) continue;
            DonchianResearchEvent ev = detected.Events[0];
            if (ev.IsOutsideBar) continue;

            if (ev.Kind == DonchianBreakoutKind.Accepted)
            {
                (decimal? lower13, decimal? upper13) = DonchianFlowSignalEvaluator.PriorChannel(hourly, i, 13, cut);
                decimal? rawStop = ev.Direction == Direction.Long ? lower13 : upper13;
                if (rawStop is not > 0m) continue;
                var acbTrade = FollowMarketHourly(symbol, "Donchian", "accepted-close-breakout", "1h",
                    ev.Direction, "trailing21", i, rawStop.Value, target: null,
                    trailing21: true, hourly, atr, filters, tickSize, observed, out DateTimeOffset? acbTerm);
                add(acbTrade, acbTerm);

                if (enableAcceptedBreakoutV2 && higherCount > 0
                    && bar.CloseTime.Value - fourHour[higherCount - 1].CloseTime.Value < TimeSpan.FromHours(4))
                {
                    if (higherCount != computedHigher)
                    {
                        ScreenerBar first = hourly[0];
                        var htfInput = new PriceContextFeatureInput(first.SourceId, first.InstrumentId, "1h",
                            first.Bar.OpenTime, [], "4h", fourHour[0].Bar.OpenTime,
                            new ArraySegment<ScreenerBar>(fourHour, 0, higherCount), []);
                        var ctx = PriceContextFeatureCalculator.CalculateArchiveHtf(htfInput, cut, DonchianV2HtfContext);
                        if (ctx.IsReady && ctx.CurrentBar == fourHour[higherCount - 1] && ctx.ConfirmedRegime is { } confirmed)
                        {
                            coreRegime = confirmed;
                            coreReady = true;
                        }
                        else
                        {
                            coreRegime = null;
                            coreReady = false;
                        }
                        computedHigher = higherCount;
                    }

                    bool aligned = coreReady && (ev.Direction == Direction.Long
                        ? coreRegime == PriceContextHtfRegime.Bull
                        : coreRegime == PriceContextHtfRegime.Bear);
                    if (aligned)
                    {
                        var v2Trade = FollowMarketHourly(symbol, "Donchian", AcceptedBreakoutV2CoreBe15Variant, "1h",
                            ev.Direction, "be1.5pct-trailing21", i, rawStop.Value, target: null,
                            trailing21: true, hourly, atr, filters, tickSize, observed, out DateTimeOffset? v2Term,
                            breakevenTriggerPercent: 1.5m, breakevenCostBufferPercent: 0.16m);
                        add(v2Trade, v2Term);
                    }
                }
            }
            else if (ev.FailedBreakoutReversalSide is { } reversal)
            {
                decimal rawStop = ev.Extreme + (reversal == Direction.Short ? tickSize : -tickSize);
                decimal target = ev.Level + (ev.OppositeLevel - ev.Level) / 2m;
                if (rawStop <= 0m || target <= 0m) continue;
                var fbTrade = FollowMarketHourly(symbol, "Donchian", "failed-breakout-reversal-candidate", "1h",
                    reversal, "fixed-target", i, rawStop, target,
                    trailing21: false, hourly, atr, filters, tickSize, observed, out DateTimeOffset? fbTerm);
                add(fbTrade, fbTerm);
            }
        }
    }

    private static void EvaluateCompression(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        decimal?[] atr,
        ResearchSymbolFilters filters,
        decimal tickSize,
        DateTimeOffset observed,
        Action<UnifiedVariantTrade, DateTimeOffset?> add,
        CancellationToken cancellationToken)
    {
        const int minimumHours = 94;
        if (hourly.Count < minimumHours) return;
        ScreenerBar first = hourly[0];
        ScreenerBar last = hourly[^1];
        ScreenerBar[] fourHour = ConfirmedBreakoutStrategy.AggregateFourHour(hourly)
            .Select(b => new ScreenerBar(first.SourceId, b.Bar, b.QuoteVolume, b.ReceiveTime, b.AvailabilityTime, b.StableSequence))
            .ToArray();
        if (fourHour.Length == 0) return;
        var fullCursor = new CausalEventCursor(last.ClosedValueAvailableAt, last.StableSequence);
        var channelInput = new PriceContextFeatureInput(first.SourceId, first.InstrumentId, "1h",
            first.Bar.OpenTime, hourly, "4h", fourHour[0].Bar.OpenTime, [], []);
        var trace = PriceContextFeatureCalculator.CalculateStructureTimeline(
            channelInput, fullCursor, CompressionContext, higherTimeframe: false).ChannelTrace;
        if (trace.Count == 0) return;
        var bySequence = trace.ToDictionary(static point => point.StableSequence);

        var observations = new ResearchCompressionBar[hourly.Count];
        int higherCount = 0, computedHigher = 0;
        var regime = ResearchCompressionHtf.Unknown;
        for (int i = 0; i < hourly.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ScreenerBar obs = hourly[i];
            var cut = new CausalEventCursor(obs.ClosedValueAvailableAt, obs.StableSequence);
            while (higherCount < fourHour.Length
                && fourHour[higherCount].CloseTime.Value <= obs.CloseTime.Value
                && fourHour[higherCount].IsEligible(cut))
            {
                higherCount++;
            }
            if (higherCount != computedHigher)
            {
                var htfInput = new PriceContextFeatureInput(first.SourceId, first.InstrumentId, "1h",
                    first.Bar.OpenTime, [], "4h", fourHour[0].Bar.OpenTime,
                    new ArraySegment<ScreenerBar>(fourHour, 0, higherCount), []);
                var ctx = PriceContextFeatureCalculator.CalculateArchiveHtf(htfInput, cut, CompressionContext);
                regime = ctx.IsReady && ctx.CurrentBar == fourHour[higherCount - 1]
                    ? ctx.ConfirmedRegime switch
                    {
                        PriceContextHtfRegime.Bull => ResearchCompressionHtf.Bull,
                        PriceContextHtfRegime.Bear => ResearchCompressionHtf.Bear,
                        PriceContextHtfRegime.Neutral => ResearchCompressionHtf.Neutral,
                        _ => ResearchCompressionHtf.Unknown
                    }
                    : ResearchCompressionHtf.Unknown;
                computedHigher = higherCount;
            }
            var htf = higherCount != 0 && obs.CloseTime.Value - fourHour[higherCount - 1].CloseTime.Value < TimeSpan.FromHours(4)
                ? regime : ResearchCompressionHtf.Unknown;
            decimal? width = null, barAtr = null;
            if (bySequence.TryGetValue(obs.StableSequence, out var pt)
                && pt.SourceEventId == obs.Bar.EventId && pt.Center > 0m)
            {
                width = (pt.Upper - pt.Lower) / pt.Center;
                barAtr = pt.Atr;
            }
            Bar b = obs.Bar;
            observations[i] = new(b.CloseTime.Value, b.Open.Value, b.High.Value, b.Low.Value,
                b.Close.Value, b.Volume.Value, width, barAtr, htf);
        }

        var indexByClose = new Dictionary<DateTimeOffset, int>(hourly.Count);
        for (int i = 0; i < hourly.Count; i++)
            indexByClose[hourly[i].CloseTime.Value] = i;

        foreach ((string armName, ResearchCompressionPolicy policy) in CompressionArms)
        {
            foreach (ResearchCompressionTransition t in ResearchCompression.Evaluate(observations, policy))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (t.Stage != ResearchCompressionStage.Confirmed || t.Side is not { } side) continue;
                if (!indexByClose.TryGetValue(t.NowUtc, out int i)) continue;
                if (atr[i] is not > 0m) continue;
                ScreenerBar bar = hourly[i];
                bool buy = side == Direction.Long;
                decimal reference = bar.Close.Value;
                decimal extreme = buy ? bar.Bar.Low.Value : bar.Bar.High.Value;
                decimal minDist = 2m * atr[i]!.Value;
                decimal buffer = 0.1m * atr[i]!.Value;
                decimal stop = buy
                    ? Math.Min(reference - minDist, extreme - buffer)
                    : Math.Max(reference + minDist, extreme + buffer);
                if (stop <= 0m) continue;
                var compTrade = FollowMarketHourly(symbol, "Compression", armName, "1h",
                    side, "trailing21", i, stop, target: null,
                    trailing21: true, hourly, atr, filters, tickSize, observed, out DateTimeOffset? compTerm);
                add(compTrade, compTerm);
            }
        }
    }

    private static void EvaluateFourHourVariants(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        Dictionary<DateTimeOffset, int> byClose,
        decimal?[] atr,
        ResearchSymbolFilters filters,
        decimal tickSize,
        DateTimeOffset observed,
        Action<UnifiedVariantTrade, DateTimeOffset?> add,
        CancellationToken cancellationToken)
    {
        ScreenerBar[] four = ConfirmedBreakoutStrategy.AggregateFourHour(hourly).ToArray();
        if (four.Length == 0) return;

        var daily = PrizrakResearch.DailyFromFourHour(four);
        bool prizrakReady = daily.Count >= 15
            && daily[14].CloseTime.Value <= four[^1].Bar.OpenTime.Value
            && four.Length > 55;
        bool retestReady = daily.Count >= 30
            && daily[29].CloseTime.Value <= four[^1].Bar.OpenTime.Value;

        if (prizrakReady)
        {
            var modeled = BuildAtCloseProjection(four);
            var modeledDaily = PrizrakResearch.DailyFromFourHour(four)
                .Select(static bar => new ScreenerBar(bar.SourceId, bar.Bar, bar.QuoteVolume,
                    bar.CloseTime, bar.CloseTime, bar.StableSequence))
                .ToArray();
            var cFrames = PrizrakResearch.CFrames(four, daily);
            var level = ResearchPrizrak.Evaluate(modeled, modeledDaily, tickSize,
                new(EligibleReturns: ResearchPrizrakReturn.Level));
            var ema = ResearchPrizrak.Evaluate(modeled, modeledDaily, tickSize,
                new(EligibleReturns: ResearchPrizrakReturn.Ema));

            foreach (var group in level.Decisions.Select(static d => (Arm: ResearchPrizrakReturn.Level, Decision: d))
                .Concat(ema.Decisions.Select(static d => (Arm: ResearchPrizrakReturn.Ema, Decision: d)))
                .GroupBy(static x => x.Decision))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var d = group.Key;
                bool shared = group.Count() == 2;
                string variant = shared ? "confirmed-level-and-ema34"
                    : group.First().Arm == ResearchPrizrakReturn.Ema
                        ? "confirmed-ema34-pullback" : "confirmed-level-retest";
                var exec = new PrizrakCExecution(cFrames, d.DecisionIndex,
                    Adaptive: true, Limit: true, AsymmetricExit: true, FourHourSetup: four);
                add(FollowFourHour(symbol, FourHourStrategies.Prizrak, variant, "Limit",
                    d.Retest.Side, d.ChannelStop, exec, four, hourly, byClose, atr, filters, tickSize, observed), null);
            }
        }

        if (retestReady)
        {
            var modeled = BuildAtCloseProjection(four);
            var baseline = ResearchRetest.Baseline(four);
            var exitFrames = baseline.Select(static f => f.Exit).ToArray();
            foreach ((string variant, RetestEntry entryMode) in new[]
            {
                ("Confirm First / Limit", RetestEntry.Current),
                ("Confirm First / Market Confirmation", RetestEntry.MarketConfirmation)
            })
            {
                var states = ResearchRetest.Run(modeled, RetestReplacement.ConfirmFirst, entryMode,
                    four[0].SourceId, _ => tickSize);
                for (int i = 0; i < states.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RetestStudyFrame frame = states[i];
                    if (frame is not { State: "confirmed", Order: { } order }) continue;
                    bool isLimit = entryMode == RetestEntry.Current;
                    var exec = new PrizrakCExecution(exitFrames, i,
                        Adaptive: true, Limit: isLimit, AsymmetricExit: true, FourHourSetup: four);
                    if (isLimit && order.Price is decimal limitPrice)
                    {
                        add(FollowFourHour(symbol, FourHourStrategies.Retest, variant, "Limit",
                            order.Side, order.InitialStop, exec, four, hourly, byClose, atr, filters, tickSize,
                            observed, explicitLimit: limitPrice), null);
                    }
                    else if (!isLimit && byClose.TryGetValue(four[i].CloseTime.Value, out int hourIdx))
                    {
                        add(FollowFourHourMarket(symbol, FourHourStrategies.Retest, variant,
                            order.Side, order.InitialStop, exec, four, hourIdx, hourly, atr, filters, tickSize, observed), null);
                    }
                }
            }
        }
    }

    private static ScreenerBar[] BuildAtCloseProjection(ScreenerBar[] bars)
    {
        var projected = new ScreenerBar[bars.Length];
        for (int i = 0; i < bars.Length; i++)
        {
            ScreenerBar s = bars[i];
            Bar raw = s.Bar;
            UtcTimestamp close = s.CloseTime;
            Bar clocked = new(raw.EventId, raw.InstrumentId, close, raw.OpenTime, close,
                raw.Open, raw.High, raw.Low, raw.Close, raw.Volume);
            projected[i] = new(s.SourceId, clocked, s.QuoteVolume, close, close, s.StableSequence);
        }
        return projected;
    }

    private static UnifiedVariantTrade FollowMarketHourly(
        string symbol,
        string family,
        string variant,
        string timeframe,
        Direction side,
        string exitPolicy,
        int signalIndex,
        decimal rawStop,
        decimal? target,
        bool trailing21,
        IReadOnlyList<ScreenerBar> hourly,
        decimal?[] atr,
        ResearchSymbolFilters filters,
        decimal tickSize,
        DateTimeOffset observed,
        out DateTimeOffset? terminalBarCloseUtc,
        decimal? breakevenTriggerPercent = null,
        decimal breakevenCostBufferPercent = 0.16m)
    {
        terminalBarCloseUtc = null;
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;
        DateTimeOffset decisionUtc = hourly[signalIndex].CloseTime.Value;
        DateTimeOffset availableUtc = hourly[signalIndex].ClosedValueAvailableAt.Value;
        DateTimeOffset expiresUtc = decisionUtc.AddHours(1);
        string id = ComputeSignalId(symbol, family, variant, decisionUtc, side);
        decimal stop = filters.ConservativePrice(side, ResearchFillRole.Stop, rawStop);
        decimal? roundedTarget = target is decimal tp
            ? filters.ConservativePrice(side, ResearchFillRole.Target, tp) : null;
        var stops = new List<FourHourStop> { new(decisionUtc, stop) };

        if (signalIndex + 1 >= hourly.Count)
        {
            return new(id, symbol, family, variant, timeframe, side.ToString(), "Market", exitPolicy,
                "History", "Pending", decisionUtc, availableUtc, observed, expiresUtc,
                null, stop, stop, roundedTarget, null, null, null, null, null, null, null, null, null,
                "awaiting-next-open", stops, []);
        }

        int first = signalIndex + 1;
        decimal entry = hourly[first].Bar.Open.Value;
        DateTimeOffset entryUtc = hourly[first].Bar.OpenTime.Value;
        if (entry <= 0m || stop <= 0m || Sign(entry - stop) <= 0m
            || (roundedTarget is { } tCheck && (tCheck <= 0m || Sign(tCheck - entry) <= 0m)))
        {
            return new(id, symbol, family, variant, timeframe, side.ToString(), "Market", exitPolicy,
                "History", "Rejected", decisionUtc, availableUtc, observed, expiresUtc,
                entry, stop, stop, roundedTarget, null, null, null, null, null, null, null, null, null,
                "invalid-risk", stops, []);
        }

        decimal mfe = 0m, mae = 0m;
        decimal currentStop = stop;
        decimal? exitPrice = null, gross = null, net = null, netR = null;
        DateTimeOffset? exitUtc = null;
        string state = "Active", reason = "open";
        bool beTriggered = false;
        var costs = FourHourSignalEngine.GetCosts;

        void UpdateExcursions(decimal favorable, decimal adverse)
        {
            mfe = Math.Max(mfe, Sign(favorable - entry) / entry * 100m);
            mae = Math.Min(mae, Sign(adverse - entry) / entry * 100m);
        }

        void CloseAt(int idx, DateTimeOffset time, decimal reference, ResearchFillRole role, string closeReason)
        {
            decimal? causalAtr = idx > 0 ? atr[idx - 1] : null;
            decimal adverse = causalAtr.HasValue
                && costs.VariableExecutionRatesFor(role, causalAtr.Value, reference) is { } rates
                ? reference * (rates.HalfSpreadRate + rates.SlippageRate) : 0m;
            decimal execExit = filters.ConservativePrice(side, role, reference - Sign(adverse));
            decimal fees = entry * costs.FeeRateFor(ResearchFillRole.Entry) + execExit * costs.FeeRateFor(role);
            decimal riskPct = Math.Abs(entry - stop) / entry * 100m;
            gross = Sign(reference - entry) / entry * 100m;
            net = (Sign(execExit - entry) - fees) / entry * 100m;
            netR = riskPct > 0m ? net / riskPct : null;
            exitPrice = execExit;
            exitUtc = time;
            state = "Closed";
            reason = closeReason;
        }

        for (int i = first; i < hourly.Count; i++)
        {
            Bar b = hourly[i].Bar;
            if (Sign(b.Open.Value - currentStop) <= 0m)
            {
                UpdateExcursions(b.Open.Value, b.Open.Value);
                CloseAt(i, b.OpenTime.Value, b.Open.Value, ResearchFillRole.Stop, "gap-through-stop-open-reference");
                break;
            }
            if (roundedTarget is decimal tpOpen && Sign(b.Open.Value - tpOpen) >= 0m)
            {
                UpdateExcursions(b.Open.Value, b.Open.Value);
                CloseAt(i, b.OpenTime.Value, tpOpen, ResearchFillRole.Target, "target-open-conservative-reference");
                break;
            }

            decimal adverse = buy ? b.Low.Value : b.High.Value;
            decimal favorable = buy ? b.High.Value : b.Low.Value;
            bool hitStop = Sign(adverse - currentStop) <= 0m;
            bool hitTarget = roundedTarget is decimal tpHit && Sign(favorable - tpHit) >= 0m;
            if (hitStop && hitTarget)
            {
                state = "Ambiguous";
                reason = "same-bar-stop-and-target";
                terminalBarCloseUtc = b.CloseTime.Value;
                break;
            }
            if (hitStop)
            {
                UpdateExcursions(entry, currentStop);
                CloseAt(i, b.CloseTime.Value, currentStop, ResearchFillRole.Stop, "intrabar-stop");
                break;
            }
            if (hitTarget)
            {
                UpdateExcursions(roundedTarget!.Value, adverse);
                CloseAt(i, b.CloseTime.Value, roundedTarget.Value, ResearchFillRole.Target, "fixed-target-intrabar");
                break;
            }

            UpdateExcursions(favorable, adverse);

            // Strictly causal bar-close breakeven activation: applies starting bar i + 1 only.
            if (breakevenTriggerPercent is decimal beTrigger && !beTriggered && mfe >= beTrigger)
            {
                decimal rawBe = entry * (1m + Sign(breakevenCostBufferPercent / 100m));
                decimal beStop = filters.ConservativePrice(side, ResearchFillRole.Stop, rawBe);
                if (buy ? beStop > currentStop && beStop < b.Close.Value
                    : beStop < currentStop && beStop > b.Close.Value)
                {
                    currentStop = beStop;
                    beTriggered = true;
                    stops.Add(new(b.CloseTime.Value, currentStop));
                }
            }

            int elapsed = i + 1 - first;
            if (elapsed >= PrizrakComparison.MaximumHours)
            {
                if (i + 1 < hourly.Count)
                    CloseAt(i + 1, hourly[i + 1].Bar.OpenTime.Value, hourly[i + 1].Bar.Open.Value,
                        ResearchFillRole.Stop, "declared-time-exit-next-open");
                else
                    reason = "declared-time-exit-pending";
                break;
            }

            if (trailing21 && i >= 21)
            {
                var cut = new CausalEventCursor(hourly[i].ClosedValueAvailableAt, hourly[i].StableSequence);
                (decimal? lo21, decimal? hi21) = DonchianFlowSignalEvaluator.PriorChannel(hourly, i, 21, cut);
                decimal? trailRaw = buy ? lo21 : hi21;
                if (trailRaw is > 0m)
                {
                    decimal candidate = filters.ConservativePrice(side, ResearchFillRole.Stop, trailRaw.Value);
                    if (buy ? candidate > currentStop && candidate < b.Close.Value
                        : candidate < currentStop && candidate > b.Close.Value)
                    {
                        currentStop = candidate;
                        stops.Add(new(b.CloseTime.Value, currentStop));
                    }
                }
            }
        }

        decimal? duration = exitUtc.HasValue ? (decimal)(exitUtc.Value - entryUtc).TotalHours : null;
        var alts = ComputeAlternatives(id, side, entry, entryUtc, stop, tickSize, hourly, first,
            atr, filters, observed, entryAtBarOpen: true);

        return new(id, symbol, family, variant, timeframe, side.ToString(), "Market", exitPolicy,
            "History", state, decisionUtc, availableUtc, observed, expiresUtc,
            entry, stop, currentStop, roundedTarget, entryUtc, exitUtc, exitPrice,
            gross, net, netR, mae, mfe, duration, reason, stops, alts);
    }

    private static UnifiedVariantTrade FollowFourHour(
        string symbol,
        string family,
        string variant,
        string entryKind,
        Direction side,
        decimal rawStop,
        PrizrakCExecution exec,
        ScreenerBar[] four,
        IReadOnlyList<ScreenerBar> hourly,
        Dictionary<DateTimeOffset, int> byClose,
        decimal?[] atr,
        ResearchSymbolFilters filters,
        decimal tickSize,
        DateTimeOffset observed,
        decimal? explicitLimit = null)
    {
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;
        ScreenerBar decision = four[exec.SignalIndex];
        DateTimeOffset decisionUtc = decision.CloseTime.Value;
        DateTimeOffset availableUtc = decision.ClosedValueAvailableAt.Value;
        DateTimeOffset expiresUtc = decisionUtc.AddHours(1);
        string id = ComputeSignalId(symbol, family, variant, decisionUtc, side);
        decimal? limit = explicitLimit ?? exec.PassivePrice(buy, decision.Close.Value, tickSize);
        decimal stop = filters.ConservativePrice(side, ResearchFillRole.Stop, rawStop);
        var stops = new List<FourHourStop> { new(decisionUtc, stop) };

        if (limit is not > 0m || stop <= 0m || Sign(limit.Value - stop) <= 0m)
        {
            return new(id, symbol, family, variant, "4h", side.ToString(), entryKind, "adaptive-4h-1d",
                "History", "Rejected", decisionUtc, availableUtc, observed, expiresUtc,
                limit, stop > 0m ? stop : 1m, stop > 0m ? stop : 1m, null, null, null, null,
                null, null, null, null, null, null, "invalid-risk",
                [new(decisionUtc, stop > 0m ? stop : 1m)], []);
        }

        decimal entry = limit.Value;
        if (!byClose.TryGetValue(decisionUtc, out int decisionHourIdx) || decisionHourIdx + 1 >= hourly.Count)
        {
            return new(id, symbol, family, variant, "4h", side.ToString(), entryKind, "adaptive-4h-1d",
                "History", "Pending", decisionUtc, availableUtc, observed, expiresUtc,
                entry, stop, stop, null, null, null, null, null, null, null, null, null, null,
                "awaiting-fill-hour", stops, []);
        }

        int first = decisionHourIdx + 1;
        Bar fillBar = hourly[first].Bar;
        if (Sign(fillBar.Open.Value - entry) <= 0m)
        {
            return new(id, symbol, family, variant, "4h", side.ToString(), entryKind, "adaptive-4h-1d",
                "History", "Rejected", decisionUtc, availableUtc, observed, expiresUtc,
                entry, stop, stop, null, null, null, null, null, null, null, null, null, null,
                "limit-marketable", stops, []);
        }
        if (buy ? fillBar.Low.Value >= entry : fillBar.High.Value <= entry)
        {
            return new(id, symbol, family, variant, "4h", side.ToString(), entryKind, "adaptive-4h-1d",
                "History", "Expired", decisionUtc, availableUtc, observed, expiresUtc,
                entry, stop, stop, null, null, null, null, null, null, null, null, null, null,
                "limit-unfilled", stops, []);
        }

        return RunAdaptiveLoop(id, symbol, family, variant, entryKind, side, decisionUtc, availableUtc,
            expiresUtc, entry, fillBar.CloseTime.Value, stop, stops, first, exec, four, hourly, atr,
            filters, tickSize, observed, entryAtBarOpen: false);
    }

    private static UnifiedVariantTrade FollowFourHourMarket(
        string symbol,
        string family,
        string variant,
        Direction side,
        decimal rawStop,
        PrizrakCExecution exec,
        ScreenerBar[] four,
        int decisionHourIdx,
        IReadOnlyList<ScreenerBar> hourly,
        decimal?[] atr,
        ResearchSymbolFilters filters,
        decimal tickSize,
        DateTimeOffset observed)
    {
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;
        ScreenerBar decision = four[exec.SignalIndex];
        DateTimeOffset decisionUtc = decision.CloseTime.Value;
        DateTimeOffset availableUtc = decision.ClosedValueAvailableAt.Value;
        DateTimeOffset expiresUtc = decisionUtc.AddHours(1);
        string id = ComputeSignalId(symbol, family, variant, decisionUtc, side);
        decimal stop = filters.ConservativePrice(side, ResearchFillRole.Stop, rawStop);
        var stops = new List<FourHourStop> { new(decisionUtc, stop) };

        if (decisionHourIdx + 1 >= hourly.Count)
        {
            return new(id, symbol, family, variant, "4h", side.ToString(), "Market", "adaptive-4h-1d",
                "History", "Pending", decisionUtc, availableUtc, observed, expiresUtc,
                null, stop, stop, null, null, null, null, null, null, null, null, null, null,
                "awaiting-next-open", stops, []);
        }

        int first = decisionHourIdx + 1;
        decimal entry = hourly[first].Bar.Open.Value;
        if (entry <= 0m || stop <= 0m || Sign(entry - stop) <= 0m)
        {
            return new(id, symbol, family, variant, "4h", side.ToString(), "Market", "adaptive-4h-1d",
                "History", "Rejected", decisionUtc, availableUtc, observed, expiresUtc,
                entry, stop, stop, null, null, null, null, null, null, null, null, null, null,
                "invalid-risk", stops, []);
        }

        return RunAdaptiveLoop(id, symbol, family, variant, "Market", side, decisionUtc, availableUtc,
            expiresUtc, entry, hourly[first].Bar.OpenTime.Value, stop, stops, first, exec, four, hourly,
            atr, filters, tickSize, observed, entryAtBarOpen: true);
    }

    private static UnifiedVariantTrade RunAdaptiveLoop(
        string id,
        string symbol,
        string family,
        string variant,
        string entryKind,
        Direction side,
        DateTimeOffset decisionUtc,
        DateTimeOffset availableUtc,
        DateTimeOffset expiresUtc,
        decimal entry,
        DateTimeOffset entryUtc,
        decimal initialStop,
        List<FourHourStop> stops,
        int first,
        PrizrakCExecution exec,
        ScreenerBar[] four,
        IReadOnlyList<ScreenerBar> hourly,
        decimal?[] atr,
        ResearchSymbolFilters filters,
        decimal tickSize,
        DateTimeOffset observed,
        bool entryAtBarOpen)
    {
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;
        var costs = FourHourSignalEngine.GetCosts;
        decimal currentStop = initialStop;
        decimal? best = null, exitPrice = null, gross = null, net = null, netR = null;
        DateTimeOffset? exitUtc = null;
        string state = "Active", reason = "open";

        void CloseAt(int idx, DateTimeOffset time, decimal reference, string closeReason)
        {
            decimal? causalAtr = idx > 0 ? atr[idx - 1] : null;
            decimal adverse = causalAtr.HasValue
                && costs.VariableExecutionRatesFor(ResearchFillRole.Stop, causalAtr.Value, reference) is { } rates
                ? reference * (rates.HalfSpreadRate + rates.SlippageRate) : 0m;
            decimal execExit = filters.ConservativePrice(side, ResearchFillRole.Stop, reference - Sign(adverse));
            decimal fees = entry * costs.FeeRateFor(ResearchFillRole.Entry) + execExit * costs.FeeRateFor(ResearchFillRole.Stop);
            decimal riskPct = Math.Abs(entry - initialStop) / entry * 100m;
            gross = Sign(reference - entry) / entry * 100m;
            net = (Sign(execExit - entry) - fees) / entry * 100m;
            netR = riskPct > 0m ? net / riskPct : null;
            exitPrice = execExit;
            exitUtc = time;
            state = "Closed";
            reason = closeReason;
        }

        for (int i = first; i < hourly.Count; i++)
        {
            Bar b = hourly[i].Bar;
            if (Sign(b.Open.Value - currentStop) <= 0m)
            {
                CloseAt(i, b.OpenTime.Value, b.Open.Value, "gap-through-stop-open-reference");
                break;
            }
            if (buy ? b.Low.Value <= currentStop : b.High.Value >= currentStop)
            {
                CloseAt(i, b.CloseTime.Value, currentStop, "intrabar-stop-price-reference-time-bounded-by-bar");
                break;
            }
            int elapsed = i + 1 - first;
            if (elapsed == PrizrakComparison.MaximumHours)
            {
                if (i + 1 < hourly.Count)
                    CloseAt(i + 1, hourly[i + 1].Bar.OpenTime.Value, hourly[i + 1].Bar.Open.Value, "declared-time-exit-next-open");
                else
                    reason = "declared-time-exit-next-open";
                break;
            }
            if (elapsed % exec.SetupHours != 0) continue;
            int frameIdx = exec.SignalIndex + elapsed / exec.SetupHours;
            if (frameIdx >= exec.Frames.Count || frameIdx >= four.Length) continue;
            PrizrakCFrame frame = exec.Frames[frameIdx];
            if (frame.Regime is { } reg && reg != side)
            {
                if (i + 1 < hourly.Count)
                    CloseAt(i + 1, hourly[i + 1].Bar.OpenTime.Value, hourly[i + 1].Bar.Open.Value, "adaptive-regime-next-open");
                else
                    reason = "adaptive-regime-next-open";
                break;
            }
            if (frame.Atr is not > 0m) continue;
            decimal close = four[frameIdx].Close.Value;
            best = buy ? Math.Max(best ?? close, close) : Math.Min(best ?? close, close);
            decimal update = PrizrakCExecution.Ratchet(side, currentStop, best.Value, close, frame, filters, exec.AsymmetricExit);
            if (update != currentStop)
            {
                currentStop = update;
                stops.Add(new(b.CloseTime.Value, currentStop));
            }
            if (Sign(close - currentStop) <= 0m)
            {
                if (i + 1 < hourly.Count)
                    CloseAt(i + 1, hourly[i + 1].Bar.OpenTime.Value, hourly[i + 1].Bar.Open.Value, "adaptive-trail-break-next-open");
                else
                    reason = "adaptive-trail-break-next-open";
                break;
            }
        }

        decimal? duration = exitUtc.HasValue ? (decimal)(exitUtc.Value - entryUtc).TotalHours : null;
        var alts = ComputeAlternatives(id, side, entry, entryUtc, initialStop, tickSize, hourly,
            entryAtBarOpen ? first : first + 1, atr, filters, observed, entryAtBarOpen);

        return new(id, symbol, family, variant, "4h", side.ToString(), entryKind, "adaptive-4h-1d",
            "History", state, decisionUtc, availableUtc, observed, expiresUtc,
            entry, initialStop, currentStop, null, entryUtc, exitUtc, exitPrice,
            gross, net, netR, null, null, duration, reason, stops, alts);
    }

    private static List<FourHourExitAlternative> ComputeAlternatives(
        string signalId,
        Direction side,
        decimal entry,
        DateTimeOffset entryUtc,
        decimal initialStop,
        decimal tickSize,
        IReadOnlyList<ScreenerBar> hourly,
        int pathStart,
        decimal?[] atr,
        ResearchSymbolFilters filters,
        DateTimeOffset observed,
        bool entryAtBarOpen)
    {
        if (pathStart >= hourly.Count || entry <= 0m || initialStop <= 0m) return [];
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;
        decimal riskPct = Math.Abs(entry - initialStop) / entry * 100m;
        var costs = FourHourSignalEngine.GetCosts;
        var path = new ScreenerBar[Math.Min(97, hourly.Count - pathStart)];
        for (int i = 0; i < path.Length; i++)
            path[i] = hourly[pathStart + i];
        var byClose = new Dictionary<DateTimeOffset, int>(hourly.Count);
        for (int i = 0; i < hourly.Count; i++)
            byClose[hourly[i].CloseTime.Value] = i;

        var list = new List<FourHourExitAlternative>(FilledSignalExitModels.Keys.Count);
        foreach (string model in FilledSignalExitModels.Keys)
        {
            FilledSignalExitResult res = FilledSignalExitModels.Observe(
                model, side, entry, new(entryUtc), initialStop, tickSize, path, new(observed), entryAtBarOpen);
            var h = res.Holding;
            string status = h.State switch
            {
                ResearchHoldingState.Closed => "Closed",
                ResearchHoldingState.Censored => "Active",
                ResearchHoldingState.Ambiguous => "Ambiguous",
                ResearchHoldingState.Rejected => "Rejected",
                _ => "Unknown"
            };
            decimal? reference = status == "Closed" ? res.ExitPrice : null;
            DateTimeOffset? exitAt = status == "Closed" ? h.ExitedAt?.Value : null;
            decimal? gross = reference is decimal r ? Sign(r - entry) / entry * 100m : null;
            decimal? execExit = null, net = null;
            string reason = h.Reason;
            if (reference is decimal price && exitAt is DateTimeOffset ex)
            {
                int idx = byClose.GetValueOrDefault(
                    reason is "time-exit-first-eligible-open" or "gap-through-initial-stop" or "target-open-conservative-reference"
                        ? ex.AddHours(1) : ex, -1);
                var role = reason is "target-open-conservative-reference" or "fixed-target-intrabar"
                    ? ResearchFillRole.Target : ResearchFillRole.Stop;
                if (idx > 0 && costs.VariableExecutionRatesFor(role, atr[idx - 1], price) is { } rates)
                {
                    execExit = filters.ConservativePrice(side, role, price - Sign(price * (rates.HalfSpreadRate + rates.SlippageRate)));
                    decimal fee = entry * costs.FeeRateFor(ResearchFillRole.Entry) + execExit.Value * costs.FeeRateFor(role);
                    net = (Sign(execExit.Value - entry) - fee) * 100m / entry;
                }
                else
                {
                    reason += ":missing-causal-execution-cost";
                }
            }
            bool active = status == "Active";
            decimal? mark = active ? res.MarkPrice : null;
            decimal? mtm = mark is decimal m ? Sign(m - entry) / entry * 100m : null;
            list.Add(new(signalId, model, status, "History", entry, initialStop, res.Target,
                entryUtc, exitAt, execExit, active ? res.MarkedAt?.Value : null, mark, mtm,
                gross, net, net.HasValue && riskPct > 0m ? net / riskPct : null,
                h.MaximumFavorablePercent, h.MaximumAdversePercent, h.DurationHours, reason,
                res.ReachedPercent.Where(static p => PercentLevels.Contains(p)).ToArray(),
                res.UnknownPercent.Where(static p => PercentLevels.Contains(p)).ToArray())
            {
                AvailableAt = observed,
                ExitReference = reference
            });
        }
        return list;
    }

    private static string ComputeSignalId(string symbol, string family, string variant,
        DateTimeOffset decisionUtc, Direction side)
    {
        string key = FormattableString.Invariant($"variant-v1|{symbol}|{family}|{variant}|{decisionUtc:O}|{side}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }
}
