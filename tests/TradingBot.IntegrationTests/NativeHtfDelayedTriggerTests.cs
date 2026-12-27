using TradingBot.App;
using TradingBot.Exchange.Binance;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed partial class NativePublicKlineFeedTests
{
    [Fact]
    public async Task DelayedNativeTriggerUsesEventTimeNotReceiptTimeForHtfCut()
    {
        using FeedFixture fixture = await CreateFixtureAsync();
        BinanceKline eligible = CreateKline(ContextOpen, "1h", true);
        BinanceKline future = CreateKline(CoClose, "1h", true);
        BinanceKline primary = CreateKline(PrimaryOpen, "15m", true);
        string eligibleId = BinanceKlineIdentity.Create("BTCUSDT", "1h",
            eligible.OpenTimeMilliseconds).EventId;
        string futureId = BinanceKlineIdentity.Create("BTCUSDT", "1h",
            future.OpenTimeMilliseconds).EventId;

        Assert.Equal(BinanceKlineIngestionStatus.Accepted,
            fixture.Feed.Accept(CreateEnvelope(eligible, CoClose.AddSeconds(1))).Status);
        DateTimeOffset laterContextReceipt = CoClose.AddHours(1).AddSeconds(1);
        Assert.Equal(BinanceKlineIngestionStatus.Accepted,
            fixture.Feed.Accept(CreateEnvelope(future, laterContextReceipt)).Status);

        NativePublicKlineEvaluation cut = Assert.IsType<NativePublicKlineEvaluation>(
            fixture.Feed.Accept(CreateEnvelope(primary, laterContextReceipt.AddSeconds(1))).Evaluation);
        Assert.Equal(eligibleId, cut.HtfCutEventId);
        Assert.Contains(cut.Input.HtfBars,
            bar => StringComparer.Ordinal.Equals(bar.Bar.EventId, eligibleId));
        Assert.DoesNotContain(cut.Input.HtfBars,
            bar => StringComparer.Ordinal.Equals(bar.Bar.EventId, futureId));
    }
}
