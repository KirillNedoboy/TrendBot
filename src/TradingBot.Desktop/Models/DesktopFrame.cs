using System.Globalization;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Models;

public enum DesktopScope { Experiment, Local }

public sealed record DesktopSelection(string Symbol, string Timeframe, DesktopScope Scope)
{
    public string StreamId => $"binance-usdm-native-kline:{Symbol}:{Timeframe}";
    public TimeSpan Interval => Timeframe == "30m" ? TimeSpan.FromMinutes(30) : TimeSpan.FromHours(1);
}

public static class DesktopPaths
{
    public const string ExperimentRelativeDirectory = "artifacts/trendbot-bober-experimental-local";
    public static string Workspace(string repositoryRoot, DesktopScope scope) => scope == DesktopScope.Experiment
        ? repositoryRoot : Path.Combine(repositoryRoot, "artifacts", "trendbot-desktop-local");
    public static string StateDirectory(string repositoryRoot, DesktopScope scope) =>
        Path.Combine(Workspace(repositoryRoot, scope), ExperimentRelativeDirectory);
}

public sealed record DesktopCandle(string EventId, DateTimeOffset OpenAt, DateTimeOffset ClosedAt,
    decimal Open, decimal High, decimal Low, decimal Close, decimal Volume,
    DateTimeOffset AvailableAt, long StableSequence, decimal? QuoteVolume = null);

public sealed record SavedOverlayPoint(string EventId, DateTimeOffset ClosedAt,
    BoberResearchPoint? Features, BoberExitResearchPoint? ExitFeatures,
    IReadOnlyList<DonchianChannelEvidence> Donchian, bool Reconstructed = false,
    IReadOnlyDictionary<string, decimal?>? IndicatorValues = null);

public sealed record DesktopFrame(DesktopSelection Selection, string CommitHash,
    SignalOnlyJournalView View, SignalJournalSnapshot Snapshot,
    IReadOnlyList<DesktopCandle> Candles, IReadOnlyList<SavedOverlayPoint> Overlays,
    DateTimeOffset? LastWebSocketObservation)
{
    public DesktopHistoryWindow? History { get; init; }
    public DesktopCandle? LastCandle => Candles.Count == 0 ? null : Candles[^1];
    public DateTimeOffset? LastClosedAt => LastCandle?.ClosedAt;
    public DateTimeOffset? CapturedAt => View.CurrentMarketState?.Cursor.AsOf.Value;
    public int IndicatorCoverage => Overlays.Count(point => point.Features is not null || point.ExitFeatures is not null);
    public int ReconstructedIndicatorPoints => Overlays.Count(static point => point.Reconstructed);
}

public sealed record RuntimeStatus(string State, int? Pid = null, string? ProcessCreatedUtc = null,
    string? DeadlineUtc = null, bool StopRequested = false, bool RuntimeOrProfileLockHeld = false,
    int MatchingProcessCount = 0, string Execution = "none")
{
    public bool IsRunning => State == "Running" && Pid is not null && MatchingProcessCount == 1;
    public bool CanStart => State is "NotPrepared" or "Stopped" or "StoppedByRequest" or "Expired";
    public static RuntimeStatus Unknown { get; } = new("Unknown");
}

public sealed record TerminalRow(string Time, string Kind, string Identity, string Detail)
{
    public string Symbol { get; init; } = string.Empty;
    public string Timeframe { get; init; } = string.Empty;
    public DateTimeOffset? ObservedAt { get; init; }
}
public sealed record StreamHealthRow(string Symbol, string Timeframe, string NativeThrough,
    string JournalThrough, string AnalyticalThrough, string State);
public sealed record StageRow(string Stage, string State, string Reasons);
public sealed record AttemptRow(string Family, string Direction, string Status, IReadOnlyList<StageRow> Stages);
public sealed record SignalRow(string SignalId, string Time, string Family, string Direction,
    string Entry, string Stop, string Target, string State)
{
    public string Symbol { get; init; } = string.Empty;
    public string Timeframe { get; init; } = string.Empty;
    public string StatusKey { get; init; } = "Unknown";
    public string Delivery { get; init; } = "Unknown";
    public DateTimeOffset? DecisionAt { get; init; }
}
public sealed record ExitRow(string SignalId, string Policy, string State, string InitialStop,
    string CurrentStop, string Target, string Gross, string NetBase, string NetElevated,
    string NetStress, string Adverse, string Favorable, string Duration, string Reason);
public sealed record StatisticRow(string Family, string Policy, int Opportunities, int Active,
    int Completed, int Wins, int Losses, string Gross, string Base, string Elevated,
    string Stress, string Unresolved);
public sealed record EntryStatisticRow(string Family, string Mode, int Bars, int Evaluations,
    int Confirmed, int NoSetup, int Pending, int Rejected, int Unknown, int Suppressed);

public static class DisplayText
{
    public const string Unknown = "Unknown";
    public static string Number(decimal? value) => value?.ToString("0.########", CultureInfo.InvariantCulture) ?? Unknown;
    public static string Percent(decimal? value) => value?.ToString("0.0000'%'", CultureInfo.InvariantCulture) ?? Unknown;
    public static string Utc(DateTimeOffset? value) => value?.ToUniversalTime().ToString("dd.MM HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
    public static string Direction(StructuralDirection value) => value switch
    {
        StructuralDirection.Up => "Восходящая",
        StructuralDirection.Down => "Нисходящая",
        StructuralDirection.Range => "Диапазон",
        StructuralDirection.Transition => "Переход",
        _ => Unknown
    };
}
