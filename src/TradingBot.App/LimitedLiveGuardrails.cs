namespace TradingBot.App;

public enum LimitedLivePositionState
{
    KnownManaged,
    KnownClear,
    Unknown,
    Manual
}

public enum LimitedLiveGuardrailBlockReason
{
    ConfigurationGateBlocked,
    KillSwitchUnknown,
    KillSwitchEnabled,
    ReconciliationRequired,
    PositionStateUnknown,
    ManualPositionDetected,
    PartialFillProtectionUnknown,
    PartialFillProtectionMissing,
    RestartRecoveryUnverified,
    RollbackUnavailable
}

public sealed record LimitedLiveGuardrailInput(
    bool ConfigurationGateSatisfied,
    bool KillSwitchKnown,
    bool? KillSwitchEnabled,
    bool ReconciliationAcknowledged,
    LimitedLivePositionState PositionState,
    bool? PartialFillProtectionConfirmed,
    bool RestartRecoveryVerified,
    bool RollbackAvailable);

public sealed record LimitedLiveGuardrailResult(
    bool EntryAllowed,
    bool RollbackRequired,
    IReadOnlyList<LimitedLiveGuardrailBlockReason> BlockReasons);

public static class LimitedLiveGuardrails
{
    public static LimitedLiveGuardrailResult Evaluate(LimitedLiveGuardrailInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!Enum.IsDefined(input.PositionState))
        {
            throw new ArgumentOutOfRangeException(nameof(input));
        }

        List<LimitedLiveGuardrailBlockReason> reasons = [];
        if (!input.ConfigurationGateSatisfied)
        {
            reasons.Add(LimitedLiveGuardrailBlockReason.ConfigurationGateBlocked);
        }

        if (!input.KillSwitchKnown || input.KillSwitchEnabled is null)
        {
            reasons.Add(LimitedLiveGuardrailBlockReason.KillSwitchUnknown);
        }
        else if (input.KillSwitchEnabled.Value)
        {
            reasons.Add(LimitedLiveGuardrailBlockReason.KillSwitchEnabled);
        }

        if (!input.ReconciliationAcknowledged)
        {
            reasons.Add(LimitedLiveGuardrailBlockReason.ReconciliationRequired);
        }

        switch (input.PositionState)
        {
            case LimitedLivePositionState.Unknown:
                reasons.Add(LimitedLiveGuardrailBlockReason.PositionStateUnknown);
                break;
            case LimitedLivePositionState.Manual:
                reasons.Add(LimitedLiveGuardrailBlockReason.ManualPositionDetected);
                break;
        }

        if (input.PartialFillProtectionConfirmed is null)
        {
            reasons.Add(LimitedLiveGuardrailBlockReason.PartialFillProtectionUnknown);
        }
        else if (!input.PartialFillProtectionConfirmed.Value)
        {
            reasons.Add(LimitedLiveGuardrailBlockReason.PartialFillProtectionMissing);
        }

        if (!input.RestartRecoveryVerified)
        {
            reasons.Add(LimitedLiveGuardrailBlockReason.RestartRecoveryUnverified);
        }

        if (!input.RollbackAvailable)
        {
            reasons.Add(LimitedLiveGuardrailBlockReason.RollbackUnavailable);
        }

        return new LimitedLiveGuardrailResult(
            EntryAllowed: reasons.Count == 0,
            RollbackRequired: reasons.Count > 0,
            BlockReasons: reasons.ToArray());
    }
}
