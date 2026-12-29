using TradingBot.Core;

namespace TradingBot.Backtesting;

/// <summary>
/// Versioned causal replay comparing Compression arms under price-context-v2 (legacy baseline)
/// versus price-context-v4 (branch recovery), plus optional box-extreme stop floor and BE@1.5%.
/// Pure and deterministic; no I/O, orders, or funding.
/// </summary>
public static class CompressionV4Replay
{
    public const string AlgorithmVersion = "compression-v4-htf-recovery-study-v1";
    private const int MinimumHours = 94;

    public static IReadOnlyList<CompressionV4Policy> DefaultArms { get; } =
    [
        new("v2-fixed-box-breakout", PriceContextFeatureCalculator.CurrentAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral)),
        new("v2-fixed-box-first-retest", PriceContextFeatureCalculator.CurrentAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.FirstRetest, ResearchCompressionHtfFilter.AlignedOrNeutral)),
        new("v2-fixed-box-price-volume-retest", PriceContextFeatureCalculator.CurrentAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.PriceVolumeRetest, ResearchCompressionHtfFilter.AlignedOrNeutral, VolumeMultiplier: 1m)),
        new("v4-fixed-box-breakout", PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral)),
        new("v4-fixed-box-first-retest", PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.FirstRetest, ResearchCompressionHtfFilter.AlignedOrNeutral)),
        new("v4-fixed-box-price-volume-retest", PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.PriceVolumeRetest, ResearchCompressionHtfFilter.AlignedOrNeutral, VolumeMultiplier: 1m)),
        new("v4-fixed-box-breakout-boxstop", PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral),
            UseBoxExtremeStopFloor: true),
        new("v4-fixed-box-breakout-be1.5", PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion,
            new(3, 6, ResearchCompressionEntry.Direct, ResearchCompressionHtfFilter.AlignedOrNeutral),
            BreakevenTriggerPercent: 1.5m),
    ];

    public static CompressionV4StudyReport RunStudy(
        string datasetLabel,
        IReadOnlyDictionary<string, IReadOnlyList<ScreenerBar>> barsBySymbol,
        IReadOnlyList<CompressionV4Policy> arms,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetLabel);
        ArgumentNullException.ThrowIfNull(barsBySymbol);
        ArgumentNullException.ThrowIfNull(arms);
        if (barsBySymbol.Count == 0)
            throw new ArgumentException("At least one symbol series is required.", nameof(barsBySymbol));
        if (arms.Count == 0)
            throw new ArgumentException("At least one arm policy is required.", nameof(arms));

        string[] symbols = barsBySymbol.Keys.Order(StringComparer.Ordinal).ToArray();
        DateTimeOffset dataStart = DateTimeOffset.MaxValue;
        DateTimeOffset dataEnd = DateTimeOffset.MinValue;
        int totalBars = 0;

        foreach (string symbol in symbols)
        {
            IReadOnlyList<ScreenerBar> bars = barsBySymbol[symbol];
            if (bars.Count == 0)
                throw new ArgumentException($"Symbol {symbol} has no hourly bars.", nameof(barsBySymbol));
            totalBars += bars.Count;
            if (bars[0].CloseTime.Value < dataStart) dataStart = bars[0].CloseTime.Value;
            if (bars[^1].CloseTime.Value > dataEnd) dataEnd = bars[^1].CloseTime.Value;
        }

        DateTimeOffset midpoint = dataStart + TimeSpan.FromTicks((dataEnd - dataStart).Ticks / 2);

        // Cache per-symbol Compression observations per PriceContextVersion so v4 arms share feature prep.
        var obsCache = new Dictionary<string, Dictionary<string, (ResearchCompressionBar[] Obs, CompressionHtfDiagnostics Diag, decimal?[] Atr)>>(StringComparer.Ordinal);
        foreach (string version in arms.Select(static a => a.PriceContextVersion).Distinct(StringComparer.Ordinal))
        {
            var perSymbol = new Dictionary<string, (ResearchCompressionBar[], CompressionHtfDiagnostics, decimal?[])>(StringComparer.Ordinal);
            foreach (string symbol in symbols)
            {
                cancellationToken.ThrowIfCancellationRequested();
                perSymbol[symbol] = BuildObservations(barsBySymbol[symbol], version, cancellationToken);
            }
            obsCache[version] = perSymbol;
        }

        var armReports = new List<CompressionArmReport>(arms.Count);
        foreach (CompressionV4Policy policy in arms)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var perSymbol = obsCache[policy.PriceContextVersion];
            var rawTrades = new List<CompressionTrade>();
            int totalH = 0, readyH = 0, bullH = 0, bearH = 0, neutralH = 0, unkH = 0;
            int compT = 0, brkT = 0, confT = 0;

            foreach (string symbol in symbols)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (obs, diag, atr) = perSymbol[symbol];
                totalH += diag.TotalHourlyBars;
                readyH += diag.ReadyHtfHours;
                bullH += diag.BullHours;
                bearH += diag.BearHours;
                neutralH += diag.NeutralHours;
                unkH += diag.UnknownHours;

                var (trades, cCount, bCount, cfCount) = EvaluateSymbolFromObservations(
                    symbol, barsBySymbol[symbol], obs, atr, policy, cancellationToken);
                compT += cCount;
                brkT += bCount;
                confT += cfCount;
                rawTrades.AddRange(trades);
            }

            var clusterCounts = new Dictionary<(DateTimeOffset DecisionUtc, string Side), int>();
            foreach (CompressionTrade trade in rawTrades)
            {
                var key = (trade.DecisionUtc, trade.Side);
                clusterCounts[key] = clusterCounts.GetValueOrDefault(key) + 1;
            }

            ReplayTradeSummary[] summaries = rawTrades
                .Select(t =>
                {
                    int size = clusterCounts[(t.DecisionUtc, t.Side)];
                    decimal? riskPct = t.EntryPrice is > 0m
                        ? Math.Abs(t.EntryPrice.Value - t.InitialStop) / t.EntryPrice.Value * 100m
                        : null;
                    return new ReplayTradeSummary(t.SignalId, t.Symbol, t.Side, t.DecisionUtc,
                        t.EntryUtc, t.ExitUtc, t.GrossPercent, t.NetPercent, t.NetR, riskPct, t.State, size, 1m / size);
                })
                .OrderBy(static t => t.DecisionUtc)
                .ThenBy(static t => t.Symbol, StringComparer.Ordinal)
                .ThenBy(static t => t.SignalId, StringComparer.Ordinal)
                .ToArray();

            AggregatedStudyMetrics agg =
                AcceptedBreakoutV2Replay.AggregateSummaries(summaries, symbols, dataStart, dataEnd, midpoint);

            var combinedDiag = new CompressionHtfDiagnostics(
                totalH, readyH, bullH, bearH, neutralH, unkH, compT, brkT, confT);

            armReports.Add(new(policy, combinedDiag, agg.EqualWeight, agg.ClusterNormalized, agg.ClusterBuckets,
                agg.EqualHalves, agg.CalendarHalfYears, agg.CalendarYears, agg.Quarters, agg.BySymbol));
        }

        return new(AlgorithmVersion, datasetLabel, dataStart, dataEnd, symbols.Length, totalBars, armReports);
    }

    public static (IReadOnlyList<CompressionTrade> Trades, CompressionHtfDiagnostics Diagnostics) EvaluateSymbol(
        string symbol,
        IReadOnlyList<ScreenerBar> hourly,
        CompressionV4Policy policy,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        ArgumentNullException.ThrowIfNull(hourly);
        ArgumentNullException.ThrowIfNull(policy);
        cancellationToken.ThrowIfCancellationRequested();

        if (hourly.Count == 0)
            return ([], new(0, 0, 0, 0, 0, 0, 0, 0, 0));
        if (hourly[0].InstrumentId.Value != symbol)
            throw new ArgumentException("Instrument does not match the requested symbol.", nameof(hourly));

        var (obs, diag, atr) = BuildObservations(hourly, policy.PriceContextVersion, cancellationToken);
        var (trades, cCount, bCount, cfCount) = EvaluateSymbolFromObservations(
            symbol, hourly, obs, atr, policy, cancellationToken);
        return (trades, diag with
        {
            CompressedTransitions = cCount,
            BreakoutTransitions = bCount,
            ConfirmedTransitions = cfCount
        });
    }

    internal static (ResearchCompressionBar[] Obs, CompressionHtfDiagnostics Diag, decimal?[] Atr)
        BuildObservations(IReadOnlyList<ScreenerBar> hourly, string priceContextVersion, CancellationToken cancellationToken)
    {
        decimal?[] atr = SignalNetHoldingEvaluator.ComputeCausalRmaAtr(hourly);
        if (hourly.Count < MinimumHours)
            return ([], new(hourly.Count, 0, 0, 0, 0, hourly.Count, 0, 0, 0), atr);

        var context = new PriceContextFeatureConfiguration(
            "1h", "4h",
            new(priceContextVersion),
            2, 2, 14, PriceContextAtrMode.Rma,
            PriceContextChannelCenterKind.Ema, 20, null,
            PriceContextChannelWidthKind.Atr, 14, 1m, 1m, 9, 21,
            PriceContextMovingAverageKind.Ema, 2, null, null, null);

        ScreenerBar first = hourly[0];
        ScreenerBar last = hourly[^1];
        ScreenerBar[] fourHour = ConfirmedBreakoutStrategy.AggregateFourHour(hourly)
            .Select(b => new ScreenerBar(first.SourceId, b.Bar, b.QuoteVolume, b.ReceiveTime, b.AvailabilityTime, b.StableSequence))
            .ToArray();
        if (fourHour.Length == 0)
            return ([], new(hourly.Count, 0, 0, 0, 0, hourly.Count, 0, 0, 0), atr);

        var fullCursor = new CausalEventCursor(last.ClosedValueAvailableAt, last.StableSequence);
        var channelInput = new PriceContextFeatureInput(first.SourceId, first.InstrumentId, "1h",
            first.Bar.OpenTime, hourly, "4h", fourHour[0].Bar.OpenTime, [], []);
        var trace = PriceContextFeatureCalculator.CalculateStructureTimeline(
            channelInput, fullCursor, context, higherTimeframe: false).ChannelTrace;
        if (trace.Count == 0)
            return ([], new(hourly.Count, 0, 0, 0, 0, hourly.Count, 0, 0, 0), atr);

        var bySequence = trace.ToDictionary(static point => point.StableSequence);
        var observations = new ResearchCompressionBar[hourly.Count];
        int higherCount = 0;
        int computedHigher = 0;
        var regime = ResearchCompressionHtf.Unknown;
        int readyH = 0, bullH = 0, bearH = 0, neutralH = 0, unkH = 0;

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
                var ctx = PriceContextFeatureCalculator.CalculateArchiveHtf(htfInput, cut, context);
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

            switch (htf)
            {
                case ResearchCompressionHtf.Bull:
                    readyH++;
                    bullH++;
                    break;
                case ResearchCompressionHtf.Bear:
                    readyH++;
                    bearH++;
                    break;
                case ResearchCompressionHtf.Neutral:
                    readyH++;
                    neutralH++;
                    break;
                default:
                    unkH++;
                    break;
            }

            decimal? width = null;
            decimal? barAtr = null;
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

        return (observations, new(hourly.Count, readyH, bullH, bearH, neutralH, unkH, 0, 0, 0), atr);
    }

    internal static (List<CompressionTrade> Trades, int Compressed, int Breakouts, int Confirmed)
        EvaluateSymbolFromObservations(
            string symbol,
            IReadOnlyList<ScreenerBar> hourly,
            ResearchCompressionBar[] observations,
            decimal?[] atr,
            CompressionV4Policy policy,
            CancellationToken cancellationToken)
    {
        if (observations.Length == 0)
            return ([], 0, 0, 0);

        ResearchSymbolFilters filters = FourHourSignalEngine.GetFilters(symbol);
        var indexByClose = new Dictionary<DateTimeOffset, int>(hourly.Count);
        for (int i = 0; i < hourly.Count; i++)
            indexByClose[hourly[i].CloseTime.Value] = i;

        int compCount = 0;
        int brkCount = 0;
        int confCount = 0;
        var results = new List<CompressionTrade>();
        DateTimeOffset? occupiedUntil = null;

        foreach (ResearchCompressionTransition t in ResearchCompression.Evaluate(observations, policy.CompressionPolicy))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (t.Stage == ResearchCompressionStage.Compressed) compCount++;
            else if (t.Stage == ResearchCompressionStage.Breakout) brkCount++;
            if (t.Stage != ResearchCompressionStage.Confirmed || t.Side is not { } side)
                continue;
            confCount++;

            if (!indexByClose.TryGetValue(t.NowUtc, out int i))
                continue;
            if (atr[i] is not decimal barAtr || barAtr <= 0m)
                continue;

            ScreenerBar bar = hourly[i];
            if (occupiedUntil.HasValue && bar.CloseTime.Value <= occupiedUntil.Value)
                continue;

            bool buy = side == Direction.Long;
            decimal reference = bar.Close.Value;
            decimal extreme = buy ? bar.Bar.Low.Value : bar.Bar.High.Value;
            decimal minDist = policy.MinimumStopAtr * barAtr;
            decimal buffer = 0.1m * barAtr;
            decimal rawStop = buy
                ? Math.Min(reference - minDist, extreme - buffer)
                : Math.Max(reference + minDist, extreme + buffer);

            if (policy.UseBoxExtremeStopFloor)
            {
                decimal boxFloor = buy ? t.BoxLow - buffer : t.BoxHigh + buffer;
                rawStop = buy ? Math.Min(rawStop, boxFloor) : Math.Max(rawStop, boxFloor);
            }

            if (rawStop <= 0m)
                continue;

            CompressionTrade trade = FollowMarketHourlyTrailing(
                symbol, policy, side, i, rawStop, hourly, atr, filters);
            results.Add(trade);

            if (trade.State == "Closed" && trade.ExitUtc.HasValue)
                occupiedUntil = trade.ExitUtc.Value;
            else if (trade.State is "Active" or "Pending" or "Ambiguous")
                occupiedUntil = DateTimeOffset.MaxValue;
        }

        return (results, compCount, brkCount, confCount);
    }

    private static CompressionTrade FollowMarketHourlyTrailing(
        string symbol,
        CompressionV4Policy policy,
        Direction side,
        int signalIndex,
        decimal rawStop,
        IReadOnlyList<ScreenerBar> hourly,
        decimal?[] atr,
        ResearchSymbolFilters filters)
    {
        bool buy = side == Direction.Long;
        decimal Sign(decimal v) => buy ? v : -v;

        DateTimeOffset decisionUtc = hourly[signalIndex].CloseTime.Value;
        DateTimeOffset availableUtc = hourly[signalIndex].ClosedValueAvailableAt.Value;
        string id = AcceptedBreakoutV2Replay.ComputeSignalId(symbol, "Compression", policy.ArmName, decisionUtc, side);
        decimal stop = filters.ConservativePrice(side, ResearchFillRole.Stop, rawStop);

        if (signalIndex + 1 >= hourly.Count)
        {
            return new(id, symbol, policy.ArmName, side.ToString(), decisionUtc, availableUtc,
                null, null, null, stop, stop, null, null, null, null, 0m, 0m,
                "Pending", "awaiting-next-open", 1, 1m, false);
        }

        int first = signalIndex + 1;
        decimal entry = hourly[first].Bar.Open.Value;
        DateTimeOffset entryUtc = hourly[first].Bar.OpenTime.Value;
        if (entry <= 0m || stop <= 0m || Sign(entry - stop) <= 0m)
        {
            return new(id, symbol, policy.ArmName, side.ToString(), decisionUtc, availableUtc,
                null, null, entry, stop, stop, null, null, null, null, 0m, 0m,
                "Rejected", "invalid-risk", 1, 1m, false);
        }

        decimal mfe = 0m;
        decimal mae = 0m;
        decimal currentStop = stop;
        decimal? exitPrice = null;
        decimal? gross = null;
        decimal? net = null;
        decimal? netR = null;
        DateTimeOffset? exitUtc = null;
        string state = "Active";
        string reason = "open";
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

            decimal adverse = buy ? b.Low.Value : b.High.Value;
            decimal favorable = buy ? b.High.Value : b.Low.Value;
            if (Sign(adverse - currentStop) <= 0m)
            {
                UpdateExcursions(entry, currentStop);
                CloseAt(i, b.CloseTime.Value, currentStop, ResearchFillRole.Stop, "intrabar-stop");
                break;
            }

            UpdateExcursions(favorable, adverse);

            if (policy.BreakevenTriggerPercent is decimal beTrigger && !beTriggered && mfe >= beTrigger)
            {
                decimal rawBe = entry * (1m + Sign(0.16m / 100m));
                decimal beStop = filters.ConservativePrice(side, ResearchFillRole.Stop, rawBe);
                if (buy ? beStop > currentStop && beStop < b.Close.Value
                    : beStop < currentStop && beStop > b.Close.Value)
                {
                    currentStop = beStop;
                    beTriggered = true;
                }
            }

            int elapsed = i + 1 - first;
            if (elapsed >= PrizrakComparison.MaximumHours)
            {
                if (i + 1 < hourly.Count)
                {
                    CloseAt(i + 1, hourly[i + 1].Bar.OpenTime.Value, hourly[i + 1].Bar.Open.Value,
                        ResearchFillRole.Stop, "declared-time-exit-next-open");
                }
                else
                {
                    reason = "declared-time-exit-pending";
                }
                break;
            }

            if (i >= policy.TrailingChannelBars)
            {
                var cut = new CausalEventCursor(hourly[i].ClosedValueAvailableAt, hourly[i].StableSequence);
                (decimal? lo, decimal? hi) = DonchianFlowSignalEvaluator.PriorChannel(hourly, i, policy.TrailingChannelBars, cut);
                decimal? trailRaw = buy ? lo : hi;
                if (trailRaw is > 0m)
                {
                    decimal candidate = filters.ConservativePrice(side, ResearchFillRole.Stop, trailRaw.Value);
                    if (buy ? candidate > currentStop && candidate < b.Close.Value
                        : candidate < currentStop && candidate > b.Close.Value)
                    {
                        currentStop = candidate;
                    }
                }
            }
        }

        return new(id, symbol, policy.ArmName, side.ToString(), decisionUtc, availableUtc,
            entryUtc, exitUtc, entry, stop, currentStop, exitPrice,
            gross, net, netR, mfe, mae, state, reason, 1, 1m, beTriggered);
    }
}

