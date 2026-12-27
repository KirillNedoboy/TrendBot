using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class PrizrakTimeframeCommandTests
{
    [Fact]
    public async Task DispatchRejectsOverridesAndRequiresFullVerifiedArchiveOutsideDestination()
    {
        string root = Directory.CreateTempSubdirectory("prizrak-timeframe-").FullName;
        try
        {
            string input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
            string output = Path.Combine(root, "output");
            await Reject(output, 2, "Usage: signal-only prizrak-timeframe-study", "--period", "full");
            await Reject(output, 2, "Usage:", "--profile", "four");
            await Reject(root, 1, "new output");
            await Reject(Path.Combine(input, "out"), 1, "outside");
            await Reject(output, 1, "BTCUSDT-1h-2022-01.zip.receipt.json");
            Assert.Equal([input], Directory.GetFileSystemEntries(root));
            Assert.Empty(Directory.GetFileSystemEntries(input));

            async Task Reject(string path, int code, string reason, params string[] extra)
            {
                using var error = new StringWriter(CultureInfo.InvariantCulture);
                Assert.Equal(code, await SignalOnlyCommand.RunAsync(
                    ["signal-only", "prizrak-timeframe-study", "--input", input, "--output", path, .. extra],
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

    [Fact]
    public void ManifestDistinguishesMatchedWindowsFromT017Parity()
    {
        var period = PrizrakStudyCommand.C45Period("full")!;
        const string original = """{"setup":"1h","higher":"4h","maximumHoldingHours":96,"researchOnly":true,"freshOutOfSampleClaim":false}""";
        using var json = JsonDocument.Parse(PrizrakStudyCommand.AddTimeframeProtocol(original, period));
        var root = json.RootElement;
        Assert.False(root.TryGetProperty("setup", out _));
        Assert.False(root.TryGetProperty("higher", out _));
        Assert.False(root.TryGetProperty("maximumHoldingHours", out _));
        Assert.False(root.GetProperty("promotionAllowed").GetBoolean());
        Assert.False(root.GetProperty("freshOutOfSampleClaim").GetBoolean());
        Assert.True(root.GetProperty("researchOnly").GetBoolean());
        Assert.True(root.GetProperty("previouslyViewed").GetBoolean());
        Assert.Equal("docs/research/PRIZRAK_C_TIMEFRAME_PROTOCOL.md", root.GetProperty("frozenProtocol").GetString());
        Assert.Equal("ac2ee3c68ecb792015ffb43345b1bfe04c58b8ca87fa7abd26ca177eb1deadc5", root.GetProperty("frozenProtocolSha256").GetString());
        Assert.Equal("8e60fc9a1abd6b507a2fbd0225c3865e0bf29c336d3f387f0d405ff62899f87a", root.GetProperty("dailyDatasetSha256").GetString());
        var matrix = root.GetProperty("matrix");
        Assert.Equal(73, matrix.GetProperty("expectedCells").GetInt32());
        Assert.Equal([1, 4, 8], matrix.GetProperty("factors").EnumerateArray().Select(f => f.GetProperty("bit").GetInt32()));
        var profiles = matrix.GetProperty("profiles").EnumerateArray().ToDictionary(p => p.GetProperty("profile").GetString()!);
        Assert.Equal(5, profiles.Count);
        Assert.Equal(period.EntryStart, profiles["parity"].GetProperty("entryStartUtc").GetDateTimeOffset());
        Assert.Equal(period.EntryEnd, profiles["parity"].GetProperty("entryEndExclusiveUtc").GetDateTimeOffset());
        Assert.Equal([13], profiles["parity"].GetProperty("masks").EnumerateArray().Select(n => n.GetInt32()));
        Assert.Equal([0, 4, 8, 9, 12, 13], profiles["four"].GetProperty("masks").EnumerateArray().Select(n => n.GetInt32()));
        Assert.Equal(24, profiles["four"].GetProperty("higherHours").GetInt32());
        Assert.Equal(4, profiles["hourly"].GetProperty("higherHours").GetInt32());
        Assert.Equal(1, profiles["ttl1"].GetProperty("lifetimeHours").GetInt32());
        Assert.Equal(384, profiles["hold384"].GetProperty("holdingHours").GetInt32());
        Assert.Equal(period.DataStart.AddDays(60), root.GetProperty("entryStartUtc").GetDateTimeOffset());
        Assert.Equal(period.DataEnd.AddHours(-384), root.GetProperty("entryEndExclusiveUtc").GetDateTimeOffset());
    }

    [Fact]
    public void ReportRequiresEveryProfileMaskAndStressAndChecksNativeConfirmationAndHourlyFillClocks()
    {
        var period = PrizrakStudyCommand.C45Period("full")!;
        var report = Fixture(period);
        var cells = report.Cells.ToArray();
        report = report with { Cells = cells };
        PrizrakStudyCommand.RequireTimeframes(report, period);
        int index = Array.FindIndex(cells, c => c is { Profile: "four", Result.Mask: 13 });
        var original = cells[index];
        DateTimeOffset at = report.StartUtc;
        DateTimeOffset fill = at.AddHours(15);
        PrizrakTrade trade = new("ETHUSDT", "Long", fill, fill.AddHours(96),
            1m, 100m, 100m, 100m, 90m, 90m, null, 2m, 1.75m, 0.25m, 0m, 0m, 0m, 0, false, "fixture", []);
        var run = original.Result.Run with { Trades = [trade], Skipped = new Dictionary<string, int>() };
        var filled = original.Result with { Run = run, SignalUtc = [at], SubmittedUtc = [at.AddHours(12)] };
        cells[index] = original with { Result = filled };
        PrizrakStudyCommand.RequireTimeframes(report, period);
        string[] csv = PrizrakStudyCommand.Summary(report).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(74, csv.Length);
        Assert.StartsWith("profile,setupHours,higherHours,holdingHours,startUtc,endUtc,mask,flags,", csv[0], StringComparison.Ordinal);
        Assert.StartsWith("four,4,24,96,", csv[index + 1], StringComparison.Ordinal);
        Assert.Contains(",13,daily+confirmation+asymmetric,both,0.25,4,1,common,1,1,1,", csv[index + 1], StringComparison.Ordinal);
        var small = report with { Cells = [original with { Result = filled with { Run = run with { HourlyEquity = [10_000m] } } }] };
        using var stream = new MemoryStream();
        string hash = PrizrakStudyCommand.WriteReport(stream, small);
        byte[] expected = Encoding.UTF8.GetBytes(CoreJsonSerializer.Serialize(small));
        Assert.Equal(expected, stream.ToArray());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(expected)), hash);

        Reject(cells[0]);
        Reject(original with { StartUtc = period.EntryStart });
        Reject(original with { HoldingHours = 384 });
        Reject(original with { Result = filled with { Mask = 2 } });
        Reject(original with { Result = filled with { LifetimeHours = 1 } });
        Reject(original with { Result = filled with { SignalUtc = [at.AddHours(1)] } });
        Reject(original with { Result = filled with { SubmittedUtc = [at.AddHours(13)] } });
        Reject(original with { Result = filled with { Run = run with { HourlyEquity = [] } } });
        Reject(original with { Result = filled with { Run = run with { Trades = [trade with { EntryUtc = fill.AddHours(1) }] } } });
        Reject(original with { Result = filled with { Run = run with { Trades = [trade with { ExitUtc = fill.AddHours(97) }] } } });
        cells[index] = original;
        index = 0;
        Reject(cells[0] with { Result = cells[0].Result with { Mask = 0 } });

        void Reject(PrizrakTimeframeCell replacement)
        {
            cells[index] = replacement;
            Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireTimeframes(report, period));
        }
    }

    private static PrizrakTimeframeReport Fixture(PrizrakStudyCommand.StudyPeriod period)
    {
        DateTimeOffset start = period.DataStart.AddDays(60), end = period.DataEnd.AddHours(-384);
        List<PrizrakTimeframeCell> cells = [];
        foreach (var (name, setup, lifetime, hold) in new[] { ("parity", 1, 1, 96), ("hourly", 1, 1, 96),
            ("four", 4, 4, 96), ("ttl1", 4, 1, 96), ("hold384", 4, 4, 384) })
        {
            bool parity = name == "parity";
            DateTimeOffset from = parity ? period.EntryStart : start, to = parity ? period.EntryEnd : end;
            decimal[] marks = new decimal[(int)(to - from).TotalHours + hold + 1];
            int[] masks = parity ? [13] : [0, 4, 8, 9, 12, 13];
            decimal[] stresses = parity ? [1m] : [1m, 1.5m, 2m];
            foreach (int mask in masks)
            {
                foreach (decimal stress in stresses)
                {
                    PrizrakRun run = new("C", "common", stress, 1, new Dictionary<string, int> { ["fixture"] = 1 }, [], marks,
                        0m, 0m, 0m, 0m, 0m, 0m, 0m, null, null, 0m, 0m, null);
                    cells.Add(new(name, setup, hold, from, to, new(mask, "both", 0.25m, lifetime, run)
                    {
                        SignalUtc = [],
                        SubmittedUtc = [],
                        SourceCandidates = 1
                    }));
                }
            }
        }
        return new(start, end, 10_000m, ["BNBUSDT", "BTCUSDT", "ETHUSDT", "SOLUSDT", "XRPUSDT"], cells);
    }
}
