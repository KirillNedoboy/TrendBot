using TradingBot.Core;

namespace TradingBot.Infrastructure;

/// <summary>One observed stage, not a new admission rule.</summary>
public sealed record SignalEntryStage(string Stage, string State,
    ImmutableValueList<string> ReasonCodes);

/// <summary>Per-family/direction evaluation of one closed input, including suppressed historical observations.</summary>
public sealed record SignalEntryEvaluation(SetupType Family, Direction Direction,
    string Status, string? SignalId, bool IsRecovery,
    ImmutableValueList<SignalEntryStage> Stages,
    SignalMultiLaneInput? DiagnosticContext = null);
