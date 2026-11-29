using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public static class SignalQualityTelegramCommand
{
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (args.Length != 17 || args[0] != "signal-only" || args[1] != "quality-telegram"
            || args[2] != "--config" || args[4] != "--study" || args[6] != "--variant"
            || args[8] != "--delivery-state" || args[10] != "--symbol" || args[12] != "--timeframe"
            || args[14] != "--family" || args[16] is not ("--dry-run" or "--confirm-publish-research")
            || args.Any(string.IsNullOrWhiteSpace))
        {
            error.WriteLine("Usage: signal-only quality-telegram --config <baseline-public.json> --study <artifact-directory> --variant <version> --delivery-state <isolated.sqlite> --symbol <symbol> --timeframe <15m|30m|1h> --family <SetupType> <--dry-run|--confirm-publish-research>");
            return 2;
        }
        try
        {
            SignalOnlyConfiguration config = SignalOnlyConfiguration.Load(args[3]);
            if (args[13] is not ("15m" or "30m" or "1h")
                || !Enum.TryParse(args[15], ignoreCase: false, out SetupType family) || !Enum.IsDefined(family))
                throw new ArgumentException("An explicit supported family is required.");
            string symbol = args[11].ToUpperInvariant();
            SignalOnlyTimeframeProfile profile = config.ProfilesForSymbol(symbol).Single(item => item.Profile.Setup!.Timeframe == args[13]);
            string configHash = SignalQualityArtifactIndex.Hash(Encoding.UTF8.GetBytes(config.ToJson()));
            SignalQualityArtifactIndex artifacts = new(args[5], args[7], new InstrumentId(symbol), family, args[13]);
            if (artifacts.Summary.ConfigurationHash != configHash)
                throw new InvalidDataException("Publication configuration differs from the saved study.");
            string deliveryPath = Path.GetFullPath(args[9]);
            StringComparison paths = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (deliveryPath.Equals(Path.GetFullPath(config.SignalJournalPath), paths)
                || deliveryPath.Equals(Path.GetFullPath(config.InputLedgerPath), paths))
                throw new ArgumentException("Publication requires a separate delivery file.");
            if (args[16] == "--dry-run" || artifacts.ReadyCount == 0)
            {
                output.WriteLine(CoreJsonSerializer.Serialize(new
                {
                    Mode = "research-publication-preview",
                    Eligible = artifacts.ReadyCount,
                    Symbol = symbol,
                    Family = family,
                    SetupTimeframe = profile.Profile.Setup!.Timeframe,
                    Variant = args[7],
                    Sent = 0,
                    CredentialsRead = false,
                    AutomaticExecutionAllowed = false
                }));
                return 0;
            }
            string grantDirectory = Path.Combine(Path.GetDirectoryName(deliveryPath)!, ".quality-publication-grants");
            string ownerPath = Path.Combine(grantDirectory, Path.GetFileName(deliveryPath) + ".destination.json");
            if (File.Exists(deliveryPath) && !File.Exists(ownerPath))
                throw new InvalidDataException("Existing delivery state has no matching qualified publication owner.");
            string? credentialsDirectory = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
            TelegramCredentials credentials = TelegramCredentials.Load(credentialsDirectory,
                credentialsDirectory is null ? Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_BOT_TOKEN") : null,
                credentialsDirectory is null ? Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_CHAT_ID") : null);
            string destination = SignalQualityArtifactIndex.DestinationFingerprint(credentials.Token, credentials.ChatId);
            SignalQualityStudyCommand.WriteImmutable(ownerPath, CoreJsonSerializer.Serialize(new
            {
                FormatVersion = 2,
                Mode = "structural-anchor-qualified-publication",
                DestinationFingerprint = destination
            }));
            string scopeHash = SignalQualityArtifactIndex.Hash(Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(new
            {
                ConfigurationHash = configHash,
                artifacts.Summary.PolicyHash,
                Variant = args[7],
                Symbol = symbol,
                Timeframe = args[13],
                Family = family
            })));
            string grantPath = Path.Combine(grantDirectory, Path.GetFileName(deliveryPath) + "." + scopeHash + ".json");
            SignalQualityStudyCommand.WriteImmutable(grantPath, CoreJsonSerializer.Serialize(new
            {
                FormatVersion = 2,
                ConfigurationHash = configHash,
                artifacts.Summary.PolicyHash,
                Variant = args[7],
                Symbol = symbol,
                Timeframe = args[13],
                Family = family,
                DestinationFingerprint = destination
            }));
            using SqliteSignalJournalStore journal = SqliteSignalJournalStore.OpenReadOnly(config.SignalJournalPath);
            using SqliteSignalOutboxDeliveryStore delivery = SqliteSignalOutboxDeliveryStore.Open(deliveryPath);
            using HttpClient http = new(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            })
            { Timeout = TimeSpan.FromSeconds(15) };
            TelegramOutboxDeliveryService sender = new(journal, delivery, http,
                SignalOutboxDeliveryPolicy.Default, credentials.Token, credentials.ChatId);
            string streamId = SignalOnlyStreamId.For(symbol, args[13]);
            int handled = 0;
            int bound = checked(Math.Max(1, artifacts.Summary.Decisions) * 3);
            for (; handled < bound; handled++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SignalOutboxDeliverySnapshot? result = await sender.DispatchQualityNextAsync(streamId, artifacts, cancellationToken).ConfigureAwait(false);
                if (result is null) break;
                output.WriteLine(CoreJsonSerializer.Serialize(new
                {
                    Kind = "quality-publication-receipt",
                    result.OutboxId,
                    result.Status,
                    result.AttemptsStarted,
                    result.LastReasonCode,
                    AutomaticExecutionAllowed = false
                }));
            }
            output.WriteLine(CoreJsonSerializer.Serialize(new
            {
                Mode = "bounded-research-publication",
                Handled = handled,
                MoreWork = delivery.HasPotentialWork(journal, streamId),
                AutomaticExecutionAllowed = false
            }));
            return 0;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException
            or ArgumentException or InvalidOperationException or SqliteException or NotSupportedException or OverflowException
            or OperationCanceledException)
        {
            error.WriteLine($"signal-only quality-telegram: unavailable ({exception.GetType().Name}); inspect durable state before retrying; no delivery is inferred");
            return 1;
        }
    }
}
