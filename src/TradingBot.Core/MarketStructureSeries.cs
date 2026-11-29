namespace TradingBot.Core;

/// <summary>Offline cache of actual Core computations. It exposes only eligible causal prefixes; unsupported clocks/quality use the ordinary calculator.</summary>
public sealed class MarketStructureSeries
{
    private readonly PriceContextFeatureInput _input;
    private readonly PriceContextFeatureConfiguration _configuration;
    private readonly bool _higher;
    private readonly PriceContextStructureTimeline _full;
    private readonly MarketStructureEvidence _evidence;
    private readonly decimal[] _maximumHigh;
    private readonly decimal[] _minimumLow;
    private readonly bool _nativePrefix;

    public MarketStructureSeries(PriceContextFeatureInput input, PriceContextFeatureConfiguration configuration, bool higher)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(configuration);
        _input = input;
        _configuration = configuration;
        _higher = higher;
        UtcTimestamp? lastAvailable = null;
        long maximumSequence = 0;
        foreach (ScreenerBar bar in input.SetupBars.Concat(input.HtfBars))
        {
            if (lastAvailable is null || bar.ClosedValueAvailableAt.Value > lastAvailable.Value) lastAvailable = bar.ClosedValueAvailableAt;
            maximumSequence = Math.Max(maximumSequence, bar.StableSequence);
        }
        if (lastAvailable is null) throw new ArgumentException("A structure series requires source bars.", nameof(input));
        CausalEventCursor last = new(lastAvailable, maximumSequence);
        _full = PriceContextFeatureCalculator.CalculateStructureTimeline(input, last, configuration, higher);
        _evidence = MarketStructureEvaluator.Evaluate(_full);
        _maximumHigh = new decimal[_full.Frames.Count];
        _minimumLow = new decimal[_full.Frames.Count];
        _nativePrefix = _full.Reasons.Count == 0 && _full.Channel.IsReady && configuration.WidthKind == PriceContextChannelWidthKind.Atr;
        for (int index = 0; index < _full.Frames.Count; index++)
        {
            ScreenerBar bar = _full.Frames[index].Bar;
            _maximumHigh[index] = index == 0 ? bar.Bar.High.Value : decimal.Max(_maximumHigh[index - 1], bar.Bar.High.Value);
            _minimumLow[index] = index == 0 ? bar.Bar.Low.Value : decimal.Min(_minimumLow[index - 1], bar.Bar.Low.Value);
            if (bar.ReceiveTime != bar.CloseTime || bar.AvailabilityTime != bar.CloseTime || bar.EventTime != bar.CloseTime
                || index > 0 && (_full.Frames[index - 1].Bar.CloseTime != bar.Bar.OpenTime
                    || _full.Frames[index - 1].Bar.StableSequence >= bar.StableSequence)) _nativePrefix = false;
        }
    }

    public MarketStructureEvidence At(CausalEventCursor cut, bool includeHistoricalChannels = false) =>
        Select(cut, includeHistoricalChannels, false);

    public MarketStructureEvidence ObservedAt(CausalEventCursor cut, bool includeHistoricalChannels = false) =>
        Select(cut, includeHistoricalChannels, true);

    private MarketStructureEvidence Select(CausalEventCursor cut, bool includeHistoricalChannels, bool observedPrefixOnly)
    {
        ArgumentNullException.ThrowIfNull(cut);
        if (cut.AsOf.Value > _full.Cursor.AsOf.Value || cut.MaxStableSequence > _full.Cursor.MaxStableSequence)
            return Calculate();
        if (!_nativePrefix) return Calculate();
        int count = 0, high = _full.Frames.Count;
        while (count < high)
        {
            int middle = count + (high - count) / 2;
            if (_full.Frames[middle].Bar.IsEligible(cut)) count = middle + 1;
            else high = middle;
        }
        if (count < _full.Channel.RequiredBars || count < (long)_configuration.PivotLeft!.Value + _configuration.PivotRight!.Value + 1
            || count == 0
            || !_full.Frames[count - 1].CertainAfter || !_full.Frames[count - 1].CertainBefore
            || _full.Frames[count - 1].SupportAfter?.Anchor > _full.Frames[count - 1].ResistanceAfter?.Anchor)
            return Calculate();
        ImmutableValueList<PriceContextChannelPoint> trace = new(_full.ChannelTrace.Where(point => point.AvailableAt.Value <= cut.AsOf.Value
            && point.StableSequence <= cut.MaxStableSequence));
        if (trace.Count < 2 || trace[^1].SourceEventId != _full.Frames[count - 1].Bar.Bar.EventId) return Calculate();
        PriceContextChannelPoint point = trace[^1];
        if (point.Atr is not { } atr) return Calculate();
        PriceContextChannel full = _full.Channel;
        List<string> futureReasons = [];
        bool futureClose = !observedPrefixOnly && _full.Frames[^1].Bar.CloseTime.Value > cut.AsOf.Value;
        bool futureSequence = !observedPrefixOnly && _full.Frames[^1].Bar.StableSequence > cut.MaxStableSequence;
        if (futureClose || futureSequence) futureReasons.Add("future");
        if (futureClose) futureReasons.AddRange(["late-availability", "bar-close-after-cursor"]);
        if (futureSequence) futureReasons.Add("future-sequence");
        ImmutableValueList<string> reasons = PriceContextObservationQuality.StableReasons(futureReasons);
        decimal half = atr * _configuration.ChannelWidthMultiplier!.Value;
        if (half > decimal.MaxValue / 2m) return Calculate();
        PriceContextChannel channel = new(PriceContextFeatureState.Ready, point.Center, trace[^2].Center, point.Upper, point.Lower,
            half, half * 2m, _maximumHigh[count - 1] - _minimumLow[count - 1], point.Atr, null,
            full.CenterPeriod, full.WidthPeriod, full.CenterKind, full.WidthKind, full.Hlc3SmoothingKind, full.RequiredBars,
            count, reasons.Count == 0 ? PriceContextFeatureCompleteness.Complete : PriceContextFeatureCompleteness.Incomplete,
            new(_full.Frames.Skip(count - full.RequiredBars).Take(full.RequiredBars).Select(frame => frame.Bar)), reasons);
        PriceContextStructureTimeline timeline = _full with
        {
            Cursor = cut,
            State = PriceContextFeatureState.Ready,
            Channel = channel,
            ChannelTrace = trace,
            Frames = new(_full.Frames.Take(count)),
            Pivots = new(_full.Pivots.Where(pivot => pivot.ConfirmationTime.Value <= cut.AsOf.Value && pivot.ConfirmationSequence <= cut.MaxStableSequence)),
            Reasons = reasons
        };
        MarketStructureEvidence current = MarketStructureEvaluator.SliceCurrent(timeline, _evidence);
        return includeHistoricalChannels
            ? current with { DonchianTrace = new(_evidence.DonchianTrace.Take(count)) } : current;

        MarketStructureEvidence Calculate()
        {
            PriceContextFeatureInput input = observedPrefixOnly
                ? new(_input.SourceId, _input.InstrumentId, _input.SetupTimeframe, _input.SetupHistoryStart,
                    new(_input.SetupBars.Where(bar => bar.IsEligible(cut))), _input.HtfTimeframe, _input.HtfHistoryStart,
                    new(_input.HtfBars.Where(bar => bar.IsEligible(cut))), _input.Trades)
                : _input;
            PriceContextStructureTimeline calculated = PriceContextFeatureCalculator.CalculateStructureTimeline(input, cut, _configuration, _higher);
            return includeHistoricalChannels ? MarketStructureEvaluator.Evaluate(calculated) : MarketStructureEvaluator.EvaluateCurrent(calculated);
        }
    }
}
