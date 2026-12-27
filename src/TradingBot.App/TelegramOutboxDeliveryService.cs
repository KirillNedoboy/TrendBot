using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>One-message, output-only dispatcher for committed signal outbox rows.</summary>
public sealed partial class TelegramOutboxDeliveryService
{
    private readonly SqliteSignalJournalStore _signalJournal;
    private readonly SqliteSignalOutboxDeliveryStore _deliveryStore;
    private readonly HttpClient _httpClient;
    private readonly SignalOutboxDeliveryPolicy _policy;
    private readonly TimeProvider _timeProvider;
    private readonly string _botToken;
    private readonly string _chatId;
    private readonly string? _savedChartDirectory;

    public TelegramOutboxDeliveryService(SqliteSignalJournalStore signalJournal,
        SqliteSignalOutboxDeliveryStore deliveryStore, HttpClient httpClient,
        SignalOutboxDeliveryPolicy policy, string botToken, string chatId,
        TimeProvider? timeProvider = null, string? savedChartDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(signalJournal);
        ArgumentNullException.ThrowIfNull(deliveryStore);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(policy);
        if (!IsSafeBotToken(botToken))
        {
            throw new ArgumentException("A valid Telegram bot token is required.",
                nameof(botToken));
        }
        if (!IsSafeChatId(chatId))
        {
            throw new ArgumentException("A valid Telegram chat ID is required.",
                nameof(chatId));
        }

        _signalJournal = signalJournal;
        _deliveryStore = deliveryStore;
        _httpClient = httpClient;
        _policy = policy;
        _botToken = botToken;
        _chatId = chatId;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _savedChartDirectory = savedChartDirectory is null ? null : Path.GetFullPath(savedChartDirectory);
    }

    internal void ValidateJournalStream(string streamId) => _ = _signalJournal.Read(streamId);

    public async Task<SignalOutboxDeliverySnapshot?> DispatchNextAsync(
        string streamId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DateTimeOffset claimedAt = _timeProvider.GetUtcNow();
        SignalOutboxLease? lease = _deliveryStore.ClaimNext(_signalJournal,
            streamId, _policy, claimedAt);
        if (lease is null)
        {
            return null;
        }

        if (!BeginDelivery(lease))
        {
            return FindDelivery(lease.StreamId, lease.Item.OutboxId);
        }

        TelegramSendResult result = await SendLeaseAsync(lease, cancellationToken).ConfigureAwait(false);
        RecordResult(lease, result, _timeProvider.GetUtcNow());
        return FindDelivery(lease.StreamId, lease.Item.OutboxId);
    }

