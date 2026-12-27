using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using Xunit;
using Journal = TradingBot.App.StrategyProposalSignalScanner.CandidateJournal;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalCandidateJournalRecoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("trendbot-journal-recovery-").FullName;
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;
    private static readonly string[] VersionOneFields = ["version", "candidates"];
    private string Committed => Path.Combine(_root, Journal.FileName);
    private string Stage => Committed + Journal.StageSuffix;
    private string Intent => Committed + Journal.IntentSuffix;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OriginalDurableCandidateIsRecoveredExactlyOnceAcrossAtomicMove(bool afterMove)
    {
        Journal.Open(_root).Record([Hit(1)]);
        var retained = Hit(2);
        var journal = Journal.Open(_root, committed =>
        {
            if (committed == afterMove) throw new IOException("synthetic interruption");
        });
        Assert.Throws<IOException>(() => journal.Record([retained]));
        Assert.True(File.Exists(Intent));
        Assert.Equal(!afterMove, File.Exists(Stage));
        var reopened = Journal.Open(_root);
        Assert.Collection(reopened.Recent(10), got => Assert.Equal(retained, got), got => Assert.Equal(Hit(1), got));
        Assert.False(File.Exists(Stage));
        Assert.False(File.Exists(Intent));
        Assert.Equal(0, Journal.Open(_root).Record([retained]));
        Assert.Equal(2, Journal.Open(_root).Count);
        using var persisted = JsonDocument.Parse(File.ReadAllBytes(Committed));
        Assert.Equal(VersionOneFields, persisted.RootElement.EnumerateObject().Select(x => x.Name));
    }

    [Theory]
    [InlineData("corrupt-intent")]
    [InlineData("orphan-stage")]
    [InlineData("tampered-stage")]
    [InlineData("stale-parent")]
    [InlineData("oversized")]
    public void UnknownOrConflictingEvidenceStopsAndPreservesFiles(string fault)
    {
        Journal.Open(_root).Record([Hit(1)]);
        SimulateBeforeMove(Hit(2));
        var journalAtFault = File.ReadAllBytes(Committed);
        switch (fault)
        {
            case "corrupt-intent": File.WriteAllText(Intent, "{}"); break;
            case "orphan-stage": File.Move(Intent, Intent + ".unrelated-fixture"); break;
            case "tampered-stage": File.WriteAllText(Stage, "{}"); break;
            case "stale-parent": File.WriteAllText(Committed, """{"version":1,"candidates":[]}"""); break;
            case "oversized":
                using (var output = File.Open(Stage, FileMode.Open, FileAccess.Write)) output.SetLength(Journal.MaximumBytes + 1L);
                break;
        }
        byte[] snapshot = File.ReadAllBytes(Committed);
        byte[] stage = File.ReadAllBytes(Stage);
        byte[]? manifest = File.Exists(Intent) ? File.ReadAllBytes(Intent) : null;
        Assert.Throws<InvalidDataException>(() => Journal.Open(_root));
        Assert.Equal(snapshot, File.ReadAllBytes(Committed));
        if (fault != "stale-parent") Assert.Equal(journalAtFault, snapshot);
        Assert.Equal(stage, File.ReadAllBytes(Stage));
        if (manifest is not null) Assert.Equal(manifest, File.ReadAllBytes(Intent));
    }

    [Fact]
    public void ValidHashDoesNotPermitChangingAnExistingCandidate()
    {
        Journal.Open(_root).Record([Hit(1)]);
        SimulateBeforeMove(Hit(2));
        using var prior = JsonDocument.Parse(File.ReadAllBytes(Intent));
        string owner = prior.RootElement.GetProperty("owner").GetString()!;
        string previousSha256 = prior.RootElement.GetProperty("previousSha256").GetString()!;
        byte[] tampered = System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(Stage)
            .Replace("\"reference\":1", "\"reference\":2", StringComparison.Ordinal));
        string targetSha256 = Convert.ToHexString(SHA256.HashData(tampered));
        File.WriteAllBytes(Stage, tampered);
        File.WriteAllBytes(Intent, JsonSerializer.SerializeToUtf8Bytes(new { owner, previousSha256, targetSha256, page = tampered }));
        byte[] snapshot = File.ReadAllBytes(Committed);
        Assert.Throws<InvalidDataException>(() => Journal.Open(_root));
        Assert.Equal(snapshot, File.ReadAllBytes(Committed));
        Assert.Equal(tampered, File.ReadAllBytes(Stage));
    }

    [Fact]
    public void CompleteIntentBeforeStageIsRecoverable()
    {
        SimulateBeforeMove(Hit(1));
        File.Move(Stage, Stage + ".isolated-fixture");
        Assert.Equal(Hit(1), Assert.Single(Journal.Open(_root).Recent(5)));
        Assert.False(File.Exists(Intent));
        Assert.False(File.Exists(Stage));
    }

    [Fact]
    public void ChangedStageIsRefusedJustBeforeAtomicPublication()
    {
        Journal.Open(_root).Record([Hit(1)]);
        byte[] before = File.ReadAllBytes(Committed);
        var journal = Journal.Open(_root, committed =>
        {
            if (!committed) File.WriteAllText(Stage, "{}");
        });
        Assert.Throws<InvalidDataException>(() => journal.Record([Hit(2)]));
        Assert.Equal(before, File.ReadAllBytes(Committed));
        Assert.Equal("{}", File.ReadAllText(Stage));
        Assert.True(File.Exists(Intent));
    }

    private void SimulateBeforeMove(StrategyProposalSignalScanner.ProposalHit hit)
    {
        var journal = Journal.Open(_root, _ => throw new IOException("synthetic stop"));
        Assert.Throws<IOException>(() => journal.Record([hit]));
    }

    private static StrategyProposalSignalScanner.ProposalHit Hit(int hour) =>
        new("Retest-Startup-v1", "Confirm First / Limit", "BTCUSDT", "4H",
            Epoch.AddHours(hour - 1), Epoch.AddHours(hour), Epoch.AddHours(hour).AddSeconds(10), Direction.Long, 1m, .9m);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

