using System.Security.Cryptography;
using TradingBot.App;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalValidationStudyTests
{
    [Fact]
    public void DirectionalFeaturesUseOnlyCompletePastIntervalsAndRetainGaps()
    {
        DateTimeOffset day = new(2023, 8, 13, 0, 0, 0, TimeSpan.Zero);
        BinanceKlineDirectionalVolume[] rows = Enumerable.Range(0, 5).Select(index => Candle(day.AddMinutes(index * 15), index == 4 ? 999m : 2m)).ToArray();
        var full = SignalValidationStudyCommand.FeatureAt(rows, day.AddHours(1), 15);
        Assert.Equal(0.2m, full.Delta);
        Assert.Equal(8m, full.UtcCvd);
        Assert.Equal(8m, full.RollingCvd);
        var gap = SignalValidationStudyCommand.FeatureAt([rows[0], rows[2], rows[3], rows[4]], day.AddHours(1), 15);
        Assert.Null(gap.UtcCvd);
        Assert.Null(gap.RollingCvd);
        var open = SignalValidationStudyCommand.FeatureAt(rows, day.AddMinutes(59), 15);
        Assert.Null(open.Delta);
        Assert.Null(open.RollingCvd);
    }

    [Fact]
    public async Task ChangedSavedInputsAndUndeclaredPeriodsFailBeforeOutputOrNetwork()
    {
        string folder = Path.Combine(Path.GetTempPath(), "signal-validation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            SignalResearchPeriod period = new("development", new(2023, 8, 7, 0, 0, 0, TimeSpan.Zero), new(2023, 8, 13, 0, 0, 0, TimeSpan.Zero));
            string report = Path.Combine(folder, "report.json"), observations = Path.Combine(folder, "observations.json"), request = Path.Combine(folder, "request.json");
            await File.WriteAllTextAsync(report, CoreJsonSerializer.Serialize(new { periods = new[] { period }, actualCells = 0, cells = Array.Empty<object>() }), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(observations, "[]", TestContext.Current.CancellationToken);
            SignalValidationRequest definition = new("signal-validation-development-v1", observations, new string('0', 64),
                report, Hash(report), folder, folder, new(["BTCUSDT"]), new([period]), new([new("synthetic", 4m, 4m, 1m, 1m, 0m)]), new([]), 100);
            StringWriter output = new(), error = new();
            await File.WriteAllTextAsync(request, CoreJsonSerializer.Serialize(definition), TestContext.Current.CancellationToken);
            Assert.Equal(2, await SignalValidationStudyCommand.RunAsync(["signal-only", "validation-study", "--request", request, "--output", Path.Combine(folder, "changed")], output, error, TestContext.Current.CancellationToken));
            Assert.False(Directory.Exists(Path.Combine(folder, "changed")));
            definition = definition with { ObservationsSha256 = Hash(observations), Periods = new([period with { Name = "unviewed" }]) };
            await File.WriteAllTextAsync(request, CoreJsonSerializer.Serialize(definition), TestContext.Current.CancellationToken);
            Assert.Equal(2, await SignalValidationStudyCommand.RunAsync(["signal-only", "validation-study", "--request", request, "--output", Path.Combine(folder, "unviewed")], output, error, TestContext.Current.CancellationToken));
            Assert.False(Directory.Exists(Path.Combine(folder, "unviewed")));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task MissingCellsRemainInTheTotalCoverageDenominator()
    {
        string folder = Path.Combine(Path.GetTempPath(), "signal-missing-coverage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
            File.Copy(Path.Combine(repo, "signal-only.flow-25.example.json"), Path.Combine(folder, "source-configuration.json"));
            File.Copy(Path.Combine(repo, "signal-only.donchian-flow.example.json"), Path.Combine(folder, "donchian-configuration.json"));
            SignalResearchPeriod period = new("synthetic", new(2023, 8, 7, 0, 0, 0, TimeSpan.Zero), new(2023, 8, 13, 0, 0, 0, TimeSpan.Zero));
            string report = Path.Combine(folder, "report.json"), observations = Path.Combine(folder, "observations.json"), request = Path.Combine(folder, "request.json");
            await File.WriteAllTextAsync(report, CoreJsonSerializer.Serialize(new { periods = new[] { period }, actualCells = 0, cells = Array.Empty<object>() }), TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(observations, "[]", TestContext.Current.CancellationToken);
            SignalValidationRequest definition = new("signal-validation-development-v1", observations, Hash(observations),
                report, Hash(report), folder, folder, new(["BTCUSDT"]), new([period]),
                new([new("synthetic", 4m, 4m, 1m, 1m, 0m)]), new([]), 100);
            await File.WriteAllTextAsync(request, CoreJsonSerializer.Serialize(definition), TestContext.Current.CancellationToken);
            string destination = Path.Combine(folder, "output");
            Assert.Equal(0, await SignalValidationStudyCommand.RunAsync(["signal-only", "validation-study", "--request", request, "--output", destination],
                new StringWriter(), new StringWriter(), TestContext.Current.CancellationToken));
            using System.Text.Json.JsonDocument coverage = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(destination, "coverage.json"), TestContext.Current.CancellationToken));
            Assert.Equal(336, coverage.RootElement.EnumerateArray().Sum(row => row.GetProperty("expectedEntryBars").GetInt32()));
            Assert.Equal(336, coverage.RootElement.EnumerateArray().Sum(row => row.GetProperty("missingEntryBars").GetInt32()));
            Assert.Equal(0, coverage.RootElement.EnumerateArray().Sum(row => row.GetProperty("coveredEntryBars").GetInt32()));
            Assert.False(Directory.EnumerateFiles(destination, "*.sqlite", SearchOption.AllDirectories).Any());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
    private static BinanceKlineDirectionalVolume Candle(DateTimeOffset open, decimal delta) => new("BTCUSDT", "15m", open.ToUnixTimeMilliseconds(),
        open.AddMinutes(15).ToUnixTimeMilliseconds() - 1, 10m, 6m, 4m, delta, 0.2m, 100m, 60m, 40m, 20m, 0.2m, delta, 0m,
        "synthetic-explicit-anchor", PublicQuantityUnit.BaseAsset, PublicQuantityUnit.QuoteAsset, PublicTimestampPrecision.UnixMilliseconds, "synthetic");
}
