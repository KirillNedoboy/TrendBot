using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TradingBot.Desktop.Services;

/// <summary>Read-only projection of the isolated observer, never a signal journal or an order feed.</summary>
internal static partial class ProposalStatusView
{
    private const int MaximumBytes = 256 * 1024;
    private static readonly JsonDocumentOptions Options = new() { AllowDuplicateProperties = false, MaxDepth = 12 };

    internal static string Read(string repository, DateTimeOffset now) =>
        ReadSnapshot(repository, now) + HistorySection(repository, now);

    private static string ReadSnapshot(string repository, DateTimeOffset now)
    {
        try
        {
            string path = Path.Combine(repository, "artifacts", "strategy-proposal-observer-v1", "status.json");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = stream.Length;
            Require(length is > 0 and <= MaximumBytes);
            var bytes = new byte[(int)length];
            stream.ReadExactly(bytes);
            Require(stream.ReadByte() < 0);
            return Format(bytes, now);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or FormatException or KeyNotFoundException or InvalidDataException)
        {
            return "Нет доступного снимка наблюдателя. Состояние стратегий неизвестно.";
        }
    }

    private static void Require(bool value)
    {
        if (!value) throw new InvalidDataException("Invalid observer snapshot.");
    }

    private static string Label(JsonElement row, string property)
    {
        string? s = row.GetProperty(property).GetString();
        if (string.IsNullOrWhiteSpace(s) || s.Length > 100 || s.Any(char.IsControl))
            throw new InvalidDataException("Invalid label.");
        return s;
    }

