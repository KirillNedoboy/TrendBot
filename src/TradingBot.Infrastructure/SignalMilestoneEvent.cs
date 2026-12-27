using TradingBot.Core;

namespace TradingBot.Infrastructure;

/// <summary>Recognises only the versioned, individually modeled targets, never a candle high alone.</summary>
public static class SignalMilestoneEvent
{
    public const string ModelVersion = "filled-signal-exits-v1";
    public static bool IsModel(SignalScenarioEvent ev) => ev.ExitScenario?.PolicyVersion == ModelVersion;

    public static int? ReachedLevel(SignalScenarioEvent ev)
    {
        if (ev.Kind != SignalScenarioEventKind.ExitScenarioCompleted ||
            ev.ExitScenario is not
            {
                PolicyVersion: ModelVersion, FilledExitOrigin: "Live", FilledExitRecoveryObserved: not true,
                State: SignalExitScenarioState.Closed, Entry: > 0m, EnteredAt: not null,
                ExitedAt: not null, ExitPrice: > 0m, Target: > 0m,
                TerminalReason: "fixed-target-intrabar" or "target-open-conservative-reference"
            } data ||
            data.SignalId != ev.SignalId || data.ExitPrice != data.Target ||
            data.ExitedAt.Value < data.EnteredAt.Value) return null;

        int level = data.PolicyKey switch
        {
            "fixed-tp-1pct" => 1,
            "fixed-tp-2pct" => 2,
            "fixed-tp-3pct" => 3,
            "fixed-tp-5pct" => 5,
            _ => 0
        };
        return level != 0 && data.ReachedPercent?.Contains(level) == true &&
            data.UnknownPercent?.Contains(level) != true && data.GrossPriceReturnPercent >= level ? level : null;
    }
}
