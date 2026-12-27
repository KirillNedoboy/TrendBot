using TradingBot.App;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalSignalScannerUniverseTests
{
    [Fact]
    public void ProposalCatalogDoesNotEnrollCandidatesOrAssumeCursorProvenance()
    {
        string[] enrolled = ["BTCUSDT", "ETHUSDT", "BNBUSDT", "XRPUSDT", "SOLUSDT"];
        var checkpoints = enrolled.ToDictionary(symbol => symbol, _ => 11L, StringComparer.Ordinal);
        checkpoints.Add("DOGEUSDT", 12);
        checkpoints.Add("FOREIGNUSDT", 99);
        var universe = StrategyProposalSignalScanner.BuildUniverseReadiness(enrolled,
            symbol => checkpoints.GetValueOrDefault(symbol));

        Assert.Equal(20, universe.Count);
        Assert.Equal(20, universe.Select(row => row.InstrumentId).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(enrolled, universe.Where(row => row.Enrolled).Select(row => row.Symbol));
        Assert.All(universe.Where(row => row.Enrolled), row => Assert.Empty(row.Blockers));
        Assert.DoesNotContain(universe, row => row.Symbol == "FOREIGNUSDT");
        var doge = Assert.Single(universe, row => row.InstrumentId == "DOGE-USDT-SWAP");
        Assert.False(doge.Enrolled);
        Assert.Equal(12L, doge.Local1HIntakeSequence);
        Assert.Collection(doge.Blockers,
            item => Assert.Equal("not-enrolled", item),
            item => Assert.Equal("instrument-metadata-unverified", item));
        Assert.All(universe.Where(row => !row.Enrolled && row.Symbol != "DOGEUSDT"), row =>
        {
            Assert.Equal(0L, row.Local1HIntakeSequence);
            Assert.Contains("no-local-1h-checkpoint", row.Blockers);
        });
    }

    [Fact]
    public void EnrolledSymbolWithNoReceiptsStaysExplicitlyBlocked()
    {
        var btc = Assert.Single(StrategyProposalSignalScanner.BuildUniverseReadiness(
            ["BTCUSDT"], _ => 0), row => row.Enrolled);
        Assert.Equal("BTC-USDT-SWAP", btc.InstrumentId);
        Assert.Equal("no-local-1h-checkpoint", Assert.Single(btc.Blockers));
    }
}
