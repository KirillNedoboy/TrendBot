using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class PrizrakStudyCommandTests : IDisposable
{
    private const string FileName = "BTCUSDT-1h-2025-01.zip";
    private readonly string root = Directory.CreateTempSubdirectory("prizrak-cli-").FullName;
    private string Input => Path.Combine(root, "input");
    private string Output => Path.Combine(root, "output");

    [Fact]
    public async Task DispatchRejectsOverridesMissingArchivesAndWritesIntoInput()
    {
        Directory.CreateDirectory(Input);
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        Assert.Equal(2, await SignalOnlyCommand.RunAsync(
            ["signal-only", "prizrak-study", "--input", Input, "--output", Output, "--end", "2025-12-31"], stdout, stderr,
            TestContext.Current.CancellationToken));
        Assert.Contains("Usage: signal-only prizrak-study", stderr.ToString(), StringComparison.Ordinal);
        await Reject(Output, FileName + ".receipt.json");
        await Reject(Path.Combine(Input, "subdir", "..", "result"), "outside");
        Assert.Empty(Directory.EnumerateFileSystemEntries(Input));
        Directory.CreateDirectory(Output);
        await Reject(Output, "new output");
        Assert.Empty(Directory.EnumerateFileSystemEntries(Output));
    }

    [Theory]
    [InlineData("wrong-month", "receipt mismatch")]
    [InlineData("tampered", "SHA-256 mismatch")]
    [InlineData("sparse", "Incomplete candle grid")]
    public async Task VerifiedReceiptCannotHideWrongArchiveCorruptionOrGaps(string defect, string reason)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Input, "archives")).FullName;
        string zip = Path.Combine(folder, FileName);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("BTCUSDT-1h-2025-01.csv").Open());
            writer.WriteLine("1735689600000,10,11,9,10,1,1735693199999,10,1,1,1,0");
        }

        string sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zip)));
        ArchiveCapture receipt = new($"data/futures/um/monthly/klines/BTCUSDT/1h/{FileName}",
            "Verified", sha256, DateTimeOffset.UnixEpoch,
            "retrospective-modeled-availability-at-exclusive-close-not-observed-latency", new([]));
        if (defect == "wrong-month")
            receipt = receipt with { RelativePath = receipt.RelativePath.Replace("2025-01", "2025-02", StringComparison.Ordinal) };
        if (defect == "tampered")
            File.AppendAllText(zip, "x");
        File.WriteAllText(zip + ".receipt.json", CoreJsonSerializer.Serialize(receipt));
        await Reject(Output, reason);
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        Assert.False(Directory.Exists(Output));
    }

    [Fact]
    public void SummaryPreservesUtcExhaustionAndLeavesUnaffectedRowsBlank()
    {
        DateTimeOffset start = new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero);
        PrizrakRun run = new("A", "native", 1.5m, 0, new Dictionary<string, int>(), [], [100m],
            0m, 0m, 0m, 0m, 0m, 0m, 0m, null, null, 0m, 0m, null);
        PrizrakReport report = new(start, start.AddHours(2), 100m, ["BTCUSDT"],
            [run, run with { CapitalExhaustedAtUtc = start.AddHours(1).ToOffset(TimeSpan.FromHours(3)) }]);
        string[] csv = PrizrakStudyCommand.Summary(report).Split('\n');
        Assert.EndsWith(",capitalExhaustedAtUtc", csv[0], StringComparison.Ordinal);
        Assert.StartsWith("A,native,1.5,", csv[1], StringComparison.Ordinal);
        Assert.EndsWith(",", csv[1], StringComparison.Ordinal);
        Assert.EndsWith(",2025-01-15T01:00:00.0000000Z", csv[2], StringComparison.Ordinal);
    }

    [Fact]
    public void FundingGridChecksNormalizedSettlementTimesAndBothEdges()
    {
        DateTimeOffset start = new(2025, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var rows = Enumerable.Range(0, 28 * 3).Select(i => ResearchFundingRateObservation.Create(
            "BTCUSDT", start.AddHours(i * 8).ToUnixTimeMilliseconds() + 15, 8, 0m)).ToArray();
        PrizrakStudyCommand.RequireFundingGrid(start, rows);
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireFundingGrid(start, rows[..^1]));
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireFundingGrid(start, rows[1..]));
        rows[7] = rows[6];
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireFundingGrid(start, rows));
    }

    private async Task Reject(string destination, string reason)
    {
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        int exit = await SignalOnlyCommand.RunAsync(
            ["signal-only", "prizrak-study", "--input", Input, "--output", destination], TextWriter.Null, error,
            TestContext.Current.CancellationToken);
        Assert.Equal(1, exit);
        Assert.Contains(reason, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(root, error.ToString(), StringComparison.Ordinal);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}