    private static string Format(byte[] bytes, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(bytes, Options);
        var root = document.RootElement;
        Require(root.GetProperty("version").GetInt32() == 2 && Label(root, "feed") == "OKX USDT-SWAP"
            && Label(root, "mode") == "local-candidates-no-orders");
        var stamp = root.GetProperty("checkedUtc").GetDateTimeOffset();
        string when = stamp.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        if (Label(root, "state") != "running") return $"Наблюдатель не работает. Последний снимок: {when}.";
        if (now < stamp || now - stamp > TimeSpan.FromMinutes(1))
            return $"Снимок неактуален: {when}. Текущие сигналы неизвестны.";

        var universe = root.TryGetProperty("currentUniverse", out var current) ? current : root.GetProperty("universeAtStartup");
        var rows = root.GetProperty("symbols");
        Require(universe.GetArrayLength() <= 20 && rows.GetArrayLength() <= 20);
        var catalog = new HashSet<string>(StringComparer.Ordinal);
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in universe.EnumerateArray())
        {
            string name = Label(item, "symbol");
            Require(catalog.Add(name));
            if (!item.TryGetProperty("blockers", out var blockers)) continue;
            Require(blockers.GetArrayLength() <= 16);
            var known = new List<string>();
            foreach (var blocker in blockers.EnumerateArray())
            {
                var reason = blocker.GetString() switch
                {
                    "instrument-metadata-unverified" => "нет проверенных данных контракта",
                    "no-local-1h-checkpoint" => "нет локальных свечей 1H",
                    "not-enrolled" => null,
                    _ => "нет подтверждения допуска"
                };
                if (reason is not null && !known.Contains(reason)) known.Add(reason);
            }
            if (known.Count != 0) reasons[name] = string.Join(", ", known);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var evaluated = new HashSet<string>(StringComparer.Ordinal);
        var currentHour = new DateTimeOffset(stamp.UtcTicks - stamp.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);
        var body = new StringBuilder();
        var candidates = new List<string>();
        foreach (var row in rows.EnumerateArray())
        {
            string symbol = Label(row, "symbol");
            Require(catalog.Contains(symbol) && seen.Add(symbol));
            string donchian = Label(row, "donchian1H");
            string compression = Label(row, "compression1H");
            var latest = OptionalTimestamp(row, "latest1H", stamp);
            var explicitEvaluation = row.TryGetProperty("evaluated1H", out _);
            var decisionClose = explicitEvaluation ? OptionalTimestamp(row, "evaluated1H", stamp)
                : donchian is "evaluated-rest-new-close" or "evaluated-rest-baseline" ? latest : null;
            var observed = OptionalTimestamp(row, "observed1H", stamp, hourly: false);
            Require(decisionClose is null || decisionClose == latest);
            Require(observed is null || latest is { } closeTime && observed >= closeTime);
            if (decisionClose == currentHour) evaluated.Add(symbol);
            string source = row.TryGetProperty("source", out var sourceElement) && sourceElement.ValueKind != JsonValueKind.Null
                ? ExplainSource(Label(row, "source"))
                : donchian.StartsWith("evaluated-rest-", StringComparison.Ordinal) ? "OKX public REST" : "источник строки не указан";
            string h1 = decisionClose is { } processed
                ? $"проверено закрытие {FormatUtc(processed)}{(processed == currentHour ? "" : " (не последнее закрытие)")}"
                : latest is { } input ? $"закрытие {FormatUtc(input)} получено, проверка не подтверждена"
                : "проверенное закрытие не указано";
            if (observed is { } observation) h1 += $"; доступно {observation.UtcDateTime:HH:mm:ss} UTC";
            var four = row.TryGetProperty("fourHour", out var detail) && detail.ValueKind == JsonValueKind.Object;
            string h4 = Label(row, "h4");
            string prizrak = four ? Label(detail, "prizrak") : h4;
            string tickVariant = four && detail.TryGetProperty("prizrakDecisionTicksV1", out var tick)
                && tick.ValueKind != JsonValueKind.Null
                ? $"; Prizrak (вариант с шагом цены, наблюдённым на каждой свече): {Explain(Label(detail, "prizrakDecisionTicksV1"))}"
                : "";
            string prizrakStartup = four && detail.TryGetProperty("prizrakStartupV1", out var prizrakSeed)
                && prizrakSeed.ValueKind != JsonValueKind.Null
                ? $"; Prizrak (прогрев по истории свечей, давление с нуля на новых свечах): {Explain(Label(detail, "prizrakStartupV1"))}"
                : "";
            string prizrakLabel = tickVariant.Length == 0 && prizrakStartup.Length == 0
                ? "Prizrak" : "Prizrak (контроль с фиксированным шагом цены)";
            string retestStartup = four && detail.TryGetProperty("retestStartupV1", out var startup)
                && startup.ValueKind != JsonValueKind.Null
                ? $"; Retest (инициализация по истории, сигналы только на новых закрытиях): {Explain(Label(detail, "retestStartupV1"))}"
                : "";
            body.AppendLine(CultureInfo.InvariantCulture, $"{symbol} · {source} · 1H: {h1}; Donchian {Explain(donchian)}; Compression {Explain(compression)}; "
                + $"{prizrakLabel} {Explain(prizrak)}{tickVariant}{prizrakStartup}; Retest {Explain(four ? Label(detail, "retest") : h4)}{retestStartup}");
            var hits = row.GetProperty("candidates");
            Require(hits.GetArrayLength() <= 32);
            foreach (var hit in hits.EnumerateArray())
            {
                Require(Label(hit, "symbol") == symbol);
                string side = Label(hit, "side");
                Require(side is "long" or "short");
                var close = hit.GetProperty("closeUtc").GetDateTimeOffset();
                var available = hit.GetProperty("availableUtc").GetDateTimeOffset();
                Require(close <= available && available <= stamp);
                candidates.Add($"{symbol} {side.ToUpperInvariant()} · {ExplainCandidateStrategy(Label(hit, "strategy"))} · {Label(hit, "variant")} · {Label(hit, "timeframe")} · {close.UtcDateTime:HH:mm} UTC"
                    + $"{CandidateLevel(hit, "reference", "ориентир")}{CandidateLevel(hit, "stop", "стоп")}");
            }
        }
        string waiting = string.Join("; ", catalog.Except(evaluated).Order(StringComparer.Ordinal).GroupBy(name => reasons.GetValueOrDefault(name, "причина не указана")).Select(group => $"{string.Join(", ", group)} ({group.Key})"));
        return $"OKX USDT-SWAP · проверено {when}\nПоследнее закрытие 1H проверено по {evaluated.Count} из {catalog.Count} инструментов.\n"
            + body + $"\nНет подтверждения проверки последнего закрытия: {(waiting.Length == 0 ? "нет" : waiting)}\n\n"
            + $"Кандидаты в этом снимке: {candidates.Count}. Это не заявки и не открытые позиции."
            + (candidates.Count == 0 ? "" : "\n" + string.Join("\n", candidates));
    }

