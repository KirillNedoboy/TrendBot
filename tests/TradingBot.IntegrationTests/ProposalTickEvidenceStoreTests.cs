using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class ProposalTickEvidenceStoreTests
{
    private const string Btc = "BTC-USDT-SWAP";
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Middle = Start.AddDays(1), End = Start.AddDays(2);
    private static readonly string SyntheticEvidence = new('A', 64);
    // Independent synthetic truth. The ledger's own declarations cannot authorize different fields.
    private static bool Witness(string id, ProposalTickEvidenceStore.Entry entry) =>
        id == Btc && entry.Tick == 0.01m && entry.EvidenceSha256 == SyntheticEvidence &&
        entry.KnownAt == entry.End && ((entry.Start == Start && (entry.End == Middle || entry.End == End))
            || (entry.Start == Middle && entry.End == End));

    [Fact]
    public void FilledExitTickObservationIsPointOnlyCausalVenueSpecificAndFailsClosed()
    {
        using var dir = new Temp();
        var store = new ProposalTickEvidenceStore(dir.Path);
        Assert.Null(store.LastObservedTickAt(Btc, Start));
        Assert.True(store.RecordPoint(Btc, 0.01m, Start, ProposalTickEvidenceStore.Rest, SyntheticEvidence));
        Assert.Null(store.LastObservedTickAt("ETHUSDT", Start));
        Assert.Null(store.LastObservedTickAt(Btc, Start.AddTicks(-1)));
        Assert.Equal(0.01m, store.LastObservedTickAt("BTCUSDT", Start.AddHours(4).AddMinutes(5)));
        Assert.Null(store.LastObservedTickAt(Btc, Start.AddHours(4).AddMinutes(5).AddTicks(1)));
        Assert.True(store.RecordGap(Btc, Start.AddMinutes(2), Start.AddMinutes(4), Start.AddMinutes(5)));
        Assert.Equal(0.01m, store.LastObservedTickAt(Btc, Start.AddMinutes(4)));
        Assert.Null(store.LastObservedTickAt(Btc, Start.AddMinutes(5)));
        Assert.True(store.RecordPoint(Btc, 0.1m, Start.AddMinutes(6), ProposalTickEvidenceStore.Rest));
        Assert.Null(store.LastObservedTickAt(Btc, Start.AddMinutes(6)));
        Assert.True(store.RecordPoint(Btc, 0.02m, Start.AddMinutes(7), ProposalTickEvidenceStore.Ws, SyntheticEvidence));
        Assert.Equal(0.02m, store.LastObservedTickAt(Btc, Start.AddMinutes(7)));
        Assert.Null(store.Resolve(Btc, Start, Start.AddMinutes(7), Start.AddMinutes(7)));
    }

    [Fact]
    public void IdenticalSnapshotsNeverGrantCoverageAndOtherContractsDoNotLeak()
    {
        using var dir = new Temp();
        var store = new ProposalTickEvidenceStore(dir.Path, Witness);
        Assert.True(store.ObserveRest(Btc, 0.01m, Start));
        Assert.True(store.RecordPoint(Btc, 0.01m, End, ProposalTickEvidenceStore.Ws));
        Assert.Null(store.Resolve(Btc, Start, End, End));
        Assert.False(store.ObserveRest("../BTC", 1m, End));
        Assert.False(store.ObserveRest(Btc, -1m, End));
        Assert.Null(store.Resolve("ETHUSDT", Start, End, End));
    }

    [Fact]
    public void AdjacentIndependentlyVerifiedIntervalsSurviveRestartButNotAsUntrustedJson()
    {
        using var dir = new Temp();
        var writer = new ProposalTickEvidenceStore(dir.Path);
        Assert.True(writer.RecordInterval(Btc, Start, Middle, Middle, 0.01m, SyntheticEvidence));
        Assert.True(writer.RecordInterval(Btc, Middle, End, End, 0.01m, SyntheticEvidence));
        Assert.Null(writer.Resolve(Btc, Start, End, End));
        var reader = new ProposalTickEvidenceStore(dir.Path, Witness);
        Assert.Equal(0.01m, reader.Resolve("BTCUSDT", Start, End, End));
        Assert.Equal(0.01m, reader.Resolve(Btc, Start, Middle, Middle));
        Assert.Null(reader.Resolve(Btc, Start, End, End.AddTicks(-1)));
        Assert.Null(reader.Resolve(Btc, Start.AddTicks(-1), End, End));
        Assert.Null(reader.Resolve(Btc, Start, End.AddTicks(1), End.AddTicks(1)));
        Assert.Null(reader.Resolve(Btc, Start, End, End.ToOffset(TimeSpan.FromHours(1))));
    }

    [Fact]
    public void LateGapBlocksPreviouslyCoveredWindowOnlyOnceKnown()
    {
        using var dir = new Temp();
        var store = new ProposalTickEvidenceStore(dir.Path, Witness);
        Assert.True(store.RecordInterval(Btc, Start, End, End, 0.01m, SyntheticEvidence));
        var later = End.AddMinutes(1);
        Assert.True(store.RecordGap(Btc, Middle.AddSeconds(-1), Middle, later));
        Assert.Equal(0.01m, store.Resolve(Btc, Start, End, End));
        Assert.Null(store.Resolve(Btc, Start, End, later));
        Assert.False(store.ObserveRest(Btc, 0.01m, End));
    }

    [Fact]
    public void NoBridgingMissingSecondNoAcceptingIncompatibleTickOrUnverifiedClaim()
    {
        using var dir = new Temp();
        var store = new ProposalTickEvidenceStore(dir.Path, (_, _) => true);
        Assert.True(store.RecordInterval(Btc, Start, Middle, Middle, 0.01m, SyntheticEvidence));
        Assert.True(store.RecordInterval(Btc, Middle.AddSeconds(1), End, End, 0.01m, SyntheticEvidence));
        Assert.Null(store.Resolve(Btc, Start, End, End));
        Assert.True(store.RecordInterval(Btc, Middle, End, End, 0.02m, SyntheticEvidence));
        Assert.Null(store.Resolve(Btc, Start, End, End));
        Assert.Null(new ProposalTickEvidenceStore(dir.Path, Witness).Resolve(Btc, Middle, End, End));
    }

    [Fact]
    public void ChangedObservationDuringIntervalInvalidatesEvenWithBothEndpointsAttested()
    {
        using var dir = new Temp();
        var store = new ProposalTickEvidenceStore(dir.Path, Witness);
        Assert.True(store.ObserveRest(Btc, 0.02m, Middle));
        Assert.True(store.RecordInterval(Btc, Start, End, End, 0.01m, SyntheticEvidence));
        Assert.Null(store.Resolve(Btc, Start, End, End));
    }

    [Fact]
    public void ReplayDoesNotModifyPayloadCorruptOrForeignLedgerNeverResolves()
    {
        using var dir = new Temp();
        var store = new ProposalTickEvidenceStore(dir.Path, Witness);
        Assert.True(store.RecordInterval(Btc, Start, End, End, 0.01m, SyntheticEvidence));
        string path = Assert.Single(Directory.GetFiles(dir.Path, "*.json"));
        byte[] original = File.ReadAllBytes(path);
        Assert.True(store.RecordInterval(Btc, Start, End, End, 0.01m, SyntheticEvidence));
        Assert.Equal(original, File.ReadAllBytes(path));
        File.Copy(path, path.Replace(Btc, "ETH-USDT-SWAP", StringComparison.Ordinal));
        Assert.Null(new ProposalTickEvidenceStore(dir.Path, (_, _) => true).Resolve("ETHUSDT", Start, End, End));
        File.WriteAllText(path, "{");
        Assert.Null(store.Resolve(Btc, Start, End, End));
        Assert.False(store.ObserveRest(Btc, 0.01m, End.AddSeconds(1)));
        Assert.Equal("{", File.ReadAllText(path));
    }

    [Fact]
    public void PendingUpdateOrUnavailableVerifierCannotCertifyPreviouslyCommittedResult()
    {
        using var dir = new Temp();
        var store = new ProposalTickEvidenceStore(dir.Path, Witness);
        Assert.True(store.RecordInterval(Btc, Start, End, End, 0.01m, SyntheticEvidence));
        Assert.Null(new ProposalTickEvidenceStore(dir.Path, (_, _) => throw new TimeoutException())
            .Resolve(Btc, Start, End, End));
        string path = Assert.Single(Directory.GetFiles(dir.Path, "*.json"));
        File.WriteAllText(path + ".pending", "{");
        Assert.Null(new ProposalTickEvidenceStore(dir.Path, Witness).Resolve(Btc, Start, End, End));
        Assert.False(store.RecordInterval(Btc, Start, End, End, 0.01m, SyntheticEvidence));
        Assert.Equal("{", File.ReadAllText(path + ".pending"));
    }

    [Fact]
    public void ConcurrentGapPublishedDuringVerificationInvalidatesOldLedgerSnapshot()
    {
        using var dir = new Temp();
        var writer = new ProposalTickEvidenceStore(dir.Path);
        Assert.True(writer.RecordInterval(Btc, Start, End, End, 0.01m, SyntheticEvidence));
        var reader = new ProposalTickEvidenceStore(dir.Path, (id, entry) =>
            writer.RecordGap(Btc, Middle, Middle, End) && Witness(id, entry));
        Assert.Null(reader.Resolve(Btc, Start, End, End));
        Assert.Null(new ProposalTickEvidenceStore(dir.Path, Witness).Resolve(Btc, Start, End, End));
    }

    private sealed class Temp : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("proposal-tick-evidence-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
