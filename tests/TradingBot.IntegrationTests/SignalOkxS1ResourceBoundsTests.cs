using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalOkxS1ResourceBoundsTests
{
    [Theory]
    [InlineData(0, 0, 4)]
    [InlineData(0, 16, 1)]
    [InlineData(0, 17, 0)]
    [InlineData(0, 18, 0)]
    [InlineData(6, 0, 1)]
    [InlineData(7, 0, 0)]
    [InlineData(8, 0, 0)]
    [InlineData(-1, 0, 0)]
    [InlineData(0, -1, 0)]
    [InlineData(0, long.MaxValue, 0)]
    public void ReadOfferRespectsSmallestRemainingLimit(int assembled, long input, int expected)
    {
        var limits = new SignalOkxS1ResourceBounds(frameBytes: 7, fragmentBytes: 4, inputBytes: 17);
        Assert.Equal(expected, limits.ReadCapacity(assembled, input));
    }

    [Theory]
    [InlineData(11L, 1L, 13L, true)]
    [InlineData(12L, 1L, 13L, true)]
    [InlineData(13L, 1L, 13L, false)]
    [InlineData(0L, 0L, 0L, true)]
    [InlineData(-1L, 1L, 1L, false)]
    [InlineData(0L, -1L, 1L, false)]
    [InlineData(0L, 1L, -1L, false)]
    [InlineData(long.MaxValue - 1, 1L, long.MaxValue, true)]
    [InlineData(long.MaxValue, 1L, long.MaxValue, false)]
    public void ArithmeticRejectsOverflowWithoutAllocating(long used, long count, long limit, bool admissible) =>
        Assert.Equal(admissible, SignalOkxS1ResourceBounds.CanConsume(used, count, limit));

    [Fact]
    public void ZeroNegativeOverflowAndCrossLimitConfigurationsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(inputBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(fragmentBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(serializedBytes: long.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(frameBytes: 1, fragmentBytes: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(rowsPerBatch: 2, totalRows: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(outputBytes: 3, markerBytes: 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(serializedBytes: 3, rowBytes: 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(sessionMilliseconds: 1, ackMilliseconds: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(shutdownMilliseconds: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SignalOkxS1ResourceBounds(jsonDepth: 17));
    }

    [Theory]
    [InlineData("1", 1, true)]
    [InlineData("яя", 4, true)]
    [InlineData("яяa", 0, false)]
    [InlineData("", 0, false)]
    public void MarkerCapIsMeasuredInUtf8Bytes(string marker, int count, bool admitted)
    {
        var limits = new SignalOkxS1ResourceBounds(outputBytes: 12, markerBytes: 4);
        Assert.Equal(8, limits.GzipBytes);
        Assert.Equal(admitted, limits.TryEncodeMarker(marker, 8, out byte[] bytes));
        Assert.Equal(count, bytes.Length);
        Assert.False(limits.TryEncodeMarker(marker, 9, out _));
        Assert.False(limits.TryEncodeMarker(marker, -1, out _));
        Assert.False(limits.TryEncodeMarker(new string((char)0xd800, 1), 0, out _));
    }

    [Fact]
    public void ARejectedRowProducesNoPartialSerializedBytes()
    {
        var limits = new SignalOkxS1ResourceBounds(serializedBytes: 10, rowBytes: 5);
        using var staging = limits.CreateRowBuffer();
        using var output = new MemoryStream();
        var options = new JsonSerializerOptions();
        Assert.Equal(4, staging.WriteRow("a", options, output, 0)); // Three bytes plus newline.
        Assert.Equal(5, staging.WriteRow("ab", options, output, 4)); // Row-limit equality.
        Assert.Equal(-1, staging.WriteRow("abc", options, output, 0)); // Above row limit.
        Assert.Equal(-1, staging.WriteRow("ab", options, output, 6)); // Above remaining total.
        Assert.Equal(-1, staging.WriteRow("a", options, output, long.MaxValue));
        Assert.Equal(5, staging.PeakBytes);
        Assert.Equal("\"a\"\n\"ab\"\n", Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public void CompressedQuotaAlsoAppliesToIncompressibleDataAndFinalization()
    {
        var limits = new SignalOkxS1ResourceBounds(outputBytes: 128, markerBytes: 16);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var output = new MemoryStream();
        using var sink = new SignalOkxMicrostructureCaptureCommand.CaptureSink(output, hash, limits.GzipBytes, _ => { });
        byte[] input = new byte[1024];
        new Random(823908).NextBytes(input);
        Assert.Throws<IOException>(() =>
        {
            using var gzip = new GZipStream(sink, CompressionLevel.NoCompression, leaveOpen: true);
            gzip.Write(input);
        });
        Assert.InRange(output.Length, 1, limits.GzipBytes);
        Assert.Equal(output.Length, sink.Length);
        Assert.Equal(SHA256.HashData(output.ToArray()), hash.GetHashAndReset());
    }
}

