using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.App;
using TradingBot.Core;
using Xunit;
using Archive = TradingBot.App.StrategyProposalSignalScanner.CandidateArchive;
using Journal = TradingBot.App.StrategyProposalSignalScanner.CandidateJournal;

namespace TradingBot.IntegrationTests;

public sealed class ProposalImmutableCandidateArchiveTests : IDisposable
{
    private static readonly JsonSerializerOptions LegacyOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    private readonly string _root = Directory.CreateTempSubdirectory("tb-archive-fixture-").FullName;

    [Fact]
    public void FullArchiveKeepsEvictedIdentitiesAndAtomicallyRejectsConflictingRetries()
    {
        var j = Journal.Open(_root);
        j.Record(Enumerable.Range(1, 512).Select(Hit));
        j.Record([Hit(513)]);
        j.Record([Hit(-10)]); // Already older than every entry in Desktop's projection.
        Assert.Equal(512, j.Count);
        Assert.Equal(514, Archive.Read(_root).Count());
        Assert.Equal(0, Journal.Open(_root).Record([Hit(1)]));
        Assert.Throws<InvalidDataException>(() => j.Record([Hit(514), Hit(1) with { Stop = 2m }]));
        var all = Archive.Read(_root).ToArray();
        Assert.Equal(514, all.Length);
        Assert.DoesNotContain(all, x => x.Hit == Hit(514));
        Assert.Contains(all, x => x.Hit == Hit(1) && x.Origin == "observer");
        Assert.Equal(j.Recent(512), all.Take(512).Select(row => row.Hit));
    }

    [Fact]
    public void ReopenCompletesProjectionAfterArchiveCommitBeforeDesktopIntent()
    {
        var j = Journal.Open(_root);
        j.Record([Hit(1)]);
        Archive.Store(_root, [Hit(2)], "observer"); // durable side of the precise crash boundary
        Assert.Single(j.Recent(10));
        var recovered = Journal.Open(_root);
        Assert.Equal(new[] { Hit(2), Hit(1) }, recovered.Recent(10));
        Assert.Equal(0, recovered.Record([Hit(2)]));
        Assert.Equal(2, Archive.Read(_root).Count());
    }

    [Fact]
    public void LegacyImportPreservesV1BytesAndDoesNotInventTheUnobservedPrefix()
    {
        var path = Path.Combine(_root, Journal.FileName);
        byte[] page = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, candidates = new[] { Hit(99) } }, LegacyOptions);
        File.WriteAllBytes(path, page);
        Assert.Equal(Hit(99), Assert.Single(Journal.Open(_root).Recent(10)));
        Assert.Equal(page, File.ReadAllBytes(path));
        Assert.Equal("retained-v1-page", Assert.Single(Archive.Read(_root)).Origin);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, Archive.FileName),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        db.Open();
        using var q = db.CreateCommand();
        q.CommandText = "SELECT prefix FROM coverage";
        Assert.Equal("unknown-before-archive", q.ExecuteScalar());
    }

    [Fact]
    public void LegacyInterruptedRotationImportsBothVerifiedPagesBeforeEviction()
    {
        string path = Path.Combine(_root, Journal.FileName);
        var first = Enumerable.Range(1, 512).Reverse().Select(Hit).ToArray();
        var second = Enumerable.Range(2, 512).Reverse().Select(Hit).ToArray();
        byte[] prior = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, candidates = first }, LegacyOptions);
        byte[] next = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, candidates = second }, LegacyOptions);
        File.WriteAllBytes(path, prior);
        File.WriteAllBytes(path + Journal.IntentSuffix, JsonSerializer.SerializeToUtf8Bytes(new
        {
            owner = "trendbot-proposal-candidate-journal-v1",
            previousSha256 = Journal.Digest(prior),
            targetSha256 = Journal.Digest(next),
            page = next
        }));
        var j = Journal.Open(_root);
        Assert.Equal(second, j.Recent(512));
        var all = Archive.Read(_root).ToArray();
        Assert.Equal(513, all.Length);
        Assert.Equal(Hit(1), all[^1].Hit);
        Assert.All(all, row => Assert.Equal("retained-v1-page", row.Origin));
    }

    private static StrategyProposalSignalScanner.ProposalHit Hit(int i) =>
        new("Retest-Startup-v1", "Confirm First / Limit", "BTCUSDT", "4H",
            DateTimeOffset.UnixEpoch.AddHours(i - 1), DateTimeOffset.UnixEpoch.AddHours(i),
            DateTimeOffset.UnixEpoch.AddHours(i).AddSeconds(1), Direction.Long, 1m, .9m);

    public void Dispose() => Directory.Delete(_root, true);
}
