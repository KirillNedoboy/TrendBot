using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

/// <summary>Fixed offline studies. No transport, first-view ledger or runtime composition.</summary>
internal static partial class PrizrakStudyCommand
{
    private static readonly string[] Symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
    private static readonly StudyPeriod Development = new("parity", new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero),
        new(2025, 10, 1, 0, 0, 0, TimeSpan.Zero), DatasetSha256);

    internal sealed record StudyPeriod(string Name, DateTimeOffset DataStart, DateTimeOffset DataEnd, string Sha256)
    {
        public DateTimeOffset EntryStart => DataStart.AddDays(14);
        public DateTimeOffset EntryEnd => DataEnd.AddHours(-PrizrakComparison.MaximumHours);
        public bool HasDailySupplement => Name is "2022" or "full";
    }

    internal static int Run(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string command = args.Length >= 2 ? args[1] : "prizrak-study";
        (StudyPeriod? period, string input, string outputPath, bool deep) = args switch
        {
            ["signal-only", "prizrak-timeframe-study" or "confirmed-breakout-study", "--input", var root, "--output", var path]
                => (C45Period("full"), root, path, false),
            ["signal-only", "prizrak-c45-study", "--input", var root, "--period", var key, "--profile", var profile, "--output", var path]
                when profile is "standard" or "deep" => (C45Period(key), root, path, profile == "deep"),
            ["signal-only", "prizrak-c-validation", "--input", var root, "--period", var key, "--output", var path]
                => (ValidationPeriod(key), root, path, false),
            ["signal-only", "prizrak-study" or "prizrak-c-study", "--input", var root, "--output", var path]
                => (Development, root, path, false),
            _ => (null, "", "", false)
        };
        if (period is null || string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(outputPath))
        {
            error.WriteLine(command switch
            {
                "prizrak-c45-study" => "Usage: signal-only prizrak-c45-study --input <archive-directory> --period <full|forward|2022|2023|2024|parity> --profile <standard|deep> --output <new-directory>",
                "prizrak-c-validation" => "Usage: signal-only prizrak-c-validation --input <archive-directory> --period <forward|2022|2023|2024|parity> --output <new-directory>",
                _ => $"Usage: signal-only {command} --input <viewed-development-directory> --output <new-directory>"
            });
            return 2;
        }

        string step = "input and output directories";
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string root = LocalPath(input);
            string destination = LocalPath(outputPath);
            if (!Directory.Exists(root) || Path.Exists(destination)
                || destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Existing input and a new output directory outside it are required.");
            LocalPath(Path.Combine(root, "archives"));
            LocalPath(Path.Combine(root, "funding-archives"));

            step = "repository policy sections netCostPolicy and donchianFlowPolicy";
            var costs = ReadPolicy<SignalRetrospectiveNetCostPolicy>("configs/signal-quality.ablation-h1-h9.example.json", "netCostPolicy");
            var donchian = ReadPolicy<DonchianFlowSignalPolicy>("signal-only.experimental-local.example.json", "donchianFlowPolicy");
            if (donchian != new DonchianFlowSignalPolicy(0.000001m, 13, 89, new(14, 1.25m, 2m, 0.25m)))
                throw new InvalidDataException("Donchian policy differs from the fixed 13/89 baseline and volatility guard.");
            if (costs.CostProfile != new ResearchExecutionCostProfile("binance-usdm-vip0-conservative-taker-v1",
                2m, 5m, 1.5m, new(1m, 0.05m), ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker)
                || costs.Sizing != new ResearchSizingPolicy(10_000m, 0.005m, 5_000m)
                || costs.ExistingFundingArchiveDirectory is not null
                || costs.IntrabarCollision != IntrabarCollisionPolicy.PessimisticStopFirst
                || costs.StressMultipliers is not [1m, 1.5m, 2m] || costs.SymbolFilters is not { Count: 5 }
                || Symbols.Any(symbol => !costs.SymbolFilters.TryGetValue(symbol, out var filters)
                    || filters is not { SourceBasis: ResearchSymbolFilters.DefaultSourceBasis }))
                throw new InvalidDataException("Unexpected net costs, sizing, stress grid, collision policy or symbol filters.");
            if (command is "prizrak-c-validation" or "prizrak-c45-study" or "prizrak-timeframe-study" or "confirmed-breakout-study")
                RequireValidationFilters(costs.SymbolFilters);
            CompressionControl? compression = command == "confirmed-breakout-study" ? ReadBreakoutControl() : null;

            List<ArchiveDigest> archives = [];
            List<ArchiveDigest> daily = [];
            List<PrizrakMarket> markets = [];
            foreach (string symbol in Symbols)
            {
                step = $"{symbol} {period.Name} local archive verification";
                markets.Add(ReadMarket(root, symbol, costs.SymbolFilters[symbol], period, archives, daily, cancellationToken));
            }
            if (Hash(archives.SelectMany(a => Convert.FromHexString(a.Sha256)).ToArray()) != period.Sha256)
                throw new InvalidDataException("The ZIP set differs from the frozen dataset for this period.");
            if (period.HasDailySupplement)
                archives.AddRange(VerifyDailySet(daily));

            step = "offline comparison";
            if (compression is not null)
            {
                var report = PrizrakComparison.RunConfirmedBreakout(markets, costs.CostProfile, costs.Sizing,
                    donchian, compression, cancellationToken);
                RequireBreakouts(report, period);
                step = "publishing confirmed breakout artifacts";
                Publish(destination, period, archives, costs, donchian, report, Summary(report), cancellationToken, compression: compression);
            }
            else if (command == "prizrak-timeframe-study")
            {
                PrizrakTimeframeReport report = PrizrakComparison.RunTimeframes(markets, period.DataStart, period.DataEnd,
                    costs.CostProfile, costs.Sizing, costs.StressMultipliers, donchian, cancellationToken);
                RequireTimeframes(report, period);
                step = "publishing timeframe study artifacts";
                Publish(destination, period, archives, costs, donchian, report, Summary(report), cancellationToken);
            }
            else if (command == "prizrak-c45-study")
            {
                PrizrakC45Report report = PrizrakComparison.RunC45(markets, period.EntryStart, period.EntryEnd,
                    costs.CostProfile, costs.Sizing, costs.StressMultipliers, donchian, deep, cancellationToken);
                RequireC45(report, period, deep);
                step = "publishing C 4+5 study artifacts";
                Publish(destination, period, archives, costs, donchian, report, Summary(report), cancellationToken, deep);
            }
            else if (command == "prizrak-c-validation")
            {
                PrizrakCValidationReport report = PrizrakComparison.RunCValidation(markets, period.EntryStart, period.EntryEnd,
                    costs.CostProfile, costs.Sizing, costs.StressMultipliers, donchian, cancellationToken);
                RequireCValidation(report, period);
                step = "publishing C validation artifacts";
                Publish(destination, period, archives, costs, donchian, report, Summary(report), cancellationToken);
            }
            else if (command == "prizrak-c-study")
            {
                PrizrakCMatrixReport report = PrizrakComparison.RunCMatrix(markets, period.EntryStart, period.EntryEnd,
                    costs.CostProfile, costs.Sizing, costs.StressMultipliers, donchian, cancellationToken);
                RequireCMatrix(report);
                step = "publishing C study artifacts";
                Publish(destination, period, archives, costs, donchian, report, Summary(report), cancellationToken);
            }
            else
            {
                PrizrakReport report = PrizrakComparison.Run(markets, period.EntryStart, period.EntryEnd, costs.CostProfile,
                    costs.Sizing, costs.StressMultipliers, donchian, cancellationToken);
                if (report.Runs.Count != 24 || report.Runs.Any(r => r.HourlyEquity.Count != (period.DataEnd - period.EntryStart).TotalHours + 1))
                    throw new InvalidDataException("The comparison matrix or mark-to-market coverage is incomplete.");
                step = "publishing study artifacts";
                Publish(destination, period, archives, costs, donchian, report, Summary(report), cancellationToken);
            }
            output.WriteLine(command switch
            {
                "confirmed-breakout-study" => "Confirmed breakout comparison complete. See manifest.json, report.json and summary.csv.",
                "prizrak-c-validation" => "Prizrak C offline validation complete. See manifest.json, report.json and summary.csv.",
                _ => "Prizrak development comparison complete. See manifest.json, report.json and summary.csv."
            });
            return 0;
        }
        catch (InvalidDataException exception)
        {
            error.WriteLine($"Prizrak study failed during {step}. {exception.Message}");
            return 1;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidOperationException or FormatException or OverflowException or NotSupportedException)
        {
            error.WriteLine($"Prizrak study failed during {step} ({exception.GetType().Name}).");
            return 1;
        }
    }

    private static string LocalPath(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network))
            throw new InvalidDataException("Network paths are not allowed.");
        for (DirectoryInfo? dir = new(full); dir is not null; dir = dir.Parent)
            if (dir.LinkTarget is not null)
                throw new InvalidDataException("Linked directories are not allowed.");
        return full;
    }

    private static string RepositoryFile(string file)
    {
        DirectoryInfo? repo = new(Environment.CurrentDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "TradingBot.slnx")))
            repo = repo.Parent;
        if (repo is null)
            throw new InvalidDataException("Run the study from the TradingBot repository.");
        return Path.Combine(repo.FullName, file);
    }

    private static T ReadPolicy<T>(string file, string section)
    {
        using var json = JsonDocument.Parse(ReadBounded(RepositoryFile(file), 1024 * 1024),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (!json.RootElement.TryGetProperty(section, out var policy))
            throw new InvalidDataException($"Missing {section} policy section.");
        return CoreJsonSerializer.Deserialize<T>(policy.GetRawText());
    }

    private const string RunColumns = "family,exit,stress,candidates,trades,gross,fees,spread,slippage,funding,net,returnPercent,winRatePercent,profitFactor,maxDrawdownPercent,maxDrawdownQuote,capitalExhaustedAtUtc\n";

    internal static string Summary(PrizrakReport report)
    {
        StringBuilder csv = new(RunColumns);
        foreach (var run in report.Runs)
            AppendRun(csv, run);
        return csv.ToString();
    }

    private static void AppendRun(StringBuilder csv, PrizrakRun run) =>
        csv.Append(CultureInfo.InvariantCulture,
                $"{run.Family},{run.Exit},{run.Stress},{run.Candidates},{run.Trades.Count},{run.Gross},{run.Fees},{run.Spread},{run.Slippage},{run.Funding},{run.Net},{run.ReturnPercent},{run.WinRatePercent},{run.ProfitFactor},{run.MaxDrawdownPercent},{run.MaxDrawdownQuote},{run.CapitalExhaustedAtUtc?.UtcDateTime:O}\n");

    private static string Manifest<T>(StudyPeriod period, List<ArchiveDigest> archives, SignalRetrospectiveNetCostPolicy costs,
        DonchianFlowSignalPolicy donchian, T report, string reportHash, byte[] summary, bool deep, CompressionControl? compression)
    {
        string manifest = CoreJsonSerializer.Serialize(new
        {
            version = report switch
            {
                ConfirmedBreakoutReport => "confirmed-breakout-study-v1",
                PrizrakTimeframeReport => "prizrak-timeframe-study-v1",
                PrizrakC45Report => "prizrak-c45-study-v1",
                PrizrakCValidationReport => "prizrak-c-validation-v1",
                PrizrakCMatrixReport => "prizrak-c-matrix-development-v1",
                _ => "prizrak-development-v1"
            },
            researchOnly = true,
            automaticExecutionAllowed = false,
            freshOutOfSampleClaim = false,
            symbols = Symbols,
            dataStartUtc = period.DataStart,
            dataEndExclusiveUtc = period.DataEnd,
            entryStartUtc = period.EntryStart,
            entryEndExclusiveUtc = period.EntryEnd,
            setup = "1h",
            higher = "4h",
            klineAvailability = KlineClock,
            fundingAvailability = FundingClock,
            fundingBasis = ResearchFundingSeries.AccrualBasis,
            maximumHoldingHours = PrizrakComparison.MaximumHours,
            maximumOpenPositions = PrizrakComparison.MaximumOpen,
            maximumGrossFraction = PrizrakComparison.GrossFraction,
            maximumPositionsPerSymbol = 1,
            capitalExhaustion = "First nonpositive hourly mark-to-market equity permanently stops new entries. Existing trades run off without a liquidation model.",
            netCostPolicy = costs,
            donchianFlowPolicy = donchian,
            datasetSha256 = period.Sha256,
            archives,
            engine = new[] { typeof(PrizrakStudyCommand), typeof(PrizrakComparison), typeof(PrizrakResearch), typeof(BinanceArchiveKlines) }
                .Select(t => new { file = Path.GetFileName(t.Assembly.Location), sha256 = Hash(File.ReadAllBytes(t.Assembly.Location)) }),
            reportSha256 = reportHash,
            summarySha256 = Hash(summary)
        });
        return report switch
        {
            ConfirmedBreakoutReport => AddBreakoutProtocol(manifest, period, compression!),
            PrizrakTimeframeReport => AddTimeframeProtocol(manifest, period),
            PrizrakC45Report => AddC45Protocol(manifest, period, deep),
            PrizrakCMatrixReport => AddCMatrixProtocol(manifest),
            PrizrakCValidationReport => AddCValidationProtocol(manifest, period),
            _ => manifest
        };
    }

    internal static string WriteReport<T>(Stream stream, T report)
    {
        if (report is PrizrakC45Report or PrizrakTimeframeReport or ConfirmedBreakoutReport)
        {
            // These studies have millions of hourly marks. Their wire types are plain camelCase records.
            JsonSerializer.Serialize(stream, report, JsonSerializerOptions.Web);
            stream.Position = 0;
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        byte[] bytes = Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(report));
        stream.Write(bytes);
        return Hash(bytes);
    }

    private static void Publish<T>(string destination, StudyPeriod period, List<ArchiveDigest> archives, SignalRetrospectiveNetCostPolicy costs,
        DonchianFlowSignalPolicy donchian, T report, string csv, CancellationToken cancellationToken, bool deep = false,
        CompressionControl? compression = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] summary = Encoding.UTF8.GetBytes(csv);
        string stage = Path.Combine(Path.GetDirectoryName(destination)!, $".prizrak-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            string reportHash;
            using (var stream = File.Create(Path.Combine(stage, "report.json")))
                reportHash = WriteReport(stream, report);
            string manifest = Manifest(period, archives, costs, donchian, report, reportHash, summary, deep, compression);
            File.WriteAllBytes(Path.Combine(stage, "summary.csv"), summary);
            File.WriteAllText(Path.Combine(stage, "manifest.json"), manifest);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(stage, destination);
        }
        finally
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, recursive: true);
        }
    }
}
