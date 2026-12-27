using TradingBot.Core;

namespace TradingBot.Backtesting;

public enum ResearchCompressionStage
{
    Compressed, Armed, Breakout, RetestTouched, Confirmed, Failed, Expired, Invalidated
}

public enum ResearchCompressionEntry { Direct, FirstRetest, PriceVolumeRetest }
public enum ResearchCompressionHtf { Unknown, Neutral, Bull, Bear }
public enum ResearchCompressionAlignment { Unknown, Neutral, Aligned, Opposed }
public enum ResearchCompressionHtfFilter { AlignedOnly, AlignedOrNeutral, AllKnown, ObserveOnly }

/// <summary>Closed 1H observation in one instrument series; features must be available at its close.</summary>
public sealed record ResearchCompressionBar(DateTimeOffset CloseUtc, decimal Open, decimal High, decimal Low,
    decimal Close, decimal Volume, decimal? Width, decimal? Atr,
    ResearchCompressionHtf Htf = ResearchCompressionHtf.Unknown);

/// <summary>Explicit offline treatment, not runtime or calibrated trading parameters.</summary>
public sealed record ResearchCompressionPolicy(int WaitBars, int RetestBars,
    ResearchCompressionEntry Entry, ResearchCompressionHtfFilter HtfFilter,
    int LookbackBars = 72, int BoxBars = 12, int VolumeLookback = 20, decimal? VolumeMultiplier = null);

public sealed record ResearchCompressionTransition(ResearchCompressionStage Stage, DateTimeOffset AnchorUtc,
    DateTimeOffset NowUtc, Direction? Side, decimal BoxHigh, decimal BoxLow, decimal AnchorWidth,
    decimal? AnchorAtr, ResearchCompressionHtf AnchorHtf, ResearchCompressionAlignment Htf, string Reason);

public sealed record ResearchCompressionConditionalCount(int Positive, int Negative, int RightCensored, int Missing)
{
    public decimal? Rate => Positive + Negative == 0 ? null : (decimal)Positive / (Positive + Negative);
}

public sealed record ResearchCompressionDiagnostics(ResearchCompressionConditionalCount ExpansionAfterCompression,
    ResearchCompressionConditionalCount DirectionalContinuationAfterBreakout);

/// <summary>Research-only fixed-box event reducer. It cannot submit or simulate fills or mutate a strategy baseline.</summary>
public static class ResearchCompression
{
    /// <summary>
    /// Projects a trusted Core feature result computed at this exact 1H bar's close/sequence cut.
    /// This does not recalculate EMA from truncated windows or authenticate arbitrary serialized feature results.
    /// A late observation belongs in a different decision-time study, not this exact-close study.
    /// </summary>
    public static ResearchCompressionBar FromCore(ScreenerBar bar, PriceContextFeatureResult features)
    {
        ArgumentNullException.ThrowIfNull(bar);
        ArgumentNullException.ThrowIfNull(features);
        var cursor = features.Cursor;
        if (bar.Bar.CloseTime.Value - bar.Bar.OpenTime.Value != TimeSpan.FromHours(1)
            || cursor.AsOf != bar.CloseTime || cursor.MaxStableSequence != bar.StableSequence || !bar.IsEligible(cursor)
            || !StringComparer.Ordinal.Equals(features.Input.SourceId, bar.SourceId)
            || features.Input.InstrumentId != bar.InstrumentId
            || features.Input.SetupTimeframe != "1h" || features.Input.HtfTimeframe != "4h"
            || features.Configuration is not
            {
                SetupTimeframe: "1h", HtfTimeframe: "4h", CenterKind: PriceContextChannelCenterKind.Ema,
                WidthKind: PriceContextChannelWidthKind.Atr, AtrMode: PriceContextAtrMode.Rma
            }
            || features.Quality.EligibleSetupBars.Count == 0 || features.Quality.EligibleSetupBars[^1] != bar)
        {
            throw new ArgumentException("Core input and Compression decision cut do not match.", nameof(features));
        }

        decimal? width = null, atr = null;
        if (features.Channel is { IsReady: true, Width: { } absoluteWidth, Center: > 0m, Atr: { } channelAtr })
        {
            var provenance = features.Channel.Provenance;
            if (provenance.Count == 0 || provenance[^1] != bar)
            {
                throw new ArgumentException("The ready channel does not prove this decision bar.", nameof(features));
            }

            width = absoluteWidth / features.Channel.Center.Value;
            atr = channelAtr;
        }

        var htf = ResearchCompressionHtf.Unknown;
        if (features.HtfContext is { IsReady: true, CurrentBar: { } higher })
        {
            var eligibleHtf = features.Quality.EligibleHtfBars;
            if (eligibleHtf.Count == 0 || eligibleHtf[^1] != higher || !higher.IsEligible(cursor)
                || higher.SourceId != bar.SourceId || higher.InstrumentId != bar.InstrumentId
                || higher.Bar.CloseTime.Value - higher.Bar.OpenTime.Value != TimeSpan.FromHours(4))
            {
                throw new ArgumentException("HTF provenance is not eligible at the decision cut.", nameof(features));
            }

            htf = features.HtfContext.ConfirmedRegime switch
            {
                PriceContextHtfRegime.Bull => ResearchCompressionHtf.Bull,
                PriceContextHtfRegime.Bear => ResearchCompressionHtf.Bear,
                PriceContextHtfRegime.Neutral => ResearchCompressionHtf.Neutral,
                _ => ResearchCompressionHtf.Unknown
            };
        }

        return new ResearchCompressionBar(bar.CloseTime.Value, bar.Bar.Open.Value, bar.Bar.High.Value,
            bar.Bar.Low.Value, bar.Bar.Close.Value, bar.Bar.Volume.Value, width, atr, htf);
    }

