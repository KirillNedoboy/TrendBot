using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Core.History;
using TradingBot.Infrastructure.History;

namespace TradingBot.DataTool;

internal static class Mi03ArchivePilot
{
    private const long MiB = 1024 * 1024;
    private const long RootBudget = 512 * MiB;
    private static readonly DateTimeOffset Start = new(2024, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = new(2024, 4, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] NativeIntervals = ["1h", "1d"];
    private static readonly HistoryMarketProduct[] Products = [HistoryMarketProduct.Spot, HistoryMarketProduct.UsdMPerpetual];

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 3 || args[0] != "mi03-archive-pilot" || args[1] != "--approval")
        {
            Console.Error.WriteLine("Usage: mi03-archive-pilot --approval <explicit-local-approval.json>");
            return 2;
        }
        string? root = null;
        bool rootOwned = false;
        List<HistoryArchiveImportResult> evidence = [];
        try
        {
            FileInfo file = new(Path.GetFullPath(args[2]));
            if (file.Length > 32768) throw new InvalidDataException("Pilot approval exceeds its byte bound.");
            string json = await File.ReadAllTextAsync(file.FullName).ConfigureAwait(false);
            PilotApproval approval = CoreJsonSerializer.Deserialize<PilotApproval>(json);
            Validate(approval);
            root = approval.DataRoot;
            string approvalHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            HistoryStorageOptions storage = new(root, approval.RepositoryRoot, 64 * MiB, 1024 * MiB,
                128, 256, 4096, 32, 65536, 8 * 1024 * 1024);
            VerifyWal(storage.DataRoot);
            MarketSeriesKey[] series = (from product in Products
                                        from interval in NativeIntervals
                                        select new MarketSeriesKey("BINANCE", product, "BTCUSDT", new(interval), HistorySeriesKind.Native, BarInterval.CalendarVersion)).ToArray();
            HistoryTimeRange range = new(Start, End);
            HistoryAccessPolicy policy = new(series.Select(s => new HistoryAccessGrant(s, range)), []);
            HistoryArchiveAuthorization authorization = new(approval.ApprovalId, approval.ApprovedAt, approval.TermsVersion,
                approval.TermsAndEligibilityConfirmed, approval.PersonalNonProductionResearch, policy);
            HistoryArchiveOptions options = new() { MaximumRequests = 20, MaximumArtifacts = 12 };
            HistoryArchiveMetrics metrics;
            using (SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(storage, policy))
            using (BinanceHistoryArchiveImporter importer = new(writer, authorization, options))
            {
                rootOwned = true;
                RequireBudget(root);
                WriteNew(root, "acquisition-approved", new
                {
                    Version = "mi03-approved-acquisition-v1",
                    approval.ApprovalId,
                    approval.ApprovedAt,
                    approvalHash,
                    Approval = approval,
                    AccessPolicyId = policy.Identity,
                    Grants = policy.Grants,
                    Classification = "development-only-never-untouched-OOS",
                    Source = "Binance Vision CC BY-NC-SA 4.0",
                    Options = options,
                    DatabaseBudgetBytes = storage.MaximumDatabaseBytes,
                    RootEnvelopeBytes = RootBudget,
                    MinimumFreeBytes = storage.MinimumFreeBytes,
                    WalProbe = "PASS .NET SQLite concurrent reader + checkpoint on the target parent"
                });
                foreach (MarketSeriesKey item in series)
                {
                    RequireBudget(root);
                    evidence.AddRange(await importer.ImportRangeAsync(item, range).ConfigureAwait(false));
                }
                foreach (MarketSeriesKey item in series)
                {
                    RequireBudget(root);
                    evidence.Add(await importer.ImportAsync(new(item, HistoryArchivePeriod.Daily, new(2024, 3, 15))).ConfigureAwait(false));
                }
                foreach (MarketSeriesKey item in series)
                {
                    RequireBudget(root);
                    evidence.Add(await importer.ImportAsync(new(item, HistoryArchivePeriod.Monthly, new(2024, 3, 1)), revalidate: true).ConfigureAwait(false));
                }
                metrics = importer.Metrics;
            }
            List<object> frozen = [];
            using (SqliteHistoryStore reopened = SqliteHistoryStore.OpenWriter(storage, policy))
            using (BinanceHistoryArchiveImporter offline = new(reopened, authorization, options, handler: new NoNetwork()))
            {
                foreach (MarketSeriesKey item in series)
                {
                    HistoryArchiveKey month = new(item, HistoryArchivePeriod.Monthly, new(2024, 3, 1));
                    HistoryArchiveImportResult result = await offline.ImportAsync(month).ConfigureAwait(false);
                    if (result.NewlyCommittedRows != 0 || result.Coverage.State != HistoryCoverageState.Complete)
                        throw new InvalidDataException("Pilot did not produce complete conflict-free restartable month coverage.");
                    HistorySlice slice = reopened.Freeze(item, range, new(new(DateTimeOffset.UtcNow), long.MaxValue), HistoryAvailabilityMode.Observed);
                    reopened.ExportSnapshot(slice.DatasetId, item, range);
                    frozen.Add(new { Series = item, slice.DatasetId, slice.Identity, Bars = slice.Bars.Count, slice.Cut, slice.AvailabilityMode });
                }
                if (offline.Metrics.Requests != 0) throw new InvalidOperationException("Offline restart attempted network access.");
                _ = reopened.CheckpointWal();
            }
            long total = RequireBudget(root);
            string report = WriteNew(root, "pilot-complete", new
            {
                Version = "mi03-pilot-evidence-v1",
                Status = "EngineeringPilotPassedNotResearchValidation",
                approval.ApprovalId,
                approvalHash,
                Range = range,
                Evidence = evidence,
                Metrics = metrics,
                Frozen = frozen,
                OfflineRestart = "PASS zero HTTP",
                TotalRootBytes = total,
                RootEnvelopeBytes = RootBudget,
                FreeBytes = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace,
                RestComparison = "NOT RUN: separately authorized source access required; no REST/WS adapter or MI-04 started"
            });
            Console.WriteLine(CoreJsonSerializer.Serialize(new { Status = "PASS", Report = report, Root = root, Metrics = metrics, Frozen = frozen, TotalRootBytes = total }));
            return 0;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException or HttpRequestException or OperationCanceledException or SqliteException or System.Text.Json.JsonException)
        {
            if (rootOwned && root is not null)
                WriteNew(root, "pilot-stopped", new
                {
                    Version = "mi03-pilot-evidence-v1",
                    Status = "StoppedNotAccepted",
                    ErrorType = exception.GetType().Name,
                    HttpStatus = exception is HttpRequestException http ? (int?)http.StatusCode : null,
                    CommittedEvidence = evidence
                });
            Console.Error.WriteLine("MI-03 pilot stopped without fallback: " + exception.GetType().Name
                + (exception is HttpRequestException request ? " HTTP " + ((int?)request.StatusCode)?.ToString(CultureInfo.InvariantCulture) : ""));
            return 1;
        }
    }

    private static void Validate(PilotApproval approval)
    {
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrendBot", "MarketIntelligence", "mi03-btc-pilot");
        if (approval.Version != "mi03-pilot-approval-v1" || !approval.TermsAndEligibilityConfirmed || !approval.PersonalNonProductionResearch
            || !approval.DevelopmentWindowConfirmed || approval.ApprovedAt > DateTimeOffset.UtcNow
            || approval.StartUtc != Start || approval.EndExclusiveUtc != End || approval.MaximumRequests != 20
            || approval.MaximumNetworkBytes != 32 * MiB || approval.MaximumDataRootBytes != RootBudget
            || !Path.GetFullPath(approval.DataRoot).Equals(expected, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFullPath(approval.RepositoryRoot).Equals(Directory.GetCurrentDirectory(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only the explicitly approved March-2024 four-series/root/budget pilot is supported.");
        ArgumentException.ThrowIfNullOrWhiteSpace(approval.ApprovalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(approval.TermsVersion);
    }

    private static long RequireBudget(string root)
    {
        long total = 0;
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            total = checked(total + new FileInfo(file).Length);
            if (total > RootBudget) throw new IOException("Pilot root envelope exhausted; no automatic cleanup of accepted evidence.");
        }
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < 1024 * MiB + 3 * 64 * MiB)
            throw new IOException("Pilot free-space reserve would be violated.");
        return total;
    }

    private static string WriteNew<T>(string root, string prefix, T content)
    {
        string path = Path.Combine(root, prefix + "-" + DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".json");
        byte[] bytes = Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(content));
        using FileStream stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        stream.Write(bytes); stream.Flush(true);
        return path;
    }

    private static void VerifyWal(string root)
    {
        string folder = Path.Combine(Path.GetDirectoryName(root)!, "wal-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "probe.sqlite");
            using SqliteConnection writer = new(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 1 }.ToString());
            writer.Open();
            using SqliteCommand command = writer.CreateCommand(); command.CommandText = "PRAGMA journal_mode=WAL";
            if (command.ExecuteScalar() as string != "wal") throw new IOException("Pilot target filesystem did not enable WAL.");
            command.CommandText = "CREATE TABLE probe(value INTEGER); INSERT INTO probe VALUES(1)"; command.ExecuteNonQuery();
            using SqliteConnection reader = new(writer.ConnectionString); reader.Open();
            using (SqliteTransaction transaction = reader.BeginTransaction(deferred: true))
            {
                using SqliteCommand count = reader.CreateCommand(); count.Transaction = transaction; count.CommandText = "SELECT count(*) FROM probe";
                if ((long)count.ExecuteScalar()! != 1) throw new IOException("WAL probe read failed.");
                command.CommandText = "INSERT INTO probe VALUES(2)"; command.ExecuteNonQuery();
                if ((long)count.ExecuteScalar()! != 1) throw new IOException("WAL reader isolation failed.");
            }
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            using SqliteDataReader checkpoint = command.ExecuteReader();
            if (!checkpoint.Read() || checkpoint.GetInt32(0) != 0) throw new IOException("WAL checkpoint failed.");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Offline restart must not access the network.");
    }

    private sealed record PilotApproval(string Version, string ApprovalId, DateTimeOffset ApprovedAt, string TermsVersion,
        bool TermsAndEligibilityConfirmed, bool PersonalNonProductionResearch, bool DevelopmentWindowConfirmed,
        string DataRoot, string RepositoryRoot, DateTimeOffset StartUtc, DateTimeOffset EndExclusiveUtc,
        int MaximumRequests, long MaximumNetworkBytes, long MaximumDataRootBytes);
}
