using System.Globalization;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.ViewModels;

public static class TerminalPresentation
{
    public static IReadOnlyList<AttemptRow> Attempts(DesktopFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        string? source = frame.View.CurrentMarketState?.LocalRegime.SourceEventId;
        SignalOnlyDiagnosticView? diagnostic = frame.View.Diagnostics.LastOrDefault(d =>
            d.InputEventId == source && d.EntryEvaluations is not null);
        return diagnostic?.EntryEvaluations?.Select(entry => new AttemptRow(Family(entry.Family),
            entry.Direction, entry.Status, entry.Stages.Select(stage => new StageRow(
                stage.Stage, stage.State, string.Join("; ", stage.ReasonCodes))).ToArray())).ToArray() ?? [];
    }

    public static IReadOnlyList<SignalRow> Signals(DesktopFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return frame.View.Signals.Reverse().Select(signal =>
        {
            SignalExitScenarioData[] alternatives = frame.View.ExitScenarios.Where(e => e.Data.SignalId == signal.SignalId)
                .Select(static e => e.Data).ToArray();
            decimal? stop = signal.PriceLevels.StopLoss ?? alternatives.FirstOrDefault()?.InitialStop;
            decimal? target = signal.PriceLevels.TakeProfit1 ?? alternatives.FirstOrDefault(e => e.Target is not null)?.Target;
            bool missingStructuralTarget = signal.Family == nameof(SetupType.DonchianFlowBreakout)
                && signal.SetupTimeframe.Equals("1h", StringComparison.OrdinalIgnoreCase)
                && signal.PriceLevels.TakeProfit1 is null && signal.PriceLevels.TakeProfit2 is null
                && (signal.QualityReasons.Contains("model-target:unknown", StringComparer.Ordinal)
                    || alternatives.Any(e => e.PolicyKey == "fixed-target" && e.Target is null
                        && e.State == SignalExitScenarioState.Rejected
                        && e.TerminalReason == "fixed-structural-target-unavailable"));
            string targetLabel = missingStructuralTarget
                ? alternatives.Any(e => e.PolicyKey == "trailing21" && e.State == SignalExitScenarioState.Active)
                    ? "Нет фикс. TP · трейл. 21"
                    : "Нет фикс. TP"
                : DisplayText.Price(target);
            decimal? modelEntry = ExitPresentation.CommonEntry(alternatives);
            bool continuation = signal.Family == nameof(SetupType.DonchianFlowBreakout)
                && signal.SetupTimeframe.Equals("1h", StringComparison.OrdinalIgnoreCase)
                && signal.QualityReasons.Contains("donchian-continuation-v1", StringComparer.Ordinal);
            var distinctStates = alternatives.Select(e => e.State).Distinct().ToArray();
            string aggregate = distinctStates.Length == 0 ? signal.Scenario?.State ?? "Unknown"
                : distinctStates.Length == 1 ? distinctStates[0].ToString()
                : distinctStates.Contains(SignalExitScenarioState.Active) ? "Active" : "Mixed";
            string state = continuation ? "Продолжение" : distinctStates.Length == 0 ? signal.AssessmentState
                : distinctStates.Length == 1 ? aggregate : string.Join(" · ", alternatives.GroupBy(e => e.State).Select(g => $"{g.Key} {g.Count()}"));
            return new SignalRow(signal.SignalId, Utc(signal.DecisionAt), Family(signal.Family), signal.Direction,
                DisplayText.Number(modelEntry), DisplayText.Number(stop), DisplayText.Number(target), state)
            {
                Symbol = signal.Instrument,
                EntityKind = modelEntry.HasValue ? "Модельный вход" : "Сигнал",
                Variant = signal.Family switch
                {
                    nameof(SetupType.DonchianFlowBreakout) => "Original Donchian Flow",
                    nameof(SetupType.VolatilityCompressionExpansion) => "Original Compression",
                    _ => signal.Family
                },
                Version = signal.FamilyAlgorithmVersion,
                Mode = signal.ProfileVersion,
                Source = DisplayVenue(signal.Venue, frame.ClosedCandleVenue) + " · journal",
                Reason = signal.PriceLevels.UnknownReason ?? string.Join("; ", signal.QualityReasons),
                Timeframe = signal.SetupTimeframe,
                DecisionAt = DateTimeOffset.Parse(signal.DecisionAt, CultureInfo.InvariantCulture),
                DisplayEntry = DisplayText.Price(modelEntry),
                SignalPrice = DisplayText.Price(signal.ReferencePrice.Price),
                DisplayStop = DisplayText.Price(stop),
                IsContinuation = continuation,
                DisplayTarget = targetLabel,
                StatusKey = continuation ? "Unknown" : aggregate
            };
        }).ToArray();
    }

