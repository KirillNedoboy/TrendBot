using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record SignalValidationRequest(string Version, string ObservationsPath, string ObservationsSha256,
    string ReportPath, string ReportSha256, string FrozenStudyDirectory, string KlineArchiveDirectory,
    ImmutableValueList<string> Symbols, ImmutableValueList<SignalResearchPeriod> Periods,
    ImmutableValueList<SignalValidationCost> Costs, ImmutableValueList<DateOnly> ExperimentDays, int MaximumObservations);

/// <summary>Read-only development validation. Never opens the OOS first-view journal, delivery or private transport.</summary>
public static partial class SignalValidationStudyCommand
{
    private static readonly string[] EntryExitPolicyVersions = ["baseline-own-cut", "structural-own-cut", "higher-objective-with-obstacle-guard-v1"];
    private static readonly string[] DirectionalFactorVersions = ["candle-delta-sign-v1", "candle-utc-cvd-sign-v1", "candle-rolling-hour-cvd-sign-v1"];
    private static readonly string[] EngineFileNames = ["TradingBot.App.dll", "TradingBot.Core.dll", "TradingBot.Backtesting.dll", "TradingBot.Infrastructure.dll"];

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (args.Length != 6 || args[0] != "signal-only" || args[1] != "validation-study"
            || args[2] != "--request" || args[4] != "--output")
        { await error.WriteLineAsync("Usage: signal-only validation-study --request <development.json> --output <new-directory>").ConfigureAwait(false); return 2; }
        try
        {
            using Process process = Process.GetCurrentProcess();
            TimeSpan cpu = process.TotalProcessorTime;
            Stopwatch timer = Stopwatch.StartNew();
            if (new FileInfo(args[3]).Length > 1024 * 1024) throw new InvalidDataException("Request exceeds 1 MiB.");
            SignalValidationRequest request = CoreJsonSerializer.Deserialize<SignalValidationRequest>(await File.ReadAllTextAsync(args[3], cancellationToken).ConfigureAwait(false));
            Validate(request);
            string root = Path.GetFullPath(args[5]);
            if (File.Exists(root) || Directory.Exists(root)) throw new ArgumentException("A new isolated output directory is required.");
            using JsonDocument report = await ReadReportAsync(request, cancellationToken).ConfigureAwait(false);
            SignalResearchPeriod[] originalPeriods = CoreJsonSerializer.Deserialize<SignalResearchPeriod[]>(report.RootElement.GetProperty("periods").GetRawText());
            if (request.Periods.Any(period => !originalPeriods.Contains(period)))
                throw new InvalidDataException("Requested periods are not in the hash-bound previously viewed report.");
            List<SignalResearchObservation> rows = await ReadRowsAsync(request, cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(root);
            Write(root, "request.json", request);
            Write(root, "predeclaration.json", new
            {
                Version = "stage-three-development-v1",
                request.ObservationsSha256,
                request.ReportSha256,
                EngineSha256 = EngineFileNames.ToDictionary(name => name, name =>
                {
                    using FileStream file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, name));
                    return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
                }, StringComparer.Ordinal),
                request.Costs,
                request.Symbols,
                request.Periods,
                request.ExperimentDays,
                EntryExitPolicies = EntryExitPolicyVersions,
                Factors = DirectionalFactorVersions,
                Estimand = "unlevered-price-equivalent-modeled-net-per-unique-opportunity;not-account-PnL",
                Funding = "each-scenario-explicit;zero-is-hypothetical-no-payment-not-observed-funding",
                Availability = "closed-bar-reference-inputs;original-availability-UNKNOWN;not-observed-publication",
                Precision = "descriptive-only-no-IID-significance;dependent-time-and-instrument-clusters",
                FreshOutOfSampleClaim = false,
                AutomaticExecutionAllowed = false
            });
            Write(root, "input-audit.json", new
            {
                SourceObservations = rows.Count,
                Unique = rows.Count(row => !row.Repeated),
                Repeated = rows.Count(row => row.Repeated),
                PreviousCells = report.RootElement.GetProperty("actualCells").GetInt32(),
                PreviousMetricCells = report.RootElement.GetProperty("cells").GetArrayLength(),
                BaselineInputsRewritten = false,
                NewConfirmationViewed = false
            });
            SignalResearchObservation[] selected = rows.Where(row => request.Symbols.Contains(row.Instrument)
                && request.Periods.Any(period => period.Name == row.Period)).ToArray();
            Write(root, "metrics.json", SignalValidationAnalysis.Cells(selected, request.Costs).ToArray());
            Write(root, "flow-diagnosis.json", SignalStageTwoAudit.Analyze(rows));
            WritePreviews(selected, request.Costs[0], root);
            await AnalyzeCoverageAsync(request, selected, root, cancellationToken).ConfigureAwait(false);
            await ComparePlansAsync(request, selected, root, cancellationToken).ConfigureAwait(false);
            timer.Stop(); process.Refresh();
            Write(root, "resources.json", new
            {
                WallMilliseconds = timer.Elapsed.TotalMilliseconds,
                CpuMilliseconds = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                PeakWorkingSetBytes = process.PeakWorkingSet64,
                OutputBytes = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length),
                NetworkBytes = 0,
                Mode = "offline-already-viewed-development;one-process;no-live-capacity-claim"
            });
            Write(root, "result.json", new
            {
                State = "DESCRIPTIVE_DEVELOPMENT_COMPLETE_CONFIRMATION_BLOCKED",
                SelectedObservations = selected.Length,
                ActualHistoricalNet = (decimal?)null,
                AccountPnl = (decimal?)null,
                QualifiedPublicationAllowed = false,
                NewConfirmationViewed = false,
                StatisticalImprovementEstablished = false,
                AutomaticExecutionAllowed = false
            });
            await output.WriteLineAsync($"validation-study: observations={rows.Count}; selected={selected.Length}; actual-net=UNKNOWN; confirmation=BLOCKED; execution=false").ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        { await error.WriteLineAsync("validation-study: cancelled; incomplete output is not complete evidence").ConfigureAwait(false); return 1; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException or ArithmeticException)
        { await error.WriteLineAsync("validation-study: " + exception.Message).ConfigureAwait(false); return 2; }
    }

    private static void Validate(SignalValidationRequest request)
    {
        if (request.Version != "signal-validation-development-v1" || request.MaximumObservations is < 1 or > 100_000
            || request.Symbols.Count is < 1 or > 5 || request.Symbols.Distinct(StringComparer.Ordinal).Count() != request.Symbols.Count
            || request.Symbols.Any(symbol => symbol.Length is < 2 or > 24 || symbol.Any(c => !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c)))
            || request.Costs.Count is < 1 or > 5 || request.Costs.Select(cost => cost.Version).Distinct(StringComparer.Ordinal).Count() != request.Costs.Count
            || request.Periods.Count is < 1 or > 7 || request.ExperimentDays.Count > 4)
            throw new ArgumentException("Bounded, explicit development request required.");
        foreach (SignalValidationCost cost in request.Costs) SignalValidationAnalysis.Validate(cost);
        foreach (SignalResearchPeriod period in request.Periods)
            if (period.ValidationStart.Offset != TimeSpan.Zero || period.OutOfSampleStart.Offset != TimeSpan.Zero
                || period.ValidationStart >= period.OutOfSampleStart) throw new ArgumentException("UTC development windows required.");
        foreach (DateOnly date in request.ExperimentDays)
            if (!request.Periods.Any(period => DateOnly.FromDateTime(period.ValidationStart.UtcDateTime) == date
                || DateOnly.FromDateTime(period.OutOfSampleStart.UtcDateTime) == date))
                throw new ArgumentException("Experiments are restricted to the declared already-viewed entry days.");
    }

    private static async Task<JsonDocument> ReadReportAsync(SignalValidationRequest request, CancellationToken token)
    {
        await using FileStream file = File.OpenRead(request.ReportPath);
        await VerifyAsync(file, request.ReportSha256, token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(file, cancellationToken: token).ConfigureAwait(false);
    }

    private static async Task<List<SignalResearchObservation>> ReadRowsAsync(SignalValidationRequest request, CancellationToken token)
    {
        await using FileStream file = File.OpenRead(request.ObservationsPath);
        await VerifyAsync(file, request.ObservationsSha256, token).ConfigureAwait(false);
        List<SignalResearchObservation> rows = [];
        await foreach (JsonElement element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(file, cancellationToken: token).ConfigureAwait(false))
        {
            if (rows.Count == request.MaximumObservations) throw new InvalidDataException("Observation budget exceeded; truncation is forbidden.");
            rows.Add(CoreJsonSerializer.Deserialize<SignalResearchObservation>(element.GetRawText()));
        }
        return rows;
    }

    private static async Task VerifyAsync(FileStream file, string hash, CancellationToken token)
    {
        if (file.Length > 128L * 1024 * 1024) throw new InvalidDataException("Saved input exceeds 128 MiB.");
        if (!Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Saved input SHA-256 changed.");
        file.Position = 0;
    }

    private static void Write<T>(string root, string name, T value) =>
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, name), CoreJsonSerializer.Serialize(value));
}
