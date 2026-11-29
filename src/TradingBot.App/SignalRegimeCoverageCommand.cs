using System.Security.Cryptography;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record SignalRegimeCoverageRequest(string Version, string FrozenStudyDirectory, string KlineArchiveDirectory,
    ImmutableValueList<string> Symbols, ImmutableValueList<string> Timeframes, ImmutableValueList<string> Periods, int MaximumCells);
public sealed record SignalRegimeCoverageCell(string Period, string Instrument, string Timeframe, string DatasetHash,
    int EvaluatedBars, int RangeBars, int LongestConsecutiveRangeBars, decimal? MedianRangeNormalizedWidth,
    ImmutableValueList<decimal> RangeNormalizedWidths, IReadOnlyDictionary<string, int> RegimeCounts);

public static class SignalRegimeCoverageCommand
{
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length != 6 || args[0] != "signal-only" || args[1] != "regime-coverage" || args[2] != "--request" || args[4] != "--output")
        { await error.WriteLineAsync("Usage: signal-only regime-coverage --request <frozen-coverage.json> --output <new-directory>").ConfigureAwait(false); return 2; }
        try
        {
            if (new FileInfo(args[3]).Length > 1024 * 1024) throw new InvalidDataException("Coverage request exceeds 1 MiB.");
            SignalRegimeCoverageRequest request = CoreJsonSerializer.Deserialize<SignalRegimeCoverageRequest>(await File.ReadAllTextAsync(args[3], cancellationToken).ConfigureAwait(false));
            if (request.Version != "expanded-frozen-regime-coverage-v1" || request.Symbols.Count is < 1 or > 2 || request.Timeframes.Count is < 1 or > 2
                || request.Timeframes.Any(timeframe => timeframe is not ("30m" or "1h")) || request.Periods.Count is < 1 or > 2
                || request.Periods.Any(period => period is not ("wide-range" or "narrow-range")) || request.MaximumCells is < 1 or > 8
                || request.Symbols.Count * request.Timeframes.Count * request.Periods.Count > request.MaximumCells)
                throw new ArgumentException("A bounded existing-window coverage declaration is required.");
            string root = Path.GetFullPath(args[5]);
            if (Directory.Exists(root) || File.Exists(root)) throw new ArgumentException("New isolated coverage directory required.");
            SignalRetrospectiveRequest original = CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(await File.ReadAllTextAsync(
                Path.Combine(request.FrozenStudyDirectory, "request.json"), cancellationToken).ConfigureAwait(false));
            Directory.CreateDirectory(root);
            Write(root, "predeclaration.json", new
            {
                Request = request,
                Method = "all-native-closes-from-original-validation-start-to-original-OOS-start-exclusive",
                OriginalRequestSha256 = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(request.FrozenStudyDirectory, "request.json"), cancellationToken).ConfigureAwait(false))).ToLowerInvariant(),
                Warmup = "all-prior-causal-closes-from-the-same-frozen-input;unchanged-Core-classifier-policy",
                original.Regime,
                FreshOutOfSampleClaim = false,
                StrategyReturnsRead = false,
                AutomaticExecutionAllowed = false
            });
            using SignalFrozenStudyReader reader = new(request.FrozenStudyDirectory, request.KlineArchiveDirectory);
            List<SignalRegimeCoverageCell> cells = [];
            List<object> exclusions = [];
            foreach (string periodName in request.Periods)
                foreach (string symbol in request.Symbols)
                    foreach (string timeframe in request.Timeframes)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        SignalResearchPeriod period = original.Periods.Single(item => item.Name == periodName);
                        try
                        {
                            SignalFrozenCell cell = await reader.ReadAsync(periodName, symbol, timeframe, cancellationToken).ConfigureAwait(false);
                            MarketStructureSeries series = new(cell.Input, cell.Configuration, false);
                            MarketRegimeSnapshot regime = MarketRegimeSnapshot.Initial(new(symbol), timeframe, original.Regime);
                            Dictionary<string, int> counts = new(StringComparer.Ordinal);
                            List<decimal> widths = [];
                            int evaluated = 0, run = 0, longest = 0;
                            foreach (ScreenerBar bar in cell.Input.SetupBars)
                            {
                                if (bar.ClosedValueAvailableAt.Value >= period.OutOfSampleStart) break;
                                long sequence = Math.Max(bar.StableSequence, cell.Input.HtfBars.Where(higher => higher.ClosedValueAvailableAt.Value <= bar.ClosedValueAvailableAt.Value)
                                    .Select(higher => higher.StableSequence).DefaultIfEmpty().Max());
                                MarketStructureEvidence structure = series.ObservedAt(new(bar.ClosedValueAvailableAt, sequence));
                                regime = MarketRegimeProjector.Apply(regime, structure, original.Regime).Snapshot;
                                if (bar.ClosedValueAvailableAt.Value < period.ValidationStart) continue;
                                evaluated++;
                                string key = regime.Confirmed.ToString();
                                counts[key] = counts.GetValueOrDefault(key) + 1;
                                if (regime.Confirmed == MarketRegime.Range)
                                {
                                    longest = Math.Max(longest, ++run);
                                    if (structure.NormalizedChannelWidth is { } width) widths.Add(width);
                                }
                                else run = 0;
                            }
                            decimal[] sorted = widths.Order().ToArray();
                            decimal? median = sorted.Length == 0 ? null : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2]
                                : sorted[sorted.Length / 2 - 1] / 2m + sorted[sorted.Length / 2] / 2m;
                            cells.Add(new(periodName, symbol, timeframe, cell.Manifest.DatasetContentHash, evaluated,
                                counts.GetValueOrDefault(nameof(MarketRegime.Range)), longest, median, new(widths), counts));
                        }
                        catch (Exception exception) when (exception is IOException or InvalidDataException)
                        { exclusions.Add(new { Period = periodName, Instrument = symbol, Timeframe = timeframe, Failure = exception.GetType().Name }); }
                    }
            Write(root, "report.json", new
            {
                Version = request.Version,
                Cells = cells,
                Exclusions = exclusions,
                FreshOutOfSampleClaim = false,
                RegimePolicyApproved = false,
                RepresentativeRegimeAcceptanceEstablished = false,
                AutomaticExecutionAllowed = false,
                Interpretation = "Contiguous six-day development windows extend the earlier one-day counts without choosing dates or tuning thresholds from returns. A manual wide/narrow name is not a causal regime label; normalized width is the existing Core ratio, not an approved broad-range threshold."
            });
            await output.WriteLineAsync($"regime-coverage: cells={cells.Count}; exclusions={exclusions.Count}; fresh-oos=false; execution=false").ConfigureAwait(false);
            return exclusions.Count == 0 ? 0 : 1;
        }
        catch (OperationCanceledException) { await error.WriteLineAsync("regime-coverage: cancelled; incomplete").ConfigureAwait(false); return 1; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or ArithmeticException)
        { await error.WriteLineAsync("regime-coverage: " + exception.Message).ConfigureAwait(false); return 2; }
    }
    private static void Write<T>(string root, string name, T value) => SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, name), CoreJsonSerializer.Serialize(value));
}
