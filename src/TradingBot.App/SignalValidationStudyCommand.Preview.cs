using System.Globalization;
using System.Text;
using TradingBot.Core;

namespace TradingBot.App;

public static partial class SignalValidationStudyCommand
{
    private static void WritePreviews(SignalResearchObservation[] rows, SignalValidationCost cost, string root)
    {
        StringBuilder text = new();
        foreach (var group in rows.Where(row => !row.Repeated && row.GeometryState == TradePlanState.Ready)
            .GroupBy(row => (row.Family, row.SetupTimeframe)).OrderBy(group => group.Key.Family).ThenBy(group => group.Key.SetupTimeframe, StringComparer.Ordinal))
        {
            SignalResearchObservation row = group.First();
            decimal sign = row.Direction == Direction.Long ? 1m : -1m;
            if (row.StopLoss is not { } stop || row.TakeProfit is not { } target) continue;
            decimal risk = sign * (row.EntryReference - stop) / row.EntryReference * 100m;
            decimal potential = sign * (target - row.EntryReference) / row.EntryReference * 100m;
            if (risk <= 0m || potential <= 0m) continue;
            decimal? net = SignalValidationAnalysis.ModeledNet(row.Direction, potential, cost);
            decimal? stopNet = SignalValidationAnalysis.ModeledNet(row.Direction, -risk, cost);
            text.AppendLine("OFFLINE PREVIEW · НЕ КВАЛИФИЦИРОВАН · НЕ ОТПРАВЛЕН");
            text.AppendLine(CultureInfo.InvariantCulture, $"{row.Instrument} {row.Direction.ToString().ToUpperInvariant()} · {row.Family} · {row.SetupTimeframe}/{row.ContextTimeframe}");
            text.AppendLine(CultureInfo.InvariantCulture, $"Research opportunity: {row.OpportunityId} · {row.Trial}");
            text.AppendLine(CultureInfo.InvariantCulture, $"Режим: {row.Regime} (causal shadow); историческая reference entry: {N(row.EntryReference)} — не гарантированный вход.");
            text.AppendLine(CultureInfo.InvariantCulture, $"SL: {N(stop)} · Целевой ориентир: {N(target)} · Стоп: {N(risk)}% · Цель: {N(potential)}%");
            text.AppendLine(CultureInfo.InvariantCulture, $"Gross R/R: {N(potential / risk)} · Modeled net potential: {N(net)}% · Modeled net R/R: {N(stopNet is < 0m ? net / -stopNet : null)}");
            text.AppendLine(CultureInfo.InvariantCulture, $"UTC setup: {row.DetectedAt.Value:yyyy-MM-dd HH:mm:ss}; confirmation: {row.ConfirmedAt.Value:yyyy-MM-dd HH:mm:ss}.");
            text.AppendLine(CultureInfo.InvariantCulture, $"Причины: {string.Join("; ", row.Reasons.Take(3))}");
            text.AppendLine("Динамические исследования: partial TP + trailing13; trailing13/21 без фиксированного TP; reverse55 после close — на следующем open.");
            text.AppendLine("Срок входа, фактическая цена после публикации, реальные расходы и допуск: UNKNOWN. Публикация запрещена. Не статистика биржевого счёта.");
            text.AppendLine();
        }
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "telegram-previews.txt"), text.ToString());
        static string N(decimal? number) => number?.ToString("0.####", CultureInfo.InvariantCulture) ?? "UNKNOWN";
    }
}
