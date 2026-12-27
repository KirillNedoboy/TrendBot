using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalOkxCapturePublicationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tb-capture-publication-");

    private static Task<int> RunAsync(string directory, Func<string, long> freeBytes, CancellationToken token) =>
        SignalOkxMicrostructureCaptureCommand.RunCoreAsync(
            ["signal-only", "okx-microstructure-capture", "--symbol", "SOLUSDT", "--output", directory,
                "--duration-seconds", "30", "--max-megabytes", "1"],
            TextWriter.Null, TextWriter.Null, (write, _) =>
            {
                write(new { sequence = 17 });
                write(new { sequence = 18 });
                return Task.CompletedTask;
            }, freeBytes, token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalSpaceCheckCannotPublishSuccessAfterLateFault(bool cancelAtFinalCheck)
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        string control = _root.CreateSubdirectory("control").FullName;
        int lastCheck = 0;
        Assert.Equal(0, await RunAsync(control, _ =>
        {
            lastCheck++;
            return long.MaxValue;
        }, token));
        Assert.True(lastCheck >= 3);

        string gzipPath = Path.Combine(control, "events.jsonl.gz");
        string controlSummary = Path.Combine(control, "capture-summary.json");
        byte[] gzipBytes = File.ReadAllBytes(gzipPath);
        byte[] summaryBytes = File.ReadAllBytes(controlSummary);
        using JsonDocument summary = JsonDocument.Parse(summaryBytes);
        JsonElement receipt = summary.RootElement;
        Assert.True(receipt.GetProperty("synthetic").GetBoolean());
        Assert.False(receipt.GetProperty("coverageVerified").GetBoolean());
        Assert.Equal(2, receipt.GetProperty("marketRecordsWritten").GetInt32());
        Assert.Equal(gzipBytes.LongLength, receipt.GetProperty("compressedBytes").GetInt64());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(gzipBytes)), receipt.GetProperty("eventsSha256").GetString());
        Assert.InRange(gzipBytes.Length + summaryBytes.Length, 1, 1024 * 1024);
        using MemoryStream source = new(gzipBytes);
        using GZipStream gzip = new(source, CompressionMode.Decompress);
        using StreamReader reader = new(gzip, Encoding.UTF8);
        using JsonDocument first = JsonDocument.Parse(Assert.IsType<string>(await reader.ReadLineAsync(token)));
        using JsonDocument second = JsonDocument.Parse(Assert.IsType<string>(await reader.ReadLineAsync(token)));
        Assert.Equal(17, first.RootElement.GetProperty("sequence").GetInt32());
        Assert.Equal(18, second.RootElement.GetProperty("sequence").GetInt32());
        Assert.Null(await reader.ReadLineAsync(token));

        string fault = _root.CreateSubdirectory("fault").FullName;
        int currentCheck = 0;
        Assert.Equal(1, await RunAsync(fault, _ =>
        {
            if (++currentCheck != lastCheck)
            {
                return long.MaxValue;
            }

            if (cancelAtFinalCheck)
            {
                stop.Cancel();
                return long.MaxValue;
            }

            return 0;
        }, stop.Token));
        Assert.Equal(lastCheck, currentCheck);
        string orphan = Path.Combine(fault, "events.jsonl.gz");
        Assert.Equal(gzipBytes, File.ReadAllBytes(orphan));
        string summaryPath = Path.Combine(fault, "capture-summary.json");
        Assert.False(File.Exists(summaryPath));
        Assert.Equal(cancelAtFinalCheck, File.Exists(summaryPath + ".pending"));
    }

    public void Dispose() => _root.Delete(recursive: true);
}

