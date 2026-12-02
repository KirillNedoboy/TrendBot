using System.Diagnostics;
using System.Security.Cryptography;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

public sealed record BoberResearchCell(string Symbol, string Period, string Timeframe, string DatasetHash,
    ImmutableValueList<ScreenerBar> Bars, ImmutableValueList<BoberResearchPoint> Features,
    ImmutableValueList<BoberExitResearchPoint> ExitFeatures, ImmutableValueList<ResearchReversal> ExitEvents);
public sealed record BoberExitExperiment(string OpportunityId, string Trial, string Symbol, string Period,
    string Timeframe, Direction Direction, decimal InitialStop, string Policy, ResearchReversal? Reversal,
    ResearchHoldingOutcome Outcome, ImmutableValueList<decimal?> ModeledNetByScenario);
public sealed record BoberChannelAdmission(string OpportunityId, string Trial, string Timeframe, string Variant,
    MarketRegime ExistingRegime, bool? DirectionAligned, ResearchHoldingOutcome? ControlOutcome,
    ImmutableValueList<decimal?> ModeledNetByScenario);

/// <summary>Offline, finite, already-viewed development only. No runtime policy, first-view journal or transport mutation.</summary>
public static class BoberResearchStudyCommand
{
    private static readonly string[] Variants = ["B-EMA14-ATR8", "C-KalmanEMA14-ATR8", "D-EMA14-MTR8",
        "E-KalmanEMA14-MTR8", "F-EMA30-ATR8", "G-EMA30-MTR8"];
    private static readonly string[] ExitPolicies = ["obv-cross", "obv-cross-di", "pivot-hl2", "pivot-structural", "kemad-reversal"];
    private static readonly string[] Symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
    private const string ViewedHash = "33de57242f8f86b2e3582e3afdbae18b123c0d12561631c3847fa1c11eda76a6";

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        if (args.Length != 6 || args[0] != "signal-only" || args[1] != "bober-study"
            || args[2] != "--request" || args[4] != "--output")
        { await error.WriteLineAsync("Usage: signal-only bober-study --request <viewed-development.json> --output <new-directory>").ConfigureAwait(false); return 2; }
        try
        {
            Stopwatch watch = Stopwatch.StartNew();
            SignalValidationRequest request = CoreJsonSerializer.Deserialize<SignalValidationRequest>(File.ReadAllText(args[3]));
            if (request.Version != "bober-development-v1" || request.ObservationsSha256 != ViewedHash
                || request.Symbols.Count != 5 || !request.Symbols.SequenceEqual(Symbols)
                || request.Periods.Count != 7 || request.MaximumObservations is <= 0 or > 100_000
                || request.Costs.Count != 3 || Directory.Exists(args[5]))
                throw new ArgumentException("The fixed bounded viewed-development request and a fresh output path are required.");
            foreach (SignalValidationCost cost in request.Costs) SignalValidationAnalysis.Validate(cost);
            FileInfo file = new(request.ObservationsPath);
            if (file.Length > 128 * 1024 * 1024) throw new InvalidDataException("Observation budget exceeded.");
            byte[] bytes = await File.ReadAllBytesAsync(file.FullName, cancellationToken).ConfigureAwait(false);
            if (Hash(bytes) != ViewedHash) throw new InvalidDataException("Viewed observation hash changed.");
            SignalResearchObservation[] observations = CoreJsonSerializer.Deserialize<SignalResearchObservation[]>(System.Text.Encoding.UTF8.GetString(bytes));
            if (observations.Length > request.MaximumObservations) throw new InvalidDataException("Observation count budget exceeded.");
            using System.Text.Json.JsonDocument protectedInputs = System.Text.Json.JsonDocument.Parse(
                File.ReadAllText("artifacts/signal-stage-three/input-inventory.json"));
            Directory.CreateDirectory(args[5]);
            string directory = args[5];
            Write("predeclaration.json", new
            {
                version = "bober-budget-v1",
                features = BoberResearchAccumulator.Version,
                request,
                variants = Variants,
                exits = ExitPolicies,
                baseline = "A-existing-saved-MarketRegime-at-identical-opportunity-cut",
                seed = 20261202,
                maxCells = 105,
                maximumWallSeconds = 180,
                maximumWorkingSetBytes = 1610612736,
                maximumOutputBytes = 67108864,
                equalWidthMultipliers = new { upper = 2.0m, lower = 2.7m },
                lagMatchedEma = 30,
                whipsaw = "opposite-direction-return-within-3-native-bars;descriptive-not-false-signal-proof",
                benchmark = "saved-causal-MarketStructure/Regime-at-opportunity;future-return-labels-only-for-offline-diagnostics",
                pivotTies = "strict-extrema-only;plateau-parity-unknown",
                obv = BoberExitResearch.Version,
                latency = "zero-additional-latency-next-native-open-reference-not-fill",
                tickRounding = "UNMODELED-no-PIT-ticks",
                funding = "hypothetical-no-payment-scenarios;actual-required-funding-UNKNOWN",
                newConfirmationViewed = false,
                productionPromotionAllowed = false,
                engine = new[]
                {
                    typeof(BoberResearchStudyCommand).Assembly.Location,
                    typeof(BoberResearchAccumulator).Assembly.Location,
                    typeof(SignalHoldingOutcomeObserver).Assembly.Location,
                    typeof(TradingBot.Infrastructure.SqliteSignalJournalStore).Assembly.Location,
                    typeof(TradingBot.Exchange.Binance.BinancePublicRestClient).Assembly.Location
                }
                    .Select(path => new { file = Path.GetFileName(path), sha256 = Hash(File.ReadAllBytes(path)) })
            });
            Write("precision-samples.json", observations.Where(row => !row.Repeated && Symbols.Contains(row.Instrument)).Select(row => new
            {
                row.Period,
                row.Instrument,
                timeframe = row.SetupTimeframe,
                row.Trial,
                row.OpportunityId,
                row.DetectedAt,
                row.ConfirmedAt,
                row.GeometryState,
                outcomes = row.HoldingOutcomes.Select(holding => new
                {
                    exit = holding.PolicyVersion,
                    holding.State,
                    holding.EnteredAt,
                    holding.ExitedAt,
                    holding.GrossPriceReturnPercent,
                    holding.MaximumFavorablePercent,
                    holding.DurationHours,
                    modeledNet = request.Costs.Select(cost => SignalValidationAnalysis.ModeledNet(row.Direction, holding.GrossPriceReturnPercent, cost))
                })
            }));
            using SignalFrozenStudyReader reader = new(request.FrozenStudyDirectory, request.KlineArchiveDirectory);
            List<object> coverage = [], metrics = [];
            List<BoberExitExperiment> exits = [];
            List<BoberChannelAdmission> admissions = [];
            HashSet<string> charts = new(StringComparer.Ordinal);
            foreach (string symbol in request.Symbols)
                foreach (SignalResearchPeriod period in request.Periods)
                    foreach (string timeframe in new[] { "15m", "30m", "1h" })
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (watch.Elapsed.TotalSeconds > 180 || Process.GetCurrentProcess().WorkingSet64 > 1610612736)
                            throw new InvalidOperationException("Finite research resource budget exceeded.");
                        string frozenPath = Path.Combine(request.FrozenStudyDirectory, "frozen", period.Name, symbol, timeframe);
                        if (!File.Exists(Path.Combine(frozenPath, "replay.json")))
                        { coverage.Add(new { symbol, period = period.Name, timeframe, state = "MISSING_ORIGINAL_FROZEN_CELL" }); continue; }
                        string viewPath = Path.Combine(frozenPath, "oos-view.json");
                        string relativeView = Path.GetRelativePath(Environment.CurrentDirectory, viewPath).Replace('\\', '/');
                        if (!protectedInputs.RootElement.GetProperty("files").TryGetProperty(relativeView, out var protectedView)
                            || !File.Exists(viewPath) || Hash(File.ReadAllBytes(viewPath)) != protectedView.GetProperty("sha256").GetString())
                            throw new InvalidDataException("Only the original protected development first views may be used.");
                        SignalFrozenCell cell = await reader.ReadAsync(period.Name, symbol, timeframe, cancellationToken).ConfigureAwait(false);
                        ImmutableValueList<ScreenerBar> bars = cell.Input.SetupBars;
                        BoberResearchAccumulator stream = new(new(symbol), timeframe);
                        BoberResearchPoint[] features = bars.Select(bar => stream.Apply(bar, new(bar.ClosedValueAvailableAt, bar.StableSequence))).ToArray();
                        long maxSequence = cell.Input.SetupBars.Concat(cell.Input.HtfBars).Max(bar => bar.StableSequence);
                        UtcTimestamp lastTime = cell.Input.SetupBars.Concat(cell.Input.HtfBars).MaxBy(bar => bar.ClosedValueAvailableAt.Value)!.ClosedValueAvailableAt;
                        PriceContextStructureTimeline timeline = PriceContextFeatureCalculator.CalculateStructureTimeline(cell.Input,
                            new(lastTime, maxSequence), cell.Configuration, false);
                        ImmutableValueList<BoberExitResearchPoint> exitFeatures = BoberExitResearch.Calculate(bars, timeline.Pivots);
                        SignalResearchObservation[] rows = observations.Where(row => row.Instrument == symbol && row.Period == period.Name
                            && row.SetupTimeframe == timeframe && !row.Repeated).ToArray();
                        HashSet<DateOnly> days = [DateOnly.FromDateTime(period.ValidationStart.UtcDateTime), DateOnly.FromDateTime(period.OutOfSampleStart.UtcDateTime)];
                        int[] entryIndices = Enumerable.Range(0, bars.Count).Where(i => days.Contains(DateOnly.FromDateTime(bars[i].CloseTime.Value.UtcDateTime))).ToArray();
                        coverage.Add(new
                        {
                            symbol,
                            period = period.Name,
                            timeframe,
                            state = "VIEWED_DEVELOPMENT",
                            bars = bars.Count,
                            entryBars = entryIndices.Length,
                            cell.Manifest.DatasetContentHash,
                            gapResets = features.Count(point => point.GapReset),
                            pivotTieBars = exitFeatures.Count(point => point.PivotTieAmbiguous),
                            opportunities = rows.Length
                        });
                        for (int variant = 0; variant < Variants.Length; variant++)
                        {
                            int flips = 0, whipsaws = 0, lastFlip = -1, run = 0;
                            List<int> durations = [];
                            ResearchChannelDirection previous = ResearchChannelDirection.Neutral;
                            List<decimal> widths = [], shocks = [];
                            int ready = 0;
                            int lastObserved = -1;
                            foreach (int index in entryIndices)
                            {
                                if (lastObserved >= 0 && index != lastObserved + 1)
                                { if (run > 0) durations.Add(run); run = 0; lastFlip = -1; previous = ResearchChannelDirection.Neutral; }
                                lastObserved = index;
                                ResearchChannelValue? channel = Channel(features[index], variant);
                                if (channel is null) continue;
                                ready++; widths.Add(channel.Upper - channel.Lower);
                                if (features[index].CurrentTrPriorMtr is { } shock) shocks.Add(shock);
                                if (previous != channel.Direction)
                                {
                                    if (previous != ResearchChannelDirection.Neutral && channel.Direction != ResearchChannelDirection.Neutral)
                                    { flips++; if (lastFlip >= 0 && index - lastFlip <= 3) whipsaws++; lastFlip = index; }
                                    if (run > 0) durations.Add(run);
                                    run = 0;
                                }
                                previous = channel.Direction; run++;
                            }
                            if (run > 0) durations.Add(run);
                            metrics.Add(new
                            {
                                symbol,
                                period = period.Name,
                                timeframe,
                                variant = Variants[variant],
                                entryBars = entryIndices.Length,
                                ready,
                                unknown = entryIndices.Length - ready,
                                flips,
                                shortReturnFlips = whipsaws,
                                meanStateBars = durations.Count == 0 ? (decimal?)null : (decimal)durations.Average(),
                                meanPriceUnitWidth = widths.Count == 0 ? (decimal?)null : widths.Average(),
                                meanTrPriorMtr = shocks.Count == 0 ? (decimal?)null : shocks.Average(),
                                transitionDelay = "INCONCLUSIVE-no-independent-transition-label",
                                causalEffect = "not-identified-by-flip-count"
                            });
                        }
                        foreach (SignalResearchObservation row in rows.Where(row => row.Family is SetupType.DonchianFlowBreakout or SetupType.FailedBreakoutReclaim))
                        {
                            int cut = -1;
                            for (int i = 0; i < bars.Count && bars[i].ClosedValueAvailableAt.Value <= row.ConfirmedAt.Value; i++) cut = i;
                            ResearchHoldingOutcome? control = row.HoldingOutcomes.SingleOrDefault(outcome => outcome.PolicyVersion == "ohlc-reference-FixedTarget-v1");
                            for (int v = 0; v < Variants.Length; v++)
                            {
                                ResearchChannelValue? channel = cut < 0 ? null : Channel(features[cut], v);
                                bool? aligned = channel is null || channel.Direction == ResearchChannelDirection.Neutral ? null
                                    : channel.Direction == (row.Direction == Direction.Long ? ResearchChannelDirection.Bullish : ResearchChannelDirection.Bearish);
                                admissions.Add(new(row.OpportunityId, row.Trial, timeframe, Variants[v], row.Regime, aligned, control,
                                    new(request.Costs.Select(cost => SignalValidationAnalysis.ModeledNet(row.Direction, control?.GrossPriceReturnPercent, cost)))));
                            }
                            if (row.Family != SetupType.DonchianFlowBreakout || timeframe == "15m" || row.StopLoss is not { } stop) continue;
                            foreach (string policy in ExitPolicies)
                            {
                                ResearchReversal? reversal = null;
                                for (int i = Math.Max(1, cut + 1); i < bars.Count; i++)
                                {
                                    if (!Reverses(policy, row.Direction, features[i - 1], features[i], exitFeatures[i - 1], exitFeatures[i])) continue;
                                    reversal = new(bars[i].Bar.EventId, bars[i].ClosedValueAvailableAt, bars[i].StableSequence); break;
                                }
                                ResearchHoldingPolicy holding = new("bober-" + policy + "-reference-v1", ResearchHoldingExit.Reverse55,
                                    timeframe == "30m" ? TimeSpan.FromHours(48) : TimeSpan.FromHours(96), 0.5m, null);
                                ResearchHoldingOutcome outcome = SignalHoldingOutcomeObserver.ObserveCausalReversal(row.Direction,
                                    row.ConfirmedAt, stop, bars, holding, reversal);
                                exits.Add(new(row.OpportunityId, row.Trial, symbol, period.Name, timeframe, row.Direction, stop, policy,
                                    reversal, outcome, new(request.Costs.Select(cost => SignalValidationAnalysis.ModeledNet(row.Direction, outcome.GrossPriceReturnPercent, cost)))));
                            }
                        }
                        if (entryIndices.Length > 0 && charts.Add(timeframe))
                        {
                            int first = Math.Max(0, entryIndices[0] - 60), count = Math.Min(180, bars.Count - first);
                            BoberResearchCell saved = new(symbol, period.Name, timeframe, cell.Manifest.DatasetContentHash,
                                new(bars.Skip(first).Take(count)), new(features.Skip(first).Take(count)), new(exitFeatures.Skip(first).Take(count)),
                                new(exits.Where(exit => exit.Symbol == symbol && exit.Period == period.Name && exit.Timeframe == timeframe && exit.Reversal is not null)
                                    .Select(exit => exit.Reversal!).Distinct()));
                            Write("chart-" + timeframe + ".json", saved);
                            SignalQualityStudyCommand.WriteImmutable(Path.Combine(directory, "chart-" + timeframe + ".svg"), BoberResearchChartRenderer.Render(saved));
                        }
                    }
            Write("coverage.json", coverage); Write("channel-metrics.json", metrics);
            Write("channel-admissions.json", admissions); Write("dynamic-exits.json", exits);
            Process process = Process.GetCurrentProcess();
            Write("resources.json", new
            {
                wallMilliseconds = watch.Elapsed.TotalMilliseconds,
                cpuMilliseconds = process.TotalProcessorTime.TotalMilliseconds,
                peakWorkingSetBytes = process.PeakWorkingSet64,
                outputBytes = Directory.EnumerateFiles(directory).Sum(path => new FileInfo(path).Length),
                networkBytes = 0,
                liveCapacityClaim = false
            });
            Write("result.json", new
            {
                status = "DESCRIPTIVE_INCONCLUSIVE",
                cells = coverage.Count,
                variants = Variants.Length,
                dynamicExitRows = exits.Count,
                noNewConfirmation = true,
                statisticalEdgeConfirmed = false,
                productionPromotion = false
            });
            await output.WriteLineAsync("bober-study: bounded viewed-development evidence saved; edge INCONCLUSIVE").ConfigureAwait(false);
            return 0;

