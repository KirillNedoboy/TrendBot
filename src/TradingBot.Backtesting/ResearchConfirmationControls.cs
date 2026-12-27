using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;

namespace TradingBot.Backtesting;

public enum ConfirmationRegime { Unknown, Aligned, Neutral, Opposed }
public enum ConfirmationPool { Exact, InstrumentSide, Side, Global }
public enum ConfirmationControlStatus { Ready, Deterministic, MissingSupport, Unreachable, UnknownRegime }
public enum ConfirmationDelayState { Waiting, Withheld, Replaced, Cancelled, Filtered, Eligible }

public sealed record ConfirmationControlStratum(string Instrument, Direction Side, ConfirmationRegime Regime);

/// <summary>Labels from an already completed training horizon only. Null raw lag means no trigger.</summary>
public sealed record ConfirmationTrainingEvent(string ParentId, ConfirmationControlStratum Stratum,
    DateTimeOffset KnownAt, DateTimeOffset HorizonEnd, DateTimeOffset LabelsAvailableAt,
    bool Mask9Intent, bool Mask13Intent, int? RawConfirmationLag);

public sealed record ConfirmationControlEvent(string ParentId, ConfirmationControlStratum Stratum,
    DateTimeOffset KnownAt, bool ImmediateControlEligible);

public sealed record ConfirmationControlFit(ConfirmationPool Pool, int Support, int Mask9, int Mask13,
    int LagOne, int LagTwo, int LagThree, int NoTrigger);

public sealed record ConfirmationThinningDecision(ConfirmationControlStatus Status, bool? Retained,
    ulong? Draw, ConfirmationControlFit? Fit);

public sealed record ConfirmationDelayPlan(ConfirmationControlStatus Status, int? TargetLag,
    ulong? Draw, ConfirmationControlFit? Fit)
{
    public ConfirmationDelayState? InitialState => Status is not (ConfirmationControlStatus.Ready or ConfirmationControlStatus.Deterministic)
        ? null : TargetLag.HasValue ? ConfirmationDelayState.Waiting : ConfirmationDelayState.Withheld;
}

public sealed record ConfirmationDelayCut(int Lag, bool Replaced, bool Cancelled, bool ContextPass);

public sealed record ConfirmationDelayProgress(ConfirmationDelayState State, int ObservedLag);

/// <summary>Frozen exploratory H29/H31 control primitives. No acquisition, fills, or evaluation outcomes enter the controls.</summary>
public sealed class ResearchConfirmationControls
{
    private const int MaxTrainingEvents = 100_000;

    private readonly ReadOnlyDictionary<Key, ConfirmationControlFit> _fit;
    private readonly int _h29Support;
    private readonly int _h31Support;
    private readonly string _fold;
    private readonly HashSet<string> _seeds;

    private ResearchConfirmationControls(Dictionary<Key, ConfirmationControlFit> fit, DateTimeOffset trainEnd,
        DateTimeOffset evaluationStart, int h29Support, int h31Support, int fold, HashSet<string> seeds)
    {
        _fit = new(fit);
        TrainEnd = trainEnd;
        EvaluationStart = evaluationStart;
        _h29Support = h29Support;
        _h31Support = h31Support;
        _seeds = seeds;
        _fold = string.Create(CultureInfo.InvariantCulture, $"F{fold}");
    }

    public DateTimeOffset TrainEnd { get; }

    public DateTimeOffset EvaluationStart { get; }

