using System.Diagnostics;
using System.Net;
using TradingBot.Infrastructure.History;
using Xunit;

namespace TradingBot.Infrastructure.Tests;

public sealed partial class HistoryProcessTests
{
    [Fact]
    public async Task KilledArchiveDownloadDiscardsOnlyItsStagingAndResumesVerifiedContent()
    {
        HistoryArchiveKey key = HistoryArchiveFixture.Key();
        byte[] zip = HistoryArchiveFixture.Zip(key, HistoryArchiveFixture.Row(key));
        if (Environment.GetEnvironmentVariable(ChildMode) == "archive-crash")
        {
            HistoryStorageOptions options = ChildOptions();
            string ready = Path.Combine(Path.GetDirectoryName(options.DataRoot)!, "archive-crash-ready");
            HistoryArchiveFixture.Handler handler = new(request => new(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.AbsolutePath.EndsWith(".CHECKSUM", StringComparison.Ordinal)
                    ? new StringContent(HistoryArchiveFixture.Hash(zip) + "  " + key.ArchiveName)
                    : new StreamContent(new PausingArchiveStream(zip, ready))
            });
            using SqliteHistoryStore writer = SqliteHistoryStore.OpenWriter(options, HistoryArchiveFixture.Policy(key));
            using BinanceHistoryArchiveImporter importer = new(writer, HistoryArchiveFixture.Authorization(HistoryArchiveFixture.Policy(key)),
                HistoryArchiveFixture.Options, HistoryArchiveFixture.After(key), handler);
            await importer.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
            throw new InvalidOperationException("Parent did not terminate scratch archive transfer.");
        }
        using HistoryStoreFixture fixture = new();
        using Process child = StartChild(fixture, nameof(KilledArchiveDownloadDiscardsOnlyItsStagingAndResumesVerifiedContent), "archive-crash");
        Task<string> output = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> error = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            string ready = Path.Combine(fixture.Workspace, "archive-crash-ready");
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            while (!File.Exists(ready))
            {
                if (child.HasExited) throw new InvalidOperationException("Scratch archive child exited before boundary: " + await output + await error);
                await Task.Delay(25, deadline.Token);
            }
            child.Kill(entireProcessTree: true); await child.WaitForExitAsync(deadline.Token);
            string archiveCache = Path.Combine(fixture.Options.DataRoot, "archive-cache");
            Assert.Single(Directory.GetFiles(archiveCache, "*.part"));
            await WaitForStagingFilesUnlockedAsync(archiveCache, deadline.Token);
            using SqliteHistoryStore recovered = await OpenWriterAfterChildExitAsync(
                fixture.Options, HistoryArchiveFixture.Policy(key), deadline.Token);
            Assert.Null(recovered.GetArchiveReceipt(key));
            Assert.Equal(0, HistoryStoreFixture.Count(recovered.DatabasePath, "history_accepted"));
            using BinanceHistoryArchiveImporter resume = new(recovered, HistoryArchiveFixture.Authorization(HistoryArchiveFixture.Policy(key)),
                HistoryArchiveFixture.Options, HistoryArchiveFixture.After(key), HistoryArchiveFixture.Serve(key, zip));
            HistoryArchiveImportResult result = await resume.ImportAsync(key, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1, result.NewlyCommittedRows); Assert.Equal(HistoryArchiveState.Verified, result.Receipt.State);
            Assert.Empty(Directory.GetFiles(archiveCache, "*.part"));
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(CancellationToken.None); }
            await output; await error;
        }
    }

    private static async Task WaitForStagingFilesUnlockedAsync(string archiveCacheDir, CancellationToken cancellationToken)
    {
        // Windows may briefly retain the killed child's open .part handle after WaitForExitAsync returns.
        foreach (string partFile in Directory.GetFiles(archiveCacheDir, "*.part"))
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using FileStream _ = new(partFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    break;
                }
                catch (IOException) when (attempt < 30)
                {
                    await Task.Delay(50, cancellationToken);
                }
            }
        }
    }

    private sealed class PausingArchiveStream(byte[] bytes, string ready) : Stream
    {
        private bool started;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!started)
            {
                int count = Math.Min(8, buffer.Length); bytes.AsMemory(0, count).CopyTo(buffer); started = true;
                return count;
            }
            await File.WriteAllTextAsync(ready, "ready", cancellationToken);
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            throw new IOException("Scratch transfer was not terminated.");
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
