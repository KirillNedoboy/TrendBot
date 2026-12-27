using System.Globalization;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Infrastructure;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalRetestStartupWatchCliTests : IDisposable
{
    private const string Seed = "twenty-forward-watch-decision-ticks-v1-retest-seed";
    private const string Shared = "twenty-forward-watch-startup-v1";
    private const string DecisionTicks = "twenty-forward-watch-decision-ticks-v1";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("proposal-seed-watch-cli-");

    [Theory]
    [InlineData(Seed, 20, true, true)]
    [InlineData(Seed, 8, true, false)]
    [InlineData(Seed, 40, true, false)]
    [InlineData(Shared, 20, true, true)]
    [InlineData(Shared, 8, true, false)]
    [InlineData(DecisionTicks, 20, false, false)]
    public async Task SeedProbeIsExplicitSeparateWindowedAndCancelled(string mode, int minute,
        bool createsSeed, bool requestsSeed)
    {
        SeedReadonlySource();
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var ordinary = new HangingHttp();
        using var seed = new HangingHttp();
        int seedClients = 0;
        var transport = new StrategyProposalSignalScanner.ObserverTransportOverrides(() => ordinary, () =>
        {
            Interlocked.Increment(ref seedClients);
            return seed;
        });

        Task<int> run = Run([StrategyProposalSignalScanner.CommandName, mode], stdout, stderr, minute,
            transport, cancel.Token);
        try
        {
            Uri ordinaryRequest = await ordinary.First.Task.WaitAsync(TimeSpan.FromSeconds(4), cancel.Token);
            Assert.Equal("/api/v5/public/instruments", ordinaryRequest.AbsolutePath);
            Assert.Equal(createsSeed ? 1 : 0, Volatile.Read(ref seedClients));
            if (requestsSeed)
            {
                Uri seedRequest = await seed.First.Task.WaitAsync(TimeSpan.FromSeconds(4), cancel.Token);
                Assert.Equal("https", seedRequest.Scheme);
                Assert.Equal("/api/v5/public/instruments", seedRequest.AbsolutePath);
                Assert.Contains("?instType=SWAP&instId=", seedRequest.Query, StringComparison.Ordinal);
            }
            else
            {
                Assert.False(seed.First.Task.IsCompleted);
            }
        }
        finally
        {
            await cancel.CancelAsync();
        }
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken));
        Assert.Empty(stderr.ToString());
        Assert.Equal(requestsSeed, seed.First.Task.IsCompleted);
        Assert.Equal(createsSeed, seed.Disposed);
        if (requestsSeed) Assert.True(seed.Cancelled.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ExistingStopFlagPreventsSeedClientAndAnyRequests()
    {
        SeedReadonlySource();
        string outputPath = OutputDirectory();
        File.WriteAllText(Path.Combine(outputPath, "stop.request"), "");
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        using var ordinary = new HangingHttp();
        var transport = new StrategyProposalSignalScanner.ObserverTransportOverrides(() => ordinary, NeverCreate);
        Assert.Equal(0, await Run([StrategyProposalSignalScanner.CommandName, Seed], stdout, stderr, 20,
            transport, TestContext.Current.CancellationToken));
        Assert.False(ordinary.First.Task.IsCompleted);
        Assert.Empty(stderr.ToString());
        using var status = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(outputPath, "status.json")));
        Assert.Equal("stopped", status.RootElement.GetProperty("state").GetString());
        Assert.Equal(0, status.RootElement.GetProperty("persistedCandidates").GetInt32());
    }

    [Fact]
    public async Task ExistingObserverLeaseAndAdditionalArgumentsCannotStartPreload()
    {
        string outputPath = OutputDirectory();
        using var lease = new FileStream(Path.Combine(outputPath, "observer.lock"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var stdout = new StringWriter(CultureInfo.InvariantCulture);
        using var stderr = new StringWriter(CultureInfo.InvariantCulture);
        using var ordinary = new HangingHttp();
        var transport = new StrategyProposalSignalScanner.ObserverTransportOverrides(() => ordinary, NeverCreate);
        Assert.Equal(1, await Run([StrategyProposalSignalScanner.CommandName, Seed], stdout, stderr, 20,
            transport, TestContext.Current.CancellationToken));
        Assert.Equal("Observer stopped: IOException", stderr.ToString().TrimEnd());
        Assert.False(ordinary.First.Task.IsCompleted);
        Assert.False(File.Exists(Path.Combine(outputPath, "status.json")));
        Assert.Equal(2, await Run([StrategyProposalSignalScanner.CommandName, Seed, "--force"], stdout, stderr, 20,
            new(NeverCreate, NeverCreate), TestContext.Current.CancellationToken));
        Assert.Contains("Usage:", stderr.ToString(), StringComparison.Ordinal);
    }

    private static HttpMessageHandler NeverCreate() => throw new InvalidOperationException("Transport must not start.");

    private Task<int> Run(string[] args, TextWriter stdout, TextWriter stderr, int minute,
        StrategyProposalSignalScanner.ObserverTransportOverrides transport, CancellationToken token) =>
        StrategyProposalSignalScanner.RunAtRootAsync(args, stdout, stderr, _root.FullName, new Clock(minute), null,
            transport, token);

    private string OutputDirectory() => Directory.CreateDirectory(
        Path.Combine(_root.FullName, StrategyProposalSignalScanner.OutputDirectory)).FullName;

    private void SeedReadonlySource()
    {
        string source = Path.Combine(_root.FullName, ConfirmedBreakoutObserver.SourceDirectory);
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "launch.json"),
            """{"kind":"desktop-isolated-public-signal-only-launch","marketData":"okx","execution":"none"}""");
        using (SqliteNativeBarInputLedger.Open(Path.Combine(source, "native-bars.sqlite"))) { }
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class Clock(int minute) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 18, 13, minute, 0, TimeSpan.Zero);
    }

    private sealed class HangingHttp : HttpMessageHandler
    {
        internal TaskCompletionSource<Uri> First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is not { } uri) throw new InvalidOperationException("Missing test target.");
            First.TrySetResult(uri);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
            throw new InvalidOperationException("Unexpected transport completion.");
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