    public static ResearchConfirmationControls Freeze(IReadOnlyList<ConfirmationTrainingEvent> training,
        DateTimeOffset trainEnd, DateTimeOffset evaluationStart, int h29MinimumSupport, int h31MinimumSupport, int fold,
        IReadOnlyList<string> seedPanel)
    {
        ArgumentNullException.ThrowIfNull(training);
        RequireUtc(trainEnd, nameof(trainEnd));
        RequireUtc(evaluationStart, nameof(evaluationStart));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(evaluationStart, trainEnd);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(h29MinimumSupport);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(h31MinimumSupport);
        ArgumentOutOfRangeException.ThrowIfNegative(fold);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(training.Count, MaxTrainingEvents);
        ArgumentNullException.ThrowIfNull(seedPanel);
        if (seedPanel.Count is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(seedPanel));
        HashSet<string> registered = new(StringComparer.Ordinal);
        foreach (string seed in seedPanel)
        {
            RequireHex(seed, nameof(seedPanel));
            if (!registered.Add(seed)) throw new ArgumentException("Seed panel IDs must be distinct.", nameof(seedPanel));
        }
        Dictionary<Key, ConfirmationControlFit> fit = [];
        HashSet<string> parents = new(StringComparer.Ordinal);
        foreach (var evt in training)
        {
            RequireHex(evt.ParentId, nameof(training));
            RequireUtc(evt.KnownAt, nameof(training));
            RequireUtc(evt.HorizonEnd, nameof(training));
            RequireUtc(evt.LabelsAvailableAt, nameof(training));
            Validate(evt.Stratum);
            if (!parents.Add(evt.ParentId) || evt.KnownAt >= evt.HorizonEnd || evt.HorizonEnd >= trainEnd
                || evt.LabelsAvailableAt < evt.HorizonEnd || evt.LabelsAvailableAt >= trainEnd
                || evt.RawConfirmationLag is not (null or 1 or 2 or 3) || evt.Mask13Intent && evt.RawConfirmationLag is null)
                throw new ArgumentException("Expected unique, internally consistent and fully available pre-cutoff training labels.", nameof(training));
            // Unknown is not the neutral regime and does not supply regime-dependent calibration.
            if (evt.Stratum.Regime == ConfirmationRegime.Unknown) continue;
            foreach (Key key in Pools(evt.Stratum))
            {
                fit.TryGetValue(key, out var prior);
                fit[key] = new(key.Pool, (prior?.Support ?? 0) + 1,
                    (prior?.Mask9 ?? 0) + (evt.Mask9Intent ? 1 : 0),
                    (prior?.Mask13 ?? 0) + (evt.Mask13Intent ? 1 : 0),
                    (prior?.LagOne ?? 0) + (evt.RawConfirmationLag == 1 ? 1 : 0),
                    (prior?.LagTwo ?? 0) + (evt.RawConfirmationLag == 2 ? 1 : 0),
                    (prior?.LagThree ?? 0) + (evt.RawConfirmationLag == 3 ? 1 : 0),
                    (prior?.NoTrigger ?? 0) + (evt.RawConfirmationLag is null ? 1 : 0));
            }
        }
        return new(fit, trainEnd, evaluationStart, h29MinimumSupport, h31MinimumSupport, fold, registered);
    }

    public ConfirmationThinningDecision Thin(ConfirmationControlEvent evt, string seed)
    {
        ValidateEvaluation(evt, seed);
        if (evt.Stratum.Regime == ConfirmationRegime.Unknown)
            return new(ConfirmationControlStatus.UnknownRegime, null, null, null);
        if (Find(evt.Stratum, true) is not { } fit)
            return new(ConfirmationControlStatus.MissingSupport, null, null, null);
        if (fit.Mask13 > fit.Mask9)
            return new(ConfirmationControlStatus.Unreachable, null, null, fit);
        ulong draw = Draw("H29", "admit", seed, evt.ParentId);
        return new(fit.Mask13 == 0 || fit.Mask13 == fit.Mask9 ? ConfirmationControlStatus.Deterministic : ConfirmationControlStatus.Ready,
            evt.ImmediateControlEligible && LessThan(draw, fit.Mask13, fit.Mask9), draw, fit);
    }

    public ConfirmationDelayPlan MatchDelay(ConfirmationControlEvent evt, string seed)
    {
        ValidateEvaluation(evt, seed);
        if (evt.Stratum.Regime == ConfirmationRegime.Unknown)
            return new(ConfirmationControlStatus.UnknownRegime, null, null, null);
        if (Find(evt.Stratum, false) is not { } fit)
            return new(ConfirmationControlStatus.MissingSupport, null, null, null);
        ulong draw = Draw("H31", "delay", seed, evt.ParentId);
        int? lag = LessThan(draw, fit.LagOne, fit.Support) ? 1
            : LessThan(draw, fit.LagOne + fit.LagTwo, fit.Support) ? 2
            : LessThan(draw, fit.LagOne + fit.LagTwo + fit.LagThree, fit.Support) ? 3 : null;
        bool deterministic = fit.LagOne == fit.Support || fit.LagTwo == fit.Support
            || fit.LagThree == fit.Support || fit.NoTrigger == fit.Support;
        return new(deterministic ? ConfirmationControlStatus.Deterministic : ConfirmationControlStatus.Ready, lag, draw, fit);
    }

