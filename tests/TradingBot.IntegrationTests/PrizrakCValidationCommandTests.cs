using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class PrizrakCValidationCommandTests
{
    [Theory]
    [InlineData("parity", 2025, 1, 9)]
    [InlineData("forward", 2025, 10, 14)]
    [InlineData("2022", 2022, 1, 12)]
    [InlineData("2023", 2023, 1, 12)]
    [InlineData("2024", 2024, 1, 12)]
    public void FrozenCalendarAndProtocolSeparateParityFromValidation(string name, int year, int month, int months)
    {
        var period = PrizrakStudyCommand.ValidationPeriod(name);
        Assert.NotNull(period);
        DateTimeOffset start = new(year, month, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(start, period.DataStart);
        Assert.Equal(start.AddMonths(months), period.DataEnd);
        Assert.Equal(start.AddDays(14), period.EntryStart);
        Assert.Equal(start.AddMonths(months).AddHours(-96), period.EntryEnd);
        Assert.Equal(32, Convert.FromHexString(period.Sha256).Length);

        using var json = JsonDocument.Parse(PrizrakStudyCommand.AddCValidationProtocol("{}", period));
        Assert.Equal(name, json.RootElement.GetProperty("period").GetString());
        Assert.Equal(name != "parity", json.RootElement.GetProperty("disjointFromCSelection").GetBoolean());
        Assert.Equal(name == "2022", json.RootElement.TryGetProperty("fundingTransition", out _));
        Assert.Equal(name == "2022", json.RootElement.TryGetProperty("dailyDatasetSha256", out _));
        var matrix = json.RootElement.GetProperty("matrix");
        Assert.Equal(171, matrix.GetProperty("expectedCells").GetInt32());
        Assert.Equal([1, 2, 4], matrix.GetProperty("lifetimeHours").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal([0.10m, 0.25m, 0.50m], matrix.GetProperty("offsetAtr").EnumerateArray().Select(x => x.GetDecimal()));
    }

    [Fact]
    public void DailyArchivesRestoreOnlyMissingUtcBarsAndRejectOverlapsOrWrongDates()
    {
        DateOnly date = new(2022, 4, 1);
        long start = new DateTimeOffset(2022, 4, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        const long step = 14_400_000;
        ArchiveKline[] complete = Enumerable.Range(0, 30 * 6).Select(i => new ArchiveKline("SOLUSDT", "4h",
            start + i * step, start + (i + 1) * step - 1, 10m, 11m, 9m, 10m, 1m, 10m)).ToArray();
        byte[] payload = Day(1, complete[..6]);
        var first = BinanceArchiveKlines.ParseDaily(payload, "SOLUSDT", "4h", date);
        var second = BinanceArchiveKlines.ParseDaily(Day(2, complete[6..12]), "SOLUSDT", "4h", date.AddDays(1));
        ArchiveKline[] supplement = [.. first, .. second];
        Assert.Equal(complete, PrizrakStudyCommand.MergeDailyGrid(date, 4, complete[12..], supplement));
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.MergeDailyGrid(date, 4, complete[12..], supplement[1..]));
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.MergeDailyGrid(date, 4, complete[11..], supplement[1..]));
        Assert.Throws<InvalidDataException>(() => BinanceArchiveKlines.Parse(payload, "SOLUSDT", "4h", date));
        Assert.Throws<InvalidDataException>(() => BinanceArchiveKlines.ParseDaily(payload, "SOLUSDT", "4h", date.AddDays(1)));
        Assert.Throws<InvalidDataException>(() => BinanceArchiveKlines.ParseDaily(Day(1, complete[6..12]), "SOLUSDT", "4h", date));

        static byte[] Day(int day, ArchiveKline[] bars)
        {
            using MemoryStream bytes = new();
            using (ZipArchive archive = new(bytes, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var writer = new StreamWriter(archive.CreateEntry($"SOLUSDT-4h-2022-04-{day:00}.csv").Open());
                foreach (var bar in bars)
                    writer.WriteLine($"{bar.OpenMilliseconds},10,11,9,10,1,{bar.ExchangeCloseMilliseconds},10,1,1,1,0");
            }
            return bytes.ToArray();
        }
    }

    [Fact]
    public void NovemberSolSchedulePreservesRecordedTransitionAndRejectsGapsOrSyntheticSettlements()
    {
        DateTimeOffset start = new(2022, 11, 1, 0, 0, 0, TimeSpan.Zero);
        List<ResearchFundingRateObservation> rows = [];
        for (DateTimeOffset at = start; at < start.AddMonths(1);)
        {
            int interval = (at.Day, at.Hour) switch
            {
                ( < 9, _) or (9, < 20) or (18, >= 16) or ( > 18, _) => 8,
                (9, 20) or (10, 0) => 4,
                _ => 2
            };
            rows.Add(ResearchFundingRateObservation.Create("SOLUSDT", at.ToUnixTimeMilliseconds(), interval, 0m));
            at = at.AddHours((at.Day, at.Hour) switch
            {
                (9, 16) => 4,
                (18, 8) => 8,
                _ => interval
            });
        }
        Assert.Equal(165, rows.Count);
        PrizrakStudyCommand.RequireSolNovember2022Grid(rows);
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireFundingGrid(start, rows));
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireSolNovember2022Grid(rows[..^1]));
        var synthetic = ResearchFundingRateObservation.Create("SOLUSDT", start.AddDays(9).AddHours(2).ToUnixTimeMilliseconds(), 2, 0m);
        rows.Insert(29, synthetic);
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireSolNovember2022Grid(rows));
        rows.RemoveAt(30);
        Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireSolNovember2022Grid(rows));
    }

    [Fact]
    public async Task DispatchRejectsOverridesUnsafeOutputAndMissingPeriodSpecificArchives()
    {
        string root = Directory.CreateTempSubdirectory("prizrak-c-validation-").FullName;
        try
        {
            string input = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
            string output = Path.Combine(root, "output");
            await Reject("2025", output, 2, "Usage: signal-only prizrak-c-validation");
            await Reject("forward", output, 2, "Usage:", "--offset", "0.3");
            await Reject("forward", Path.Combine(input, "nested", "..", "out"), 1, "outside");
            await Reject("forward", root, 1, "new output");
            await Reject("forward", output, 1, "BTCUSDT-1h-2025-10.zip.receipt.json");
            await Reject("parity", output, 1, "BTCUSDT-1h-2025-01.zip.receipt.json");
            await Reject("2024", output, 1, "BTCUSDT-1h-2024-01.zip.receipt.json");
            Assert.Equal([input], Directory.GetFileSystemEntries(root));
            Assert.Empty(Directory.GetFileSystemEntries(input));

            async Task Reject(string period, string path, int code, string reason, params string[] extra)
            {
                using var stderr = new StringWriter(CultureInfo.InvariantCulture);
                Assert.Equal(code, await SignalOnlyCommand.RunAsync(
                    ["signal-only", "prizrak-c-validation", "--input", input, "--period", period, "--output", path, .. extra],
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
    public void CoverageRequiresUniqueGridAndCompleteHourlyRunoff()
    {
        var period = PrizrakStudyCommand.ValidationPeriod("2024")!;
        var report = Fixture(period);
        PrizrakStudyCommand.RequireCValidation(report, period);
        var first = report.Cells[0];
        Reject(report.Cells[1]);
        Reject(first with { Direction = "buy" });
        Reject(first with { LifetimeHours = 1 });
        Reject(first with { Run = first.Run with { HourlyEquity = new decimal[8448] } });
        Reject(first with { Run = first.Run with { Exit = "native" } });
        Reject(first with { Run = first.Run with { Candidates = 1 } });

        void Reject(PrizrakCValidationCell replacement) =>
            Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireCValidation(
                report with { Cells = [replacement, .. report.Cells.Skip(1)] }, period));
    }

    [Fact]
    public void SubmissionClockAndDirectionMustMatchTheFilledTradeAndCsv()
    {
        var period = PrizrakStudyCommand.ValidationPeriod("forward")!;
        var report = Fixture(period);
        var cells = report.Cells.ToArray();
        report = report with { Cells = cells };
        int index = Array.FindIndex(cells, c => c is { Direction: "long", Mask: 25, LifetimeHours: 4, OffsetAtr: 0.25m });
        DateTimeOffset at = period.EntryStart;
        PrizrakTrade trade = new("ETHUSDT", "Long", at.AddHours(3), at.AddHours(5),
            1m, 100m, 100m, 100m, 90m, 90m, null, 2m, 1.75m, 0.25m, 0m, 0m, 0m, 0, false, "fixture", []);
        var run = cells[index].Run with { Candidates = 1, Trades = [trade] };
        var filled = cells[index] with { SubmittedUtc = [at], Run = run };
        cells[index] = filled;
        PrizrakStudyCommand.RequireCValidation(report, period);
        string[] rows = PrizrakStudyCommand.Summary(report).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(172, rows.Length);
        Assert.StartsWith("mask,flags,direction,offsetAtr,lifetimeHours,exit,stress,", rows[0], StringComparison.Ordinal);
        Assert.StartsWith("25,side+adaptive+passive,long,0.25,4,common,1,1,1,", rows[index + 1], StringComparison.Ordinal);
        Assert.EndsWith(",1,0,1.75,0,0,0,", rows[index + 1], StringComparison.Ordinal);
        Reject(filled with { SubmittedUtc = [] });
        Reject(filled with { SubmittedUtc = [at.AddHours(4)] });
        Reject(filled with { Run = run with { Trades = [trade with { EntryUtc = at.AddHours(4) }] } });
        Reject(filled with { Run = run with { Trades = [trade with { Side = "Short" }] } });

        void Reject(PrizrakCValidationCell cell)
        {
            cells[index] = cell;
            Assert.Throws<InvalidDataException>(() => PrizrakStudyCommand.RequireCValidation(report, period));
        }
    }

    private static PrizrakCValidationReport Fixture(PrizrakStudyCommand.StudyPeriod period)
    {
        decimal[] marks = new decimal[(int)(period.DataEnd - period.EntryStart).TotalHours + 1];
        PrizrakRun run = new("C", "common", 1m, 0, new Dictionary<string, int>(), [], marks,
            0m, 0m, 0m, 0m, 0m, 0m, 0m, null, null, 0m, 0m, null);
        List<PrizrakCValidationCell> cells = [];
        foreach (string side in new[] { "both", "long", "short" })
        {
            foreach (decimal stress in new[] { 1m, 1.5m, 2m })
            {
                var scenario = run with { Stress = stress };
                cells.Add(new(0, side, 0m, 0, scenario) { SubmittedUtc = [] });
                foreach (int mask in new[] { 24, 25 })
                {
                    foreach (int lifetime in new[] { 1, 2, 4 })
                    {
                        foreach (decimal offset in new[] { 0.10m, 0.25m, 0.50m })
                            cells.Add(new(mask, side, offset, lifetime, scenario) { SubmittedUtc = [] });
                    }
                }
            }
        }
        return new(period.EntryStart, period.EntryEnd, 10_000m, ["BNBUSDT", "BTCUSDT", "ETHUSDT", "SOLUSDT", "XRPUSDT"], cells);
    }
}
