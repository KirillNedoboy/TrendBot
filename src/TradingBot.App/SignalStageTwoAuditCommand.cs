using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.Core;

namespace TradingBot.App;

public static class SignalStageTwoAuditCommand
{
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length != 8 || args[0] != "signal-only" || args[1] != "quality-diagnose"
            || args[2] != "--observations" || args[4] != "--sha256" || args[6] != "--output"
            || args[5].Length != 64 || !args[5].All(char.IsAsciiHexDigit))
        {
            await error.WriteLineAsync("Usage: signal-only quality-diagnose --observations <saved.json> --sha256 <input-hash> --output <new-directory>").ConfigureAwait(false);
            return 2;
        }
        try
        {
            string destination = Path.GetFullPath(args[7]);
            if (Directory.Exists(destination) || File.Exists(destination)) throw new ArgumentException("A new isolated output directory is required.");
            await using FileStream source = new(args[3], FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (source.Length > 128L * 1024 * 1024) throw new InvalidDataException("Observation file exceeds 128 MiB audit bound.");
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
            if (!StringComparer.OrdinalIgnoreCase.Equals(hash, args[5])) throw new InvalidDataException("Observation source hash does not match the declared input.");
            source.Position = 0;
            List<SignalResearchObservation> records = [];
            await foreach (JsonElement element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(source, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (records.Count == 100_000) throw new InvalidDataException("Observation count exceeds the audit bound.");
                records.Add(CoreJsonSerializer.Deserialize<SignalResearchObservation>(element.GetRawText()));
            }
            SignalStageTwoAuditReport report = SignalStageTwoAudit.Analyze(records);
            Directory.CreateDirectory(destination);
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(destination, "input-manifest.json"), CoreJsonSerializer.Serialize(new
            {
                Version = "signal-stage-two-audit-input-v1",
                SourceFile = Path.GetFileName(args[3]),
                Sha256 = hash,
                SourceBytes = source.Length,
                report.Observations,
                PreviouslyViewedOutOfSample = true,
                AutomaticExecutionAllowed = false
            }));
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(destination, "audit.json"), CoreJsonSerializer.Serialize(report));
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(destination, "audit.md"), Markdown(report));
            await output.WriteLineAsync($"quality-diagnose: observations={report.Observations}; unique={report.Unique}; repeated={report.Repeated}; fresh-oos=false; execution=false").ConfigureAwait(false);
            return 0;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or ArgumentException or InvalidOperationException or OverflowException)
        {
            await error.WriteLineAsync("quality-diagnose: " + exception.Message).ConfigureAwait(false);
            return 2;
        }
    }

    private static string Markdown(SignalStageTwoAuditReport report)
    {
        StringBuilder text = new("# Saved-observation stage-two diagnostics\n\nPreviously viewed OOS; descriptive only. No new confirmation, economic edge or execution authorization.\n\n");
        text.AppendLine("| Trial | TF | Unique | Ordered geometry | Median setup-confirmation h | Median stop % | Median target % | Median gross R/R |");
        text.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|");
        foreach (SignalGeometryAudit row in report.Geometry.Where(row => row.Scope == "all" && row.Split == "oos"
            && (row.Trial.Contains("FlowAtr", StringComparison.Ordinal) || row.Trial.Contains("FlowStochastic", StringComparison.Ordinal))))
            text.AppendLine(CultureInfo.InvariantCulture, $"| {row.Trial} | {row.Timeframe} | {row.Unique} | {row.OrderedGeometry} | {N(row.MedianConfirmationHours)} | {N(row.MedianStopPercent)} | {N(row.MedianTargetPercent)} | {N(row.MedianGrossRewardRisk)} |");
        text.AppendLine("\nThe medians describe different selected cohorts. They do not establish a causal effect of filtering or confirmation delay. Full instrument/direction/regime/period metrics, exact-entry exit pairs and detector-key match coverage are in audit.json.\n");
        foreach (string limitation in report.Limitations) text.Append("- ").AppendLine(limitation);
        return text.ToString();
    }

    private static string N(decimal? value) => value?.ToString("0.####", CultureInfo.InvariantCulture) ?? "UNKNOWN";
}
