using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace TradingBot.Core;

public enum SignalExitScenarioState
{
    Active,
    Closed,
    Ambiguous,
    Unknown,
    Expired,
    Rejected
}

public sealed record SignalExitScenarioData
{
    public string ScenarioId { get; }
    public string SignalId { get; }
    public string PolicyKey { get; }
    public string PolicyVersion { get; }
    public Direction Direction { get; }
    public SignalExitScenarioState State { get; }
    public UtcTimestamp CreatedAt { get; }
    public UtcTimestamp UpdatedAt { get; }
    public UtcTimestamp AvailabilityTime { get; }
    public long StableSequence { get; }
    public string SourceEventId { get; }
    public decimal? InitialStop { get; }
    public decimal? CurrentStop { get; }
    public decimal? Target { get; }
    public decimal? Entry { get; }
    public UtcTimestamp? EnteredAt { get; }
    public UtcTimestamp? ExitedAt { get; }
    public decimal? GrossPriceReturnPercent { get; }
    public decimal? NetBasePercent { get; }
    public decimal? NetElevatedPercent { get; }
    public decimal? NetStressPercent { get; }
    public decimal? MaximumAdversePercent { get; }
    public decimal? MaximumFavorablePercent { get; }
    public decimal? DurationHours { get; }
    public string OutcomeState { get; }
    public string? TerminalReason { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ExitPrice { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? ModelTickSize { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MarkPrice { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UtcTimestamp? MarkedAt { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? MarkGrossPercent { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableValueList<int>? ReachedPercent { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ImmutableValueList<int>? UnknownPercent { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FilledExitOrigin { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FilledExitRecoveryObserved { get; }

    [JsonIgnore]
    public bool ActualExecutionObserved { get; }

    [JsonConstructor]
    public SignalExitScenarioData(string scenarioId, string signalId, string policyKey,
        string policyVersion, Direction direction, SignalExitScenarioState state,
        UtcTimestamp createdAt, UtcTimestamp updatedAt, UtcTimestamp availabilityTime,
        long stableSequence, string sourceEventId, decimal? initialStop,
        decimal? currentStop, decimal? target, decimal? entry, UtcTimestamp? enteredAt,
        UtcTimestamp? exitedAt, decimal? grossPriceReturnPercent, decimal? netBasePercent,
        decimal? netElevatedPercent, decimal? netStressPercent,
        decimal? maximumAdversePercent, decimal? maximumFavorablePercent,
        decimal? durationHours, string outcomeState, string? terminalReason,
        decimal? exitPrice = null,
        decimal? modelTickSize = null,
        decimal? markPrice = null,
        UtcTimestamp? markedAt = null,
        decimal? markGrossPercent = null,
        ImmutableValueList<int>? reachedPercent = null,
        ImmutableValueList<int>? unknownPercent = null,
        string? filledExitOrigin = null,
        bool? filledExitRecoveryObserved = null)
    {
        SignalContractHash.RequireSha256(signalId, nameof(signalId));
        RequireText(policyKey, nameof(policyKey));
        RequireText(policyVersion, nameof(policyVersion));
        if (!StringComparer.Ordinal.Equals(scenarioId,
                ComputeScenarioId(signalId, policyKey, policyVersion)))
            throw new ArgumentException("The exit scenario identity does not match its signal and policy.", nameof(scenarioId));
        ContractGuard.RequireDefined(direction, nameof(direction));
        ContractGuard.RequireDefined(state, nameof(state));
        ArgumentNullException.ThrowIfNull(createdAt);
        ArgumentNullException.ThrowIfNull(updatedAt);
        ArgumentNullException.ThrowIfNull(availabilityTime);
        if (stableSequence < 0 || updatedAt.Value < createdAt.Value
            || availabilityTime.Value < updatedAt.Value)
            throw new ArgumentOutOfRangeException(nameof(stableSequence), "Exit scenario clocks must be causal and ordered.");
        ContractGuard.RequireText(sourceEventId, nameof(sourceEventId));
        if (initialStop is not > 0m || currentStop is not > 0m
            || target is <= 0m || entry is <= 0m
            || (entry is null) != (enteredAt is null)
            || enteredAt is { } entered && (entered.Value < createdAt.Value || entered.Value > updatedAt.Value)
            || exitedAt is { } exited && (exited.Value < createdAt.Value || exited.Value > updatedAt.Value)
            || durationHours is < 0m)
            throw new ArgumentException("Exit scenario prices or clocks are invalid.");
        if (direction == Direction.Long ? currentStop < initialStop : currentStop > initialStop)
            throw new ArgumentException("An exit scenario cannot weaken its initial protective stop.", nameof(currentStop));
        if (state == SignalExitScenarioState.Active
            ? terminalReason is not null || exitedAt is not null
            : string.IsNullOrWhiteSpace(terminalReason) || exitedAt is null)
            throw new ArgumentException("Only terminal exit scenarios have an exit time and reason.", nameof(terminalReason));
        RequireText(outcomeState, nameof(outcomeState));
        ScenarioId = scenarioId;
        SignalId = signalId;
        PolicyKey = policyKey;
        PolicyVersion = policyVersion;
        Direction = direction;
        State = state;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
        AvailabilityTime = availabilityTime;
        StableSequence = stableSequence;
        SourceEventId = sourceEventId;
        InitialStop = initialStop;
        CurrentStop = currentStop;
        Target = target;
        Entry = entry;
        EnteredAt = enteredAt;
        ExitedAt = exitedAt;
        GrossPriceReturnPercent = grossPriceReturnPercent;
        NetBasePercent = netBasePercent;
        NetElevatedPercent = netElevatedPercent;
        NetStressPercent = netStressPercent;
        MaximumAdversePercent = maximumAdversePercent;
        MaximumFavorablePercent = maximumFavorablePercent;
        DurationHours = durationHours;
        OutcomeState = outcomeState;
        TerminalReason = terminalReason;
        if (exitPrice is <= 0m || modelTickSize is <= 0m || markPrice is <= 0m ||
            exitPrice is not null && (entry is null || exitedAt is null) ||
            (markPrice is null) != (markedAt is null) ||
            markedAt is not null && (enteredAt is null || markedAt.Value < enteredAt.Value || markedAt.Value > availabilityTime.Value) ||
            filledExitOrigin is not (null or "Live" or "Recovery" or "History"))
            throw new ArgumentException("Invalid modeled exit evidence.");
        ExitPrice = exitPrice;
        ModelTickSize = modelTickSize;
        MarkPrice = markPrice;
        MarkedAt = markedAt;
        MarkGrossPercent = markGrossPercent;
        ReachedPercent = reachedPercent;
        UnknownPercent = unknownPercent;
        FilledExitOrigin = filledExitOrigin;
        FilledExitRecoveryObserved = filledExitRecoveryObserved;
    }

    /// <summary>Legacy targets are immutable. A percent target binds once to the actual shared entry, never the signal quote.</summary>
    public bool CanAdvanceTargetTo(SignalExitScenarioData next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (Target == next.Target) return true;
        if (PolicyVersion != "filled-signal-exits-v1" || PolicyKey != next.PolicyKey ||
            PolicyVersion != next.PolicyVersion || Target is not null || Entry is not null ||
            next.Target is not > 0m || next.Entry is not > 0m || ModelTickSize is not > 0m ||
            ModelTickSize != next.ModelTickSize || Direction != next.Direction) return false;
        decimal percent = PolicyKey switch
        {
            "fixed-tp-1pct" => 0.01m,
            "fixed-tp-2pct" => 0.02m,
            "fixed-tp-3pct" => 0.03m,
            "fixed-tp-5pct" => 0.05m,
            _ => 0m
        };
        if (percent == 0m) return false;
        bool buy = Direction == Direction.Long;
        try
        {
            decimal units = next.Entry.Value * (1m + (buy ? percent : -percent)) / ModelTickSize.Value;
            return (buy ? decimal.Ceiling(units) : decimal.Floor(units)) * ModelTickSize.Value == next.Target;
        }
        catch (OverflowException) { return false; }
    }

    public static string ComputeScenarioId(string signalId, string policyKey,
        string policyVersion)
    {
        SignalContractHash.RequireSha256(signalId, nameof(signalId));
        RequireText(policyKey, nameof(policyKey));
        RequireText(policyVersion, nameof(policyVersion));
        string material = CoreJsonSerializer.Serialize(new { SignalId = signalId, PolicyKey = policyKey, PolicyVersion = policyVersion });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }


    private static void RequireText(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (value.Length > 256 || value.Any(char.IsControl))
            throw new ArgumentException("Exit scenario text is outside its bounded format.", parameterName);
    }
}

public sealed record SignalExitScenarioSnapshot
{
    public SignalExitScenarioData Data { get; }
    public string LastEventId { get; }

    [JsonConstructor]
    public SignalExitScenarioSnapshot(SignalExitScenarioData data, string lastEventId)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentException.ThrowIfNullOrWhiteSpace(lastEventId);
        Data = data;
        LastEventId = lastEventId;
    }
}
