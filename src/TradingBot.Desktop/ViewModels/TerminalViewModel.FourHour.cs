using TradingBot.Core;
using TradingBot.Desktop.Models;

namespace TradingBot.Desktop.ViewModels;

public sealed partial class TerminalViewModel
{
    public IReadOnlyList<StrategyPerformance> Performance { get; private set; } = [];
    public IReadOnlyList<StatusBadge> StrategyOverview { get; private set; } = [];
    public int InitialStatisticsTab => IsReadOnly ? 0 : 3;

    private bool FourHourReady(FourHourSeries stream) => _journal.FourHourError is null
        && _journal.FourHour?.State is "running" or "degraded"
        && stream is { State: "ready", Error: null, SourceCloseUtc: { } last }
        && last == ExpectedClose(_clock.GetUtcNow(), TimeSpan.FromHours(1));

    private static string StrategyState(string state) => state switch
    {
        "warmup" => "прогрев",
        "neutral" => "нет условий",
        "watch" => "наблюдение",
        "confirmed" => "подтверждение",
        "awaiting-confirmation" => "ожидание подтверждения",
        "awaiting-retest" => "ожидание ретеста",
        "cancelled" => "отмена",
        "expired" => "срок истёк",
        "filtered" => "отсев",
        "invalid-risk" => "недопустимый риск",
        _ => state
    };

    private string FourHourHealth(FourHourSeries stream)
    {
        if (_journal.FourHourError is { } issue) return issue;
        if (_journal.FourHour?.State == "stopped") return "Наблюдатель остановлен";
        if (!FourHourReady(stream))
            return (stream.State switch
            {
                "warmup" => "Прогрев",
                "stale" or "ready" => "Данные устарели",
                "error" => "Ошибка",
                _ => "Поток не готов"
            }) + (stream.Error is null ? "" : " · " + stream.Error);
        return $"Prizrak · {StrategyState(stream.PrizrakState)}   /   Retest · {StrategyState(stream.RetestState)}";
    }

    private bool StrategyReady(FourHourSeries stream, string family) => FourHourReady(stream)
        && (family == FourHourStrategies.Prizrak ? stream.PrizrakState : stream.RetestState) != "warmup";

    private SignalRow FourHourRow(FourHourSeries stream, FourHourSignal signal)
    {
        string sample = signal.Origin switch
        {
            "Live" => StrategyPerformance.Observed,
            "Recovery" => StrategyPerformance.Recovery,
            _ => StrategyPerformance.History
        };
        bool live = sample == StrategyPerformance.Observed && StrategyReady(stream, signal.Strategy);
        (string key, string state) = signal.State switch
        {
            "Pending" when live => ("Pending", "Ожидает входа"),
            "Active" when live => ("Active", "Активен"),
            "Pending" or "Active" => ("Unknown", sample == StrategyPerformance.Observed ? "Не подтверждён" : "Не завершён"),
            "Closed" => ("Closed", "Закрыт"),
            "Expired" => ("Expired", "Срок истёк"),
            "Rejected" => ("Rejected", "Отклонён"),
            _ => ("Unknown", "Неизвестно")
        };
        return new(signal.SignalId, DisplayText.Utc(signal.DecisionUtc), signal.Strategy, signal.Side,
            DisplayText.Number(signal.EntryUtc is null ? null : signal.Limit), DisplayText.Number(signal.InitialStop), "—", state)
        {
            Symbol = signal.Symbol,
            EntityKind = signal.EntryUtc.HasValue ? "Модельный вход" : "Сигнал",
            Variant = signal.Strategy == FourHourStrategies.Prizrak ? "Original C 1+3+4" : "Original Retest",
            Version = "four-hour-book-v1",
            Mode = "strict-v1",
            Source = "OKX · native 4h journal",
            Reason = signal.Reason ?? DisplayText.Unknown,
            AvailableAt = signal.AvailableUtc,
            Timeframe = "4h",
            StatusKey = key,
            Sample = sample,
            DecisionAt = signal.DecisionUtc,
            DisplayEntry = DisplayText.Price(signal.EntryUtc is null ? null : signal.Limit),
            SignalPrice = DisplayText.Price(stream.Candles.FirstOrDefault(b => b.CloseUtc == signal.DecisionUtc && b.AvailableUtc <= signal.AvailableUtc)?.Close),
            DisplayStop = DisplayText.Price(signal.InitialStop),
            Delivery = "—",
            FourHour = signal
        };
    }

