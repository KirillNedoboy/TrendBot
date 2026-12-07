using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class LimitedLiveGuardrailsTests
{
    [Fact]
    public void KillSwitchUnknownOrEnabledBlocksEntryAndRequiresRollback()
    {
        LimitedLiveGuardrailResult unknown = LimitedLiveGuardrails.Evaluate(
            Input(killSwitchKnown: false, killSwitchEnabled: null));
        LimitedLiveGuardrailResult enabled = LimitedLiveGuardrails.Evaluate(
            Input(killSwitchKnown: true, killSwitchEnabled: true));

        Assert.False(unknown.EntryAllowed);
        Assert.True(unknown.RollbackRequired);
        Assert.Contains(LimitedLiveGuardrailBlockReason.KillSwitchUnknown, unknown.BlockReasons);
        Assert.False(enabled.EntryAllowed);
        Assert.Contains(LimitedLiveGuardrailBlockReason.KillSwitchEnabled, enabled.BlockReasons);
    }

    [Theory]
    [InlineData("Unknown", "PositionStateUnknown")]
    [InlineData("Manual", "ManualPositionDetected")]
    public void UnknownOrManualPositionBlocksEntry(string stateName, string reasonName)
    {
        LimitedLivePositionState state = Enum.Parse<LimitedLivePositionState>(stateName);
        LimitedLiveGuardrailResult result = LimitedLiveGuardrails.Evaluate(
            Input(positionState: state));

        Assert.False(result.EntryAllowed);
        Assert.True(result.RollbackRequired);
        Assert.Contains(Enum.Parse<LimitedLiveGuardrailBlockReason>(reasonName),
            result.BlockReasons);
    }

    [Fact]
    public void PartialFillWithoutProtectionBlocksEntryAndRequiresRollback()
    {
        LimitedLiveGuardrailResult result = LimitedLiveGuardrails.Evaluate(
            Input(partialFillProtectionConfirmed: false));

        Assert.False(result.EntryAllowed);
        Assert.True(result.RollbackRequired);
        Assert.Contains(LimitedLiveGuardrailBlockReason.PartialFillProtectionMissing,
            result.BlockReasons);
    }

    [Fact]
    public void RestartRecoveryMustBeVerifiedBeforeEntry()
    {
        LimitedLiveGuardrailResult result = LimitedLiveGuardrails.Evaluate(
            Input(restartRecoveryVerified: false));

        Assert.False(result.EntryAllowed);
        Assert.True(result.RollbackRequired);
        Assert.Contains(LimitedLiveGuardrailBlockReason.RestartRecoveryUnverified,
            result.BlockReasons);
    }

    [Fact]
    public void ReconciliationAndRollbackAvailabilityAreRequired()
    {
        LimitedLiveGuardrailResult result = LimitedLiveGuardrails.Evaluate(
            Input(reconciliationAcknowledged: false, rollbackAvailable: false));

        Assert.False(result.EntryAllowed);
        Assert.True(result.RollbackRequired);
        Assert.Contains(LimitedLiveGuardrailBlockReason.ReconciliationRequired,
            result.BlockReasons);
        Assert.Contains(LimitedLiveGuardrailBlockReason.RollbackUnavailable,
            result.BlockReasons);
    }

    [Fact]
    public void FullyKnownSafeStateAllowsPreparationWithoutExecutionSurface()
    {
        LimitedLiveGuardrailResult result = LimitedLiveGuardrails.Evaluate(Input());

        Assert.True(result.EntryAllowed);
        Assert.False(result.RollbackRequired);
        Assert.Empty(result.BlockReasons);
        Assert.Equal(0, typeof(LimitedLiveGuardrails).GetMethods()
            .Count(method => method.Name.Contains("Submit", StringComparison.OrdinalIgnoreCase)
                || method.Name.Contains("Dispatch", StringComparison.OrdinalIgnoreCase)));
    }

    private static LimitedLiveGuardrailInput Input(
        bool configurationGateSatisfied = true,
        bool killSwitchKnown = true,
        bool? killSwitchEnabled = false,
        bool reconciliationAcknowledged = true,
        LimitedLivePositionState positionState = LimitedLivePositionState.KnownManaged,
        bool? partialFillProtectionConfirmed = true,
        bool restartRecoveryVerified = true,
        bool rollbackAvailable = true) => new(configurationGateSatisfied,
            killSwitchKnown, killSwitchEnabled, reconciliationAcknowledged, positionState,
            partialFillProtectionConfirmed, restartRecoveryVerified, rollbackAvailable);
}
