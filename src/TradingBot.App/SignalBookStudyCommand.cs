using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public sealed record SignalBookStudyRequest(string Version, string Venue, string Symbol, DateOnly UtcDate,
    string ArchivePath, string ArchiveSha256, TimeSpan WindowDuration, TimeSpan ModeledAvailabilityLatency,
    int MaximumSamples, int TopN, decimal MidBandPriceDistance);

/// <summary>Bounded real archive replay, without claiming observed receive latency or cross-venue qualification.</summary>
public static class SignalBookStudyCommand
{
    public static int Run(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken = default)
    {
        if (args.Length != 6 || args[0] != "signal-only" || args[1] != "book-study" || args[2] != "--request" || args[4] != "--output")
        { error.WriteLine("Usage: signal-only book-study --request <bounded-book.json> --output <new-directory>"); return 2; }
        try
        {
            using Process process = Process.GetCurrentProcess();
            TimeSpan cpuStart = process.TotalProcessorTime;
            Stopwatch timer = Stopwatch.StartNew();
            if (new FileInfo(args[3]).Length > 1024 * 1024) throw new InvalidDataException("Book request exceeds 1 MiB.");
            SignalBookStudyRequest request = CoreJsonSerializer.Deserialize<SignalBookStudyRequest>(File.ReadAllText(args[3]));
            if (request.Version != "bybit-native-book-development-v1" || request.Venue != "bybit-linear"
                || request.TopN is < 1 or > 50 || request.MidBandPriceDistance <= 0m)
                throw new ArgumentException("Explicit isolated Bybit book-development request required.");
            string root = Path.GetFullPath(args[5]);
            if (Directory.Exists(root) || File.Exists(root)) throw new ArgumentException("New isolated book-study output required.");
            BybitBookArchiveCapture capture = BybitArchiveOrderBooks.Read(request.ArchivePath, request.Symbol, request.UtcDate,
                request.ArchiveSha256, request.WindowDuration, request.ModeledAvailabilityLatency, request.MaximumSamples, cancellationToken);
            Directory.CreateDirectory(root);
            Write("request.json", request);
            Write("dataset-manifest.json", capture.Manifest);
            Write("selected-capture.json", capture.Records);
            UtcTimestamp cut = new(capture.Manifest.SelectionEndExclusive.Value + request.ModeledAvailabilityLatency);
            LiquidityHistoryInput input = new(new(request.Symbol), capture.Records, new(cut, capture.Records[^1].StableSequence),
                "Bybit historical ob500; original receive availability UNKNOWN; modeled latency; native units; NOT Binance; continuity not proven");
            LiquidityHistoryAnalyticsConfiguration configuration = new("bybit-book-development-v1",
                new("bybit-native-depth-v1", request.WindowDuration, request.WindowDuration, request.WindowDuration,
                    request.TopN, request.MaximumSamples), request.MidBandPriceDistance, request.MaximumSamples);
            LiquidityHistoryAnalysisResult analysis = LiquidityHistoryAnalytics.Calculate(input, configuration);
            string json = CoreJsonSerializer.Serialize(analysis);
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "analysis.json"), json);
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
            SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, "heatmap.svg"), SignalLiquidityChartCommand.Render(analysis, hash));
            timer.Stop(); process.Refresh();
            Write("resources.json", new
            {
                WallMilliseconds = timer.Elapsed.TotalMilliseconds,
                CpuMilliseconds = (process.TotalProcessorTime - cpuStart).TotalMilliseconds,
                PeakWorkingSetBytes = process.PeakWorkingSet64,
                capture.Manifest.CompressedBytes,
                capture.Manifest.DecompressedBytes,
                capture.Manifest.RawRows,
                capture.Manifest.SelectedRows,
                SynchronizedBookSamples = analysis.Books.Count,
                OutputBytesAtMeasurement = Directory.EnumerateFiles(root).Sum(file => new FileInfo(file).Length),
                Profile = "one-venue-one-symbol-five-second-default-window;not-25-symbol-live-capacity"
            });
            Write("result.json", new
            {
                State = "OBSERVED_ARCHIVE_MODELED_AVAILABILITY_REPLAY",
                analysis.SourceState,
                analysis.Quality,
                AnalysisSha256 = hash,
                CrossVenueConfirmationAllowed = false,
                ActualHistoricalNet = (decimal?)null,
                AutomaticExecutionAllowed = false,
                OriginalReceiveAvailability = "UNKNOWN",
                ArchiveContinuityProven = false,
                MissingTrades = "No matching Bybit trade tape was loaded; trade-dependent features cannot qualify from book snapshots alone."
            });
            output.WriteLine($"book-study: venue=Bybit; archive-rows={capture.Manifest.RawRows}; selected={capture.Records.Count}; reconstructed={analysis.Books.Count}; state={analysis.SourceState}; original-availability=UNKNOWN; execution=false");
            return 0;
            void Write<T>(string name, T value) => SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, name), CoreJsonSerializer.Serialize(value));
        }
        catch (OperationCanceledException) { error.WriteLine("book-study: cancelled; incomplete study is not accepted"); return 1; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException
            or ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException)
        { error.WriteLine("book-study: " + exception.Message); return 2; }
    }
}