    internal async Task<IReadOnlyList<SignalOutboxDeliverySnapshot>> DispatchTimeframesAsync(
        IReadOnlyList<string> streamIds, TimeSpan groupingDelay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(streamIds);
        if (groupingDelay < TimeSpan.Zero || groupingDelay >= _policy.LeaseDuration
            || streamIds.Count > 4
            || streamIds.Distinct(StringComparer.Ordinal).Count() != streamIds.Count)
        {
            throw new ArgumentException("The timeframe streams or grouping delay are invalid.", nameof(streamIds));
        }

        cancellationToken.ThrowIfCancellationRequested();
        SignalOutboxLease? first = null;
        foreach (string streamId in streamIds)
        {
            if (!_deliveryStore.HasPotentialWork(_signalJournal, streamId))
            {
                continue;
            }
            first = _deliveryStore.ClaimNext(_signalJournal, streamId, _policy,
                _timeProvider.GetUtcNow());
            if (first is not null)
            {
                break;
            }
        }
        if (first is null)
        {
            return [];
        }

        List<SignalOutboxLease> leases = [first];
        if (streamIds.Count > 1
            && first.Item.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated)
        {
            TimeSpan remaining = first.Signal.BarInterval.CloseTime.Value
                + groupingDelay - _timeProvider.GetUtcNow();
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining > groupingDelay ? groupingDelay : remaining,
                    _timeProvider, cancellationToken).ConfigureAwait(false);
            }
            foreach (string streamId in streamIds)
            {
                if (StringComparer.Ordinal.Equals(streamId, first.StreamId))
                {
                    continue;
                }
                if (!_deliveryStore.HasPotentialWork(_signalJournal, streamId))
                {
                    continue;
                }
                SignalOutboxLease? lease = _deliveryStore.ClaimNext(_signalJournal,
                    streamId, _policy, _timeProvider.GetUtcNow());
                if (lease is not null)
                {
                    leases.Add(lease);
                }
            }
        }

        List<SignalOutboxDeliverySnapshot> snapshots = [];
        var groups = leases.GroupBy(lease => (
            Instrument: lease.Signal.Identity.InstrumentId.Value,
            lease.Signal.Identity.Direction,
            Close: lease.Signal.BarInterval.CloseTime.Value,
            Unique: lease.Item.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated
                && !IsExperimental(lease) ? string.Empty : lease.Item.OutboxId));
        foreach (IGrouping<(string Instrument, Direction Direction, DateTimeOffset Close, string Unique),
                     SignalOutboxLease> group in groups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<SignalOutboxLease> started = [];
            foreach (SignalOutboxLease lease in group)
            {
                if (BeginDelivery(lease))
                {
                    started.Add(lease);
                }
            }
            TelegramSendResult? result = null;
            if (started.Count != 0)
            {
                if (started.Count == 1)
                    result = await SendLeaseAsync(started[0], cancellationToken).ConfigureAwait(false);
                else
                {
                    string message = TelegramSignalMessageFormatter.FormatGroup(started);
                    result = await TelegramBotApiClient.SendMessageAsync(_httpClient, _botToken,
                        _chatId, message, cancellationToken).ConfigureAwait(false);
                }
                DateTimeOffset completedAt = _timeProvider.GetUtcNow();
                foreach (SignalOutboxLease lease in started)
                {
                    RecordResult(lease, result, completedAt);
                }
            }
            foreach (SignalOutboxLease lease in group)
            {
                if (FindDelivery(lease.StreamId, lease.Item.OutboxId) is { } snapshot)
                {
                    snapshots.Add(snapshot);
                }
            }
            if (result?.Kind == TelegramSendResultKind.RateLimited)
            {
                break;
            }
        }
        return snapshots;
    }

    private bool IsExperimental(SignalOutboxLease lease) =>
        _signalJournal.ReadCurrentState(lease.StreamId).ScenarioSnapshot?
            .ExitScenarioStates.Any(item => item.Data.SignalId == lease.Signal.Identity.SignalId) == true;

    private async Task<TelegramSendResult> SendLeaseAsync(SignalOutboxLease lease,
        CancellationToken cancellationToken)
    {
        if (SignalMilestoneEvent.ReachedLevel(lease.Item.ScenarioEvent) is int level)
            return await TelegramBotApiClient.SendMessageAsync(_httpClient, _botToken, _chatId,
                MilestoneCaption(lease, level), cancellationToken).ConfigureAwait(false);
        SignalScenarioProjectionSnapshot? snapshot =
            _signalJournal.ReadCurrentState(lease.StreamId).ScenarioSnapshot;
        if (snapshot?.ExitScenarioStates.Any(item =>
                item.Data.SignalId == lease.Signal.Identity.SignalId) != true)
            return await TelegramBotApiClient.SendMessageAsync(_httpClient, _botToken,
                _chatId, TelegramSignalMessageFormatter.Format(lease.Item, lease.Signal,
                    lease.Evidence), cancellationToken).ConfigureAwait(false);

        SignalExitScenarioData[] scenarios = snapshot.Events.Where(item =>
                item.Kind == SignalScenarioEventKind.ExitScenarioCreated
                && item.SignalId == lease.Signal.Identity.SignalId)
            .Where(static item => !SignalMilestoneEvent.IsModel(item))
            .Select(static item => item.ExitScenario!).ToArray();
        SignalJournalChartReference? chart = _signalJournal
            .ReadOutputForEvent(lease.StreamId, lease.Item.ScenarioEvent.CauseEventId)
            .Diagnostics.SelectMany(static item => item.SavedCharts is { } charts
                ? (IEnumerable<SignalJournalChartReference>)charts : [])
            .SingleOrDefault(item => item.SignalId == lease.Signal.Identity.SignalId);
        if (chart is null || _savedChartDirectory is null)
            return new TelegramSendResult(TelegramSendResultKind.PermanentFailure);
        byte[] content;
        try
        {
            string path = Path.Combine(_savedChartDirectory, chart.FileName);
            FileInfo file = new(path);
            if (!file.Exists || file.Length is <= 0 or > 5_000_000)
                return new TelegramSendResult(TelegramSendResultKind.PermanentFailure);
            content = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new TelegramSendResult(TelegramSendResultKind.PermanentFailure);
        }
        if (!StringComparer.Ordinal.Equals(chart.Sha256,
                Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant()))
            return new TelegramSendResult(TelegramSendResultKind.PermanentFailure);
        string caption = TelegramSignalMessageFormatter.FormatExperimental(
            lease.Item, lease.Signal, scenarios);
        return await TelegramBotApiClient.SendDocumentAsync(_httpClient, _botToken,
            _chatId, caption, content, chart.FileName, cancellationToken).ConfigureAwait(false);
    }

    private void RecordResult(SignalOutboxLease lease, TelegramSendResult result,
        DateTimeOffset completedAt)
    {
        switch (result.Kind)
        {
            case TelegramSendResultKind.Acknowledged:
                _deliveryStore.RecordAcknowledgement(lease, _policy, completedAt,
                    result.ExternalMessageId!);
                break;
            case TelegramSendResultKind.RateLimited:
                _deliveryStore.RecordFailure(lease, _policy, completedAt,
                    SignalOutboxFailureKind.RateLimited, result.RetryAfterSeconds);
                break;
            case TelegramSendResultKind.PermanentFailure:
                _deliveryStore.RecordFailure(lease, _policy, completedAt,
                    SignalOutboxFailureKind.Permanent);
                break;
            case TelegramSendResultKind.UnknownDelivery:
                _deliveryStore.RecordUnknownDelivery(lease, _policy, completedAt);
                break;
            default:
                throw new InvalidOperationException(
                    "The Telegram sender returned an unsupported result.");
        }
    }

    private SignalOutboxDeliverySnapshot? FindDelivery(string streamId,
        string outboxId) => _deliveryStore.Read(streamId).FirstOrDefault(item =>
            StringComparer.Ordinal.Equals(item.OutboxId, outboxId));

    private static bool IsSafeBotToken(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 256
        && value.All(static character => char.IsAsciiLetterOrDigit(character)
            || character is ':' or '_' or '-');

    private static bool IsSafeChatId(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Length <= 128
        && value.All(static character => char.IsAsciiLetterOrDigit(character)
            || character is '@' or '_' or '-');
}

internal static class TelegramSignalMessageFormatter
{
    public static string FormatGroup(IReadOnlyList<SignalOutboxLease> leases)
    {
        ArgumentNullException.ThrowIfNull(leases);
        if (leases.Count == 0)
        {
            throw new ArgumentException("A Telegram message requires a committed signal.", nameof(leases));
        }
        string message = string.Join("\n\n", leases.Select(static lease =>
            Format(lease.Item, lease.Signal, lease.Evidence)));
        if (message.Length > 4096)
        {
            throw new InvalidDataException(
                "The grouped Telegram signal exceeds the Bot API text limit.");
        }
        return message;
    }

    public static string Format(SignalJournalOutboxItem item, SignalRecord signal,
        SignalEvidenceRecord evidence)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(evidence);
        if (!StringComparer.Ordinal.Equals(item.ScenarioEvent.SignalId,
                signal.Identity.SignalId)
            || !StringComparer.Ordinal.Equals(item.SignalRecordHash, signal.RecordHash)
            || !StringComparer.Ordinal.Equals(signal.EvidenceHash, evidence.RecordHash))
        {
            throw new InvalidDataException(
                "The Telegram message does not match its committed signal record.");
        }

        List<string> lines =
        [
            "Исследовательский сигнал (не ордер)",
            $"Инструмент: {signal.Identity.InstrumentId.Value}",
            $"Направление: {DirectionText(signal.Identity.Direction)}",
            $"Стратегия: {FamilyText(signal.Identity.Family)}",
            $"Таймфрейм: {TimeframeText(signal.Identity.SetupTimeframe)}",
            $"Оценка: {AssessmentText(signal.AssessmentState)}",
            $"Время решения (UTC): {signal.DecisionAt.Value.ToUniversalTime():O}",
            $"Время события сценария (UTC): {item.ScenarioEvent.AvailabilityTime.Value.ToUniversalTime():O}",
            $"Событие сценария: {ScenarioEventText(item.ScenarioEvent.Kind)}",
            "Статистическая проверка: неизвестно"
        ];
        lines.Add($"Цена закрытия для ориентира (не цена исполнения): {signal.ReferencePrice.Price.Value.ToString(CultureInfo.InvariantCulture)}");
        if (signal.Identity.Family == SetupType.DonchianFlowBreakout)
        {
            string? exitReason = item.ScenarioEvent.ReasonCode switch
            {
                "opposite-channel-55-breakout" => "обратный пробой канала 55",
                "channel-stop-touched" => "касание модельного стопа",
                "channel-target-touched" => "касание модельной цели",
                "channel-exit-ambiguous" => "стоп и цель или обратный пробой в одной свече; порядок неизвестен",
                _ => null
            };
            if (exitReason is not null)
            {
                lines.Add($"Причина завершения сценария: {exitReason}; исполнение не моделируется.");
            }
            string Value(string key)
            {
                string prefix = key + ":";
                string? reason = evidence.QualityReasons.FirstOrDefault(item =>
                    item.StartsWith(prefix, StringComparison.Ordinal));
                return reason is null ? "неизвестно" : reason[prefix.Length..];
            }
            lines.Add($"Канал 55: нижняя {Value("channel-lower-55")}; верхняя {Value("channel-upper-55")}");
            lines.Add($"Тень сигнальной свечи: минимум {Value("signal-low")}; максимум {Value("signal-high")}");
            lines.Add($"Поток WMA 9 / 34: {Value("flow-fast-wma-9")} / {Value("flow-slow-wma-34")}");
            lines.Add($"Объём / средний объём 20: {Value("volume")} / {Value("volume-mean-20")}");
            lines.Add($"Границы 13: {Value("channel-lower-13")} / {Value("channel-upper-13")}; 21: {Value("channel-lower-21")} / {Value("channel-upper-21")}");
            lines.Add($"Границы 89: {Value("channel-lower-89")} / {Value("channel-upper-89")}; 144: {Value("channel-lower-144")} / {Value("channel-upper-144")}");
            if (evidence.QualityReasons.Any(static item => item.StartsWith("model-stop-period:", StringComparison.Ordinal)))
            {
                lines.Add($"Модельный стоп по каналу {Value("model-stop-period")}: {Value("model-stop")}");
            }
            if (evidence.QualityReasons.Any(static item => item.StartsWith("model-target-period:", StringComparison.Ordinal)))
            {
                lines.Add($"Модельная цель по каналу {Value("model-target-period")}: {Value("model-target")}");
            }
            lines.Add("Канальные уровни — исследовательские ориентиры, не защитные ордера или гарантированные цели.");
        }
        if (signal.PriceLevels is { State: SignalPriceLevelsState.Ready } levels)
        {
            lines.Add($"Ориентировочный стоп-лосс: {levels.StopLoss!.Value.ToString(CultureInfo.InvariantCulture)}");
            lines.Add($"Цель 1: {levels.TakeProfit1!.Value.ToString(CultureInfo.InvariantCulture)}; цель 2: {levels.TakeProfit2!.Value.ToString(CultureInfo.InvariantCulture)}");
            lines.Add("Уровни исследовательские: это не ордера и не цены исполнения; округление по шагу биржи не выполнено.");
        }
        else if (signal.Identity.Family != SetupType.DonchianFlowBreakout)
        {
            lines.Add($"Стоп-лосс и цели: недоступны ({ReasonText(signal.PriceLevels?.UnknownReason)})");
        }
        if (evidence.MarketContext is { } context)
        {
            lines.Add($"VWAP сессии UTC: {context.Vwap.Value?.ToString(CultureInfo.InvariantCulture) ?? ReasonText(context.Vwap.UnknownReason)}");
            lines.Add($"POC наблюдаемых сделок: {context.Poc.Price?.ToString(CultureInfo.InvariantCulture) ?? ReasonText(context.Poc.UnknownReason)} (шаг {context.Poc.BinSize.ToString(CultureInfo.InvariantCulture)}, сделок: {context.Poc.TradeCount})");
            lines.Add(context.LatestLiquidation is { } liquidation
                ? $"Выборочная ликвидация: {TradeSideText(liquidation.Side)} {liquidation.Quantity.ToString(CultureInfo.InvariantCulture)} по {liquidation.Price.ToString(CultureInfo.InvariantCulture)} (поток неполный)"
                : "Выборочные ликвидации: за период не наблюдались (поток неполный)");
        }
        lines.Add($"ID сигнала: {signal.Identity.SignalId}");
        lines.Add($"ID доставки: {item.OutboxId}");
        string message = string.Join('\n', lines);
        if (message.Length > 4096)
        {
            throw new InvalidDataException(
                "The formatted Telegram signal exceeds the Bot API text limit.");
        }
        return message;
    }

    internal static string FormatExperimental(SignalJournalOutboxItem item,
        SignalRecord signal, IReadOnlyList<SignalExitScenarioData> scenarios)
    {
        if (item.ScenarioEvent.SignalId != signal.Identity.SignalId
            || item.SignalRecordHash != signal.RecordHash
            || scenarios.Count == 0 || scenarios.Any(data => data.SignalId != signal.Identity.SignalId))
            throw new InvalidDataException("Experimental notification must match its committed signal and scenarios.");
        static string Number(decimal? value) =>
            value?.ToString("0.########", CultureInfo.InvariantCulture) ?? "UNKNOWN";
        List<string> lines =
        [
            "EXPERIMENTAL — EDGE NOT CONFIRMED",
            $"{signal.Identity.InstrumentId.Value} {signal.Identity.SetupTimeframe} {signal.Identity.Direction} · {signal.Identity.Family}",
            $"UTC {item.ScenarioEvent.AvailabilityTime.Value:yyyy-MM-dd HH:mm:ss}"
        ];
        if (item.ScenarioEvent.Kind == SignalScenarioEventKind.AlertCreated)
        {
            lines.Add($"Entry reference: {Number(signal.ReferencePrice.Price.Value)} (signal close).");
            lines.Add($"Initial SL: {Number(scenarios[0].InitialStop)}; Fixed TP: {Number(scenarios.FirstOrDefault(data => data.PolicyKey == "fixed-target")?.Target)}.");
            lines.Add("Alternative exits: " + string.Join(", ", scenarios.OrderBy(static data => data.PolicyKey,
                StringComparer.Ordinal).Select(static data => data.PolicyKey)) + ".");
            lines.Add("Один вход, независимые сценарии. Model entry: next native open; это не исполнение.");
        }
        else if (item.ScenarioEvent.ExitScenario is { } scenario)
        {
            lines.Add($"{scenario.PolicyKey}: {scenario.State}; {item.ScenarioEvent.ReasonCode}");
            lines.Add($"Entry {Number(scenario.Entry)}; SL {Number(scenario.CurrentStop)} (initial {Number(scenario.InitialStop)}); TP {Number(scenario.Target)}.");
            lines.Add($"Gross {Number(scenario.GrossPriceReturnPercent)}%; modeled net Base/Elevated/Stress {Number(scenario.NetBasePercent)}/{Number(scenario.NetElevatedPercent)}/{Number(scenario.NetStressPercent)}%.");
            lines.Add($"MAE/MFE OHLC bounds {Number(scenario.MaximumAdversePercent)}/{Number(scenario.MaximumFavorablePercent)}%; duration {Number(scenario.DurationHours)}h.");
            lines.Add("Остальные exit scenarios независимы. Не фактическая сделка.");
        }
        else
        {
            lines.Add($"Setup lifecycle: {ScenarioEventText(item.ScenarioEvent.Kind)}; {item.ScenarioEvent.ReasonCode}");
            lines.Add("Это изменение setup; независимые exit scenarios сохраняют собственные состояния.");
        }
        lines.Add("Signal ID: " + signal.Identity.SignalId);
        string text = string.Join('\n', lines);
        if (text.Length > 1024)
            throw new InvalidDataException("Experimental Telegram caption exceeds its bounded document limit.");
        return text;
    }

    private static string DirectionText(Direction value) => value switch
    {
        Direction.Long => "лонг",
        Direction.Short => "шорт",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    private static string FamilyText(SetupType value) => value switch
    {
        SetupType.BoundaryRejection => "Отбой от границы",
        SetupType.CenterRetest => "Ретест центра канала",
        SetupType.FailedBreakoutReclaim => "Возврат после ложного пробоя",
        SetupType.BreakoutRetestContinuation => "Продолжение после пробоя и ретеста",
        SetupType.FlowStochasticRecovery => "Восстановление потока по стохастику",
        SetupType.FlowRsiRecovery => "Восстановление потока по RSI",
        SetupType.FlowAtrRecovery => "Восстановление потока по ATR",
        SetupType.VolatilityCompressionExpansion => "Расширение после сжатия волатильности",
        SetupType.DonchianFlowBreakout => "Пробой 55 с потоком и объёмом",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    private static string TimeframeText(string value) => value switch
    {
        "5m" => "5 минут",
        "15m" => "15 минут",
        "30m" => "30 минут",
        "1h" => "1 час",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    private static string AssessmentText(SignalAssessmentState value) => value switch
    {
        SignalAssessmentState.Research => "исследовательская",
        SignalAssessmentState.ConfirmedOnClosedBar => "подтверждено на закрытой свече",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    private static string ScenarioEventText(SignalScenarioEventKind value) => value switch
    {
        SignalScenarioEventKind.AlertCreated => "сигнал создан",
        SignalScenarioEventKind.Continued => "сценарий продолжается",
        SignalScenarioEventKind.Canceled => "сценарий отменён",
        SignalScenarioEventKind.Expired => "срок сценария истёк",
        SignalScenarioEventKind.OverlapLinked => "связано пересечение сценариев",
        SignalScenarioEventKind.ExitScenarioCreated => "альтернативный выход создан",
        SignalScenarioEventKind.ExitScenarioUpdated => "альтернативный выход обновлён",
        SignalScenarioEventKind.ExitScenarioCompleted => "альтернативный выход завершён",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    private static string TradeSideText(TradeSide value) => value switch
    {
        TradeSide.Buy => "покупка",
        TradeSide.Sell => "продажа",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    private static string ReasonText(string? value) => value switch
    {
        null => "не записано в старом сигнале",
        "price-levels-signal-bar-unavailable" => "нет свечи сигнала",
        "price-levels-atr-unavailable" => "ATR недоступен",
        "session-history-incomplete" => "история сессии неполная",
        "session-volume-unavailable" => "объём сессии недоступен",
        "session-volume-overflow" => "переполнение объёма сессии",
        "trade-window-incomplete" => "окно сделок неполное",
        "trade-source-time-unavailable" => "нет времени источника сделки",
        "trade-input-invalid" => "некорректные данные сделки",
        "no-observed-trades" => "нет наблюдаемых сделок",
        _ => $"недоступно; код: {value}"
    };
}

internal enum TelegramSendResultKind
{
    Acknowledged,
    RateLimited,
    PermanentFailure,
    UnknownDelivery
}

internal sealed record TelegramSendResult(TelegramSendResultKind Kind,
    string? ExternalMessageId = null, int? RetryAfterSeconds = null);

internal static class TelegramBotApiClient
{
    private const string ApiEndpoint = "https://api.telegram.org/bot";
    private static readonly JsonSerializerOptions RequestJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<TelegramSendResult> SendDocumentAsync(HttpClient httpClient,
        string botToken, string chatId, string caption, byte[] document, string fileName,
        CancellationToken cancellationToken)
    {
        if (caption.Length > 1024) throw new ArgumentException("Telegram document caption exceeds 1024 characters.", nameof(caption));
        using HttpRequestMessage request = new(HttpMethod.Post, string.Concat(ApiEndpoint, botToken, "/sendDocument"));
        MultipartFormDataContent content = new();
        request.Content = content;
        content.Add(new StringContent(chatId, Encoding.UTF8), "chat_id");
        content.Add(new StringContent(caption, Encoding.UTF8), "caption");
        ByteArrayContent attachment = new(document);
        attachment.Headers.ContentType = new MediaTypeHeaderValue("image/svg+xml");
        content.Add(attachment, "document", fileName);
        return await SendRequestAsync(httpClient, request, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<TelegramSendResult> SendMessageAsync(
        HttpClient httpClient, string botToken, string chatId, string text,
        CancellationToken cancellationToken)
    {
        string endpoint = string.Concat(ApiEndpoint, botToken, "/sendMessage");
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(JsonSerializer.Serialize(
            new TelegramSendMessage(chatId, text), RequestJsonOptions),
            Encoding.UTF8, "application/json");
        return await SendRequestAsync(httpClient, request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<TelegramSendResult> SendRequestAsync(HttpClient httpClient,
        HttpRequestMessage request, CancellationToken cancellationToken)
    {

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException
            or OperationCanceledException or IOException)
        {
            return new TelegramSendResult(TelegramSendResultKind.UnknownDelivery);
        }

        using (response)
        {
            int statusCode = (int)response.StatusCode;
            if (statusCode == (int)HttpStatusCode.TooManyRequests)
            {
                int? retryAfterSeconds = null;
                try
                {
                    string rateLimitBody = await response.Content
                        .ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    using JsonDocument rateLimitDocument =
                        JsonDocument.Parse(rateLimitBody);
                    retryAfterSeconds = ReadRetryAfterSeconds(
                        rateLimitDocument.RootElement);
                }
                catch (Exception exception) when (exception is HttpRequestException
                    or OperationCanceledException or IOException or JsonException)
                {
                }
                return new TelegramSendResult(TelegramSendResultKind.RateLimited,
                    RetryAfterSeconds: retryAfterSeconds);
            }
            if (statusCode is >= 400 and < 500
                && statusCode != (int)HttpStatusCode.RequestTimeout)
            {
                return new TelegramSendResult(
                    TelegramSendResultKind.PermanentFailure);
            }

            string body;
            try
            {
                body = await response.Content.ReadAsStringAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException
                or OperationCanceledException or IOException)
            {
                return new TelegramSendResult(TelegramSendResultKind.UnknownDelivery);
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return new TelegramSendResult(
                        TelegramSendResultKind.UnknownDelivery);
                }
                bool apiOk = root.TryGetProperty("ok", out JsonElement ok)
                    && ok.ValueKind == JsonValueKind.True;
                int? errorCode = ReadErrorCode(root);
                if (!apiOk && errorCode == (int)HttpStatusCode.TooManyRequests)
                {
                    return new TelegramSendResult(TelegramSendResultKind.RateLimited,
                        RetryAfterSeconds: ReadRetryAfterSeconds(root));
                }

                if (apiOk && response.IsSuccessStatusCode
                    && root.TryGetProperty("result", out JsonElement result)
                    && result.ValueKind == JsonValueKind.Object
                    && result.TryGetProperty("message_id", out JsonElement messageId)
                    && messageId.TryGetInt64(out long parsedMessageId)
                    && parsedMessageId > 0)
                {
                    return new TelegramSendResult(TelegramSendResultKind.Acknowledged,
                        parsedMessageId.ToString(CultureInfo.InvariantCulture));
                }

                if (!apiOk && IsClientError(errorCode))
                {
                    return new TelegramSendResult(
                        TelegramSendResultKind.PermanentFailure);
                }
            }
            catch (JsonException)
            {
                return new TelegramSendResult(TelegramSendResultKind.UnknownDelivery);
            }
        }

        return new TelegramSendResult(TelegramSendResultKind.UnknownDelivery);

    }

    private static int? ReadErrorCode(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("error_code", out JsonElement errorCode)
        && errorCode.TryGetInt32(out int value) ? value : null;

    private static int? ReadRetryAfterSeconds(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("parameters", out JsonElement parameters)
            || parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("retry_after", out JsonElement retryAfter)
            || !retryAfter.TryGetInt64(out long seconds)
            || seconds <= 0)
        {
            return null;
        }
        return seconds >= int.MaxValue ? int.MaxValue : (int)seconds;
    }

    private static bool IsClientError(int? statusCode) =>
        statusCode is >= 400 and < 500;

    private sealed record TelegramSendMessage(
        [property: JsonPropertyName("chat_id")] string ChatId,
        [property: JsonPropertyName("text")] string Text);
}