    /// <summary>
    /// Descriptive, fixed-horizon labels, computed separately from policy decisions. Observe-only/direct
    /// detection makes the diagnostic cohort independent of retest and directional HTF treatments.
    /// Expansion means any fully observed forward width exceeds anchor width; continuation means the
    /// horizon close improves directionally on the breakout close. Tail observations are not negatives.
    /// Cohorts can overlap; rates are not inference, relative lift, or a profitability estimate.
    /// </summary>
    public static ResearchCompressionDiagnostics Measure(IReadOnlyList<ResearchCompressionBar> bars,
        ResearchCompressionPolicy policy, int continuationBars)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(continuationBars);
        var treatments = Evaluate(bars, policy with
        {
            Entry = ResearchCompressionEntry.Direct,
            HtfFilter = ResearchCompressionHtfFilter.ObserveOnly
        });
        if (bars.Count == 0)
        {
            return new(new(0, 0, 0, 0), new(0, 0, 0, 0));
        }

        int expansionYes = 0, expansionNo = 0, expansionCensored = 0, expansionMissing = 0;
        int continuationYes = 0, continuationNo = 0, continuationCensored = 0;
        foreach (var transition in treatments)
        {
            int i = checked((int)((transition.NowUtc - bars[0].CloseUtc).Ticks / TimeSpan.TicksPerHour));
            if (transition.Stage == ResearchCompressionStage.Compressed)
            {
                if (bars.Count - i - 1 < policy.WaitBars)
                {
                    expansionCensored++;
                    continue;
                }

                bool expanded = false, missing = false;
                for (int j = 1; j <= policy.WaitBars; j++)
                {
                    var width = bars[i + j].Width;
                    missing |= width is null;
                    expanded |= width > transition.AnchorWidth;
                }
                if (missing) expansionMissing++;
                else if (expanded) expansionYes++;
                else expansionNo++;
            }
            else if (transition is { Stage: ResearchCompressionStage.Breakout, Side: { } side })
            {
                if (bars.Count - i - 1 < continuationBars)
                {
                    continuationCensored++;
                    continue;
                }

                decimal start = bars[i].Close, end = bars[i + continuationBars].Close;
                if (side == Direction.Long ? end > start : end < start) continuationYes++;
                else continuationNo++;
            }
        }