public sealed record CompressionV4Policy(
    string ArmName,
    string PriceContextVersion,
    ResearchCompressionPolicy CompressionPolicy,
    decimal? BreakevenTriggerPercent = null,
    bool UseBoxExtremeStopFloor = false,
    decimal MinimumStopAtr = 2m,
    int TrailingChannelBars = 21);

public sealed record CompressionHtfDiagnostics(
    int TotalHourlyBars,
    int ReadyHtfHours,
    int BullHours,
    int BearHours,
    int NeutralHours,
    int UnknownHours,
    int CompressedTransitions,
    int BreakoutTransitions,
    int ConfirmedTransitions);

public sealed record CompressionTrade(
    string SignalId,
    string Symbol,
    string Variant,
    string Side,
    DateTimeOffset DecisionUtc,
    DateTimeOffset AvailableUtc,
    DateTimeOffset? EntryUtc,
    DateTimeOffset? ExitUtc,
    decimal? EntryPrice,
    decimal InitialStop,
    decimal CurrentStop,
    decimal? ExitPrice,
    decimal? GrossPercent,
    decimal? NetPercent,
    decimal? NetR,
    decimal MfePercent,
    decimal MaePercent,
    string State,
    string Reason,
    int ClusterSize,
    decimal ClusterWeight,
    bool BreakevenTriggered);

public sealed record CompressionArmReport(
    CompressionV4Policy Policy,
    CompressionHtfDiagnostics Diagnostics,
    PortfolioMetrics EqualWeight,
    PortfolioMetrics ClusterNormalized,
    IReadOnlyList<SliceMetrics> ClusterBuckets,
    IReadOnlyList<PeriodSliceMetrics> EqualHalves,
    IReadOnlyList<PeriodSliceMetrics> CalendarHalfYears,
    IReadOnlyList<PeriodSliceMetrics> CalendarYears,
    IReadOnlyList<SliceMetrics> Quarters,
    IReadOnlyList<SliceMetrics> BySymbol);

public sealed record CompressionV4StudyReport(
    string AlgorithmVersion,
    string DatasetLabel,
    DateTimeOffset DataStartUtc,
    DateTimeOffset DataEndUtc,
    int SymbolCount,
    int TotalHourlyBars,
    IReadOnlyList<CompressionArmReport> Arms);
