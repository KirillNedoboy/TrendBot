using TradingBot.Core;
using Xunit;

namespace TradingBot.Core.Tests;

public sealed class ResearchExecutionCostContractsTests
{
    [Theory]
    [InlineData(Direction.Long, ResearchFillRole.Entry, 100.01, 0.1, 100.1)]
    [InlineData(Direction.Long, ResearchFillRole.Stop, 95.09, 0.1, 95.0)]
    [InlineData(Direction.Long, ResearchFillRole.Target, 110.09, 0.1, 110.0)]
    [InlineData(Direction.Short, ResearchFillRole.Entry, 100.09, 0.1, 100.0)]
    [InlineData(Direction.Short, ResearchFillRole.Stop, 105.01, 0.1, 105.1)]
    [InlineData(Direction.Short, ResearchFillRole.Target, 90.01, 0.1, 90.1)]
    public void ConservativePriceRoundsAdverselyForEveryDirectionAndRole(
        Direction direction, ResearchFillRole role, decimal rawPrice, decimal tickSize, decimal expected)
    {
        ResearchSymbolFilters filters = new(tickSize, 0.001m, 0.001m, 5m);
        decimal quantized = filters.ConservativePrice(direction, role, rawPrice);
        Assert.Equal(expected, quantized);
    }

    [Fact]
    public void SymbolFiltersFloorQuantityAndRejectBelowMinimums()
    {
        ResearchSymbolFilters filters = new(0.1m, 0.01m, 0.05m, 10m);
        Assert.Equal(0.12m, filters.FloorQuantity(0.129m));
        Assert.Equal("declared-snapshot-not-pit", filters.SourceBasis);
        Assert.False(filters.MeetsMinimums(0.04m, 1000m));
        Assert.False(filters.MeetsMinimums(0.05m, 100m));
        Assert.True(filters.MeetsMinimums(0.05m, 200m));
    }

    [Fact]
    public void VolatilitySlippageScalesWithCausalAtrAndFailsClosedWhenAtrUnavailable()
    {
        ResearchVolatilitySlippageModel model = new(1.0m, 0.10m);
        // ATR = 2.0, Price = 100.0 => ATR/Price = 0.02 => * 10000 = 200 bps => 1.0 + 0.10 * 200 = 21.0 bps
        Assert.Equal(21.0m, model.CalculateSlippageBps(2.0m, 100.0m));
        Assert.Null(model.CalculateSlippageBps(null, 100.0m));
        Assert.Null(model.CalculateSlippageBps(0m, 100.0m));
        Assert.Null(model.CalculateSlippageBps(-1m, 100.0m));
    }

    [Fact]
    public void StressMultiplierScalesOnlyVariableExecutionCostsNotExchangeFees()
    {
        ResearchExecutionCostProfile baseProfile = new(
            "vip0-base-v1",
            makerFeeBps: 2m,
            takerFeeBps: 5m,
            halfSpreadBps: 1.5m,
            new ResearchVolatilitySlippageModel(1.0m, 0.10m),
            ResearchLiquidityRole.Taker,
            ResearchLiquidityRole.Maker,
            ResearchLiquidityRole.Taker);

        ResearchExecutionCostProfile stress15 = baseProfile.WithStressMultiplier(1.5m);
        ResearchExecutionCostProfile stress20 = baseProfile.WithStressMultiplier(2.0m);

        // Fees stay 1.0x under all stress multipliers
        Assert.Equal(0.0005m, baseProfile.FeeRateFor(ResearchFillRole.Entry));
        Assert.Equal(0.0005m, stress15.FeeRateFor(ResearchFillRole.Entry));
        Assert.Equal(0.0005m, stress20.FeeRateFor(ResearchFillRole.Entry));
        Assert.Equal(0.0002m, stress20.FeeRateFor(ResearchFillRole.Target));

        // Taker leg: halfSpread = 1.5 bps, slip = 1.0 + 0.10 * (1 / 100) * 10000 = 11.0 bps
        var baseVar = baseProfile.VariableExecutionRatesFor(ResearchFillRole.Entry, 1m, 100m);
        var s15Var = stress15.VariableExecutionRatesFor(ResearchFillRole.Entry, 1m, 100m);
        var s20Var = stress20.VariableExecutionRatesFor(ResearchFillRole.Entry, 1m, 100m);

        Assert.NotNull(baseVar);
        Assert.NotNull(s15Var);
        Assert.NotNull(s20Var);
        Assert.Equal(0.00015m, baseVar.Value.HalfSpreadRate);
        Assert.Equal(0.0011m, baseVar.Value.SlippageRate);
        Assert.Equal(0.000225m, s15Var.Value.HalfSpreadRate);
        Assert.Equal(0.00165m, s15Var.Value.SlippageRate);
        Assert.Equal(0.0003m, s20Var.Value.HalfSpreadRate);
        Assert.Equal(0.0022m, s20Var.Value.SlippageRate);

        // Maker leg: zero spread and zero slippage even under 2.0x stress and even without ATR
        var makerVar = stress20.VariableExecutionRatesFor(ResearchFillRole.Target, null, 100m);
        Assert.NotNull(makerVar);
        Assert.Equal(0m, makerVar.Value.HalfSpreadRate);
        Assert.Equal(0m, makerVar.Value.SlippageRate);

        // Taker leg without ATR fails closed
        Assert.Null(baseProfile.VariableExecutionRatesFor(ResearchFillRole.Stop, null, 100m));
    }

    [Fact]
    public void CostProfileAndFiltersRoundTripDeterministicallyThroughCoreJson()
    {
        ResearchExecutionCostProfile profile = new(
            "vip0-base-v1",
            2m,
            5m,
            1.5m,
            new ResearchVolatilitySlippageModel(1.0m, 0.05m),
            ResearchLiquidityRole.Taker,
            ResearchLiquidityRole.Taker,
            ResearchLiquidityRole.Taker,
            1.5m);
        string json = CoreJsonSerializer.Serialize(profile);
        ResearchExecutionCostProfile restored = CoreJsonSerializer.Deserialize<ResearchExecutionCostProfile>(json);
        Assert.Equal(profile, restored);

        ResearchSymbolFilters filters = new(0.1m, 0.001m, 0.001m, 5m);
        string filterJson = CoreJsonSerializer.Serialize(filters);
        Assert.Equal(filters, CoreJsonSerializer.Deserialize<ResearchSymbolFilters>(filterJson));

        ResearchSizingPolicy sizing = new(10_000m, 0.01m, 5_000m);
        string sizingJson = CoreJsonSerializer.Serialize(sizing);
        Assert.Equal(sizing, CoreJsonSerializer.Deserialize<ResearchSizingPolicy>(sizingJson));
    }

    [Fact]
    public void InvalidNegativeOrZeroContractsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResearchSymbolFilters(0m, 0.01m, 0.01m, 5m));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResearchSymbolFilters(0.1m, -0.01m, 0.01m, 5m));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResearchVolatilitySlippageModel(-0.1m, 0.1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResearchVolatilitySlippageModel(1m, -0.1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResearchExecutionCostProfile(
            "v1", -1m, 5m, 1m, new(1m, 0.1m), ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResearchExecutionCostProfile(
            "v1", 2m, 5m, 1m, new(1m, 0.1m), ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, ResearchLiquidityRole.Taker, 0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResearchSizingPolicy(0m, 0.01m, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResearchSizingPolicy(1000m, 0m, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ResearchSizingPolicy(1000m, 1.5m, null));
    }
}
