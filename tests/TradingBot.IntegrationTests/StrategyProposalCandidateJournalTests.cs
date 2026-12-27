using TradingBot.App;
using TradingBot.Core;
using Xunit;
using Journal = TradingBot.App.StrategyProposalSignalScanner.CandidateJournal;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalCandidateJournalTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("trendbot-candidate-journal-").FullName;
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
    private string PathToJournal => Path.Combine(_root, Journal.FileName);

    [Fact]
    public void RetainsCandidateAcrossEmptySnapshotAndDuplicateAfterRestart()
    {
        var hit = MakeHit(1);
        var journal = Journal.Open(_root);
        Assert.False(File.Exists(PathToJournal));
        Assert.Equal(1, journal.Record([hit]));
        byte[] persisted = File.ReadAllBytes(PathToJournal);
        var reopened = Journal.Open(_root);
        Assert.Equal(hit, Assert.Single(reopened.Recent(10)));
        Assert.Equal(0, reopened.Record([]));
        Assert.Equal(0, reopened.Record([hit]));
        Assert.Equal(persisted, File.ReadAllBytes(PathToJournal));
    }

    [Fact]
    public void RetainsNewestCandidatesAndKeepsVariantsSeparate()
    {
        var journal = Journal.Open(_root);
        journal.Record(Enumerable.Range(1, Journal.Capacity).Reverse().Select(index => MakeHit(index)));
        var newest = MakeHit(Journal.Capacity + 1);
        var variant = newest with { Strategy = "Retest", Variant = "Confirm First / Limit", Timeframe = "4H" };
        Assert.Equal(2, journal.Record([variant, newest]));
        var reopened = Journal.Open(_root);
        Assert.Equal(Journal.Capacity, reopened.Count);
        Assert.Equal(new[] { newest, variant }, reopened.Recent(2));
        Assert.DoesNotContain(MakeHit(1), reopened.Recent(Journal.Capacity));
        Assert.DoesNotContain(MakeHit(2), reopened.Recent(Journal.Capacity));
        Assert.InRange(new FileInfo(PathToJournal).Length, 1, Journal.MaximumBytes);
    }

    [Fact]
    public void ConflictingObservationDoesNotReplaceAuthoritativeCandidate()
    {
        var hit = MakeHit(1);
        var journal = Journal.Open(_root);
        journal.Record([hit]);
        byte[] previous = File.ReadAllBytes(PathToJournal);
        Assert.Throws<InvalidDataException>(() => journal.Record([hit with { Reference = 2m }]));
        Assert.Equal(previous, File.ReadAllBytes(PathToJournal));
        Assert.Equal(hit, Assert.Single(journal.Recent(1)));
    }

    [Fact]
    public void ExistingPendingFileCausesFailureWithoutChangingCommittedPage()
    {
        var hit = MakeHit(1);
        var journal = Journal.Open(_root);
        journal.Record([hit]);
        string pending = PathToJournal + ".pending";
        File.WriteAllText(pending, "incomplete test evidence");
        Assert.ThrowsAny<IOException>(() => journal.Record([MakeHit(2)]));
        Assert.Equal("incomplete test evidence", File.ReadAllText(pending));
        Assert.Equal(hit, Assert.Single(Journal.Open(_root).Recent(1)));
    }

    [Fact]
    public void RejectsOversizedOrUnsupportedFileInsteadOfSilentlyClearing()
    {
        using (var oversized = File.Create(PathToJournal)) oversized.SetLength(Journal.MaximumBytes + 1);
        Assert.Throws<InvalidDataException>(() => Journal.Open(_root));
        File.WriteAllText(PathToJournal, """{"version":2,"candidates":[]}""");
        Assert.Throws<InvalidDataException>(() => Journal.Open(_root));
        Assert.Equal("""{"version":2,"candidates":[]}""", File.ReadAllText(PathToJournal));
    }

    private static StrategyProposalSignalScanner.ProposalHit MakeHit(int index) =>
        new("Donchian", "accepted-close-breakout", "BTCUSDT", "1H",
            Start.AddHours(index - 1), Start.AddHours(index), Start.AddHours(index).AddSeconds(1),
            Direction.Long, 1m, null);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

