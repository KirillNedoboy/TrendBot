using System.Security.Cryptography;
using System.Text;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalRetrospectiveFrozenGuardTests
{
    private static readonly string Repo = TestRepositoryPaths.FindRoot();

    [Fact]
    public void DateSpanIsBoundedBeforeAnyArchiveCapture()
    {
        SignalRetrospectiveRequest request = LoadRequest();
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.flow-25.example.json"));
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.donchian-flow.example.json"));
        SignalRetrospectiveCommand.Validate(request, baseline, donchian);
        request = request with
        {
            Periods = new(request.Periods.Select((period, index) => index == 0
            ? period with { OutOfSampleStart = period.ValidationStart.AddDays(30) } : period))
        };
        Assert.Throws<ArgumentException>(() => SignalRetrospectiveCommand.Validate(request, baseline, donchian));
    }

    [Fact]
    public async Task ResumeCannotCreateAnUnseenOosViewOrTuneRegisteredTrials()
    {
        string temporary = Path.Combine(Path.GetTempPath(), "trendbot-frozen-guard-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(temporary, "original"), destination = Path.Combine(temporary, "amended");
        Directory.CreateDirectory(source);
        SignalRetrospectiveRequest request = LoadRequest();
        SignalOnlyConfiguration baseline = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.flow-25.example.json"));
        SignalOnlyConfiguration donchian = SignalOnlyConfiguration.Load(Path.Combine(Repo, "configs/signal-only.donchian-flow.example.json"));
        SignalQualityStudyPolicy quality = CoreJsonSerializer.Deserialize<SignalQualityStudyPolicy>(File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.shadow.example.json")));
        ImmutableValueList<SignalResearchTrial> trials = SignalRetrospectiveProtocol.Trials(baseline.ResearchStrategies!, baseline.PriceLevelsPolicy!, donchian.DonchianFlowPolicy!.BodyFloor);
        string[] binaries = [typeof(SignalOnlyCommand).Assembly.Location, typeof(MarketStructureEvaluator).Assembly.Location,
            typeof(FrozenResearchManifest).Assembly.Location, typeof(BinanceArchiveKlines).Assembly.Location];
        Directory.CreateDirectory(Path.Combine(source, "engine-binaries"));
        foreach (string binary in binaries) File.Copy(binary, Path.Combine(source, "engine-binaries", Path.GetFileName(binary)));
        string codeHash = Hash(binaries.Select(binary => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(binary))).ToLowerInvariant()).ToArray());
        string configurationHash = Hash(new
        {
            request,
            Baseline = baseline.ToJson(),
            Donchian = donchian.ToJson(),
            quality,
            trials,
            codeHash
        });
        SignalResearchPeriod period = request.Periods[0];
        string stream = $"retrospective:{period.Name}:BTCUSDT:15m";
        List<ScreenerBar> bars = [];
        List<ReplayEnvelope> events = [];
        for (int index = 0; index < 4; index++)
        {
            UtcTimestamp open = new(period.ValidationStart.AddMinutes(index * 15)), close = new(open.Value.AddMinutes(15));
            Bar bar = new($"synthetic-{index}", new("BTCUSDT"), close, open, close, new(100m), new(102m), new(98m), new(101m), new(1m));
            bars.Add(new("synthetic-fixture", bar, 100m, close, close, index + 1));
            events.Add(new(stream, new(bar, close, close, index + 1)));
        }
        FrozenResearchManifest manifest = FrozenResearchManifest.Create(stream, "synthetic-fixture", "synthetic-native-fixture-not-market-evidence",
            ["BTCUSDT", "15m", "1h"], [], events, configurationHash, [new("protocol", configurationHash)],
            [new("conditional-symbol", "BTCUSDT")], "no-execution", "OHLC-reference", ["synthetic-guard-fixture"]);
        SignalStudyManifest study = SignalRetrospectiveCommand.FreezeStudy(request, period, stream, manifest, trials, bars, configurationHash);
        string cell = Path.Combine(source, "frozen", period.Name, "BTCUSDT", "15m");
        FrozenResearchManifestJournal.WriteOnce(manifest, Path.Combine(cell, "replay.json"));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(cell, "study.json"), study.CanonicalJson);
        List<string> exclusions = [];
        foreach (SignalResearchPeriod item in request.Periods)
            foreach (string symbol in baseline.Symbols)
                foreach (string timeframe in new[] { "15m", "30m", "1h" })
                    if (item.Name != period.Name || symbol != "BTCUSDT" || timeframe != "15m")
                        exclusions.Add($"retrospective:{item.Name}:{symbol}:{timeframe}:missing-native-archive-not-an-inferred-listing-date");
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(source, "request.json"), CoreJsonSerializer.Serialize(request));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(source, "source-configuration.json"), baseline.ToJson());
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(source, "donchian-configuration.json"), donchian.ToJson());
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(source, "economic-policy.json"), CoreJsonSerializer.Serialize(quality));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(source, "trials.json"), CoreJsonSerializer.Serialize(trials));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(source, "exclusions.json"), CoreJsonSerializer.Serialize(exclusions));
        SignalQualityStudyCommand.WriteImmutable(Path.Combine(source, "archive-receipts.json"), "[]");
        SignalStudyOutOfSampleViewJournal views = new(Path.Combine(temporary, ".signal-retrospective-oos-views"));
        try
        {
            using StringWriter output = new(), error = new();
            string[] command = ["signal-only", "quality-replay", "--frozen", source, "--output", destination];
            Assert.Equal(1, await SignalRetrospectiveCommand.RunAsync(command, output, error, TestContext.Current.CancellationToken));
            Assert.Equal(SignalStudyOutOfSampleViewState.Unseen, views.GetState(study));
            Assert.False(Directory.Exists(destination));
            string originalView = views.MarkViewed(study, new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))).CanonicalJson;
            SignalResearchTrial[] changed = trials.ToArray();
            changed[0] = changed[0] with { Version = "unregistered-changed-hypothesis" };
            await File.WriteAllTextAsync(Path.Combine(source, "trials.json"), CoreJsonSerializer.Serialize(changed), TestContext.Current.CancellationToken);
            Assert.Equal(1, await SignalRetrospectiveCommand.RunAsync(command, output, error, TestContext.Current.CancellationToken));
            Assert.False(Directory.Exists(destination));
            Assert.Equal(originalView, views.MarkViewed(study, new(new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero))).CanonicalJson);
        }
        finally { Directory.Delete(temporary, true); }
    }

    private static SignalRetrospectiveRequest LoadRequest() => CoreJsonSerializer.Deserialize<SignalRetrospectiveRequest>(
        File.ReadAllText(Path.Combine(Repo, "configs/signal-quality.retrospective.example.json")));
    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(value)))).ToLowerInvariant();
}