    public static IReadOnlyList<ExitRow> Exits(DesktopFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return frame.View.ExitScenarios.Select(exit =>
        {
            SignalExitScenarioData d = exit.Data;
            return new ExitRow(d.SignalId, d.PolicyKey, exit.State, DisplayText.Number(d.InitialStop),
                DisplayText.Number(d.CurrentStop), DisplayText.Number(d.Target), DisplayText.Percent(d.GrossPriceReturnPercent),
                DisplayText.Percent(d.NetBasePercent), DisplayText.Percent(d.NetElevatedPercent), DisplayText.Percent(d.NetStressPercent),
                DisplayText.Number(d.MaximumAdversePercent), DisplayText.Number(d.MaximumFavorablePercent),
                d.DurationHours?.ToString("0.00' ч'", CultureInfo.InvariantCulture) ?? "открыт / Unknown",
                d.TerminalReason ?? d.OutcomeState);
        }).ToArray();
    }

    public static IReadOnlyList<StatisticRow> Statistics(DesktopFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return frame.View.ExitStatistics.Select(s => new StatisticRow(Family(s.Family), s.PolicyKey,
            s.ConfirmedOpportunities, s.Active, s.Completed, s.Profitable, s.Losing, DisplayText.Percent(s.MeanGrossPercent),
            DisplayText.Percent(s.MeanNetBasePercent), DisplayText.Percent(s.MeanNetElevatedPercent), DisplayText.Percent(s.MeanNetStressPercent),
            $"Unknown {s.Unknown} · ambiguous {s.Ambiguous} · expired {s.Expired} · censored {s.Censored} · rejected {s.Rejected}")).ToArray();
    }

    public static IReadOnlyList<EntryStatisticRow> EntryStatistics(DesktopFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return frame.View.EntryStatistics.Select(s => new EntryStatisticRow(Family(s.Family), s.IsRecovery ? "Recovery" : "Live",
            s.ClosedBars, s.DirectionalEvaluations, s.ConfirmedOpportunities, s.NoSetup, s.Pending, s.Rejected, s.Unknown, s.RecoverySuppressed)).ToArray();
    }

    public static IReadOnlyList<TerminalRow> Events(DesktopFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        Dictionary<string, DesktopCandle> candles = frame.Candles.ToDictionary(static c => c.EventId, StringComparer.Ordinal);
        var diagnostics = frame.Snapshot.Diagnostics.Select(d =>
        {
            DateTimeOffset? at = d.MarketState?.Cursor.AsOf.Value ?? d.BoberFeatures?.AvailableAt.Value
                ?? d.BoberExitFeatures?.AvailableAt.Value
                ?? (candles.TryGetValue(d.InputEventId, out DesktopCandle? c) ? c.AvailableAt : null);
            string identities = d.EntryEvaluations is null ? d.InputEventId
                : string.Join(", ", d.EntryEvaluations.Select(e => e.SignalId).Where(id => id is not null));
            return (At: at, Row: new TerminalRow(DisplayText.Utc(at), d.Code, identities.Length == 0 ? d.InputEventId : identities,
                string.Join("; ", d.ReasonCodes)));
        });
        var scenarios = frame.Snapshot.ScenarioEvents.Select(e => (At: (DateTimeOffset?)e.AvailabilityTime.Value,
            Row: new TerminalRow(DisplayText.Utc(e.AvailabilityTime.Value), e.Kind.ToString(), e.SignalId,
                e.ExitScenario is { } exit ? $"{exit.PolicyKey}: {exit.State}; {exit.TerminalReason ?? exit.OutcomeState}"
                    : e.ReasonCode ?? e.CauseEventId)));
        return diagnostics.Concat(scenarios).OrderBy(static item => item.At).TakeLast(500).Reverse()
            .Select(item => item.Row with { Symbol = frame.Selection.Symbol, Timeframe = frame.Selection.Timeframe, ObservedAt = item.At }).ToArray();
    }

    internal static string DisplayVenue(string? signalVenue, string? frameClosedCandleVenue) =>
        !string.IsNullOrWhiteSpace(frameClosedCandleVenue)
        && frameClosedCandleVenue.StartsWith("okx", StringComparison.OrdinalIgnoreCase)
            ? "OKX"
            : string.IsNullOrWhiteSpace(signalVenue) ? DisplayText.Unknown : signalVenue;

    public static string Family(string family) => family switch
    {
        "DonchianFlowBreakout" => "Donchian",
        "FailedBreakoutReclaim" => "Failed Breakout Reclaim",
        "VolatilityCompressionExpansion" => "Compression / Expansion",
        _ => family
    };

    private static string Utc(string text) => DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
        DateTimeStyles.None, out DateTimeOffset value) ? DisplayText.Utc(value) : DisplayText.Unknown;
}
