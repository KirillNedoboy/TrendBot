using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using TradingBot.Core;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.Infrastructure.Tests;

public sealed class BybitArchiveOrderBooksTests
{
    private static readonly DateOnly Day = new(2023, 8, 13);

    [Fact]
    public void NativeNoncontiguousUpdateIdsPreserveUnchangedLevelsAndAbsoluteDeletion()
    {
        using Fixture fixture = new();
        BybitBookArchiveCapture capture = fixture.Read();
        Assert.Equal(5, capture.Manifest.RawRows);
        Assert.Equal(1, capture.Manifest.OutsideDeclaredUtcDayRows);
        Assert.Equal(3, capture.Manifest.SelectedRows);
        Assert.Equal(3, capture.Manifest.NativeUpdateJumps);
        Assert.Equal(900, capture.Records[^1].Provenance.DepthMetadata!.FinalUpdateId);
        Assert.Null(capture.Records[^1].Provenance.DepthMetadata!.PreviousUpdateId);
        Assert.Equal(1002, capture.Records[^1].Provenance.SourceStableSequence);
        LiquidityHistoryAnalysisResult result = Calculate(capture.Records);
        Assert.Equal(3, result.Books.Count);
        Assert.Equal(8m, Assert.Single(result.Books[1].Asks, level => level.Price.Value == 101m).Quantity.Value);
        Assert.Equal(102m, Assert.Single(result.Books[2].Asks).Price.Value);
        Assert.Equal(99m, Assert.Single(result.Books[2].Bids).Price.Value);
        Assert.NotEqual(LaneCFeatureState.SequenceGap, result.SourceState);
        Assert.False(result.IsConfirmable);
    }

    [Fact]
    public void SourceSequenceModelsCannotBeMixedAndLegacyJsonBytesRemainUnchanged()
    {
        CaptureDepthMetadata legacy = new(100, 100, null, 1, true);
        const string oldJson = "{\"firstUpdateId\":100,\"finalUpdateId\":100,\"previousUpdateId\":null,\"recoveryGeneration\":1,\"isSnapshot\":true}";
        Assert.Equal(oldJson, CoreJsonSerializer.Serialize(legacy));
        Assert.Equal(legacy, CoreJsonSerializer.Deserialize<CaptureDepthMetadata>(oldJson));
        using Fixture fixture = new();
        BybitBookArchiveCapture capture = fixture.Read();
        UtcTimestamp time = capture.Records[^1].EventTime;
        BookDelta other = new("other-venue", new("BNBUSDT"), time, [new(new(99m), new(1m))], [new(new(101m), new(1m))]);
        CaptureEnvelope mixed = CaptureEnvelope.FromMarketEvent("other-venue", 5, other, time, time, 5,
            new("other-venue", "depth", null, other.EventId, null, new([]), legacy));
        LiquidityHistoryAnalysisResult result = Calculate(new(capture.Records.Concat([mixed])));
        Assert.Equal(LaneCFeatureState.Conflict, result.SourceState);
        Assert.False(result.IsConfirmable);
    }

    [Fact]
    public void NativeRestartSnapshotReplacesBookBeforeTheNewUpdateEpoch()
    {
        using Fixture fixture = new(restart: true);
        BybitBookArchiveCapture capture = fixture.Read();
        LiquidityHistoryAnalysisResult result = Calculate(capture.Records);
        Assert.Equal(1, capture.Records[2].Provenance.DepthMetadata!.FinalUpdateId);
        Assert.Equal(2, capture.Records[2].Provenance.DepthMetadata!.RecoveryGeneration);
        Assert.Equal(97m, Assert.Single(result.Books[2].Bids).Price.Value);
        Assert.DoesNotContain(result.Books[3].Bids, level => level.Price.Value == 99m);
        Assert.Equal(104m, Assert.Single(result.Books[3].Asks).Price.Value);
        Assert.NotEqual(LaneCFeatureState.SequenceGap, result.SourceState);
    }

    [Fact]
    public void WrongHashMissingSnapshotAndSampleBudgetCannotBecomeAcceptedHistory()
    {
        using Fixture fixture = new();
        Assert.Throws<InvalidDataException>(() => fixture.Read(new string('0', 64)));
        Assert.Throws<InvalidDataException>(() => fixture.Read(maximum: 2));
        using Fixture missing = new(firstSnapshot: false);
        Assert.Throws<InvalidDataException>(() => missing.Read());
    }

    private static LiquidityHistoryAnalysisResult Calculate(ImmutableValueList<CaptureEnvelope> records)
    {
        UtcTimestamp cut = new(new DateTimeOffset(2023, 8, 13, 0, 0, 5, TimeSpan.Zero));
        return LiquidityHistoryAnalytics.Calculate(new(new("BNBUSDT"), records, new(cut, 10), "Bybit-archive-test;no-original-availability"),
            new("test-book", new("test-native-book", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), 2, 10), 2m, 10));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        private readonly string _path;
        private readonly string _hash;
        public Fixture(bool firstSnapshot = true, bool restart = false)
        {
            Directory.CreateDirectory(_directory);
            _path = System.IO.Path.Combine(_directory, "book.zip");
            long start = new DateTimeOffset(2023, 8, 13, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            string type = firstSnapshot ? "snapshot" : "delta";
            string[] rows =
            [
                Row(type, start, 500, 1000, "[[\"99\",\"10\"],[\"98\",\"5\"]]", "[[\"101\",\"8\"]]"),
                Row("delta", start + 100, 600, 1001, "[[\"99\",\"6\"]]", "[[\"102\",\"5\"]]"),
                Row("delta", start + 200, 900, 1002, "[[\"98\",\"0\"]]", "[[\"101\",\"0\"]]"),
                Row("delta", start + 60000, 999, 1003, "[[\"99\",\"999\"]]", "[]"),
                Row("delta", start + 86400038, 1000, 1004, "[]", "[[\"102\",\"999\"]]")
            ];
            if (restart)
            {
                rows[2] = Row("snapshot", start + 200, 1, 1002, "[[\"97\",\"3\"]]", "[[\"103\",\"4\"]]");
                rows[3] = Row("delta", start + 300, 2, 1003, "[[\"98\",\"2\"]]", "[[\"103\",\"0\"],[\"104\",\"4\"]]");
            }
            using (FileStream stream = File.Create(_path))
            using (ZipArchive zip = new(stream, ZipArchiveMode.Create))
            using (StreamWriter writer = new(zip.CreateEntry("2023-08-13_BNBUSDT_ob500.data").Open(), new UTF8Encoding(false)))
                writer.Write(string.Join('\n', rows) + "\n");
            using FileStream input = File.OpenRead(_path);
            _hash = Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
        }
        public BybitBookArchiveCapture Read(string? hash = null, int maximum = 10) => BybitArchiveOrderBooks.Read(_path, "BNBUSDT", Day,
            hash ?? _hash, TimeSpan.FromSeconds(5), TimeSpan.Zero, maximum, TestContext.Current.CancellationToken);
        public void Dispose() => Directory.Delete(_directory, true);
        private static string Row(string type, long time, long update, long sequence, string bids, string asks) =>
            $"{{\"topic\":\"orderbook.500.BNBUSDT\",\"type\":\"{type}\",\"ts\":{time},\"data\":{{\"s\":\"BNBUSDT\",\"u\":{update},\"seq\":{sequence},\"b\":{bids},\"a\":{asks}}}}}";
    }
}
