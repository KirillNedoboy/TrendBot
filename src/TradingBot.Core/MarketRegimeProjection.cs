using System.Text.Json.Serialization;

namespace TradingBot.Core;

public enum MarketRegime { Unknown, TrendUp, TrendDown, Range, Compression, Transition }
public enum MarketRegimeTransitionStatus { Applied, Duplicate, Late, Conflict, PolicyMismatch }

public sealed record MarketRegimePolicy(string Version, int? LookbackBars, int? ConfirmationBars);

public sealed record MarketRegimeSnapshot(InstrumentId InstrumentId, string Timeframe,
    MarketRegimePolicy Policy, CausalEventCursor? Cursor, string? SourceEventId, string? InputHash,
    MarketRegime Confirmed, MarketRegime? Pending, int PendingCount,
    ImmutableValueList<decimal> PriorWidths, decimal? TrendEfficiency,
    decimal? NormalizedAtr, decimal? SpreadPercent, decimal? ObservedDepth,
    string? UnknownReason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InputFingerprintVersion = null)
{
    public static MarketRegimeSnapshot Initial(InstrumentId instrumentId, string timeframe,
        MarketRegimePolicy policy) => new(instrumentId, timeframe, policy, null, null, null,
            MarketRegime.Unknown, null, 0, new([]), null, null, null, null, "regime-unobserved",
            MarketRegimeProjector.UsedInputFingerprintVersion);
}

public sealed record MarketRegimeTransition(MarketRegimeTransitionStatus Status,
    MarketRegimeSnapshot Snapshot);

/// <summary>Shadow classification only; this surface cannot admit strategies or authorize orders.</summary>
public static class MarketRegimeProjector
{
    public const string FormulaVersion = "market-regime-shadow-v1";
    public const string UsedInputFingerprintVersion = "regime-used-inputs-v1";

    public static MarketRegimeTransition Apply(MarketRegimeSnapshot current,
        MarketStructureEvidence evidence, MarketRegimePolicy policy,
        decimal? spreadPercent = null, decimal? observedDepth = null)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(policy);
        PriceContextStructureTimeline timeline = evidence.Timeline;
        if (current.InstrumentId != timeline.InstrumentId || current.Timeframe != timeline.Timeframe
            || current.Policy != policy)
            return new(MarketRegimeTransitionStatus.PolicyMismatch, current);
        if (current.InputFingerprintVersion is not (null or UsedInputFingerprintVersion))
            return new(MarketRegimeTransitionStatus.PolicyMismatch, current);
        MarketStructureEvidence legacyEvidence = current.InputFingerprintVersion is null
            && timeline.ChannelTrace.Any(point => point.Atr is not null)
            ? evidence with { Timeline = timeline with { ChannelTrace = new(timeline.ChannelTrace.Select(point => point with { Atr = null })) } }
            : evidence;
        string hash = current.InputFingerprintVersion is null
            ? SignalContractHash.Compute(new { FormulaVersion, evidence = legacyEvidence, policy, spreadPercent, observedDepth })
            : SignalContractHash.Compute(new
            {
                FormulaVersion,
                timeline.InstrumentId,
                timeline.Timeframe,
                timeline.PriceContextVersion,
                timeline.Cursor,
                timeline.State,
                timeline.Reasons,
                Current = timeline.Frames.Count == 0 ? null : timeline.Frames[^1].Bar,
                evidence.Direction,
                evidence.CenterSlope,
                evidence.NormalizedChannelWidth,
                evidence.NormalizedAtr,
                Closes = timeline.Frames.Skip(Math.Max(0, timeline.Frames.Count - Math.Max(0, policy.LookbackBars ?? 0) - 1))
                    .Select(frame => frame.Bar.Close.Value),
                policy,
                spreadPercent,
                observedDepth
            });
        string? eventId = timeline.Frames.Count == 0 ? null : timeline.Frames[^1].Bar.Bar.EventId;
        if (eventId is not null && current.SourceEventId == eventId)
            return new(current.InputHash == hash ? MarketRegimeTransitionStatus.Duplicate
                : MarketRegimeTransitionStatus.Conflict, current);
        if (current.Cursor is { } prior
            && (timeline.Cursor.AsOf.Value < prior.AsOf.Value
                || timeline.Cursor.MaxStableSequence <= prior.MaxStableSequence))
            return new(MarketRegimeTransitionStatus.Late, current);