    /// <summary>Advance only one newly available close. Neither realized confirmation lag nor P/V is an input.</summary>
    public static ConfirmationDelayProgress Advance(ConfirmationDelayPlan plan, ConfirmationDelayProgress progress,
        ConfirmationDelayCut cut)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(cut);
        if (plan.InitialState != ConfirmationDelayState.Waiting || plan.TargetLag is not (1 or 2 or 3)
            || progress.State != ConfirmationDelayState.Waiting || progress.ObservedLag < 0
            || cut.Lag != progress.ObservedLag + 1 || cut.Lag > plan.TargetLag)
            throw new ArgumentException("Only a waiting plan can consume its next causal bar.", nameof(cut));
        ConfirmationDelayState state = cut.Replaced ? ConfirmationDelayState.Replaced
            : cut.Cancelled ? ConfirmationDelayState.Cancelled
            : cut.Lag != plan.TargetLag ? ConfirmationDelayState.Waiting
            : cut.ContextPass ? ConfirmationDelayState.Eligible : ConfirmationDelayState.Filtered;
        return new(state, cut.Lag);
    }

    private ConfirmationControlFit? Find(ConfirmationControlStratum stratum, bool thinning)
    {
        int minimum = thinning ? _h29Support : _h31Support;
        foreach (Key key in Pools(stratum))
        {
            if (!_fit.TryGetValue(key, out var fit) || (thinning ? fit.Mask9 : fit.Support) < minimum)
                continue;
            if (key.Pool == ConfirmationPool.Global &&
                (!_fit.TryGetValue(new(ConfirmationPool.Side, null, stratum.Side, ConfirmationRegime.Unknown), out var ownSide)
                    || (thinning ? ownSide.Mask9 : ownSide.Support) == 0))
                return null;
            return fit;
        }
        return null;
    }

    private void ValidateEvaluation(ConfirmationControlEvent evt, string seed)
    {
        ArgumentNullException.ThrowIfNull(evt);
        RequireHex(evt.ParentId, nameof(evt));
        RequireHex(seed, nameof(seed));
        if (!_seeds.Contains(seed)) throw new ArgumentException("Seed was not in the frozen panel.", nameof(seed));
        Validate(evt.Stratum);
        RequireUtc(evt.KnownAt, nameof(evt));
        ArgumentOutOfRangeException.ThrowIfLessThan(evt.KnownAt, EvaluationStart);
    }

    private static void Validate(ConfirmationControlStratum stratum)
    {
        ArgumentNullException.ThrowIfNull(stratum);
        ArgumentException.ThrowIfNullOrWhiteSpace(stratum.Instrument);
        if (!Enum.IsDefined(stratum.Side) || !Enum.IsDefined(stratum.Regime))
            throw new ArgumentException("Invalid direction or regime.", nameof(stratum));
    }

    private readonly record struct Key(ConfirmationPool Pool, string? Instrument, Direction? Side, ConfirmationRegime Regime);

    private static Key[] Pools(ConfirmationControlStratum stratum) =>
    [
        new(ConfirmationPool.Exact, stratum.Instrument, stratum.Side, stratum.Regime),
        new(ConfirmationPool.InstrumentSide, stratum.Instrument, stratum.Side, ConfirmationRegime.Unknown),
        new(ConfirmationPool.Side, null, stratum.Side, ConfirmationRegime.Unknown),
        new(ConfirmationPool.Global, null, null, ConfirmationRegime.Unknown),
    ];

    private ulong Draw(string hypothesis, string domain, string seed, string parent)
    {
        byte[] bytes = SHA256.HashData(Encoding.ASCII.GetBytes($"TB1|{hypothesis}|{_fold}|{domain}|{seed}|{parent}"));
        return BinaryPrimitives.ReadUInt64BigEndian(bytes);
    }

    private static bool LessThan(ulong value, int numerator, int denominator) =>
        (UInt128)value * (uint)denominator < ((UInt128)(uint)numerator << 64);

    private static void RequireHex(string value, string parameter)
    {
        if (value is null || value.Length != 64 || value.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Expected a lowercase 64-hex protocol identifier.", parameter);
    }

    private static void RequireUtc(DateTimeOffset value, string parameter)
    {
        if (value.Offset != TimeSpan.Zero)
            throw new ArgumentException("Timestamp must be UTC.", parameter);
    }
}
