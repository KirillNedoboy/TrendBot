using TradingBot.Core;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    internal sealed record FourHourReadiness(int PrizrakEligibleUtcDays, int RetestEligibleUtcDays,
        string Prizrak, string Retest,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? PrizrakDecisionTicksV1 = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? RetestStartupV1 = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? PrizrakStartupV1 = null);

    /// <summary>Reports readiness, not authorization; valid history alone never enables 4H signals.</summary>
    internal static FourHourReadiness DescribeFourHourReadiness(IReadOnlyList<ScreenerBar> bars)
    {
        const string warmup = "warmup-insufficient-okx-history";
        const string metadata = "blocked-instrument-metadata";
        if (bars.Count == 0)
            return new(0, 0, warmup, warmup);

        ScreenerBar last = bars[^1];
        string expectedSource = $"okx-usdt-swap:{last.InstrumentId.Value}";
        for (int i = 0; i < bars.Count; i++)
        {
            var bar = bars[i];
            if (bar.SourceId != expectedSource || bar.InstrumentId != last.InstrumentId
                || bar.CloseTime.Value.UtcDateTime.Ticks % TimeSpan.FromHours(4).Ticks != 0
                || bar.CloseTime.Value - bar.Bar.OpenTime.Value != TimeSpan.FromHours(4)
                || (i > 0 && bars[i - 1].CloseTime.Value != bar.Bar.OpenTime.Value))
                return new(0, 0, "blocked-unproven-4h-history", "blocked-unproven-4h-history");
            // Both current adapters project to a close-index clock only if preceding bars
            // were known strictly before the next close. Never backdate a bulk download.
            if (i + 1 < bars.Count && bar.ClosedValueAvailableAt.Value >= bars[i + 1].CloseTime.Value)
                return new(0, 0, "blocked-late-4h-history", "blocked-late-4h-history");
        }

        var daily = PrizrakResearch.DailyFromFourHour(bars);
        DateTimeOffset open = last.Bar.OpenTime.Value;
        var closedByOpen = daily.TakeWhile(day => day.CloseTime.Value <= open);
        int retestDays = 0, prizrakDays = 0;
        DateTimeOffset? latestPrizrakDay = null;
        bool prizrakPrefixAvailable = true;
        foreach (var day in closedByOpen)
        {
            retestDays++;
            // The actual C45 cursor cannot skip a late day. Count only its known prefix.
            prizrakPrefixAvailable &= day.ClosedValueAvailableAt.Value <= last.CloseTime.Value;
            if (!prizrakPrefixAvailable) continue;
            prizrakDays++;
            latestPrizrakDay = day.CloseTime.Value;
        }

        // Source C45 needs a 10-day seed and three subsequent EMA updates for a slope;
        // a non-null trading direction depends on the values, not just this history count.
        bool prizrakReady = bars.Count > 55 && prizrakDays >= 13
            && latestPrizrakDay is { } known && open - known < TimeSpan.FromDays(1);
        bool retestReady = retestDays >= 30;
        return new(prizrakDays, retestDays, prizrakReady ? metadata : warmup, retestReady ? metadata : warmup);
    }
}
