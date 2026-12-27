using System.Globalization;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class ProposalHistoricalCommandTests
{
    private static readonly DateTimeOffset Origin = new(2023, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ReplayUsesClosedCandleDecisionsProducesModelFillsAndCannotOverwriteAReport()
    {
        var input = Fixture();
        var (decisions, trades, summary) = ProposalHistoricalCommand.Evaluate(input);
        var accepted = Assert.Single(decisions, row => row.Variant == "accepted-close-breakout" && row.Stage == "Candidate");
        Assert.Equal(Origin.AddHours(181), accepted.CloseUtc);
        var inclusive = ProposalHistoricalCommand.Evaluate(input with { LastDecisionUtc = accepted.CloseUtc });
        Assert.Contains(inclusive.Decisions, row => row.Stage == "Candidate" && row.CloseUtc == accepted.CloseUtc && row.Variant == accepted.Variant);
        Assert.Contains(trades, row => row.Variant == accepted.Variant && row.Profile == "native" && row.EnteredAt > row.DecisionUtc);
        Assert.Contains(trades, row => row.Variant == accepted.Variant && row.Profile == "common-fixed-1R" && row.Net.HasValue);
        Assert.Contains(summary, row => row.Variant == accepted.Variant && row.Profile == "common-fixed-1R" && row.KnownNet > 0);

        string directory = Path.Combine(Path.GetTempPath(), "trendbot-proposal-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Assert.Equal(0, Invoke(input, directory, stdout, stderr));
            string p = Path.Combine(directory, "run.json");
            byte[] exact = File.ReadAllBytes(p);
            Assert.True(File.Exists(Path.Combine(directory, "model-trades.csv")));
            Assert.Equal(1, Invoke(input, directory, stdout, stderr));
            Assert.Equal(exact, File.ReadAllBytes(p));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void MissingFundingAndMissingPITRulesAreNotMeasuredZero()
    {
        var input = Fixture();
        var absent = input.Markets[0] with
        {
            FundingFromUtc = null,
            FundingUntilUtc = null,
            FundingBasis = null
        };
        var unknown = ProposalHistoricalCommand.Evaluate(input with { Markets = [absent] });
        Assert.Contains(unknown.Trades, row => row.Disposition == "Closed" && row.Gross.HasValue && row.Net is null);

        var invalid = absent with { RulesKnownUtc = input.FirstDecisionUtc.AddHours(1) };
        unknown = ProposalHistoricalCommand.Evaluate(input with { Markets = [invalid] });
        Assert.Contains(unknown.Trades, row => row.Disposition == "Unavailable" && row.EnteredAt is null);
        Assert.DoesNotContain(unknown.Trades, row => row.Net.HasValue);

        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        Assert.Equal(1, Invoke(input with { Venue = "opaque" }, Path.GetTempPath(), output, error));
        Assert.Contains("single venue", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateFundingSettlementsAreNotChargedTwice()
    {
        var input = Fixture();
        var same = new ProposalHistoricalCommand.Funding(Origin.AddHours(8), Origin.AddHours(8), .001m, 100m);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        Assert.Equal(1, Invoke(input with { Markets = [input.Markets[0] with { FundingEvents = [same, same] }] },
            Path.GetTempPath(), TextWriter.Null, error));
        Assert.Contains("Duplicate or conflicting funding settlement", error.ToString(), StringComparison.Ordinal);
    }

    private static int Invoke(ProposalHistoricalCommand.Input input, string path, TextWriter stdout, TextWriter stderr)
    {
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(input, ProposalCompareCommand.Json));
        return ProposalHistoricalCommand.Run([ProposalHistoricalCommand.Name, path], stream, stdout, stderr);
    }

    private static ProposalHistoricalCommand.Input Fixture()
    {
        var h = Enumerable.Range(0, 240).Select(i =>
        {
            decimal high = i == 180 ? 111m : i == 184 ? 130m : 101m;
            decimal close = i == 180 ? 110m : 100m;
            return new ProposalHistoricalCommand.Candle(Origin.AddHours(i), 100m, high, 99m, close, 20m, 2000m);
        }).ToArray();
        // Score the controlled breakout only; the later wide candle is follow-up, not another signal.
        return new("synthetic-pipeline", "synthetic", "synthetic-no-holdout", Origin.AddHours(179), Origin.AddHours(183),
            10_000m, 50m, 0.0002m, 0.0005m,
            [new("BTC-USDT-SWAP", new ResearchSymbolFilters(.1m, .001m, .001m, 1m), Origin, h, null, 60,
                [], Origin, Origin.AddDays(10), 3m, 1m, MetadataEvidence: "synthetic-constant",
                FundingBasis: "synthetic-no-payments-covered")]);
    }
}