        if (string.IsNullOrWhiteSpace(policy.Version) || policy.LookbackBars is not > 0
            || policy.ConfirmationBars is not > 0)
            return Unknown("regime-policy-unknown");
        int window = policy.LookbackBars.Value;
        if (timeline.State != PriceContextFeatureState.Ready || evidence.NormalizedChannelWidth is null
            || timeline.Frames.Count <= window)
            return Unknown("regime-history-or-quality-unavailable");
        decimal movement = 0m;
        int start = timeline.Frames.Count - window - 1;
        try
        {
            for (int index = start + 1; index < timeline.Frames.Count; index++)
                movement = checked(movement + Math.Abs(checked(timeline.Frames[index].Bar.Close.Value
                    - timeline.Frames[index - 1].Bar.Close.Value)));
            decimal displacement = Math.Abs(checked(timeline.Frames[^1].Bar.Close.Value
                - timeline.Frames[start].Bar.Close.Value));
            decimal? efficiency = movement > 0m ? displacement / movement : null;
            MarketRegime candidate = Classify(evidence, current.PriorWidths, window);
            MarketRegime confirmed = current.Confirmed;
            MarketRegime? pending = current.Pending;
            int count = current.PendingCount;
            if (candidate == MarketRegime.Unknown)
            {
                confirmed = MarketRegime.Unknown;
                pending = null;
                count = 0;
            }
            else if (candidate == confirmed)
            {
                pending = null;
                count = 0;
            }
            else
            {
                count = pending == candidate ? checked(count + 1) : 1;
                pending = candidate;
                if (count >= policy.ConfirmationBars.Value)
                {
                    confirmed = candidate;
                    pending = null;
                    count = 0;
                }
            }
            List<decimal> widths = new(Math.Min(window, current.PriorWidths.Count + 1));
            for (int index = Math.Max(0, current.PriorWidths.Count - window + 1);
                index < current.PriorWidths.Count; index++) widths.Add(current.PriorWidths[index]);
            widths.Add(evidence.NormalizedChannelWidth.Value);
            return new(MarketRegimeTransitionStatus.Applied,
                new(timeline.InstrumentId, timeline.Timeframe, policy, timeline.Cursor, eventId, hash,
                    confirmed, pending, count, new(widths), efficiency, evidence.NormalizedAtr,
                    spreadPercent, observedDepth, candidate == MarketRegime.Unknown ? "regime-structure-unavailable" : null,
                    current.InputFingerprintVersion));
        }
        catch (OverflowException)
        {
            return Unknown("regime-decimal-overflow");
        }

        MarketRegimeTransition Unknown(string reason) => new(MarketRegimeTransitionStatus.Applied,
            new(timeline.InstrumentId, timeline.Timeframe, policy, timeline.Cursor, eventId, hash,
                MarketRegime.Unknown, null, 0, new([]), null, evidence.NormalizedAtr,
                spreadPercent, observedDepth, reason, current.InputFingerprintVersion));
    }

    private static MarketRegime Classify(MarketStructureEvidence evidence,
        ImmutableValueList<decimal> priorWidths, int window)
    {
        if (priorWidths.Count == window
            && priorWidths.All(width => evidence.NormalizedChannelWidth < width))
            return MarketRegime.Compression;
        return evidence.Direction switch
        {
            StructuralDirection.Up when evidence.CenterSlope > 0m => MarketRegime.TrendUp,
            StructuralDirection.Down when evidence.CenterSlope < 0m => MarketRegime.TrendDown,
            StructuralDirection.Range => MarketRegime.Range,
            StructuralDirection.Unknown => MarketRegime.Unknown,
            _ => MarketRegime.Transition
        };
    }
}