            void Write<T>(string name, T value)
            {
                string text = CoreJsonSerializer.Serialize(value);
                if (Directory.EnumerateFiles(directory).Sum(path => new FileInfo(path).Length) + System.Text.Encoding.UTF8.GetByteCount(text) > 67108864)
                    throw new InvalidOperationException("Research output budget exceeded.");
                SignalQualityStudyCommand.WriteImmutable(Path.Combine(directory, name), text);
            }
        }
        catch (OperationCanceledException)
        { await error.WriteLineAsync("bober-study: cancelled; incomplete artifacts are not accepted").ConfigureAwait(false); return 1; }
        catch (Exception exception) when (exception is IOException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or ArithmeticException)
        { await error.WriteLineAsync("bober-study: " + exception.Message).ConfigureAwait(false); return 2; }
    }

    private static ResearchChannelValue? Channel(BoberResearchPoint point, int index) => index switch
    { 0 => point.EmaAtr, 1 => point.KemadAtr, 2 => point.EmaMtr, 3 => point.KemadMtr, 4 => point.LagMatchedAtr, _ => point.LagMatchedMtr };

    private static bool Reverses(string policy, Direction direction, BoberResearchPoint previous, BoberResearchPoint current,
        BoberExitResearchPoint before, BoberExitResearchPoint now)
    {
        bool longSide = direction == Direction.Long;
        ResearchChannelDirection opposite = longSide ? ResearchChannelDirection.Bearish : ResearchChannelDirection.Bullish;
        ResearchChannelDirection same = longSide ? ResearchChannelDirection.Bullish : ResearchChannelDirection.Bearish;
        return policy switch
        {
            "obv-cross" => longSide ? now.ObvCrossDown : now.ObvCrossUp,
            "obv-cross-di" => longSide ? now.ObvCrossDown && now.MinusDi60 > now.PlusDi60 : now.ObvCrossUp && now.PlusDi60 > now.MinusDi60,
            "pivot-hl2" => before.OriginalPivotDirection == same && now.OriginalPivotDirection == opposite,
            "pivot-structural" => before.StructuralPivotDirection == same && now.StructuralPivotDirection == opposite,
            "kemad-reversal" => previous.KemadAtr?.Direction == same && current.KemadAtr?.Direction == opposite,
            _ => throw new ArgumentException("Unregistered exit.", nameof(policy))
        };
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
