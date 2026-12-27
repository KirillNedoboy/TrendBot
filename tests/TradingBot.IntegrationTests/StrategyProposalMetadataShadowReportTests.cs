using System.Text;
using TradingBot.App.MarketData;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class StrategyProposalMetadataShadowReportTests
{
    private static readonly DateTimeOffset Decision = DateTimeOffset.FromUnixTimeSeconds(1700000000);
    private static byte[] Metadata(string id) => Encoding.UTF8.GetBytes("{\"code\":\"0\",\"data\":[{\"instId\":\"" + id + "\",\"instType\":\"SWAP\",\"ctType\":\"linear\",\"settleCcy\":\"USDT\",\"state\":\"live\",\"ctValCcy\":\"DOGE\",\"tickSz\":\"0.01\",\"lotSz\":\"1\",\"minSz\":\"1\",\"ctVal\":\"1\",\"listTime\":\"1600000000000\"}]}");

    [Fact]
    public void SyntheticWireInputRemainsUnverifiedAndDoesNotBecomeAdmission()
    {
        var input = new StrategyProposalMetadataShadowReport.Input("DOGE-USDT-SWAP", Metadata("DOGE-USDT-SWAP"), Decision);
        var rows = StrategyProposalMetadataShadowReport.Inspect(Decision, [input]);
        Assert.Equal(20, rows.Count);
        var doge = Assert.Single(rows, x => x.Instrument == "DOGE-USDT-SWAP");
        Assert.Equal("parsed-origin-unverified", doge.Status);
        Assert.NotNull(doge.PayloadSha256);
        Assert.False(doge.CanAdmit);
        Assert.Equal("metadata-missing", Assert.Single(rows, x => x.Instrument == "ADA-USDT-SWAP").Status);
    }

    [Fact]
    public void FutureObservationIsNotVisibleAtEarlierDecisionEvenWithEarlierListing()
    {
        var input = new StrategyProposalMetadataShadowReport.Input("DOGE-USDT-SWAP", Metadata("DOGE-USDT-SWAP"), Decision.AddSeconds(1));
        var result = Assert.Single(StrategyProposalMetadataShadowReport.Inspect(Decision, [input]), x => x.Instrument == input.Instrument);
        Assert.Equal("observed-after-decision", result.Status);
        Assert.Null(result.PayloadSha256);
        Assert.False(result.CanAdmit);
    }

    [Fact]
    public void RejectsMismatchedPayloadDuplicateAndOffCatalogInputs()
    {
        var wrong = new StrategyProposalMetadataShadowReport.Input("ADA-USDT-SWAP", Metadata("DOGE-USDT-SWAP"), Decision);
        var result = Assert.Single(StrategyProposalMetadataShadowReport.Inspect(Decision, [wrong]), x => x.Instrument == wrong.Instrument);
        Assert.Equal("invalid-metadata", result.Status);
        Assert.False(result.CanAdmit);
        var doge = new StrategyProposalMetadataShadowReport.Input("DOGE-USDT-SWAP", Metadata("DOGE-USDT-SWAP"), Decision);
        Assert.Throws<InvalidDataException>(() => StrategyProposalMetadataShadowReport.Inspect(Decision, [doge, doge]));
        Assert.Throws<InvalidDataException>(() => StrategyProposalMetadataShadowReport.Inspect(Decision, [doge with { Instrument = "OTHER-USDT-SWAP" }]));
    }
}