        return new(new(expansionYes, expansionNo, expansionCensored, expansionMissing),
            new(continuationYes, continuationNo, continuationCensored, 0));
    }

    public static IReadOnlyList<ResearchCompressionTransition> Evaluate(
        IReadOnlyList<ResearchCompressionBar> bars, ResearchCompressionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(bars);
        ArgumentNullException.ThrowIfNull(policy);
        if (policy.WaitBars is not (1 or 3 or 6) || policy.RetestBars <= 0 || policy.LookbackBars <= 0
            || policy.BoxBars <= 0 || policy.VolumeLookback <= 0 || !Enum.IsDefined(policy.Entry)
            || !Enum.IsDefined(policy.HtfFilter) || policy.VolumeMultiplier is <= 0m
            || (policy.Entry == ResearchCompressionEntry.PriceVolumeRetest && policy.VolumeMultiplier is null))
        {
            throw new ArgumentOutOfRangeException(nameof(policy));
        }

        List<ResearchCompressionTransition> output = [];
        Setup? setup = null;
        for (int i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            Validate(bar, i == 0 ? null : bars[i - 1]);
            if (setup is null)
            {
                setup = TryArm(bars, policy, output, i, bar);
                continue;
            }

            if (setup.Side is null)
            {
                if (bar.Width is null || bar.Width < setup.Width)
                {
                    Emit(output, setup, bar, ResearchCompressionStage.Invalidated,
                        bar.Width is null ? "width-unavailable" : "new-lower-width");
                    setup = bar.Width is null ? null : TryArm(bars, policy, output, i, bar);
                    continue;
                }

                if (!setup.Armed && bar.Width > setup.Width)
                {
                    setup.Armed = true;
                    Emit(output, setup, bar, ResearchCompressionStage.Armed, "width-expanded");
                }

                if (setup.Armed && (bar.Close > setup.High || bar.Close < setup.Low))
                {
                    setup.Side = bar.Close > setup.High ? Direction.Long : Direction.Short;
                    setup.BreakoutIndex = i;
                    setup.Alignment = Classify(setup.Side.Value, bar.Htf);
                    Emit(output, setup, bar, ResearchCompressionStage.Breakout, "first-close-outside-fixed-box");
                    if (!Allows(setup.Alignment, policy.HtfFilter))
                    {
                        Emit(output, setup, bar, ResearchCompressionStage.Failed, "breakout-htf-treatment");
                        setup = null;
                    }
                    else if (policy.Entry == ResearchCompressionEntry.Direct)
                    {
                        Emit(output, setup, bar, ResearchCompressionStage.Confirmed, "direct-breakout");
                        setup = null;
                    }
                }
                else if (bar.Close > setup.High || bar.Close < setup.Low)
                {
                    Emit(output, setup, bar, ResearchCompressionStage.Invalidated, "breakout-before-expansion");
                    setup = null;
                }
                else if (i - setup.Index >= policy.WaitBars)
                {
                    Emit(output, setup, bar, ResearchCompressionStage.Expired, "no-breakout-in-window");
                    setup = null;
                }

                continue;
            }

            bool isLong = setup.Side == Direction.Long;
            if (isLong ? bar.Close < setup.Low : bar.Close > setup.High)
            {
                Emit(output, setup, bar, ResearchCompressionStage.Failed, "close-through-opposite-box-edge");
                setup = null;
                continue;
            }

            if (setup.TouchIndex < 0 && (isLong ? bar.Low <= setup.High : bar.High >= setup.Low))
            {
                setup.TouchIndex = i;
                setup.TouchExtreme = isLong ? bar.High : bar.Low;
                Emit(output, setup, bar, ResearchCompressionStage.RetestTouched, "first-touch-of-breakout-edge");
            }

            bool reclaimed = isLong ? bar.Close > setup.High : bar.Close < setup.Low;
            bool volumeRequired = policy.Entry == ResearchCompressionEntry.PriceVolumeRetest;
            bool confirmedContinuation = !volumeRequired || (setup.TouchIndex >= 0 && i > setup.TouchIndex
                && (isLong ? bar.Close > setup.TouchExtreme : bar.Close < setup.TouchExtreme)
                && PassesVolume(bars, i, policy.VolumeLookback, policy.VolumeMultiplier!.Value));
            if (setup.TouchIndex >= 0 && reclaimed && confirmedContinuation)
            {
                Emit(output, setup, bar, ResearchCompressionStage.Confirmed, volumeRequired
                    ? "reclaimed-breakout-edge-with-prior-volume-confirmation" : "reclaimed-breakout-edge");
                setup = null;
            }
            else if (i - setup.BreakoutIndex >= policy.RetestBars)
            {
                Emit(output, setup, bar, ResearchCompressionStage.Expired, "no-retest-confirmation-in-window");
                setup = null;
            }
        }

        return output.AsReadOnly();
    }

    public static ResearchCompressionAlignment Classify(Direction side, ResearchCompressionHtf htf)
    {
        if (side is not (Direction.Long or Direction.Short))
        {
            throw new ArgumentOutOfRangeException(nameof(side));
        }

        return htf switch
        {
            ResearchCompressionHtf.Unknown => ResearchCompressionAlignment.Unknown,
            ResearchCompressionHtf.Neutral => ResearchCompressionAlignment.Neutral,
            ResearchCompressionHtf.Bull when side == Direction.Long => ResearchCompressionAlignment.Aligned,
            ResearchCompressionHtf.Bear when side == Direction.Short => ResearchCompressionAlignment.Aligned,
            ResearchCompressionHtf.Bull or ResearchCompressionHtf.Bear => ResearchCompressionAlignment.Opposed,
            _ => throw new ArgumentOutOfRangeException(nameof(htf))
        };
    }

    private static bool Allows(ResearchCompressionAlignment alignment, ResearchCompressionHtfFilter filter) => filter switch
    {
        ResearchCompressionHtfFilter.AlignedOnly => alignment == ResearchCompressionAlignment.Aligned,
        ResearchCompressionHtfFilter.AlignedOrNeutral => alignment is ResearchCompressionAlignment.Aligned
            or ResearchCompressionAlignment.Neutral,
        ResearchCompressionHtfFilter.AllKnown => alignment != ResearchCompressionAlignment.Unknown,
        ResearchCompressionHtfFilter.ObserveOnly => true,
        _ => false
    };

    private static Setup? TryArm(IReadOnlyList<ResearchCompressionBar> bars, ResearchCompressionPolicy policy,
        List<ResearchCompressionTransition> output, int i, ResearchCompressionBar bar)
    {
        if (i < policy.LookbackBars || i < policy.BoxBars - 1 || bar.Width is not { } width ||
            !IsNewMinimum(bars, i, policy.LookbackBars, width))
        {
            return null;
        }

        decimal high = bar.High, low = bar.Low;
        for (int back = 1; back < policy.BoxBars; back++)
        {
            high = Math.Max(high, bars[i - back].High);
            low = Math.Min(low, bars[i - back].Low);
        }

        if (high <= low)
        {
            return null;
        }

        var setup = new Setup(i, bar.CloseUtc, high, low, width, bar.Atr, bar.Htf);
        Emit(output, setup, bar, ResearchCompressionStage.Compressed, "strict-new-minimum");
        return setup;
    }

    private static bool IsNewMinimum(IReadOnlyList<ResearchCompressionBar> bars, int index, int length, decimal width)
    {
        for (int back = 1; back <= length; back++)
        {
            if (bars[index - back].Width is not { } previous || previous <= width)
            {
                return false;
            }
        }
        return true;
    }

    private static bool PassesVolume(IReadOnlyList<ResearchCompressionBar> bars, int index, int length, decimal multiplier)
    {
        if (index < length)
        {
            return false;
        }
        // Updating by a fraction of the difference keeps the mean between observed extrema.
        decimal mean = 0m;
        for (int offset = 0; offset < length; offset++)
        {
            decimal observed = bars[index - length + offset].Volume;
            mean += (observed - mean) / (offset + 1);
        }
        if (mean <= 0m)
        {
            return false;
        }
        try
        {
            return bars[index].Volume >= mean * multiplier;
        }
        catch (OverflowException)
        {
            // An unrepresentably large positive threshold cannot be met by a decimal volume.
            return false;
        }
    }

    private static void Emit(List<ResearchCompressionTransition> output, Setup setup, ResearchCompressionBar bar,
        ResearchCompressionStage stage, string reason) => output.Add(new(stage, setup.AnchorUtc, bar.CloseUtc, setup.Side,
            setup.High, setup.Low, setup.Width, setup.Atr, setup.AnchorHtf, setup.Alignment, reason));

    private static void Validate(ResearchCompressionBar bar, ResearchCompressionBar? previous)
    {
        ArgumentNullException.ThrowIfNull(bar);
        if (bar.CloseUtc.Offset != TimeSpan.Zero || bar.CloseUtc.Ticks % TimeSpan.TicksPerHour != 0
            || (previous is not null && bar.CloseUtc - previous.CloseUtc != TimeSpan.FromHours(1))
            || bar.Low <= 0m || bar.Low > Math.Min(bar.Open, bar.Close) || bar.High < Math.Max(bar.Open, bar.Close)
            || bar.Volume < 0m || bar.Width < 0m || bar.Atr < 0m || !Enum.IsDefined(bar.Htf))
        {
            throw new ArgumentException("Expected contiguous eligible 1H UTC observations and valid OHLC features.");
        }
    }

    private sealed class Setup(int index, DateTimeOffset anchorUtc, decimal high, decimal low,
        decimal width, decimal? atr, ResearchCompressionHtf htf)
    {
        public int Index { get; } = index;
        public DateTimeOffset AnchorUtc { get; } = anchorUtc;
        public decimal High { get; } = high;
        public decimal Low { get; } = low;
        public decimal Width { get; } = width;
        public decimal? Atr { get; } = atr;
        public ResearchCompressionHtf AnchorHtf { get; } = htf;
        public Direction? Side { get; set; }
        public bool Armed { get; set; }
        public int TouchIndex { get; set; } = -1;
        public decimal TouchExtreme { get; set; }
        public int BreakoutIndex { get; set; }
        public ResearchCompressionAlignment Alignment { get; set; }
    }
}
