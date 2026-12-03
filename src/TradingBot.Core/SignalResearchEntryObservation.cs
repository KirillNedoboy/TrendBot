namespace TradingBot.Core;

/// <summary>Diagnostic phase of the existing structural entry state machine; never an extra filter.</summary>
public sealed record SignalResearchEntryObservation(SetupType Family, Direction Direction,
    string State, ImmutableValueList<string> ReasonCodes);
