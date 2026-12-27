using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class PrizrakC45CommandTests
{
    [Theory]
    [InlineData(false, "standard", 153, 1)]
    [InlineData(true, "deep", 144, 4)]
    public void ContinuousWindowUsesOneWarmupOneRunoffAndBothArchiveDigests(bool deep, string profile, int cells, int lifetime)
    {
        Assert.Null(PrizrakStudyCommand.ValidationPeriod("full"));
        var period = PrizrakStudyCommand.C45Period("full")!;
        DateTimeOffset start = new(2022, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(start, period.DataStart);
        Assert.Equal(start.AddMonths(59), period.DataEnd);
        Assert.Equal(start.AddDays(14), period.EntryStart);
        Assert.Equal(start.AddMonths(59).AddDays(-4), period.EntryEnd);
        Assert.Equal("49944b619843e6276db485e31951f58b9025fc6115a8c7080cdf178699517701", period.Sha256);
        using var json = JsonDocument.Parse(PrizrakStudyCommand.AddC45Protocol("{}", period, deep));
        var root = json.RootElement;
        Assert.Equal("full", root.GetProperty("period").GetString());
        Assert.Equal(profile, root.GetProperty("profile").GetString());
        Assert.True(root.GetProperty("previouslyViewed").GetBoolean());
        Assert.Equal("8e60fc9a1abd6b507a2fbd0225c3865e0bf29c336d3f387f0d405ff62899f87a", root.GetProperty("dailyDatasetSha256").GetString());
        Assert.True(root.TryGetProperty("fundingTransition", out _));
        Assert.Equal("docs/research/PRIZRAK_C45_PROTOCOL.md", root.GetProperty("frozenProtocol").GetString());
        Assert.Equal("e7feb91a398372f410f0fe7ecac5bec2ca9b3ae413d98233d4790e1ac3d0ebd1", root.GetProperty("frozenProtocolSha256").GetString());
        var matrix = root.GetProperty("matrix");
        Assert.Equal(cells, matrix.GetProperty("expectedCells").GetInt32());
        Assert.Equal(lifetime, matrix.GetProperty("lifetimeHours").GetInt32());
        Assert.Equal(deep ? 0.50m : 0.25m, matrix.GetProperty("offsetAtr").GetDecimal());
        Assert.Equal(Enumerable.Range(0, 16), matrix.GetProperty("passiveMasks").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal([1, 2, 4, 8], matrix.GetProperty("factors").EnumerateArray().Select(x => x.GetProperty("bit").GetInt32()));
        foreach (string name in new[] { "2022", "2023", "2024", "parity", "forward" })
        {
            var segment = PrizrakStudyCommand.C45Period(name)!;
            Assert.Equal(PrizrakStudyCommand.ValidationPeriod(name), segment);
            Assert.Equal(name == "2022", segment.HasDailySupplement);
        }
    }

    [Fact]
    public async Task DispatchRequiresFrozenProfileAndPeriodAndLeavesNoOutputOnFailure()
    {
        string root = Directory.CreateTempSubdirectory("prizrak-c45-").FullName;
        try
        {
            string input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
            string output = Path.Combine(root, "output");
            await Reject("full", "custom", output, 2, "Usage: signal-only prizrak-c45-study");
            await Reject("2025", "standard", output, 2, "Usage:");
            await Reject("full", "deep", output, 2, "Usage:", "--offset", "0.2");
            await Reject("full", "deep", root, 1, "new output");
            await Reject("full", "standard", Path.Combine(input, "out"), 1, "outside");
            await Reject("full", "standard", output, 1, "BTCUSDT-1h-2022-01.zip.receipt.json");
            await Reject("forward", "deep", output, 1, "BTCUSDT-1h-2025-10.zip.receipt.json");
            Assert.Equal([input], Directory.GetFileSystemEntries(root));
            Assert.Empty(Directory.GetFileSystemEntries(input));

            async Task Reject(string period, string profile, string path, int code, string reason, params string[] extra)
            {
                using var error = new StringWriter(CultureInfo.InvariantCulture);
                Assert.Equal(code, await SignalOnlyCommand.RunAsync(
                    ["signal-only", "prizrak-c45-study", "--input", input, "--period", period, "--profile", profile, "--output", path, .. extra],
                    TextWriter.Null, error, TestContext.Current.CancellationToken));
                Assert.Contains(reason, error.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(root, error.ToString(), StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GridAndClocksRequireExactControlsDirectionsAndConfirmationDelay(bool deep)
    {
        var period = PrizrakStudyCommand.C45Period("parity")!;
        var report = Fixture(period, deep);
        var cells = report.Cells.ToArray();
        report = report with { Cells = cells };
        PrizrakStudyCommand.RequireC45(report, period, deep);
        int index = Array.FindIndex(cells, c => c is { Mask: 15, Direction: "long" });
        PrizrakC45Cell original = cells[index];
        DateTimeOffset at = period.EntryStart;
        DateTimeOffset fill = at.AddHours(deep ? 6 : 3);
        PrizrakTrade trade = new("ETHUSDT", "Long", fill, fill.AddHours(5),
            1m, 100m, 100m, 100m, 90m, 90m, null, 2m, 1.75m, 0.25m, 0m, 0m, 0m, 0, false, "fixture", []);
        var run = original.Run with { Candidates = 1, Trades = [trade] };
        var filled = original with { SignalUtc = [at], SubmittedUtc = [at.AddHours(3)], Run = run };
        cells[index] = filled;
        PrizrakStudyCommand.RequireC45(report, period, deep);
        string[] rows = PrizrakStudyCommand.Summary(report).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(deep ? 145 : 154, rows.Length);
        Assert.StartsWith("mask,flags,direction,offsetAtr,lifetimeHours,sourceCandidates,exit,stress,", rows[0], StringComparison.Ordinal);
        Assert.StartsWith(deep ? "0,4+5,both,0.50,4," : "-1,market-C,both,0,0,", rows[1], StringComparison.Ordinal);
        Assert.StartsWith("15,daily+sideways+confirmation+asymmetric,long,", rows[index + 1], StringComparison.Ordinal);
        Assert.Contains(",1,common,1,1,1,", rows[index + 1], StringComparison.Ordinal);
        Assert.EndsWith(",1,0,1.75,0,0,0,", rows[index + 1], StringComparison.Ordinal);

        var small = report with { Cells = [filled with { Run = run with { HourlyEquity = [10_000m, 10_001.75m] } }] };
        using var stream = new MemoryStream();
        string hash = PrizrakStudyCommand.WriteReport(stream, small);
        byte[] expected = Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(small));
        Assert.Equal(expected, stream.ToArray());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(expected)), hash);

        Reject(cells[0]);
        Reject(filled with { Mask = -1, OffsetAtr = 0m, LifetimeHours = 0 });
        Reject(filled with { OffsetAtr = 0.1m });
        Reject(filled with { SourceCandidates = 0 });
        Reject(filled with { SignalUtc = [] });
        Reject(filled with { SubmittedUtc = [] });
        Reject(filled with { SubmittedUtc = [at] });
        Reject(filled with { SignalUtc = [at.AddHours(-1)] });
        Reject(filled with { SubmittedUtc = [at.AddHours(4)] });
        Reject(filled with { Run = run with { HourlyEquity = [] } });
        Reject(filled with { Run = run with { Trades = [trade with { EntryUtc = fill.AddHours(1) }] } });
        Reject(filled with { Run = run with { Trades = [trade with { Side = "Short" }] } });
        cells[index] = original;
        index = Array.FindIndex(cells, c => c is { Mask: 1, Direction: "long" });
        Reject(filled with { Mask = 1 });

        void Reject(PrizrakC45Cell replacement)
        {
            cells[index] = replacement;
            Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireC45(report, period, deep));
        }
    }

    private static PrizrakC45Report Fixture(PrizrakStudyCommand.StudyPeriod period, bool deep)
    {
        decimal[] marks = new decimal[(int)(period.DataEnd - period.EntryStart).TotalHours + 1];
        PrizrakRun run = new("C", "common", 1m, 0, new Dictionary<string, int>(), [], marks,
            0m, 0m, 0m, 0m, 0m, 0m, 0m, null, null, 0m, 0m, null);
        List<PrizrakC45Cell> cells = [];
        for (int mask = deep ? 0 : -1; mask <= 15; mask++)
        {
            foreach (string direction in new[] { "both", "long", "short" })
            {
                int source = direction == "short" ? 0 : 1;
                int count = mask <= 0 ? source : 0;
                foreach (decimal stress in new[] { 1m, 1.5m, 2m })
                {
                    var scenario = run with { Stress = stress, Candidates = count, Skipped = new Dictionary<string, int> { ["fixture"] = count } };
                    cells.Add(new(mask, direction, mask == -1 ? 0m : deep ? 0.50m : 0.25m, mask == -1 ? 0 : deep ? 4 : 1, scenario)
                    {
                        SubmittedUtc = [],
                        SignalUtc = [],
                        SourceCandidates = source
                    });
                }
            }
        }
        return new(period.EntryStart, period.EntryEnd, 10_000m, ["BNBUSDT", "BTCUSDT", "ETHUSDT", "SOLUSDT", "XRPUSDT"], cells);
    }
}
