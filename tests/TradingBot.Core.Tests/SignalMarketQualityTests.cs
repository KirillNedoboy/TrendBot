using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class SignalMarketQualityTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("depth")]
    [InlineData("partition")]
    public void UnknownBookCannotBeReplacedByOhlcvOrEstimatedCosts(string missing)
    {
        UtcTimestamp at = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        SignalMarketQualityObservation? book = new("fixture", new("BTCUSDT"), "BINANCE_USDM", "synthetic-book-fixture",
            at, at, 1, 0.01m, 100m, TimeSpan.FromSeconds(1));
        book = missing switch
        {
            "missing" => null,
            "stale" => book with { ObservedAt = new(at.Value.AddSeconds(-2)) },
            "future" => book with { AvailableAt = new(at.Value.AddSeconds(1)) },
            "depth" => book with { AvailableDepthNotional = 0m },
            "partition" => book with { Instrument = new("ETHUSDT") },
            _ => book
        };
        SignalEconomicsPolicy policy = new("fixture", false, null, null, null, null, null, 0.02m, null, null, null,
            FundingCostApplicability.Unknown, null, null);
        Assert.Equal(TradePlanState.Unknown, SignalMarketQualityEvaluator.Evaluate(book, new("BTCUSDT"),
            new("BINANCE_USDM", 0.1m), new(at, 1), policy).State);
    }
}
