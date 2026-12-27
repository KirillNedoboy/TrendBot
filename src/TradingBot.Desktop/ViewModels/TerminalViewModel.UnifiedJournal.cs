using System.Globalization;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;

namespace TradingBot.Desktop.ViewModels;

public sealed record SignalStatisticRow(string Family, string Variant, string Symbol, string Direction, string Timeframe,
    string Version, string Mode, string Source, string Sample, string Period, int Signals, int Candidates);

public sealed partial class TerminalViewModel
{
    private readonly IDesktopCandidateReader? _candidateReader;
    private IReadOnlyList<SignalRow> _candidateRows = [];
    private DateTimeOffset _lastCandidateRead = DateTimeOffset.MinValue;
    private string _signalVariant = "Все", _signalMode = "Все", _signalKind = "Все";
    private bool _showCandidates = true;
    private string _tradeView = "Все сценарии", _tradeState = "Все";
    public bool ShowCandidates
    {
        get => _showCandidates;
        set { if (Set(ref _showCandidates, value)) FilterSignals(); }
    }
    public IReadOnlyList<SignalRow> VisibleUnifiedSignals { get; private set; } = [];
    public IReadOnlyList<SignalStatisticRow> SignalStatisticRows { get; private set; } = [];
    public string CandidateStatus { get; private set; } = "Состояние кандидатов Unknown.";
    public string SignalLifecycle => string.Join(Environment.NewLine, SignalInspector.Lifecycle);
    public IReadOnlyList<string> SignalVariants { get; private set; } = ["Все"];
    public IReadOnlyList<string> SignalModes { get; private set; } = ["Все"];
    public IReadOnlyList<string> SignalKinds { get; } = ["Все", "Кандидат", "Сигнал", "Модельный вход"];
    public string SignalVariant { get => _signalVariant; set { if (value is not null && Set(ref _signalVariant, value)) FilterSignals(); } }
    public string SignalMode { get => _signalMode; set { if (value is not null && Set(ref _signalMode, value)) FilterSignals(); } }
    public string SignalKind { get => _signalKind; set { if (value is not null && Set(ref _signalKind, value)) FilterSignals(); } }
    public IReadOnlyList<ModelTradeRow> ModelTrades { get; private set; } = [];
    public IReadOnlyList<ModelTradeRow> VisibleModelTrades { get; private set; } = [];
    public IReadOnlyList<string> TradeViews { get; } = ["Все сценарии", "Основная модель", "Альтернативные сценарии"];
    public IReadOnlyList<string> TradeStates { get; } = ["Все", "Ожидающие исполнения", "Открытые", "Завершённые", "Отменённые", "Неисполненные", "Неизвестно"];
    public string TradeView { get => _tradeView; set { if (value is not null && Set(ref _tradeView, value)) FilterTrades(); } }
    public string TradeState { get => _tradeState; set { if (value is not null && Set(ref _tradeState, value)) FilterTrades(); } }
    public string TradeSummary => $"{ModelTrades.Select(r => r.SignalId).Distinct(StringComparer.Ordinal).Count()} Signal ID · "
        + $"{ModelTrades.Count} сценариев, альтернативных {ModelTrades.Count(r => r.IsAlternative)} · показано {VisibleModelTrades.Count}. Сценарии не суммируются как позиции портфеля.";
    public string OverviewModelCounts => $"Сохранённых сценариев {ModelTrades.Count} · альтернатив {ModelTrades.Count(r => r.IsAlternative)} · "
        + $"открытых основных моделей {ModelTrades.Where(r => !r.IsAlternative && r.State == "Открытые").Select(r => r.SignalId).Distinct(StringComparer.Ordinal).Count()}. Портфельные позиции не выводятся из альтернатив.";

    private void ApplyCandidates(CandidateReadResult result, DateTimeOffset readAt)
    {
        _candidateRows = result.Rows;
        _lastCandidateRead = readAt;
        CandidateStatus = result.Status;
        Raise(nameof(CandidateStatus));
        RefreshSignalOptions();
        FilterSignals();
    }

    private void RefreshSignalOptions()
    {
        string[] symbols = ["Все", .. Symbols.Concat(_candidateRows.Select(r => r.Symbol)).Distinct(StringComparer.Ordinal)];
        string[] families = ["Все", .. (IsReadOnly ? ReadOnlyFamilies : StrategyPerformance.Families)
            .Concat(_candidateRows.Select(r => r.Family)).Distinct(StringComparer.Ordinal)];
        string[] variants = ["Все", .. Signals.Concat(_candidateRows).Select(r => r.Variant).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        string[] modes = ["Все", .. Signals.Concat(_candidateRows).Select(r => r.Mode).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        // SelectingItemsControl may temporarily publish null while its source changes.
        // Keep stable item sources, and never rebuild them in response to a selection event.
        if (!SignalSymbols.SequenceEqual(symbols)) { SignalSymbols = symbols; Raise(nameof(SignalSymbols)); Raise(nameof(SignalSymbol)); }
        if (!SignalStrategies.SequenceEqual(families)) { SignalStrategies = families; Raise(nameof(SignalStrategies)); Raise(nameof(SignalStrategy)); }
        if (!SignalVariants.SequenceEqual(variants)) { SignalVariants = variants; Raise(nameof(SignalVariants)); Raise(nameof(SignalVariant)); }
        if (!SignalModes.SequenceEqual(modes)) { SignalModes = modes; Raise(nameof(SignalModes)); Raise(nameof(SignalMode)); }
    }

    private void FilterTrades()
    {
        VisibleModelTrades = ModelTrades.Where(r => (TradeState == "Все" || r.State == TradeState)
            && (TradeView == "Все сценарии" || r.IsAlternative == (TradeView == "Альтернативные сценарии"))).ToArray();
        Raise(nameof(VisibleModelTrades)); Raise(nameof(TradeSummary)); Raise(nameof(ModelTrades));
        Raise(nameof(OverviewModelCounts));
    }

    private void RefreshSignalStatistics()
    {
        SignalStatisticRows = Signals.Concat(_candidateRows).GroupBy(r => (r.Family, r.Variant, r.Symbol, r.Direction,
            r.Timeframe, r.Version, r.Mode, r.Source, r.Sample,
            Period: r.DecisionAt?.ToUniversalTime().ToString("yyyy-MM", CultureInfo.InvariantCulture) ?? DisplayText.Unknown))
            .Select(g => new SignalStatisticRow(g.Key.Family, g.Key.Variant, g.Key.Symbol, g.Key.Direction, g.Key.Timeframe,
                g.Key.Version, g.Key.Mode, g.Key.Source, g.Key.Sample, g.Key.Period,
                g.Count(r => !r.IsCandidate), g.Count(r => r.IsCandidate)))
            .OrderByDescending(r => r.Period, StringComparer.Ordinal).ThenBy(r => r.Family, StringComparer.Ordinal)
            .ThenBy(r => r.Variant, StringComparer.Ordinal).ThenBy(r => r.Symbol, StringComparer.Ordinal).ToArray();
        Raise(nameof(SignalStatisticRows));
    }

    private static bool IsUnchangedFrame(DesktopFrame? current, DesktopFrame? next)
    {
        if (current is null && next is null) return true;
        if (current is null || next is null) return false;
        return current.Selection == next.Selection
            && StringComparer.Ordinal.Equals(current.CommitHash, next.CommitHash)
            && current.JournalClosedAt == next.JournalClosedAt
            && current.FourHourCut == next.FourHourCut
            && ReferenceEquals(current.View, next.View)
            && ReferenceEquals(current.FourHour, next.FourHour);
    }
}
