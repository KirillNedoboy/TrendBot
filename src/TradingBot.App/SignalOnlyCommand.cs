using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>Public-only composition root for durable per-instrument signal capture.</summary>
public static class SignalOnlyCommand
{
    public const string CommandName = "signal-only";

    public static async Task<int> RunAsync(string[] args, TextWriter? output = null,
        TextWriter? error = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        output ??= Console.Out;
        error ??= Console.Error;

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "telegram-test")
            return await TestTelegramAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2
            && StringComparer.OrdinalIgnoreCase.Equals(args[0], CommandName)
            && StringComparer.OrdinalIgnoreCase.Equals(args[1], "telegram-send"))
        {
            return await DeliverTelegramAsync(args, output, error,
                cancellationToken).ConfigureAwait(false);
        }

        if (args.Length >= 2
            && StringComparer.OrdinalIgnoreCase.Equals(args[0], CommandName)
            && StringComparer.OrdinalIgnoreCase.Equals(args[1], "render"))
        {
            return await RenderJournalAsync(args, output, error).ConfigureAwait(false);
        }

        if (args.Length >= 2
            && StringComparer.Ordinal.Equals(args[0], CommandName)
            && StringComparer.Ordinal.Equals(args[1], "opportunity-report"))
        {
            return SignalOpportunityReportCommand.Run(args, output, error);
        }

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "quality-study")
        {
            return SignalQualityStudyCommand.Run(args, output, error, cancellationToken);
        }

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "quality-telegram")
        {
            return await SignalQualityTelegramCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);
        }

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "quality-replay")
        {
            return await SignalRetrospectiveCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);
        }

        if (args.Length >= 2 && args[0] == CommandName && args[1] == SignalStage3PortfolioCommand.SubcommandName)
        {
            return await SignalStage3PortfolioCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);
        }

        if (args.Length >= 2 && args[0] == CommandName && args[1] == SignalOkxMicrostructureCaptureCommand.SubcommandName)
        {
            return await SignalOkxMicrostructureCaptureCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);
        }

        if (args.Length >= 2 && args[0] == CommandName && args[1] == SignalShadowParityCommand.SubcommandName)
        {
            return await SignalShadowParityCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);
        }

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "quality-diagnose")
            return await SignalStageTwoAuditCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "market-study")
            return await SignalMarketStudyCommand.RunAsync(args, output, error, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "economic-study")
            return await SignalEconomicStudyCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "regime-coverage")
            return await SignalRegimeCoverageCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "liquidity-chart")
            return SignalLiquidityChartCommand.Run(args, output, error);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "book-study")
            return SignalBookStudyCommand.Run(args, output, error, cancellationToken);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "validation-study")
            return await SignalValidationStudyCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "signal-statistics")
            return SignalStatisticsCommand.Run(args, output, error);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "bober-study")
            return await BoberResearchStudyCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "desktop-four-hour")
            return await ConfirmedBreakoutObserver.RunDesktopAsync(args, output, error, Directory.GetCurrentDirectory(),
                TimeProvider.System, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == "confirmed-breakout")
            return await ConfirmedBreakoutObserver.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName
            && args[1] is "prizrak-study" or "prizrak-c-study" or "prizrak-c-validation" or "prizrak-c45-study" or "prizrak-timeframe-study"
                or "confirmed-breakout-study")
            return PrizrakStudyCommand.Run(args, output, error, cancellationToken);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == AcceptedBreakoutV2StudyCommand.SubcommandName)
            return AcceptedBreakoutV2StudyCommand.Run(args, output, error, cancellationToken);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == FailedBreakoutV2StudyCommand.SubcommandName)
            return FailedBreakoutV2StudyCommand.Run(args, output, error, cancellationToken);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == CompressionV4StudyCommand.SubcommandName)
            return CompressionV4StudyCommand.Run(args, output, error, cancellationToken);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == StrategyValidationAuditCommand.SubcommandName)
            return StrategyValidationAuditCommand.Run(args, output, error, cancellationToken);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == FailedBreakoutStopAuditCommand.SubcommandName)
            return await FailedBreakoutStopAuditCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == FailedBreakoutDeepResearchCommand.SubcommandName)
            return await FailedBreakoutDeepResearchCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2 && args[0] == CommandName && args[1] == PositionManagementStudyCommand.SubcommandName)
            return await PositionManagementStudyCommand.RunAsync(args, output, error, cancellationToken).ConfigureAwait(false);

        if (args.Length >= 2
            && StringComparer.Ordinal.Equals(args[0], CommandName)
            && StringComparer.Ordinal.Equals(args[1], "preflight"))
        {
            return await SignalOnlyBoundedPreflight.RunAsync(args, output, error,
                cancellationToken).ConfigureAwait(false);
        }

        if (args.Length >= 2
            && StringComparer.Ordinal.Equals(args[0], CommandName)
            && StringComparer.Ordinal.Equals(args[1], "bounded-run"))
        {
            return await SignalOnlyBoundedRun.RunAsync(args, output, error,
                cancellationToken).ConfigureAwait(false);
        }

        Dictionary<string, string> options = new(StringComparer.Ordinal);
        bool validOptions = args.Length >= 3 && args.Length % 2 == 1
            && StringComparer.OrdinalIgnoreCase.Equals(args[0], CommandName)
            && StringComparer.Ordinal.Equals(args[1], "--config")
            && !string.IsNullOrWhiteSpace(args[2]);
        for (int index = 3; validOptions && index < args.Length; index += 2)
            validOptions = args[index] is "--telegram-state" or "--duration" or "--until" or "--lifecycle" or "--market-data" or "--stop-file" or "--symbols"
                && !string.IsNullOrWhiteSpace(args[index + 1])
                && options.TryAdd(args[index], args[index + 1]);
        bool hasLifecycle = options.TryGetValue("--lifecycle", out string? lifecycleText);
        string marketDataVenue = options.TryGetValue("--market-data", out string? configuredVenue)
            ? configuredVenue : "binance";
        if (!validOptions
            || options.ContainsKey("--duration") && options.ContainsKey("--until")
            || hasLifecycle && (options.ContainsKey("--duration") || options.ContainsKey("--until")
                || !StringComparer.Ordinal.Equals(lifecycleText, "continuous"))
            || marketDataVenue is not ("binance" or "okx"))
        {
            await error.WriteLineAsync(
                "Usage: signal-only --config <file> [--telegram-state <file>] [--duration <d.hh:mm:ss> | --until <UTC timestamp> | --lifecycle continuous] [--market-data binance|okx] [--stop-file <file>] [--symbols <comma-separated configured symbols>]")
                .ConfigureAwait(false);
            return 2;
        }
        bool continuousLifecycle = hasLifecycle;
        bool useOkx = StringComparer.Ordinal.Equals(marketDataVenue, "okx");

        SignalOnlyConfiguration configuration;
        try
        {
            configuration = SignalOnlyConfiguration.Load(args[2]);
        }
        catch (Exception exception) when (exception is IOException or JsonException
            or ArgumentException or NotSupportedException)
        {
            await output.WriteLineAsync(
                SignalOnlyJournalRenderer.ConfigurationUnavailableDiagnosticJson())
                .ConfigureAwait(false);
            await error.WriteLineAsync("signal-only: invalid public configuration")
                .ConfigureAwait(false);
            return 2;
        }

        string? deliveryPath = null;
        string? botToken = null;
        string? chatId = null;
        if (options.TryGetValue("--telegram-state", out string? configuredDeliveryPath))
        {
            try
            {
                string? directory = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
                TelegramCredentials credentials = TelegramCredentials.Load(directory,
                    directory is null ? Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_BOT_TOKEN") : null,
                    directory is null ? Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_CHAT_ID") : null);
                botToken = credentials.Token;
                chatId = credentials.ChatId;
            }
            catch (InvalidOperationException)
            {
                await error.WriteLineAsync("signal-only: complete valid Telegram credentials are required");
                return 2;
            }

            try
            {
                if (StringComparer.Ordinal.Equals(configuredDeliveryPath, ":memory:"))
                {
                    throw new ArgumentException("The delivery state must be file-backed.");
                }
                deliveryPath = Path.GetFullPath(configuredDeliveryPath);
                StringComparer pathComparer = OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                if (pathComparer.Equals(deliveryPath, configuration.InputLedgerPath)
                    || pathComparer.Equals(deliveryPath, configuration.SignalJournalPath))
                {
                    throw new ArgumentException("Delivery state requires a separate file.");
                }
            }
            catch (Exception exception) when (exception is ArgumentException
                or IOException or NotSupportedException)
            {
                await error.WriteLineAsync("signal-only: invalid delivery state path")
                    .ConfigureAwait(false);
                return 2;
            }
        }
        string[] selectedSymbols = options.TryGetValue("--symbols", out string? symbolText)
            ? symbolText.Split(',', StringSplitOptions.TrimEntries).Select(static value => value.ToUpperInvariant()).ToArray()
            : configuration.Symbols.ToArray();
        if (selectedSymbols.Length == 0
            || selectedSymbols.Distinct(StringComparer.Ordinal).Count() != selectedSymbols.Length
            || selectedSymbols.Any(symbol => !configuration.Symbols.Contains(symbol)))
        {
            await error.WriteLineAsync("signal-only: requested symbols are not a unique configured subset");
            return 2;
        }
        DateTimeOffset now = DateTimeOffset.UtcNow;
        TimeSpan? duration = null;
        if (options.TryGetValue("--duration", out string? durationText))
        {
            if (!TimeSpan.TryParseExact(durationText, "c", CultureInfo.InvariantCulture,
                    out TimeSpan parsedDuration) || parsedDuration <= TimeSpan.Zero
                || parsedDuration > TimeSpan.FromHours(48))
            {
                await error.WriteLineAsync("signal-only: duration must be positive and no longer than 48 hours");
                return 2;
            }
            duration = parsedDuration;
        }
        if (options.TryGetValue("--until", out string? untilText))
        {
            if (!DateTimeOffset.TryParse(untilText, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTimeOffset until)
                || until.Offset != TimeSpan.Zero || until - now > TimeSpan.FromHours(48))
            {
                await error.WriteLineAsync("signal-only: until must be an absolute UTC deadline within 48 hours");
                return 2;
            }
            if (until <= now)
            {
                await output.WriteLineAsync("signal-only: experiment deadline has passed; open scenarios retained");
                return 0;
            }
            duration = until - now;
        }
        if (configuration.ExperimentalExitSetVersion is not null && duration is null && !continuousLifecycle)
        {
            await error.WriteLineAsync("signal-only: experimental runtime requires a bounded duration, UTC deadline, or --lifecycle continuous");
            return 2;
        }
        string? stopFile = options.TryGetValue("--stop-file", out string? configuredStopFile)
            ? Path.GetFullPath(configuredStopFile) : null;
        if (stopFile is not null && File.Exists(stopFile))
        {
            await output.WriteLineAsync("signal-only: stop file is present; open scenarios retained");
            return 0;
        }


        using CancellationTokenSource consoleStop = new();
        using CancellationTokenSource runStop =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                consoleStop.Token);
        if (duration is { } lifetime)
            consoleStop.CancelAfter(lifetime);
        DateTimeOffset? deadline = duration is { } remainingLifetime ? now + remainingLifetime : null;
        Task stopWatcher = stopFile is null && deadline is null ? Task.CompletedTask
            : WatchExperimentStopAsync(stopFile, deadline, consoleStop);
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            consoleStop.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                kind = "signal-only-starting",
                experimental = configuration.ExperimentalExitSetVersion,
                lifecycle = continuousLifecycle ? "continuous" : "bounded",
                marketData = useOkx ? "okx-usdt-swap" : "binance-usdm",
                label = configuration.ExperimentalExitSetVersion is null
                    ? "RESEARCH"
                    : continuousLifecycle ? "SIGNAL-ONLY CONTINUOUS" : "EXPERIMENTAL — EDGE NOT CONFIRMED",
                symbols = selectedSymbols,
                deadlineUtc = duration is { } remaining ? now + remaining : (DateTimeOffset?)null,
                execution = "none"
            })).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(configuration.SignalJournalPath)!);
            using FileStream? runtimeLock = configuration.ExperimentalExitSetVersion is null
                ? null : new FileStream(configuration.SignalJournalPath + ".run-lock",
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            await RunConfiguredAsync(configuration, TextWriter.Synchronized(output), runStop,
                deliveryPath, botToken, chatId, selectedSymbols, useOkx).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
            || consoleStop.IsCancellationRequested)
        {
            await output.WriteLineAsync("signal-only: stopped")
                .ConfigureAwait(false);
            return 0;
        }
        catch (BinanceApiException exception)
        {
            new SignalOnlyRuntimeDiagnostics(configuration.SignalJournalPath + ".runtime-faults.jsonl",
                error, botToken, chatId).Report(exception, new("*", null, "public-api"), "runtime-stopped");
            await error.WriteLineAsync(JsonSerializer.Serialize(new
            {
                kind = "public-api-failure",
                status = (int)exception.StatusCode,
                exchangeCode = exception.Code,
                endpoint = exception.RequestUri?.AbsolutePath
            })).ConfigureAwait(false);
            return 1;
        }
        catch (SqliteException exception)
        {
            new SignalOnlyRuntimeDiagnostics(configuration.SignalJournalPath + ".runtime-faults.jsonl",
                error, botToken, chatId).Report(exception, new("*", null, "sqlite"), "runtime-stopped");
            return 1;
        }
        catch (Exception exception)
        {
            new SignalOnlyRuntimeDiagnostics(configuration.SignalJournalPath + ".runtime-faults.jsonl",
                error, botToken, chatId).Report(exception, new("*", null, "runtime"), "runtime-stopped");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            consoleStop.Cancel();
            await stopWatcher.ConfigureAwait(false);
        }
    }

    private static async Task WatchExperimentStopAsync(string? path,
        DateTimeOffset? deadline, CancellationTokenSource stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (path is not null && File.Exists(path)
                    || deadline is { } end && DateTimeOffset.UtcNow >= end)
                {
                    stop.Cancel();
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(1), stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static async Task<int> TestTelegramAsync(string[] args, TextWriter output,
        TextWriter error, CancellationToken cancellationToken)
    {
        if (args.Length != 2 && (args.Length != 4 || args[2] != "--chart"))
        {
            await error.WriteLineAsync("Usage: signal-only telegram-test [--chart <saved-public-market.svg>]");
            return 2;
        }
        try
        {
            string? directory = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
            TelegramCredentials credentials = TelegramCredentials.Load(directory,
                directory is null ? Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_BOT_TOKEN") : null,
                directory is null ? Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_CHAT_ID") : null);
            using HttpClient http = new(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            })
            { Timeout = TimeSpan.FromSeconds(30) };
            const string text = "TEST NOTIFICATION — EXPERIMENTAL — EDGE NOT CONFIRMED\nПроверка локальной доставки TrendBot + Bober. Это не торговый сигнал; Entry, ордера и сделки не создавались.";
            TelegramSendResult result;
            if (args.Length == 4)
            {
                FileInfo chart = new(args[3]);
                if (!chart.Exists || chart.Length is <= 0 or > 5_000_000
                    || !StringComparer.OrdinalIgnoreCase.Equals(chart.Extension, ".svg"))
                    throw new InvalidDataException("A bounded saved SVG market chart is required.");
                byte[] content = await File.ReadAllBytesAsync(chart.FullName, cancellationToken).ConfigureAwait(false);
                result = await TelegramBotApiClient.SendDocumentAsync(http, credentials.Token,
                    credentials.ChatId, text, content, "experimental-market-test.svg",
                    cancellationToken).ConfigureAwait(false);
            }
            else
                result = await TelegramBotApiClient.SendMessageAsync(http, credentials.Token,
                    credentials.ChatId, text, cancellationToken).ConfigureAwait(false);
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                kind = "telegram-test-only",
                status = result.Kind.ToString(),
                tradingSignalCreated = false
            })).ConfigureAwait(false);
            return result.Kind == TelegramSendResultKind.Acknowledged ? 0 : 1;
        }
        catch (Exception exception) when (exception is InvalidOperationException
            or IOException or UnauthorizedAccessException or ArgumentException)
        {
            await error.WriteLineAsync($"signal-only telegram-test: failed ({exception.GetType().Name}); credentials redacted");
            return 2;
        }
    }


    private static async Task<int> RenderJournalAsync(string[] args,
        TextWriter output, TextWriter error)
    {
        if (args.Length is not (8 or 10)
            || !StringComparer.Ordinal.Equals(args[2], "--journal")
            || !StringComparer.Ordinal.Equals(args[4], "--symbol")
            || !StringComparer.Ordinal.Equals(args[6], "--format")
            || string.IsNullOrWhiteSpace(args[3])
            || string.IsNullOrWhiteSpace(args[5])
            || !IsSupportedRenderFormat(args[7])
            || args.Length == 10 && (args[8] != "--timeframe"
                || PublicSignalTimeframes.ContextForSetup(args[9]) is null))
        {
            await error.WriteLineAsync(
                "Usage: TradingBot.App signal-only render --journal <file> --symbol <symbol> --format <json|console> [--timeframe <5m|15m|30m|1h>]")
                .ConfigureAwait(false);
            return 2;
        }

        string symbol = args[5].ToUpperInvariant();
        if (symbol.Length > 32 || !symbol.All(char.IsAsciiLetterOrDigit))
        {
            await error.WriteLineAsync("signal-only render: invalid public symbol")
                .ConfigureAwait(false);
            return 2;
        }

        string streamId = SignalOnlyStreamId.For(symbol, args.Length == 10 ? args[9] : "15m");
        try
        {
            using SqliteSignalJournalStore journal =
                SqliteSignalJournalStore.OpenReadOnly(args[3]);
            SignalJournalSnapshot snapshot = journal.Read(streamId);
            string rendered = StringComparer.OrdinalIgnoreCase.Equals(args[7], "json")
                ? SignalOnlyJournalRenderer.RenderJson(streamId, snapshot)
                : SignalOnlyJournalRenderer.RenderConsole(streamId, snapshot);
            await output.WriteLineAsync(rendered).ConfigureAwait(false);
            return 0;
        }
        catch (Exception exception)
        {
            await error.WriteLineAsync(
                $"signal-only render: failed ({exception.GetType().Name})")
                .ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<int> DeliverTelegramAsync(string[] args,
        TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (args.Length is not (8 or 10)
            || !StringComparer.Ordinal.Equals(args[2], "--journal")
            || !StringComparer.Ordinal.Equals(args[4], "--delivery-state")
            || !StringComparer.Ordinal.Equals(args[6], "--symbol")
            || string.IsNullOrWhiteSpace(args[3])
            || string.IsNullOrWhiteSpace(args[5])
            || string.IsNullOrWhiteSpace(args[7])
            || args.Length == 10 && (args[8] != "--timeframe"
                || PublicSignalTimeframes.ContextForSetup(args[9]) is null))
        {
            await error.WriteLineAsync(
                "Usage: TradingBot.App signal-only telegram-send --journal <file> --delivery-state <file> --symbol <symbol> [--timeframe <5m|15m|30m|1h>]")
                .ConfigureAwait(false);
            return 2;
        }

        TelegramCredentials credentials;
        try
        {
            string? directory = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
            credentials = TelegramCredentials.Load(directory,
                directory is null ? Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_BOT_TOKEN") : null,
                directory is null ? Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_CHAT_ID") : null);
        }
        catch (InvalidOperationException)
        {
            await error.WriteLineAsync("signal-only telegram-send: complete valid Telegram credentials are required");
            return 2;
        }

        string symbol = args[7].ToUpperInvariant();
        if (symbol.Length > 32 || !symbol.All(char.IsAsciiLetterOrDigit))
        {
            await error.WriteLineAsync(
                "signal-only telegram-send: invalid public symbol")
                .ConfigureAwait(false);
            return 2;
        }

        try
        {
            string journalPath = Path.GetFullPath(args[3]);
            string deliveryPath = Path.GetFullPath(args[5]);
            StringComparer pathComparer = OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (pathComparer.Equals(journalPath, deliveryPath))
            {
                await error.WriteLineAsync(
                    "signal-only telegram-send: journal and delivery state require separate files")
                    .ConfigureAwait(false);
                return 2;
            }

            using SqliteSignalJournalStore journal =
                SqliteSignalJournalStore.OpenReadOnly(journalPath);
            using SqliteSignalOutboxDeliveryStore deliveryStore =
                SqliteSignalOutboxDeliveryStore.Open(deliveryPath);
            using HttpClient httpClient = new(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            })
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            TelegramOutboxDeliveryService sender = new(journal, deliveryStore,
                httpClient, SignalOutboxDeliveryPolicy.Default, credentials.Token, credentials.ChatId,
                savedChartDirectory: journalPath + ".charts");
            string streamId = SignalOnlyStreamId.For(symbol, args.Length == 10 ? args[9] : "15m");
            SignalOutboxDeliverySnapshot? result =
                await sender.DispatchNextAsync(streamId, cancellationToken)
                    .ConfigureAwait(false);
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                channel = "Telegram",
                status = result?.Status.ToString() ?? "Idle",
                outboxId = result?.OutboxId,
                attemptsStarted = result?.AttemptsStarted
            })).ConfigureAwait(false);
            return 0;
        }
        catch (Exception exception)
        {
            await error.WriteLineAsync(
                $"signal-only telegram-send: failed ({exception.GetType().Name})")
                .ConfigureAwait(false);
            return 1;
        }
    }


    private static bool IsSupportedRenderFormat(string format) =>
        StringComparer.OrdinalIgnoreCase.Equals(format, "json")
        || StringComparer.OrdinalIgnoreCase.Equals(format, "console");

    private static async Task RunConfiguredAsync(SignalOnlyConfiguration configuration,
        TextWriter output, CancellationTokenSource runStop, string? deliveryPath,
        string? botToken, string? chatId, string[] selectedSymbols, bool useOkx = false)
    {
        output = TextWriter.Synchronized(output);
        SignalOnlyRuntimeDiagnostics diagnostics = new(configuration.SignalJournalPath + ".runtime-faults.jsonl",
            output, botToken, chatId);
        using HttpClient httpClient = new();
        IBinancePublicRestClient restClient = useOkx
            ? new OkxPublicRestClient(httpClient)
            : new BinancePublicRestClient(httpClient);
        using SqliteNativeBarInputLedger inputLedger =
            SqliteNativeBarInputLedger.Open(configuration.InputLedgerPath);
        using SqliteSignalJournalStore signalJournal =
            SqliteSignalJournalStore.Open(configuration.SignalJournalPath);
        if (deliveryPath is not null && !File.Exists(deliveryPath)
            && configuration.StreamIds().Any(streamId =>
                signalJournal.Read(streamId).Outbox.Count != 0))
        {
            await output.WriteLineAsync(
                "signal-only: existing outbox requires its original Telegram delivery state")
                .ConfigureAwait(false);
            throw new InvalidOperationException(
                "An existing signal outbox requires its original delivery state.");
        }

        using SqliteSignalOutboxDeliveryStore? deliveryStore = deliveryPath is null
            ? null : SqliteSignalOutboxDeliveryStore.Open(deliveryPath);
        using HttpClient? telegramHttpClient = deliveryStore is null ? null : new HttpClient(
            new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        TelegramOutboxDeliveryService? sender = deliveryStore is null ? null : new(
            signalJournal, deliveryStore, telegramHttpClient!,
            SignalOutboxDeliveryPolicy.Default, botToken!, chatId!,
            savedChartDirectory: configuration.SignalJournalPath + ".charts");
        using SemaphoreSlim? okxStartupGate = useOkx && selectedSymbols.Length > 5
            ? new SemaphoreSlim(2, 2) : null;
        List<Task> tasks = selectedSymbols
            .Select(symbol => SignalOnlyRuntimeDiagnostics.SuperviseAsync(
                localStop => RunInstrumentAsync(symbol, configuration, restClient, inputLedger, signalJournal, output, localStop, useOkx, okxStartupGate),
                new(symbol, null, "instrument-worker"), runStop, diagnostics))
            .ToList();
        Task marketCompletion = Task.WhenAll(tasks);
        if (sender is not null)
        {
            tasks.Add(SignalOnlyRuntimeDiagnostics.SuperviseAsync(
                localStop => RunTelegramAsync(sender, selectedSymbols.Select(symbol =>
                    (IReadOnlyList<string>)configuration.ProfilesForSymbol(symbol)
                        .Select(item => SignalOnlyStreamId.For(symbol, item.Profile.Setup!.Timeframe!)).ToArray()),
                    output, localStop), new("TELEGRAM", null, "outbox-delivery"), runStop, diagnostics));
        }
        try
        {
            if (sender is not null)
            {
                await Task.WhenAny(marketCompletion, tasks[^1]).ConfigureAwait(false);
                if (marketCompletion.IsCompleted && !runStop.IsCancellationRequested)
                {
                    runStop.Cancel();
                    throw new InvalidOperationException("No public instrument workers remain active; inspect persisted runtime faults.");
                }
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (!runStop.IsCancellationRequested)
                throw new InvalidOperationException("No public instrument workers remain active; inspect persisted runtime faults.");
        }
        catch
        {
            runStop.Cancel();
            throw;
        }
    }

    private static async Task RunTelegramAsync(TelegramOutboxDeliveryService sender,
        IEnumerable<IReadOnlyList<string>> instrumentStreams, TextWriter output, CancellationTokenSource runStop)
    {
        try
        {
            await SignalOnlyTelegramPump.RunAsync(sender, instrumentStreams, output,
                TimeSpan.FromSeconds(5), runStop.Token).ConfigureAwait(false);
        }
        catch
        {
            runStop.Cancel();
            throw;
        }
    }

    // The signal worker never requests metadata on its decision path. Consume the existing
    // instrument-specific observer's point evidence, only if known at the model entry boundary.
    private static Func<DateTimeOffset, decimal?> CreateFilledExitTickResolver(
        string journalPath, string symbol, bool useOkx)
    {
        if (useOkx)
        {
            for (DirectoryInfo? parent = new FileInfo(journalPath).Directory; parent is not null; parent = parent.Parent)
            {
                if (!File.Exists(Path.Combine(parent.FullName, "TradingBot.slnx"))) continue;
                var store = new ProposalTickEvidenceStore(Path.Combine(parent.FullName, StrategyProposalSignalScanner.OutputDirectory));
                return asOf => store.LastObservedTickAt(symbol, asOf)
                    ?? (FourHourSignalEngine.TryGetTickSize(symbol, out decimal tick) ? tick : null);
            }
        }
        // No evidence of tick size for this venue; never borrow a different venue's grid.
        return _ => null;
    }

    private static async Task RunInstrumentAsync(string symbol,
        SignalOnlyConfiguration configuration, IBinancePublicRestClient restClient,
        SqliteNativeBarInputLedger inputLedger,
        SqliteSignalJournalStore signalJournal, TextWriter output,
        CancellationTokenSource runStop, bool useOkx = false,
        SemaphoreSlim? startupGate = null)
    {
        SignalOnlyProcessingContext processing = new(symbol, null, "instrument-initialization");
        try
        {
            IReadOnlyList<SignalOnlyTimeframeProfile> profiles = configuration.ProfilesForSymbol(symbol);
            List<(NativePublicKlineFeed Feed, SignalOnlyInstrumentConsumer Consumer)> consumers = [];
            using SignalMultiLaneMarketData? multiLane = configuration.MultiLanePolicy is { } policy
                ? new SignalMultiLaneMarketData(symbol, policy, restClient,
                    onFirstObservation: kind => output.WriteLine(JsonSerializer.Serialize(new
                    {
                        kind = "multi-lane-source-observed",
                        symbol,
                        source = kind
                    })))
                : null;
            try
            {
                bool gateAcquired = false;
                try
                {
                    if (startupGate is not null)
                    {
                        await startupGate.WaitAsync(runStop.Token).ConfigureAwait(false);
                        gateAcquired = true;
                    }
                    foreach (SignalOnlyTimeframeProfile setting in profiles)
                    {
                        string setupTimeframe = setting.Profile.Setup!.Timeframe!;
                        string streamId = SignalOnlyStreamId.For(symbol, setupTimeframe);
                        processing = new(symbol, setupTimeframe, "native-history-restore");
                        NativeBarInputLedgerSnapshot snapshot = inputLedger.Read(streamId);
                        NativePublicKlineFeed feed = snapshot.Receipts.Count != 0
                            ? configuration.DonchianFlowPolicy is not null
                                && configuration.ResearchStrategies is null
                                ? NativePublicKlineFeed.RestoreSetupOnlyFromLedger(restClient, symbol,
                                    setting.Profile, inputLedger)
                                : NativePublicKlineFeed.RestoreFromLedger(restClient, symbol,
                                    setting.Profile, inputLedger)
                            : configuration.DonchianFlowPolicy is not null
                                && configuration.ResearchStrategies is null
                                ? await NativePublicKlineFeed.WarmupSetupOnlyAsync(restClient, symbol,
                                    setting.Profile, inputLedger, cancellationToken: runStop.Token).ConfigureAwait(false)
                                : await NativePublicKlineFeed.WarmupAsync(restClient, symbol,
                                    setting.Profile, inputLedger, cancellationToken: runStop.Token).ConfigureAwait(false);
                        processing = processing with { Stage = "signal-state-recovery" };
                        SignalOnlyInstrumentConsumer consumer = new(symbol, setting.Profile,
                            setting.ScenarioPolicies, feed, inputLedger, signalJournal, multiLane,
                            configuration.ResearchStrategies, configuration.PriceLevelsPolicy,
                            configuration.DonchianFlowPolicy, configuration.ExperimentalExitSetVersion,
                            configuration.ExperimentalExitSetVersion is null ? null
                                : configuration.SignalJournalPath + ".charts",
                            filledExitTickAt: configuration.ExperimentalExitSetVersion is null ? null
                                : CreateFilledExitTickResolver(configuration.SignalJournalPath, symbol, useOkx));
                        consumers.Add((feed, consumer));
                        if (snapshot.Receipts.Count != 0)
                        {
                            processing = processing with { Stage = "history-backfill" };
                            await consumer.BackfillAsync(runStop.Token).ConfigureAwait(false);
                        }
                        processing = processing with { Stage = "initial-market-state" };
                        await consumer.CaptureExperimentalMarketStateAsync(runStop.Token).ConfigureAwait(false);
                        await output.WriteLineAsync(JsonSerializer.Serialize(new
                        {
                            mode = SignalOnlyConfiguration.SignalOnlyMode,
                            symbol,
                            setupTimeframe,
                            inputSequence = inputLedger.Read(streamId).Checkpoint.LastIntakeSequence
                        })).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (gateAcquired)
                    {
                        try { await Task.Delay(TimeSpan.FromMilliseconds(400), runStop.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                        startupGate!.Release();
                    }
                }

                processing = new(symbol, null, "shared-market-stream");
                if (useOkx)
                {
                    OkxPublicWebSocketClient okxStream = new();
                    Task priceTask = RunOkxSharedPriceAsync(symbol, consumers, okxStream,
                        signalJournal, output, runStop.Token);
                    if (multiLane is null)
                    {
                        await priceTask.ConfigureAwait(false);
                    }
                    else
                    {
                        await RunMultiLaneAsync(priceTask, multiLane.RunOkxAsync(okxStream, runStop.Token),
                            runStop).ConfigureAwait(false);
                    }
                }
                else
                {
                    using BinanceMarketWebSocketClient marketClient = new();
                    marketClient.Diagnostic += diagnostic =>
                    {
                        foreach ((NativePublicKlineFeed feed, _) in consumers)
                        {
                            if (diagnostic.StreamName is null
                                || diagnostic.StreamName == BinanceSubscription.Kline(symbol, feed.SetupTimeframe).StreamName
                                || diagnostic.StreamName == BinanceSubscription.Kline(symbol, feed.ContextTimeframe).StreamName)
                            {
                                feed.OnStreamDiagnostic(diagnostic);
                            }
                        }
                        if (diagnostic.Kind != BinanceStreamDiagnosticKind.Duplicate)
                        {
                            output.WriteLine(JsonSerializer.Serialize(new
                            {
                                kind = "public-stream-diagnostic",
                                symbol,
                                code = diagnostic.Kind.ToString()
                            }));
                        }
                    };
                    Task priceTask = RunSharedPriceAsync(symbol, consumers, marketClient,
                        signalJournal, output, runStop.Token);
                    if (multiLane is null)
                    {
                        await priceTask.ConfigureAwait(false);
                    }
                    else
                    {
                        await RunMultiLaneAsync(priceTask, multiLane.RunAsync(runStop.Token),
                            runStop).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                foreach ((_, SignalOnlyInstrumentConsumer consumer) in consumers)
                {
                    consumer.Dispose();
                }
            }
            if (!runStop.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    "The public market stream ended without cancellation.");
            }
        }
        catch (Exception exception)
        {
            runStop.Cancel();
            SignalOnlyRuntimeDiagnostics.Attach(exception, processing);
            throw;
        }
    }

    private static async Task RunOkxSharedPriceAsync(string symbol,
        IReadOnlyList<(NativePublicKlineFeed Feed, SignalOnlyInstrumentConsumer Consumer)> consumers,
        OkxPublicWebSocketClient okxStream, SqliteSignalJournalStore journal,
        TextWriter output, CancellationToken cancellationToken)
    {
        string[] timeframes = consumers
            .SelectMany(item => item.Feed.SetupOnly
                ? new[] { item.Feed.SetupTimeframe }
                : new[] { item.Feed.SetupTimeframe, item.Feed.ContextTimeframe })
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        SignalOnlyInstrumentConsumer[] hourly = consumers.Where(static item => item.Feed.SetupTimeframe == "1h")
            .Select(static item => item.Consumer).ToArray();
        if (hourly.Length == 0)
        {
            await PumpAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        DateTimeOffset cooldownUntil = DateTimeOffset.MinValue;
        bool recoveryBlocked = false;
        TimeSpan phase = TimeSpan.FromSeconds(1 + symbol.Sum(static c => (int)c) % 15);
        Task market = PumpAsync(lifetime.Token);
        Task recovery = OkxClosedBarRecovery.RunAsync(TimeProvider.System, phase, OkxClosedBarRecovery.Cadence,
            RecoverAsync, lifetime.Token);
        try { await (await Task.WhenAny(market, recovery).ConfigureAwait(false)).ConfigureAwait(false); }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(market, recovery).ConfigureAwait(false); }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        }

        async Task RecoverAsync(CancellationToken token)
        {
            if (recoveryBlocked || DateTimeOffset.UtcNow < cooldownUntil) return;
            foreach (SignalOnlyInstrumentConsumer consumer in hourly)
            {
                try { await consumer.BackfillAsync(scheduledOkx: true, token).ConfigureAwait(false); }
                catch (OkxScheduledRestException error)
                {
                    (recoveryBlocked, cooldownUntil) = OkxClosedBarRecovery.HandleHttpFailure(error, DateTimeOffset.UtcNow);
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        kind = recoveryBlocked ? "scheduled-okx-recovery-blocked" : "scheduled-okx-recovery-cooldown",
                        symbol,
                        code = $"http-{(int)error.Status}",
                        retryAt = recoveryBlocked ? (DateTimeOffset?)null : cooldownUntil
                    }));
                    return;
                }
                catch (HttpRequestException)
                {
                    ReportCooldown("transport");
                    return;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    ReportCooldown("timeout");
                    return;
                }
                catch (Exception exception)
                {
                    SignalOnlyRuntimeDiagnostics.Attach(exception, consumer.ProcessingContext);
                    throw;
                }
            }
        }

        void ReportCooldown(string code) => output.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "scheduled-okx-recovery-cooldown",
            symbol,
            code
        }));

        void OnDiagnostic(BinanceStreamDiagnostic diagnostic)
        {
            foreach ((NativePublicKlineFeed feed, SignalOnlyInstrumentConsumer consumer) in consumers)
            {
                if (feed.SetupTimeframe == "1h") consumer.QueueScheduledOkxDiagnostic(diagnostic);
                else feed.OnStreamDiagnostic(diagnostic);
            }
            if (diagnostic.Kind != BinanceStreamDiagnosticKind.Duplicate)
            {
                output.WriteLine(JsonSerializer.Serialize(new
                {
                    kind = "public-stream-diagnostic",
                    marketData = "okx-usdt-swap",
                    symbol,
                    code = diagnostic.Kind.ToString()
                }));
            }
        }
        async Task PumpAsync(CancellationToken token)
        {
            await foreach (BinanceStreamEnvelope envelope in okxStream.ReadKlinesAsync(
                symbol, timeframes, OnDiagnostic, token).ConfigureAwait(false))
            {
                if (envelope.Payload is not BinanceKlineEvent kline
                    || !StringComparer.Ordinal.Equals(kline.Symbol, symbol))
                {
                    throw new InvalidDataException("The OKX public candle stream has an unexpected symbol or event.");
                }
                foreach ((NativePublicKlineFeed feed, SignalOnlyInstrumentConsumer consumer) in consumers)
                {
                    if (kline.Kline.Timeframe != feed.SetupTimeframe
                        && (feed.SetupOnly || kline.Kline.Timeframe != feed.ContextTimeframe))
                    {
                        continue;
                    }
                    try
                    {
                        await consumer.ProcessStreamEnvelopeAsync(envelope,
                            update => WritePublicCloseAsync(update, symbol, feed.StreamId, journal, output,
                                feed.SetupTimeframe, consumer.CaptureLiveMarketContext(update)),
                            () => output.WriteLineAsync(JsonSerializer.Serialize(new
                            {
                                kind = "public-stream-receiving",
                                marketData = "okx-usdt-swap",
                                symbol,
                                setupTimeframe = feed.SetupTimeframe
                            })), scheduledOkx: feed.SetupTimeframe == "1h", token).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        SignalOnlyRuntimeDiagnostics.Attach(exception, consumer.ProcessingContext);
                        throw;
                    }
                }
            }
        }
    }

    internal static async Task RunSharedPriceAsync(string symbol,
        IReadOnlyList<(NativePublicKlineFeed Feed, SignalOnlyInstrumentConsumer Consumer)> consumers,
        BinanceMarketWebSocketClient marketClient, SqliteSignalJournalStore journal,
        TextWriter output, CancellationToken cancellationToken)
    {
        BinanceSubscription[] subscriptions = consumers
            .SelectMany(item => item.Feed.SetupOnly
                ? new[] { item.Feed.SetupTimeframe }
                : new[] { item.Feed.SetupTimeframe, item.Feed.ContextTimeframe })
            .Distinct(StringComparer.Ordinal)
            .Select(timeframe => BinanceSubscription.Kline(symbol, timeframe))
            .ToArray();
        await foreach (BinanceStreamEnvelope envelope in marketClient.ReadAsync(subscriptions,
            cancellationToken).ConfigureAwait(false))
        {
            if (envelope.Payload is not BinanceKlineEvent kline
                || !StringComparer.Ordinal.Equals(kline.Symbol, symbol))
            {
                throw new InvalidDataException("The public candle stream has an unexpected symbol or event.");
            }
            foreach ((NativePublicKlineFeed feed, SignalOnlyInstrumentConsumer consumer) in consumers)
            {
                if (kline.Kline.Timeframe != feed.SetupTimeframe
                    && (feed.SetupOnly || kline.Kline.Timeframe != feed.ContextTimeframe))
                {
                    continue;
                }
                try
                {
                    await consumer.ProcessStreamEnvelopeAsync(envelope,
                        update => WritePublicCloseAsync(update, symbol, feed.StreamId, journal, output,
                            feed.SetupTimeframe, consumer.CaptureLiveMarketContext(update)),
                        () => output.WriteLineAsync(JsonSerializer.Serialize(new
                        {
                            kind = "public-stream-receiving",
                            symbol,
                            setupTimeframe = feed.SetupTimeframe
                        })), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    SignalOnlyRuntimeDiagnostics.Attach(exception, consumer.ProcessingContext);
                    throw;
                }
            }
        }
    }

    private static async Task RunMultiLaneAsync(Task priceTask, Task laneTask,
        CancellationTokenSource runStop)
    {
        try
        {
            Task first = await Task.WhenAny(priceTask, laneTask).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            if (!runStop.IsCancellationRequested)
            {
                throw new IOException("A required public signal feed ended unexpectedly.");
            }
        }
        finally
        {
            runStop.Cancel();
            try
            {
                await Task.WhenAll(priceTask, laneTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (runStop.IsCancellationRequested)
            {
            }
        }
    }

    internal static async Task WritePublicCloseAsync(NativePublicKlineFeedUpdate update,
        string symbol, string streamId, SqliteSignalJournalStore journal, TextWriter output,
        string setupTimeframe = "15m", SignalMarketContext? marketContext = null)
    {
        NativePublicKlineEvaluation? evaluation = update.Evaluation;
        BinanceKlineSourceMetadata? source = evaluation?.TriggerRevision.SourceMetadata
            .FirstOrDefault(item => item.StableSequence == evaluation.IntakeSequence);
        await output.WriteLineAsync(JsonSerializer.Serialize(new
        {
            kind = "public-close",
            symbol,
            setupTimeframe,
            status = update.Status.ToString(),
            timeframe = update.Identity?.Timeframe,
            candleClosedAt = evaluation?.TriggerRevision.EndExclusiveTime.Value,
            receivedAt = source?.ReceiveTime?.Value,
            availableAt = source?.AvailabilityTime?.Value,
            projectionObservedAt = DateTimeOffset.UtcNow,
            marketContext,
            readiness = update.Evaluation is null ? null
                : update.Evaluation.IsReady ? "ready" : "unknown",
            reasons = update.Evaluation?.ReadinessReasons
        })).ConfigureAwait(false);
        if (update.Status != BinanceKlineIngestionStatus.Accepted
            || update.Identity?.Timeframe != setupTimeframe)
        {
            return;
        }

        var (signals, diagnostics) = journal.ReadOutputForEvent(streamId, update.Identity.EventId);
        foreach (SignalJournalDiagnostic diagnostic in diagnostics)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                kind = "signal-diagnostic",
                symbol,
                setupTimeframe,
                code = diagnostic.Code,
                reasons = diagnostic.ReasonCodes
            })).ConfigureAwait(false);
        }
        foreach (SignalJournalSignal item in signals)
        {
            SignalMultiLaneAssessment? lanes = item.Evidence.MultiLaneInput is { } laneInput
                ? SignalMultiLaneResearchEvaluator.Evaluate(laneInput) : null;
            SignalPriceLevels? levels = item.Signal.PriceLevels;
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                kind = "signal",
                symbol,
                timeframe = item.Signal.Identity.SetupTimeframe,
                direction = item.Signal.Identity.Direction.ToString(),
                setup = item.Signal.Identity.Family.ToString(),
                decisionAt = item.Signal.DecisionAt.Value,
                signalId = item.Signal.Identity.SignalId,
                referenceClose = item.Signal.ReferencePrice.Price.Value,
                priceLevels = new
                {
                    state = levels?.State.ToString() ?? "Unknown",
                    policyVersion = levels?.PolicyVersion,
                    atr = levels?.Atr,
                    stopLoss = levels?.StopLoss,
                    takeProfit1 = levels?.TakeProfit1,
                    takeProfit2 = levels?.TakeProfit2,
                    unknownReason = levels?.UnknownReason ?? (levels is null
                        ? item.Signal.Identity.Family == SetupType.DonchianFlowBreakout
                            ? "channel-levels-in-evidence" : "not-recorded-for-legacy-signal"
                        : null),
                    semantics = "research-only-unrounded-not-orders-or-fills"
                },
                marketContext = item.Evidence.MarketContext,
                evidenceReasons = item.Evidence.QualityReasons,
                research = "RESEARCH",
                statisticalValidation = "UNKNOWN",
                laneB = lanes?.LaneB.ToString(),
                laneC = lanes?.LaneC.ToString()
            })).ConfigureAwait(false);
        }
    }
}