    private SignalRow VariantRow(UnifiedVariantTrade trade)
    {
        string sample = trade.Origin switch
        {
            "Live" => StrategyPerformance.Observed,
            "Recovery" => StrategyPerformance.Recovery,
            _ => StrategyPerformance.History
        };
        (string key, string state) = trade.State switch
        {
            "Pending" => ("Pending", "Ожидает входа"),
            "Active" => ("Active", "Активен"),
            "Closed" => ("Closed", "Закрыт"),
            "Expired" => ("Expired", "Срок истёк"),
            "Rejected" => ("Rejected", "Отклонён"),
            "Ambiguous" => ("Ambiguous", "Неоднозначно"),
            _ => ("Unknown", "Неизвестно")
        };
        return new(trade.SignalId, DisplayText.Utc(trade.DecisionUtc), trade.Family, trade.Side,
            DisplayText.Number(trade.EntryUtc is null ? null : trade.EntryPrice),
            DisplayText.Number(trade.InitialStop),
            DisplayText.Number(trade.Target),
            state)
        {
            Symbol = trade.Symbol,
            EntityKind = trade.EntryUtc.HasValue ? "Модельный вход" : "Сигнал",
            Variant = trade.Variant,
            Version = trade.Version,
            Mode = trade.EntryKind,
            Source = "OKX · unified model",
            Reason = trade.Reason,
            AvailableAt = trade.AvailableUtc,
            Timeframe = trade.Timeframe,
            StatusKey = key,
            Sample = sample,
            DecisionAt = trade.DecisionUtc,
            DisplayEntry = DisplayText.Price(trade.EntryUtc is null ? null : trade.EntryPrice),
            DisplayStop = DisplayText.Price(trade.InitialStop),
            DisplayTarget = DisplayText.Price(trade.Target),
            Delivery = "—",
            VariantTrade = trade
        };
    }

    private void UpdateStrategyOverview()
    {
        if (IsReadOnly) return;
        var book = _journal.FourHour;
        var hourly = _journal.Streams.Where(s => s.Selection.Timeframe == "1h").ToArray();
        int current = hourly.Count(s => (_attachReadOnly || Status.IsRunning) && s.ReadError is null && s.FaultStage is null
            && s.View.CurrentMarketState?.Cursor.AsOf.Value >= ExpectedClose(_clock.GetUtcNow(), s.Selection.Interval).AddSeconds(-10));
        var overview = StrategyPerformance.Families.Select(family =>
        {
            bool four = family is FourHourStrategies.Prizrak or FourHourStrategies.Retest;
            int ready = four ? book?.Streams.Count(s => StrategyReady(s, family)) ?? 0 : current;
            int active = Signals.Count(s => s.Family == family && s.Sample == StrategyPerformance.Observed && s.StatusKey == "Active");
            string health = four && _journal.FourHourError is { } issue ? issue
                : four && book is null ? "нет данных"
                : !four && _attachReadOnly ? $"свежих срезов {ready}/{Symbols.Count}; процесс не проверен"
                : four && book?.State == "stopped" || !four && !Status.IsRunning ? "остановлен"
                : $"готово {ready}/{Symbols.Count}";
            string label = family == StrategyPerformance.Compression ? "Compression" : family;
            string text = $"{label} · {(four ? "4h" : "1h")} · {health} · активных {active}";
            return ready == Symbols.Count && (four || !_attachReadOnly)
                ? new StatusBadge(text, "#8EC4AE", "#162B27", "#29473E")
                : new StatusBadge(text, "#D8B372", "#251F17", "#4B3D26");
        }).ToArray();
        if (StrategyOverview.SequenceEqual(overview)) return;
        StrategyOverview = overview;
        Raise(nameof(StrategyOverview));
    }
}
