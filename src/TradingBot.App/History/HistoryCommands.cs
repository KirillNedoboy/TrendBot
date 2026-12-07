using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Exchange.Binance.History;
using TradingBot.Infrastructure.History;

namespace TradingBot.App.History;

public sealed record HistoryWorkerConfiguration(string Version, string DataRoot, string RepositoryRoot,
    string ApprovalId, bool TermsAndEligibilityConfirmed, string Classification,
    HistorySyncJob Job, HistoryAccessGrant[] Grants, HistoryAccessExclusion[] Exclusions,
    HistoryTransportOptions Transport, HistorySyncLimits Limits, long MaximumDatabaseBytes, long MinimumFreeBytes);

public static class HistoryCommands
{
    public const string CommandName = "history";

    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        try
        {
            if (args.Length == 4 && args[0] == CommandName && args[1] == "query" && args[2] == "--catalog")
                return await HistoryReadCommands.RunAsync(args, Console.In, Console.Out, cancellationToken).ConfigureAwait(false);
            if (args.Length != 4 || args[0] != CommandName || args[1] is not ("sync" or "worker" or "status" or "acquire" or "refresh") || args[2] != "--configuration")
                throw new ArgumentException("Expected explicit History command and configuration.");
            FileInfo file = new(Path.GetFullPath(args[3]));
            if (file.Length > 65536) throw new InvalidDataException("History configuration byte budget exceeded.");
            string json = await File.ReadAllTextAsync(file.FullName, cancellationToken).ConfigureAwait(false);
            if (args[1] is "acquire" or "refresh")
            {
                string amendmentPath = Path.ChangeExtension(file.FullName, ".amendment.json");
                HistoryCampaignAmendment? amendment = null;
                if (File.Exists(amendmentPath))
                {
                    if (new FileInfo(amendmentPath).Length > 65536) throw new InvalidDataException("Campaign amendment exceeds its byte budget.");
                    amendment = CoreJsonSerializer.Deserialize<HistoryCampaignAmendment>(
                        await File.ReadAllTextAsync(amendmentPath, cancellationToken).ConfigureAwait(false));
                }
                HistoryCampaign campaign = new(CoreJsonSerializer.Deserialize<HistoryCampaignConfiguration>(json), amendment: amendment);
                HistoryLibraryCatalog catalog = await (args[1] == "refresh" ? campaign.RefreshAsync(cancellationToken)
                    : campaign.RunAsync(cancellationToken)).ConfigureAwait(false);
                Console.WriteLine(CoreJsonSerializer.Serialize(new { Version = "history-library-v1", Kind = "catalog", Catalog = catalog }));
                return 0;
            }
            HistoryWorkerConfiguration configuration = CoreJsonSerializer.Deserialize<HistoryWorkerConfiguration>(json);
            if (configuration.Version != HistoryWorkerProtocol.Version || !configuration.TermsAndEligibilityConfirmed
                || configuration.Classification != "development-only" || configuration.Transport.MinimumRequestInterval < TimeSpan.FromSeconds(1))
                throw new ArgumentException("History requires explicit version, eligibility, development grants and pacing.");
            HistoryAccessPolicy policy = new(configuration.Grants, configuration.Exclusions);
            HistoryStorageOptions storage = new(configuration.DataRoot, configuration.RepositoryRoot,
                configuration.MaximumDatabaseBytes, configuration.MinimumFreeBytes, configuration.Transport.PageBars,
                configuration.Transport.PageBars, 4096, 32, 65536, 8 * 1024 * 1024);
            using SqliteHistoryStore store = args[1] == "status" ? SqliteHistoryStore.OpenReader(storage, policy, verifyIntegrity: false) : SqliteHistoryStore.OpenWriter(storage, policy);
            using BinanceHistoryPublicSource source = new(policy, configuration.Transport);
            HistoryCoordinator coordinator = new(store, source, configuration.Job, policy, configuration.Transport,
                configuration.Limits, configuration.ApprovalId);
            if (args[1] == "worker") return await HistoryWorkerProtocol.RunAsync(coordinator, Console.In, Console.Out, cancellationToken).ConfigureAwait(false);
            HistorySyncProgress progress = args[1] == "status" ? coordinator.Current : await coordinator.RunAsync(cancellationToken).ConfigureAwait(false);
            Console.WriteLine(CoreJsonSerializer.Serialize(new HistoryWorkerReply(HistoryWorkerProtocol.Version, "status", null,
                coordinator.JobId, progress, null)));
            return args[1] == "status" ? 0 : HistoryWorkerProtocol.ExitCode(progress.State);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or InvalidOperationException
            or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or OperationCanceledException or HttpRequestException)
        {
            // No config contents, raw server body, local path or arbitrary exception message crosses stdout.
            Console.WriteLine(CoreJsonSerializer.Serialize(new { Version = HistoryWorkerProtocol.Version, Kind = "error", ErrorCode = exception.GetType().Name }));
            return 2;
        }
    }
}