    private static string ExplainCandidateStrategy(string strategy) => strategy switch
    {
        "Prizrak-Startup-v1" => "Prizrak-Startup-v1 (прогрев по истории, давление с нуля)",
        "Prizrak-DecisionTicks-v1" => "Prizrak-DecisionTicks-v1 (наблюдённый шаг каждой свечи)",
        _ => strategy
    };

    private static string CandidateLevel(JsonElement hit, string key, string label)
    {
        if (!hit.TryGetProperty(key, out var element) || element.ValueKind == JsonValueKind.Null) return "";
        Require(element.TryGetDecimal(out decimal price) && price > 0);
        return $" · {label}: {price.ToString("G29", CultureInfo.InvariantCulture)}";
    }

    private static DateTimeOffset? OptionalTimestamp(JsonElement row, string property, DateTimeOffset stamp, bool hourly = true)
    {
        if (!row.TryGetProperty(property, out var element) || element.ValueKind == JsonValueKind.Null) return null;
        var value = element.GetDateTimeOffset();
        Require(value <= stamp && (!hourly || value.UtcTicks % TimeSpan.TicksPerHour == 0));
        return value;
    }

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string ExplainSource(string value) => value switch
    {
        "okx-public-rest" => "OKX public REST",
        "okx-local-verified-ledger" => "локальный поток OKX",
        _ => "источник строки не распознан"
    };

    private static string Explain(string value) => value switch
    {
        "ready" => "готов",
        "waiting-for-startup-seed" => "ожидается начальная история; старые сигналы не пересчитываются",
        "waiting-for-first-post-seed-4h-close" => "ожидается первое новое закрытие 4H",
        "evaluated-fresh-4h-startup-v1" => "проверено новое закрытие 4H",
        "evaluated-startup-v1-at-last-4h-close" => "проверено на прошлом закрытии 4H (не текущий сигнал)",
        "superseded-by-native-retest" => "проверка передана основному Retest",
        "superseded-by-verified-prizrak" => "проверка передана варианту Prizrak с подтверждённым шагом цены",
        "blocked-tick-evidence-write" => "не удалось сохранить наблюдение шага цены",
        "evaluated-fresh-4h-rest-close" => "проверено новое закрытие 4H",
        "waiting-for-fresh-4h-close" => "ожидается новое закрытие 4H",
        _ when value.StartsWith("blocked-startup-prizrak:", StringComparison.Ordinal) => "прогрев Prizrak не прошёл проверку",
        "blocked-startup-seed-not-attempted" => "начальная история не подготовлена",
        "blocked-startup-missed-4h-close" => "пропущено закрытие 4H; старые сигналы не пересчитываются",
        "blocked-startup-noncontiguous-4h-live" => "разрыв между начальной историей и новыми свечами 4H",
        _ when value.StartsWith("blocked-startup-seed:", StringComparison.Ordinal) => "начальная история не прошла проверку",
        "evaluated-at-last-4h-close" => "проверено на прошлом закрытии 4H (не текущий сигнал)",
        "evaluated-rest-baseline" => "входное закрытие проверено без исторической выдачи",
        "evaluated-rest-new-close" => "новое закрытие проверено",
        "blocked-listing" => "контракт не подтверждён",
        "blocked-warmup" => "недостаточно истории",
        "blocked-stale" => "новое закрытие ещё не получено",
        "blocked-revision" => "обнаружено расхождение свечей",
        "watching-with-htf-gate" => "с фильтром старшего периода",
        "warmup-insufficient-okx-history" => "недостаточно истории",
        "blocked-late-4h-history" => "история получена с опозданием",
        "stale" => "устаревшие данные",
        "blocked" => "нет допуска",
        "blocked-instrument-metadata" => "нет проверенных исторических данных контракта",
        "blocked-unproven-4h-history" => "происхождение истории 4H не подтверждено",
        "warmup" => "недостаточно истории",
        _ => value
    };
}
