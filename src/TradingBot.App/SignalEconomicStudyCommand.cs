using System.Diagnostics;
using System.Security.Cryptography;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public sealed record SignalEconomicScenario(string Version, decimal InitialEquityUsdt, decimal MaximumGrossNotionalUsdt,
    int MaximumPositions, decimal MaximumLossUsdt, decimal MaximumDrawdownUsdt, decimal PerCandidateRiskFraction,
    decimal MaximumCandidateNotionalUsdt, decimal AssumedTickSize, decimal AssumedQuantityStep,
    decimal AssumedMinimumQuantity, decimal AssumedMinimumNotionalUsdt, decimal MakerFeeRate,
    decimal TakerFeeRate, decimal BidAskSpreadPrice, decimal AdverseSlippagePrice, TimeSpan ExecutionLatency,
    EconomicFundingMode FundingMode, bool AssumeNativeQuantityIsLinearBase, int MaximumObservations);

/// <summary>Scenario account PnL over public prints; never observed historical net or execution permission.</summary>
public static class SignalEconomicStudyCommand
{
    private static readonly string[] Limitations =
    [
        "Native quantities, venue rules, fee tier, spread and slippage are scenario assumptions, not observed PIT facts.",
        "Each entry-version/timeframe/management has its own portfolio; never add these alternative account curves together.",
        "The finite day may leave open/censored/unknown positions; missing funding or follow-up never becomes zero return.",
        "FundingMode=AssumeNoPayment is a hypothetical no-additional-payment scenario, not historical funding evidence.",
        "Trade prices order observations but do not prove queue priority, available book liquidity or actual fills."
    ];
    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length != 8 || args[0] != "signal-only" || args[1] != "economic-study"
            || args[2] != "--market-study" || args[4] != "--scenario" || args[6] != "--output")
        { await error.WriteLineAsync("Usage: signal-only economic-study --market-study <completed-directory> --scenario <explicit-assumptions.json> --output <new-directory>").ConfigureAwait(false); return 2; }
        try
        {
            using Process process = Process.GetCurrentProcess();
            TimeSpan cpuStart = process.TotalProcessorTime;
            Stopwatch timer = Stopwatch.StartNew();
            string source = Path.GetFullPath(args[3]), root = Path.GetFullPath(args[7]);
            if (File.Exists(root) || Directory.Exists(root)) throw new ArgumentException("A new isolated economic output directory is required.");
            if (new FileInfo(args[5]).Length > 1024 * 1024) throw new InvalidDataException("Scenario exceeds 1 MiB.");
            SignalEconomicScenario scenario = CoreJsonSerializer.Deserialize<SignalEconomicScenario>(await File.ReadAllTextAsync(args[5], cancellationToken).ConfigureAwait(false));
            Validate(scenario);
            string requestPath = Path.Combine(source, "request.json");
            if (new FileInfo(requestPath).Length > 1024 * 1024) throw new InvalidDataException("Market-study request exceeds 1 MiB.");
            SignalMarketStudyRequest request = CoreJsonSerializer.Deserialize<SignalMarketStudyRequest>(await File.ReadAllTextAsync(requestPath, cancellationToken).ConfigureAwait(false));
            SignalMarketStudyCommand.Validate(request);
            using System.Text.Json.JsonDocument completion = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(source, "result.json"), cancellationToken).ConfigureAwait(false));
            if (completion.RootElement.GetProperty("state").GetString() != "DESCRIPTIVE_DEVELOPMENT_COMPLETE")
                throw new InvalidDataException("Only a completed bounded market study can supply an economic scenario.");
            BinanceArchiveTradesCapture capture = await BinanceArchiveTrades.ReadCachedAsync(request.ExistingTradeArchiveDirectory ?? Path.Combine(source, "raw"), request.Symbol,
                request.UtcDate, request.ArchiveBounds, cancellationToken).ConfigureAwait(false);
            if (capture.Manifest.Sha256 != completion.RootElement.GetProperty("sha256").GetString()
                || capture.Diagnostics.Any(item => item.Code == PublicCaptureDiagnosticCode.Conflict))
                throw new InvalidDataException("The completed source no longer binds the verified trade archive.");
            List<SignalResearchObservation> candidates = await SignalMarketStudyCommand.ReadObservationsAsync(request, cancellationToken).ConfigureAwait(false);
            if (capture.Trades.Count > scenario.MaximumObservations) throw new ArgumentException("Economic observation budget exceeded; no downsampled price path is substituted.");
            EconomicTradeObservation[] observations = capture.Trades.Select((row, index) =>
            {
                UtcTimestamp time = new(DateTimeOffset.FromUnixTimeMilliseconds(row.TradeTimeMilliseconds));
                return new EconomicTradeObservation("archive:" + row.AggregateTradeId, new(request.Symbol), time,
                    new(time.Value + request.ModeledHistoricalLatency), index + 1L, new(row.Price), new(row.Quantity));
            }).ToArray();
            Directory.CreateDirectory(root);
            Write(root, "scenario.json", scenario);
            Write(root, "source-binding.json", new
            {
                request.Symbol,
                request.UtcDate,
                capture.Manifest.Sha256,
                request.ObservationsSha256,
                MarketRequestSha256 = Hash(await File.ReadAllBytesAsync(requestPath, cancellationToken).ConfigureAwait(false)),
                QuantityBasis = "explicit-unverified-linear-base-scenario-binding-not-observed-metadata",
                VenueRules = "scenario-assumptions-not-point-in-time-exchange-rules",
                FeeTier = "scenario-not-observed-account-tier",
                FundingBasis = scenario.FundingMode.ToString(),
                OriginalAvailability = "UNKNOWN;modeled-as-declared-in-market-study",
                AutomaticExecutionAllowed = false
            });
            List<object> comparisons = [];
            using SignalFrozenStudyReader? frozenReader = request.FrozenStudyDirectory is null ? null
                : new(request.FrozenStudyDirectory, request.KlineArchiveDirectory!);
            Dictionary<(string Period, string Timeframe), List<EconomicReplayObservation>> paths = [];
            foreach (var group in candidates.GroupBy(row => (row.Trial, row.SetupTimeframe))
                .OrderBy(group => group.Key.Trial, StringComparer.Ordinal).ThenBy(group => group.Key.SetupTimeframe, StringComparer.Ordinal))
            {
                var pathKey = (group.First().Period, group.Key.SetupTimeframe);
                if (!paths.TryGetValue(pathKey, out List<EconomicReplayObservation>? path))
                {
                    path = new(observations);
                    if (frozenReader is not null)
                    {
                        SignalFrozenCell cell = await frozenReader.ReadAsync(group.First().Period, request.Symbol, group.Key.SetupTimeframe, cancellationToken).ConfigureAwait(false);
                        DateTimeOffset dayStart = new(request.UtcDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                        IEnumerable<ScreenerBar> nativeBars = cell.Input.SetupBars.Where(bar => bar.CloseTime.Value <= dayStart).TakeLast(55)
                            .Concat(cell.Input.SetupBars.Where(bar => bar.Bar.OpenTime.Value >= dayStart && bar.CloseTime.Value < dayStart.AddDays(1)));
                        foreach (ScreenerBar bar in nativeBars)
                        {
                            path.Add(new EconomicBarObservation("native:" + bar.Bar.EventId, new(request.Symbol),
                                bar.Bar.OpenTime, bar.CloseTime, new(bar.CloseTime.Value + request.ModeledHistoricalLatency), path.Count + 1L,
                                bar.Bar.Open, bar.Bar.High, bar.Bar.Low, bar.Bar.Close, hasCompleteTradeCoverage: bar.Bar.OpenTime.Value >= dayStart));
                        }
                    }
                    paths.Add(pathKey, path);
                }
                foreach (EconomicExitManagement management in Enum.GetValues<EconomicExitManagement>())
                {
                    if (management != EconomicExitManagement.Fixed && frozenReader is null) continue;
                    cancellationToken.ThrowIfCancellationRequested();
                    string identity = group.Key.Trial + "-" + group.Key.SetupTimeframe + "-" + management;
                    EconomicReplayPolicy policy = Policy(capture.Manifest.Sha256!, identity, scenario);
                    List<EconomicPositionRequest> requests = [];
                    List<string> excluded = [];
                    foreach (SignalResearchObservation row in group.OrderBy(row => row.ConfirmedAt.Value).ThenBy(row => row.OpportunityId, StringComparer.Ordinal))
                    {
                        if (row.GeometryState != TradePlanState.Ready || row.StopLoss is not > 0m || row.TakeProfit is not > 0m
                            || (row.Direction == Direction.Long ? row.StopLoss >= row.EntryReference || row.TakeProfit <= row.EntryReference
                                : row.StopLoss <= row.EntryReference || row.TakeProfit >= row.EntryReference))
                        { excluded.Add(row.OpportunityId + ":reference-geometry-not-ready"); continue; }
                        decimal feesPerUnit = checked((row.EntryReference + row.StopLoss.Value) * scenario.TakerFeeRate);
                        RiskMathResult risk = new LinearPerpetualRiskMathCalculator().Calculate(new(new(request.Symbol), row.Direction,
                            new(scenario.InitialEquityUsdt, "USDT"), scenario.PerCandidateRiskFraction, new(row.EntryReference), new(row.StopLoss.Value),
                            new(feesPerUnit, "USDT"), new(2m * scenario.AdverseSlippagePrice + scenario.BidAskSpreadPrice, "USDT")));
                        decimal quantity = decimal.Min(risk.RawQuantity.Value, scenario.MaximumCandidateNotionalUsdt / row.EntryReference);
                        EconomicExecutionPolicy market = new(EconomicOrderType.Market, EconomicLiquidity.Taker, null, 1m, scenario.ExecutionLatency);
                        requests.Add(new(row.OpportunityId, new(request.Symbol), row.Direction, row.ConfirmedAt, requests.Count + 1L,
                            new(quantity), new(row.EntryReference), new(row.StopLoss.Value),
                            management is EconomicExitManagement.Fixed or EconomicExitManagement.PartialTargetTrailing13 ? new Price(row.TakeProfit.Value) : null,
                            market, market, market,
                            new("saved-entry-native-management-v1", management, management == EconomicExitManagement.PartialTargetTrailing13 ? 0.5m : null)));
                    }
                    Write(root, identity + ".declaration.json", new
                    {
                        policy,
                        Requests = requests,
                        Excluded = excluded,
                        SizingBasis = "shared-risk-math-on-explicit-initial-scenario-equity;fixed-risk-unit-not-compounding",
                        ExitBasis = "saved-initial-stop;native-closed-bar-management;explicit-half-partial;no-intrabar-bar-reconstruction"
                    });
                    ModeledEconomicReplayResult result = ModeledEconomicReplayCoordinator.Replay(policy, requests, path, cancellationToken);
                    int stride = Math.Max(1, (result.PortfolioSamples.Count + 1999) / 2000);
                    Write(root, identity + ".json", new
                    {
                        Policy = policy,
                        result.Positions,
                        result.Ledger,
                        result.ModeledNet,
                        result.ActualHistoricalNet,
                        result.FinalCash,
                        result.FinalEquity,
                        result.MaximumDrawdown,
                        result.Diagnostics,
                        PortfolioSamples = result.PortfolioSamples.Where((_, index) => index % stride == 0 || index == result.PortfolioSamples.Count - 1).ToArray(),
                        PortfolioDisplayStride = stride,
                        DrawdownComputedOnEveryObservation = true
                    });
                    comparisons.Add(new
                    {
                        group.Key.Trial,
                        group.Key.SetupTimeframe,
                        Management = management,
                        SourceCandidates = group.Count(),
                        Excluded = excluded.Count,
                        result.ModeledNet,
                        result.ActualHistoricalNet,
                        result.FinalCash,
                        result.FinalEquity,
                        result.MaximumDrawdown,
                        Closed = result.Positions.Count(position => position.State == EconomicPositionState.Closed),
                        OpenOrUnknown = result.Positions.Count(position => position.State is EconomicPositionState.Open or EconomicPositionState.Unknown),
                        Rejected = result.Positions.Count(position => position.State == EconomicPositionState.Rejected),
                        Ambiguous = result.Positions.Count(position => position.State == EconomicPositionState.Ambiguous)
                    });
                }
            }
            Write(root, "report.json", new
            {
                Version = "explicit-economic-scenario-report-v1",
                Comparisons = comparisons,
                SourceObservations = observations.Length,
                ActualHistoricalNet = (decimal?)null,
                AutomaticExecutionAllowed = false,
                EconomicEdgeEstablished = false,
                Limitations = Limitations
            });
            timer.Stop(); process.Refresh();
            Write(root, "resources.json", new
            {
                WallMilliseconds = timer.Elapsed.TotalMilliseconds,
                CpuMilliseconds = (process.TotalProcessorTime - cpuStart).TotalMilliseconds,
                PeakWorkingSetBytes = process.PeakWorkingSet64,
                OutputBytesAtMeasurement = Directory.EnumerateFiles(root).Sum(file => new FileInfo(file).Length),
                Portfolios = comparisons.Count,
                NativeBarWarmup = "last-55-pre-day-closes-for-management-only",
                Profile = "one-symbol-one-day-scenario;not-observed-account-or-25-symbol-capacity-proof"
            });
            await output.WriteLineAsync($"economic-study: portfolios={comparisons.Count}; source-trades={observations.Length}; actual-historical-net=UNKNOWN; execution=false").ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        { await error.WriteLineAsync("economic-study: cancelled; incomplete scenario").ConfigureAwait(false); return 1; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or System.Text.Json.JsonException or ArgumentException
            or InvalidOperationException or ArithmeticException)
        { await error.WriteLineAsync("economic-study: " + exception.Message).ConfigureAwait(false); return 2; }
    }

    private static EconomicReplayPolicy Policy(string dataset, string id, SignalEconomicScenario scenario) => new(dataset, id, scenario.Version,
        new(scenario.InitialEquityUsdt, "USDT"), new(scenario.MaximumGrossNotionalUsdt, "USDT"), scenario.MaximumPositions,
        new(scenario.MaximumLossUsdt, "USDT"), new(scenario.MaximumDrawdownUsdt, "USDT"),
        new(new(scenario.AssumedTickSize), new(scenario.AssumedQuantityStep), new(scenario.AssumedMinimumQuantity), new(scenario.AssumedMinimumNotionalUsdt, "USDT")),
        new(scenario.Version, EconomicSpreadSource.ScenarioAssumption, scenario.BidAskSpreadPrice, scenario.AdverseSlippagePrice,
            scenario.MakerFeeRate, scenario.TakerFeeRate), new(scenario.FundingMode), EconomicSameTimestampOrdering.ExitsBeforeEntries,
        new(scenario.MaximumObservations, 100, 1000));

    private static void Validate(SignalEconomicScenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        if (scenario.Version != "unapproved-economic-scenario-v1" || !scenario.AssumeNativeQuantityIsLinearBase
            || scenario.PerCandidateRiskFraction is <= 0m or > 1m || scenario.MaximumCandidateNotionalUsdt <= 0m
            || scenario.MakerFeeRate <= 0m || scenario.TakerFeeRate <= 0m || scenario.BidAskSpreadPrice <= 0m
            || scenario.AdverseSlippagePrice <= 0m || scenario.ExecutionLatency <= TimeSpan.Zero
            || scenario.MaximumObservations is < 1 or > 500_000)
            throw new ArgumentException("Explicit nonzero-cost, positive-latency, unapproved bounded economic scenario required.", nameof(scenario));
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void Write<T>(string root, string name, T value) => SignalQualityStudyCommand.WriteImmutable(Path.Combine(root, name), CoreJsonSerializer.Serialize(value));
}
