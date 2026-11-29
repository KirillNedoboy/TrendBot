using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public sealed record SignalMarketStudyRequest(string Version, string Symbol, DateOnly UtcDate, UtcTimestamp DecisionAt,
    TimeSpan ModeledHistoricalLatency, string QuantityInterpretation, BinanceArchiveTradesOptions ArchiveBounds,
    MarketVolumeAnalyticsConfiguration Volume, string ObservationsPath, string ObservationsSha256,
    ImmutableValueList<string> EntryVersions, ImmutableValueList<string> SetupTimeframes, int MaximumCandidates,
    string? SavedDecisionPath, string? SavedDecisionSha256, string? FrozenStudyDirectory, string? KlineArchiveDirectory,
    string? ExistingTradeArchiveDirectory = null);
public sealed record SignalFeatureAblation(string Version, string EntryVersion, string Timeframe,
    int SourceOpportunities, int CoveredOpportunities, int Accepted, int Rejected, int Unknown,
    SignalResearchMetrics CoveredControl, SignalResearchMetrics AcceptedSample);

/// <summary>One isolated public-archive development study. No private client, outbox or execution composition.</summary>
public static partial class SignalMarketStudyCommand
{
    private static readonly string[] MissingEconomicInputs = ["observed-original-latency", "point-in-time-base-unit/rules-binding",
        "historical-synchronized-book", "observed-fee-tier/fills/funding/account-allocation", "independent-confirmation-criteria-and-data"];
    private sealed record FeatureValue(AnalyticsQualityStatus Status, int Count, decimal? Cvd, decimal? Rolling,
        decimal? Vwap, decimal? Val, decimal? Vah, decimal? LastCompleteFootprintDelta);

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        HttpClient? publicArchiveClient = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length != 6 || args[0] != "signal-only" || args[1] != "market-study"
            || args[2] != "--request" || args[4] != "--output")
        { await error.WriteLineAsync("Usage: signal-only market-study --request <research.json> --output <new-directory>").ConfigureAwait(false); return 2; }
        try
        {
            if (new FileInfo(args[3]).Length > 1024 * 1024) throw new InvalidDataException("Study request exceeds 1 MiB.");
            SignalMarketStudyRequest request = CoreJsonSerializer.Deserialize<SignalMarketStudyRequest>(await File.ReadAllTextAsync(args[3], cancellationToken).ConfigureAwait(false));
            Validate(request);
            string root = Path.GetFullPath(args[5]);
            if (Directory.Exists(root) || File.Exists(root)) throw new ArgumentException("A new isolated study directory is required.");
            using Process process = Process.GetCurrentProcess();
            TimeSpan cpuBefore = process.TotalProcessorTime;
            Stopwatch timer = Stopwatch.StartNew();
            List<SignalResearchObservation> sourceRows = await ReadObservationsAsync(request, cancellationToken).ConfigureAwait(false);
            SignalQualityDecision? saved = ReadSavedDecision(request);
            Directory.CreateDirectory(root);
            Write(root, "request.json", request);
            ILookup<(string Trial, string SetupTimeframe), SignalResearchObservation> declaredCohorts =
                sourceRows.ToLookup(row => (row.Trial, row.SetupTimeframe));
            Write(root, "trial-coverage.json", request.EntryVersions.SelectMany(entry => request.SetupTimeframes.Select(timeframe => new
            {
                EntryVersion = entry,
                Timeframe = timeframe,
                SourceOpportunities = declaredCohorts[(entry, timeframe)].Count(),
                State = declaredCohorts[(entry, timeframe)].Any() ? "OBSERVED_DEVELOPMENT_OPPORTUNITIES" : "NO_OBSERVED_OPPORTUNITY",
                AutomaticExecutionAllowed = false
            })).ToArray());
            Write(root, "predeclaration.json", new
            {
                Version = "public-trade-development-ablation-v1",
                request.ObservationsSha256,
                request.EntryVersions,
                request.Symbol,
                request.UtcDate,
                request.ModeledHistoricalLatency,
                request.QuantityInterpretation,
                FeatureVersions = FeatureVersions,
                OutcomeVersion = "ohlc-reference-FixedTarget-v1",
                Availability = "retrospective-modeled-event-time-plus-declared-latency;original-receipt-UNKNOWN",
                Estimand = "same-entry/same-exit-feature-conditioned-reference-returns-on-common-covered-cohort",
                Split = "development-previously-viewed-validation-and-OOS",
                FreshOutOfSampleClaim = false,
                Selection = "all-declared-nonrepeated-symbol/day-opportunities;fail-if-candidate-bound-exceeded",
                Multiplicity = "report-every-single-feature-and-negative-result;no-combined-filter-or-promotion",
                AutomaticExecutionAllowed = false
            });
            using SocketsHttpHandler? handler = publicArchiveClient is null ? new() { AllowAutoRedirect = false, MaxConnectionsPerServer = 1 } : null;
            using HttpClient? ownedClient = handler is null ? null : new(handler) { Timeout = request.ArchiveBounds.HttpDeadline };
            HttpClient client = publicArchiveClient ?? ownedClient!;
            BinanceArchiveTradesCapture capture = request.ExistingTradeArchiveDirectory is null
                ? await BinanceArchiveTrades.CaptureAsync(client, Path.Combine(root, "raw"),
                    request.Symbol, request.UtcDate, request.ArchiveBounds, cancellationToken).ConfigureAwait(false)
                : await BinanceArchiveTrades.ReadCachedAsync(request.ExistingTradeArchiveDirectory,
                    request.Symbol, request.UtcDate, request.ArchiveBounds, cancellationToken).ConfigureAwait(false);
            Write(root, "archive-manifest.json", capture.Manifest);
            Write(root, "source-diagnostics.json", capture.Diagnostics);
            if (capture.Manifest.State != BinanceArchiveTradesCacheState.Verified)
            {
                Write(root, "result.json", new { State = "BLOCKED-public-archive-unavailable", ArchiveState = capture.Manifest.State, AutomaticExecutionAllowed = false });
                await output.WriteLineAsync("market-study: archive unavailable; no analytical or execution readiness").ConfigureAwait(false);
                return 1;
            }
            if (capture.Diagnostics.Any(item => item.Code == PublicCaptureDiagnosticCode.Conflict))
                throw new InvalidDataException("Conflicting aggregate-trade identities cannot supply analytical evidence.");
            FreezeProtocol(request, capture, root);
            ImmutableValueList<CaptureEnvelope> records = ConvertTrades(capture, request);
            CausalEventCursor cut = new(request.DecisionAt, records.Count == 0 ? 0 : records[^1].StableSequence);
            MarketVolumeAnalysisResult volume = MarketVolumeAnalytics.Calculate(VolumeInput(request, records, cut), request.Volume);
            Write(root, "volume-evidence.json", volume);
            SignalMarketVolumeChartEvidence chart = new(new(request.Symbol), request.DecisionAt, capture.Manifest.Sha256!,
                "modeled historical availability; native source quantities, not verified base/notional", volume);
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "chart.svg"), SignalMarketVolumeChartRenderer.Render(chart, new(true, true, true, true), saved));
            List<SignalFeatureAblation> ablations = AnalyzeFeatures(sourceRows, records, request, cancellationToken);
            Write(root, "ablations.json", ablations);
            ImmutableValueList<SignalEntryExitExperimentRow> entryExits = await SignalEntryExitExperiment.RunAsync(request, sourceRows, root, cancellationToken).ConfigureAwait(false);
            Write(root, "entry-exit-experiments.json", entryExits);
            ReconcileDirectionalVolume(request, capture, root);
            timer.Stop();
            process.Refresh();
            Write(root, "resources.json", new
            {
                WallMilliseconds = timer.Elapsed.TotalMilliseconds,
                CpuMilliseconds = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds,
                PeakWorkingSetBytes = process.PeakWorkingSet64,
                CurrentWorkingSetBytes = process.WorkingSet64,
                capture.Manifest.CompressedBytes,
                capture.Manifest.DecompressedBytes,
                capture.Manifest.RawRowCount,
                capture.Manifest.NormalizedRowCount,
                OutputBytesAtMeasurement = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length),
                Profile = "one-symbol-one-UTC-day;single-download;bounded-inputs;not-25-symbol-capacity-proof"
            });
            Write(root, "result.json", new
            {
                State = "DESCRIPTIVE_DEVELOPMENT_COMPLETE",
                capture.Manifest.Sha256,
                SourceRows = sourceRows.Count,
                CoveredCandidates = ablations.Select(row => row.CoveredOpportunities).DefaultIfEmpty().Max(),
                volume.Quality,
                ActualHistoricalNet = (decimal?)null,
                ActualHistoricalAccountDrawdown = (decimal?)null,
                QualifiedPublicationAllowed = false,
                EconomicEdgeEstablished = false,
                AutomaticExecutionAllowed = false,
                Missing = MissingEconomicInputs
            });
            await output.WriteLineAsync($"market-study: trades={capture.Trades.Count}; candidates={sourceRows.Count}; ablations={ablations.Count}; historical-net=UNKNOWN; execution=false").ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        { await error.WriteLineAsync("market-study: cancelled or public deadline expired; incomplete output is not accepted").ConfigureAwait(false); return 1; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or HttpRequestException or JsonException or ArgumentException
            or InvalidOperationException or OverflowException or FormatException)
        { await error.WriteLineAsync("market-study: " + exception.Message).ConfigureAwait(false); return 2; }
    }

    private static readonly string[] FeatureVersions = ["utc-anchor-cvd-sign-v1", "rolling-cvd-sign-v1", "trade-vwap-side-v1", "value-area-break-side-v1", "last-complete-footprint-delta-v1"];

    private static List<SignalFeatureAblation> AnalyzeFeatures(List<SignalResearchObservation> source,
        ImmutableValueList<CaptureEnvelope> records, SignalMarketStudyRequest request, CancellationToken cancellationToken)
    {
        Dictionary<string, FeatureValue> cache = new(StringComparer.Ordinal);
        List<(SignalResearchObservation Row, FeatureValue Feature)> covered = [];
        foreach (SignalResearchObservation row in source)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string key = row.ConfirmedAt.Value.ToString("O", CultureInfo.InvariantCulture);
            if (!cache.TryGetValue(key, out FeatureValue? feature))
            {
                MarketVolumeAnalysisResult calculated = MarketVolumeAnalytics.Calculate(
                    VolumeInput(request, records, new(row.ConfirmedAt, records.Count)), request.Volume);
                feature = Summarize(calculated, row.ConfirmedAt);
                cache.Add(key, feature);
            }
            if (feature.Count != 0) covered.Add((row, feature));
        }
        List<SignalFeatureAblation> result = [];
        foreach (var group in source.GroupBy(row => (row.Trial, row.SetupTimeframe)).OrderBy(group => group.Key.Trial, StringComparer.Ordinal)
            .ThenBy(group => group.Key.SetupTimeframe, StringComparer.Ordinal))
        {
            var common = covered.Where(item => item.Row.Trial == group.Key.Trial && item.Row.SetupTimeframe == group.Key.SetupTimeframe).ToArray();
            foreach (string version in FeatureVersions)
            {
                List<SignalResearchObservation> accepted = [];
                int unknown = 0, rejected = 0;
                foreach (var item in common)
                {
                    bool? admit = Classify(version, item.Row, item.Feature);
                    if (admit is true) accepted.Add(item.Row);
                    else if (admit is false) rejected++;
                    else unknown++;
                }
                result.Add(new(version, group.Key.Trial, group.Key.SetupTimeframe, group.Count(), common.Length,
                    accepted.Count, rejected, unknown, SignalRetrospectiveReport.Calculate(common.Select(item => item.Row).ToArray(), "ohlc-reference-FixedTarget-v1"),
                    SignalRetrospectiveReport.Calculate(accepted, "ohlc-reference-FixedTarget-v1")));
            }
        }
        return result;
    }

    private static bool? Classify(string version, SignalResearchObservation row, FeatureValue feature)
    {
        decimal sign = row.Direction == Direction.Long ? 1m : -1m;
        if (feature.Status != AnalyticsQualityStatus.Ready) return null;
        return version switch
        {
            "utc-anchor-cvd-sign-v1" => feature.Cvd is { } cvd ? sign * cvd > 0m : null,
            "rolling-cvd-sign-v1" => feature.Rolling is { } rolling ? sign * rolling > 0m : null,
            "trade-vwap-side-v1" => feature.Vwap is { } vwap ? sign * (row.EntryReference - vwap) > 0m : null,
            "value-area-break-side-v1" => row.Direction == Direction.Long
                ? feature.Vah is { } high ? row.EntryReference > high : null
                : feature.Val is { } low ? row.EntryReference < low : null,
            "last-complete-footprint-delta-v1" => feature.LastCompleteFootprintDelta is { } delta ? sign * delta > 0m : null,
            _ => throw new ArgumentException("Unknown registered feature version.", nameof(version))
        };
    }

    private static FeatureValue Summarize(MarketVolumeAnalysisResult feature, UtcTimestamp cut)
    {
        MarketFootprintRow[] eligible = feature.Footprint.Where(item => item.CandleEndExclusive.Value <= cut.Value).ToArray();
        DateTimeOffset? latest = eligible.Length == 0 ? null : eligible.Max(item => item.CandleStart.Value);
        decimal? delta = latest is null ? null : eligible.Where(item => item.CandleStart.Value == latest).Sum(item => item.Bin.Delta);
        return new(feature.Quality.Status, feature.ObservedTradeCount, feature.CumulativeVolumeDelta, feature.RollingCvd,
            feature.AnchoredVwap, feature.Val, feature.Vah, delta);
    }

    private static ImmutableValueList<CaptureEnvelope> ConvertTrades(BinanceArchiveTradesCapture capture, SignalMarketStudyRequest request)
    {
        List<CaptureEnvelope> rows = new(capture.Trades.Count);
        foreach (BinanceNormalizedAggregateTrade row in capture.Trades)
        {
            UtcTimestamp time = new(DateTimeOffset.FromUnixTimeMilliseconds(row.TradeTimeMilliseconds));
            UtcTimestamp available = new(time.Value + request.ModeledHistoricalLatency);
            Trade trade = new("archive-aggregate:" + row.AggregateTradeId.ToString(CultureInfo.InvariantCulture), new(request.Symbol), time,
                new(row.Price), new(row.Quantity), row.IsBuyerMaker ? TradeSide.Sell : TradeSide.Buy);
            rows.Add(new(1, "isolated-public-trades:" + request.Symbol, rows.Count + 1L, rows.Count + 1L,
                CaptureRecordKind.Trade, trade, null, time, available, available, time,
                new CaptureProvenance("official-binance-vision", "aggTrades", null, trade.EventId, null,
                    new ImmutableValueList<string>(["modeled-historical-availability", "native-quantity-unit-unbound"]), null, row.AggregateTradeId)));
        }
        return new(rows);
    }

    internal static async Task<List<SignalResearchObservation>> ReadObservationsAsync(SignalMarketStudyRequest request, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(request.ObservationsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 128L * 1024 * 1024) throw new InvalidDataException("Source observations exceed 128 MiB.");
        string hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
        if (hash != request.ObservationsSha256) throw new InvalidDataException("Previously viewed observation hash changed.");
        stream.Position = 0;
        DateTimeOffset start = new(request.UtcDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        List<SignalResearchObservation> result = [];
        int count = 0;
        await foreach (JsonElement element in JsonSerializer.DeserializeAsyncEnumerable<JsonElement>(stream, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (++count > 100_000) throw new InvalidDataException("Source observation count exceeds its bound.");
            SignalResearchObservation row = CoreJsonSerializer.Deserialize<SignalResearchObservation>(element.GetRawText());
            if (row.Repeated || row.Instrument != request.Symbol || !request.EntryVersions.Contains(row.Trial)
                || !request.SetupTimeframes.Contains(row.SetupTimeframe) || row.ConfirmedAt.Value <= start || row.ConfirmedAt.Value >= start.AddDays(1)) continue;
            if (result.Count == request.MaximumCandidates) throw new InvalidDataException("Candidate bound exceeded; no truncated sample is accepted.");
            result.Add(row);
        }
        return result;
    }

    private static SignalQualityDecision? ReadSavedDecision(SignalMarketStudyRequest request)
    {
        if (request.SavedDecisionPath is null) return null;
        using FileStream stream = new(request.SavedDecisionPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("Saved Core decision exceeds 8 MiB.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (!StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexString(SHA256.HashData(bytes)), request.SavedDecisionSha256))
            throw new InvalidDataException("Saved Core decision hash changed.");
        SignalQualityDecision decision = CoreJsonSerializer.Deserialize<SignalQualityDecision>(System.Text.Encoding.UTF8.GetString(bytes));
        if (decision.Evidence.Baseline.Identity.InstrumentId.Value != request.Symbol || decision.Evidence.Baseline.DecisionAt != request.DecisionAt)
            throw new InvalidDataException("Saved Core decision does not match the requested public cut.");
        return decision;
    }

    internal static void Validate(SignalMarketStudyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Symbol);
        ArgumentNullException.ThrowIfNull(request.DecisionAt);
        ArgumentNullException.ThrowIfNull(request.ArchiveBounds);
        ArgumentNullException.ThrowIfNull(request.Volume);
        ArgumentNullException.ThrowIfNull(request.EntryVersions);
        ArgumentNullException.ThrowIfNull(request.SetupTimeframes);
        ArgumentNullException.ThrowIfNull(request.ObservationsSha256);
        if (request.Version != "market-volume-development-v1" || request.Symbol.Length is < 2 or > 24
            || request.Symbol.Any(c => !char.IsAsciiLetterUpper(c) && !char.IsAsciiDigit(c))
            || DateOnly.FromDateTime(request.DecisionAt.Value.UtcDateTime) != request.UtcDate
            || request.ModeledHistoricalLatency < TimeSpan.Zero || request.ModeledHistoricalLatency > TimeSpan.FromSeconds(5)
            || request.QuantityInterpretation != "native-source-quantity-not-observed-base-or-notional"
            || request.MaximumCandidates is < 1 or > 100 || request.ArchiveBounds.MaxRows > 500_000
            || request.ArchiveBounds.MaxCompressedBytes > 32 * 1024 * 1024 || request.ArchiveBounds.MaxDecompressedBytes > 128L * 1024 * 1024
            || request.Volume.MaximumInputRecords < request.ArchiveBounds.MaxRows || request.EntryVersions.Count is < 1 or > 30
            || request.SetupTimeframes.Count is < 1 or > 3 || request.SetupTimeframes.Any(timeframe => timeframe is not ("15m" or "30m" or "1h"))
            || (request.FrozenStudyDirectory is null) != (request.KlineArchiveDirectory is null)
            || request.ObservationsSha256.Length != 64 || !request.ObservationsSha256.All(char.IsAsciiHexDigit)
            || (request.SavedDecisionPath is null) != (request.SavedDecisionSha256 is null))
            throw new ArgumentException("Explicit bounded public development-study configuration required.", nameof(request));
    }

    private static MarketVolumeInput VolumeInput(SignalMarketStudyRequest request, ImmutableValueList<CaptureEnvelope> records, CausalEventCursor cut)
    {
        DateTimeOffset start = new(request.UtcDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        return new(new(request.Symbol), records, cut, null,
            "verified-official-archive-contents;modeled-availability;native-quantity-unit-unbound",
            coverageStart: new(start), coverageEndExclusive: new(start.AddDays(1)));
    }

    private static void Write<T>(string root, string name, T value) => SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, name), CoreJsonSerializer.Serialize(value));
}
