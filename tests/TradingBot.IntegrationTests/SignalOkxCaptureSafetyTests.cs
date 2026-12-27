using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalOkxCaptureSafetyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tb-capture-test-").FullName;
    private string Events => Path.Combine(_root, "events.jsonl.gz");
    private string Summary => Path.Combine(_root, "capture-summary.json");

    private Task<int> RunAsync(Func<Action<object>, CancellationToken, Task> producer,
        CancellationToken cancellationToken, Func<string, long>? free = null, TextWriter? error = null) =>
        SignalOkxMicrostructureCaptureCommand.RunCoreAsync(
            ["signal-only", "okx-microstructure-capture", "--symbol", "SOLUSDT", "--output", _root,
                "--duration-seconds", "30", "--max-megabytes", "1"],
            TextWriter.Null, error ?? TextWriter.Null, producer, free ?? (_ => long.MaxValue), cancellationToken);

    [Fact]
    public async Task FinishesReadableGzipAndPublishesSummary()
    {
        Assert.Equal(0, await RunAsync((write, _) =>
        {
            write(new { sequence = 17 });
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken));
        Assert.True(File.Exists(Summary));
        using JsonDocument summary = JsonDocument.Parse(File.ReadAllText(Summary));
        Assert.True(summary.RootElement.GetProperty("hasRecords").GetBoolean());
        Assert.False(summary.RootElement.GetProperty("coverageVerified").GetBoolean());
        string actualHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Events)));
        Assert.Equal(actualHash, summary.RootElement.GetProperty("eventsSha256").GetString());
        using FileStream input = File.OpenRead(Events);
        using GZipStream gzip = new(input, CompressionMode.Decompress);
        using StreamReader reader = new(gzip);
        using JsonDocument record = JsonDocument.Parse(await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        Assert.Equal(17, record.RootElement.GetProperty("sequence").GetInt32());
    }

    [Fact]
    public async Task FaultAfterRecordCannotBecomeSuccessDuringShutdown()
    {
        const string sensitive = "synthetic-sensitive-message";
        using StringWriter errors = new();
        bool called = false;
        Assert.Equal(1, await RunAsync((write, _) =>
        {
            write(new { sequence = 1 });
            called = true;
            return Task.FromException(new IOException(sensitive));
        }, TestContext.Current.CancellationToken, error: errors));
        Assert.Contains(nameof(IOException), errors.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(sensitive, errors.ToString(), StringComparison.Ordinal);
        Assert.True(called);
        Assert.False(File.Exists(Summary));
    }

    [Fact]
    public async Task ExternalCancellationCannotPublishSuccess()
    {
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Assert.Equal(1, await RunAsync((write, token) =>
        {
            write(new { sequence = 1 });
            stop.Cancel();
            return Task.FromCanceled(token);
        }, stop.Token));
        Assert.True(stop.IsCancellationRequested);
        Assert.False(File.Exists(Summary));
    }

    [Fact]
    public async Task EmptyProducerCannotPublishSuccess()
    {
        Assert.Equal(1, await RunAsync((_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Summary));
    }

    [Theory]
    [InlineData("events.jsonl.gz")]
    [InlineData("capture-summary.json")]
    public async Task ExistingArtifactRemainsUnchanged(string name)
    {
        string original = Path.Combine(_root, name);
        File.WriteAllText(original, "previous");
        bool called = false;
        Assert.Equal(1, await RunAsync((_, _) =>
        {
            called = true;
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken));
        Assert.False(called);
        Assert.Equal("previous", File.ReadAllText(original));
        Assert.Equal(original, Assert.Single(Directory.GetFiles(_root)));
    }

    [Fact]
    public async Task LowSpaceRefusesBeforeProducer()
    {
        bool called = false;
        Assert.Equal(1, await RunAsync((_, _) =>
        {
            called = true;
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken, _ => 0));
        Assert.False(called);
        Assert.False(File.Exists(Summary));
    }

    [Fact]
    public async Task IncompressiblePayloadCannotExceedTotalOneMiB()
    {
        byte[] noise = new byte[1536 * 1024];
        new Random(1729).NextBytes(noise);
        bool called = false;
        Assert.Equal(1, await RunAsync((write, _) =>
        {
            called = true;
            write(new { noise });
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken));
        Assert.True(called);
        Assert.False(File.Exists(Summary));
        Assert.InRange(Directory.GetFiles(_root).Sum(path => new FileInfo(path).Length), 0L, 1024L * 1024);
    }

    [Fact]
    public async Task UnexpectedProducerCancellationIsNotARequestedStop()
    {
        bool called = false;
        Assert.Equal(1, await RunAsync((write, _) =>
        {
            write(new { sequence = 1 });
            called = true;
            return Task.FromCanceled(new CancellationToken(canceled: true));
        }, TestContext.Current.CancellationToken));
        Assert.True(called);
        Assert.False(File.Exists(Summary));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
