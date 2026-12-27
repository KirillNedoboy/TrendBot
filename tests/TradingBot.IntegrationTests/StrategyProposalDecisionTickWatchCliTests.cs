using System.Globalization;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalDecisionTickWatchCliTests : IDisposable
{
    private const string DecisionTicks = "twenty-forward-watch-decision-ticks-v1";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("proposal-watch-cli-");

    [Theory]
    [InlineData("twenty-forward-watch")]
    [InlineData(DecisionTicks)]
    public async Task ExplicitWatchModesHonorSameStopRequestWithoutPolling(string mode)
    {
        string source = Path.Combine(_root.FullName, ConfirmedBreakoutObserver.SourceDirectory);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "launch.json"),
            """{"kind":"desktop-isolated-public-signal-only-launch","marketData":"okx","execution":"none"}""");
        using (SqliteNativeBarInputLedger.Open(Path.Combine(source, "native-bars.sqlite"))) { }
        string outputDirectory = CreateOutputDirectory();
        File.WriteAllText(Path.Combine(outputDirectory, "stop.request"), "");
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);

        Assert.Equal(0, await Run([StrategyProposalSignalScanner.CommandName, mode], output, error));
        Assert.Empty(error.ToString());
        Assert.Empty(output.ToString());
        Assert.True(File.Exists(Path.Combine(outputDirectory, "observer.lock")));
        using var status = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(outputDirectory, "status.json")));
        var root = status.RootElement;
        Assert.Equal("stopped", root.GetProperty("state").GetString());
        Assert.Equal("local-candidates-no-orders", root.GetProperty("mode").GetString());
        Assert.Empty(root.GetProperty("symbols").EnumerateArray());
        Assert.Equal(0, root.GetProperty("persistedCandidates").GetInt32());
    }

    [Fact]
    public async Task NewModeCannotAcquireAnAlreadyHeldLegacyObserverLease()
    {
        string outputDirectory = CreateOutputDirectory();
        using var lease = new FileStream(Path.Combine(outputDirectory, "observer.lock"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);

        Assert.Equal(1, await Run([StrategyProposalSignalScanner.CommandName, DecisionTicks], output, error));
        Assert.Equal("Observer stopped: IOException", error.ToString().TrimEnd());
        Assert.Empty(output.ToString());
        Assert.False(File.Exists(Path.Combine(outputDirectory, "status.json")));
    }

    [Fact]
    public async Task NewModeRejectsAdditionalArgumentsRatherThanOpeningTheSource()
    {
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);

        Assert.Equal(2, await Run([StrategyProposalSignalScanner.CommandName, DecisionTicks, "--instruments", "ETHUSDT"],
            output, error));
        Assert.Contains(DecisionTicks, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(output.ToString());
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, StrategyProposalSignalScanner.OutputDirectory)));
    }

    private Task<int> Run(string[] args, TextWriter output, TextWriter error) =>
        StrategyProposalSignalScanner.RunAtRootAsync(args, output, error, _root.FullName,
            TimeProvider.System, null, TestContext.Current.CancellationToken);

    private string CreateOutputDirectory() => Directory.CreateDirectory(
        Path.Combine(_root.FullName, StrategyProposalSignalScanner.OutputDirectory)).FullName;

    public void Dispose() => _root.Delete(recursive: true);
}
