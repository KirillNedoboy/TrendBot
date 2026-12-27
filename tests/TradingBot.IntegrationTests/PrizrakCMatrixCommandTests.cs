using System.Globalization;
using TradingBot.App;
using TradingBot.Backtesting;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class PrizrakCMatrixCommandTests
{
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = new(2025, 9, 27, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] Exits = ["common", "native"];
    private static readonly decimal[] Stresses = [1m, 1.5m, 2m];

    [Fact]
    public async Task DispatchRejectsHoldoutOverridesUnsafeOutputAndMissingReceipts()
    {
        string root = Directory.CreateTempSubdirectory("prizrak-c-cli-").FullName;
        try
        {
            string input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
            string output = Path.Combine(root, "output");
            await Reject(output, 2, "Usage: signal-only prizrak-c-study", "--end", "2025-12-31");
            await Reject(Path.Combine(input, "nested", "..", "output"), 1, "outside");
            await Reject(root, 1, "new output");
            await Reject(output, 1, "BTCUSDT-1h-2025-01.zip.receipt.json");
            Assert.Equal([input], Directory.GetFileSystemEntries(root));
            Assert.Empty(Directory.GetFileSystemEntries(input));

            async Task Reject(string path, int code, string reason, params string[] extra)
            {
                using var stderr = new StringWriter(CultureInfo.InvariantCulture);
                Assert.Equal(code, await SignalOnlyCommand.RunAsync(
                    ["signal-only", "prizrak-c-study", "--input", input, "--output", path, .. extra],
                    TextWriter.Null, stderr, TestContext.Current.CancellationToken));
                Assert.Contains(reason, stderr.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(root, stderr.ToString(), StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CoverageRequiresEveryDistinctScenarioAndFullRunoff()
    {
        PrizrakRun run = Run() with { HourlyEquity = new decimal[6217] };
        PrizrakCCell[] cells = (from mask in Enumerable.Range(0, 32)
                                from exit in Exits
                                from stress in Stresses
                                select new PrizrakCCell(mask, run with { Exit = exit, Stress = stress })).ToArray();
        PrizrakCMatrixReport report = new(Start, End, 10_000m, ["BTCUSDT"], cells);
        PrizrakStudyCommand.RequireCMatrix(report);
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireCMatrix(report with { EndUtc = End.AddDays(1) }));
        cells[0] = cells[1];
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireCMatrix(report));
        cells[0] = new(0, run with { HourlyEquity = new decimal[6216] });
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireCMatrix(report));
    }

    [Fact]
    public void CsvIdentifiesAllFactorsAndPreservesSideTotalsPassiveMissesAndExhaustion()
    {
        PrizrakTrade buy = new("BTCUSDT", "Long", Start, Start.AddHours(1),
            1m, 100m, 100m, 100m, 90m, 90m, null, 2m, 1.75m, 0.25m, 0m, 0m, 0m, 0, false, "fixture", []);
        PrizrakRun run = Run() with
        {
            Stress = 1.5m,
            Candidates = 7,
            Skipped = new Dictionary<string, int> { ["rejected-limit-unfilled"] = 2, ["rejected-limit-marketable"] = 3 },
            Trades = [buy, buy with { Side = "Short", Gross = -1m, Net = -1.25m }],
            CapitalExhaustedAtUtc = Start.AddHours(1).ToOffset(TimeSpan.FromHours(3))
        };
        PrizrakCMatrixReport report = new(Start, End, 10_000m, ["BTCUSDT"], [new(0, Run()), new(31, run)]);
        string[] rows = PrizrakStudyCommand.Summary(report).Split('\n');
        Assert.StartsWith("0,baseline,common,1,", rows[1], StringComparison.Ordinal);
        Assert.EndsWith(",0,0,", rows[1], StringComparison.Ordinal);
        Assert.StartsWith("31,side+strength+reentry+adaptive+passive,common,1.5,7,2,", rows[2], StringComparison.Ordinal);
        Assert.EndsWith(",1,1,1.75,-1.25,2,3,2025-01-15T01:00:00.0000000Z", rows[2], StringComparison.Ordinal);
        Assert.Equal(rows[0].Split(',').Length, rows[2].Split(',').Length);
    }

    private static PrizrakRun Run() => new("C", "common", 1m, 0, new Dictionary<string, int>(), [], [100m],
        0m, 0m, 0m, 0m, 0m, 0m, 0m, null, null, 0m, 0m, null);
}
