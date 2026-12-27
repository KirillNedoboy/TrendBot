using Xunit;
using Scanner = TradingBot.App.StrategyProposalSignalScanner;

namespace TradingBot.IntegrationTests;

public sealed partial class StrategyProposalForwardRetestStartupTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DurableRestartBetweenTouchAndDecisionReproducesUninterruptedPendingSetup(bool prizrak, bool mirror)
    {
        using var reference = new Fixture(mirror, prizrakPath: prizrak);
        using var resumed = new Fixture(mirror, prizrakPath: prizrak);
        var token = TestContext.Current.CancellationToken;
        var a = reference.Feed(enablePrizrak: prizrak);
        var b = resumed.Feed(enablePrizrak: prizrak, commit: new Scanner.ForwardCutCommit(
            resumed.DirectoryPath, Scanner.CandidateJournal.Open(resumed.DirectoryPath)));
        await a.WarmRetestStartupAsync(reference.SeedClient, token);
        await b.WarmRetestStartupAsync(resumed.SeedClient, token);
        for (int i = 180; i <= 181; i++)
        {
            reference.Observe(i);
            resumed.Observe(i);
            await a.PollAsync(reference.Input, token);
            await b.PollAsync(resumed.Input, token);
        }

        var reopen = new Scanner.ForwardCutCommit(resumed.DirectoryPath, Scanner.CandidateJournal.Open(resumed.DirectoryPath));
        reopen.Recover();
        b = resumed.Feed(enablePrizrak: prizrak, commit: reopen);
        var duplicate = await b.PollAsync(resumed.Input, token);
        Assert.Empty(duplicate.Candidates);
        Assert.Equal("restored-post-seed-prefix-no-signal-replay", duplicate.FourHour!.RetestStartupV1);
        int before = resumed.SeedTransport.Requests.Count;
        reference.Observe(182);
        resumed.Observe(182);
        var expected = (await a.PollAsync(reference.Input, token)).Candidates;
        var actual = (await b.PollAsync(resumed.Input, token)).Candidates;
        Assert.Contains(expected, hit => hit.Strategy == (prizrak ? "Prizrak-Startup-v1" : "Retest-Startup-v1"));
        Assert.Equal(expected.ToArray(), actual.ToArray());
        Assert.Equal(before, resumed.SeedTransport.Requests.Count);
    }

    [Fact]
    public async Task InterruptedNoHitCutRestoresPendingSetupWithoutRepeatingOldDecision()
    {
        using var f = new Fixture(false);
        var token = TestContext.Current.CancellationToken;
        var journal = Scanner.CandidateJournal.Open(f.DirectoryPath);
        bool stop = false;
        var feed = f.Feed(commit: new Scanner.ForwardCutCommit(f.DirectoryPath, journal, step =>
        {
            if (stop && step == "state-candle") throw new IOException("simulated no-hit process failure");
        }));
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        f.Observe(180);
        Assert.Empty((await feed.PollAsync(f.Input, token)).Candidates);
        f.Observe(181);
        stop = true;
        await Assert.ThrowsAsync<Scanner.ForwardCutFailure>(() => feed.PollAsync(f.Input, token));
        var reopened = Scanner.CandidateJournal.Open(f.DirectoryPath);
        var commit = new Scanner.ForwardCutCommit(f.DirectoryPath, reopened);
        commit.Recover();
        commit.Recover();
        Assert.Equal(0, reopened.Count);
        feed = f.Feed(commit: commit);
        Assert.Empty((await feed.PollAsync(f.Input, token)).Candidates);
        f.Observe(182);
        var confirmation = (await feed.PollAsync(f.Input, token)).Candidates;
        Assert.Contains(confirmation, hit => hit.AnchorUtc == Close(180) && hit.CloseUtc == Close(182));
        Assert.Equal(confirmation.Count, Scanner.CandidateJournal.Open(f.DirectoryPath).Count);
    }

    [Fact]
    public async Task CorruptSeedCannotCreatePendingSetupOrBlockIndependentNativeCollection()
    {
        using var f = new Fixture(false);
        var token = TestContext.Current.CancellationToken;
        var commit = new Scanner.ForwardCutCommit(f.DirectoryPath, Scanner.CandidateJournal.Open(f.DirectoryPath));
        var feed = f.Feed(commit: commit);
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        f.Observe(180);
        await feed.PollAsync(f.Input, token);
        File.WriteAllText(Path.Combine(f.DirectoryPath, "prospective-4h-BTCUSDT.startup-seed-v1.json"), "{}");
        feed = f.Feed(commit: commit);
        f.Observe(181);
        var rejected = await feed.PollAsync(f.Input, token);
        Assert.StartsWith("blocked-startup-checkpoint:", rejected.FourHour!.RetestStartupV1, StringComparison.Ordinal);
        Assert.Empty(rejected.Candidates);
        Assert.Equal(Close(181), Scanner.ForwardFourFeed.DecodeForwardFour(Symbol,
            File.ReadAllBytes(Path.Combine(f.DirectoryPath, "prospective-4h-BTCUSDT.json")))[^1].Close);
    }

    [Fact]
    public async Task TerminalPrizrakTickFailureRemainsTerminalAfterRestart()
    {
        using var f = new Fixture(false, prizrakPath: true);
        var token = TestContext.Current.CancellationToken;
        var commit = new Scanner.ForwardCutCommit(f.DirectoryPath, Scanner.CandidateJournal.Open(f.DirectoryPath));
        var feed = f.Feed(enablePrizrak: true, commit: commit);
        await feed.WarmRetestStartupAsync(f.SeedClient, token);
        f.BlockTickWrites();
        f.Observe(180);
        var stopped = await feed.PollAsync(f.Input, token);
        Assert.Equal("blocked-tick-evidence-write", stopped.FourHour!.PrizrakStartupV1);
        feed = f.Feed(enablePrizrak: true, commit: commit);
        f.Observe(181);
        var next = await feed.PollAsync(f.Input, token);
        Assert.Equal("blocked-tick-evidence-write", next.FourHour!.PrizrakStartupV1);
        Assert.Equal("evaluated-fresh-4h-startup-v1", next.FourHour.RetestStartupV1);
    }
}
