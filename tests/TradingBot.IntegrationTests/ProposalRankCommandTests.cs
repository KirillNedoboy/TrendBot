using System.Text;
using System.Text.Json;
using TradingBot.App;
using TradingBot.Backtesting;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class ProposalRankCommandTests
{
    private const string Btc = "BTC-USDT-SWAP";
    private const string Eth = "ETH-USDT-SWAP";
    private const string Sol = "SOL-USDT-SWAP";
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset Cut = Start.AddHours(5);
    private static readonly string[] Symbols = [Btc, Eth, Sol];
    private static ResearchClose[] Bars(string id, params decimal[] returns)
    {
        var close = 100m;
        var output = new List<ResearchClose>();
        for (int i = 0; i <= returns.Length; i++)
        {
            var t = Start.AddHours(i);
            output.Add(new(id, t, t, close, "OKX", "USDT-SWAP"));
            if (i < returns.Length) close *= 1 + returns[i];
        }
        return [.. output];
    }

    private static ProposalRankCommand.Input Input()
    {
        var btc = Bars(Btc, -.1m, .1m, -.1m, .1m, .1m);
        var eth = Bars(Eth, -.15m, .15m, -.05m, .05m, .2m);
        var sol = Bars(Sol, -.15m, .15m, -.05m, .05m, -.1m);
        return new(Cut, Cut.AddSeconds(4), new(TimeSpan.FromHours(1), TimeSpan.FromHours(2), 1, 4),
            [new("Donchian","accepted","SOLUSDT","1H",Start,Cut,Cut.AddSeconds(2),Direction.Long,1m,null),
             new("Compression","fixed-box","ETHUSDT","1H",Start,Cut,Cut.AddSeconds(1),Direction.Long,1m,null)],
            Symbols.Select(id => new ResearchContractSnapshot(id, "OKX", "USDT-SWAP", Start.AddDays(-1), null, Start)).ToArray(),
            [.. btc, .. eth, .. sol]);
    }

    [Fact]
    public void ActualCommandUsesSharedCutAndPreHorizonRegressionWithoutFilteringAnyCandidates()
    {
        var request = Input();
        using var stdin = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(request, ProposalRankCommand.Json));
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, ProposalRankCommand.Run(["proposal-rank"], stdin, stdout, stderr));
        var reply = JsonSerializer.Deserialize<ProposalRankCommand.Result>(stdout.ToString(), ProposalRankCommand.Json)!;
        Assert.Collection(reply.Annotations, eth =>
        {
            Assert.Equal(request.Candidates[1], eth.Candidate); Assert.Equal(1, eth.Rank);
            Assert.Equal(Math.Sqrt(3), eth.DirectionalScore!.Value, 10);
        }, sol => { Assert.Equal(request.Candidates[0], sol.Candidate); Assert.Equal(2, sol.Rank); });
        Assert.Empty(stderr.ToString());
    }

    [Fact]
    public void DoesNotRankPreviousCommonBarInPlaceOfRequestedBar()
    {
        var input = Input();
        var stale = input with { Closes = input.Closes.Where(c => c.CloseTime < Cut).ToArray() };
        var prefix = Symbols.Select(id => new ResearchClose(id, Start.AddHours(-1), Start.AddHours(-1), 96m, "OKX", "USDT-SWAP"));
        var result = ProposalRankCommand.Annotate(stale with { Closes = [.. prefix, .. stale.Closes] });
        Assert.Equal(2, result.Annotations.Count);
        Assert.All(result.Annotations, x => { Assert.Null(x.Rank); Assert.Null(x.DirectionalScore); Assert.Equal("MissingCommonClose", x.Status); });
    }

    [Fact]
    public void FutureAndLateRevisionsCannotModifyDecisionAndForeignSeriesIsNotUsed()
    {
        var request = Input();
        var a = ProposalRankCommand.Annotate(request);
        var after = request.Closes[^1] with { AvailableAt = request.DecisionUtc.AddSeconds(1), Close = 10000m };
        var b = ProposalRankCommand.Annotate(request with { Closes = [after, .. request.Closes.Reverse()] });
        Assert.Equal(a.Annotations.ToArray(), b.Annotations.ToArray());
        var foreign = ProposalRankCommand.Annotate(request with { Closes = request.Closes.Select(x => x.InstrumentId == Sol ? x with { Venue = "Binance" } : x).ToArray() });
        Assert.Equal(2, foreign.Annotations.Count);
        Assert.Null(foreign.Annotations[1].Rank);
        Assert.Equal("MissingHistory", foreign.Annotations[1].Status);
    }

    [Fact]
    public void RejectsNotYetObservedAndDuplicateCandidateIdentities()
    {
        var request = Input();
        Assert.Throws<InvalidDataException>(() => ProposalRankCommand.Annotate(request with { Candidates = [request.Candidates[0] with { AvailableUtc = request.DecisionUtc.AddSeconds(1) }] }));
        Assert.Throws<InvalidDataException>(() => ProposalRankCommand.Annotate(request with { Candidates = [request.Candidates[0], request.Candidates[0]] }));
    }

    [Fact]
    public void DoesNotDefaultMissingResearchWindowOrLeakPartialOutput()
    {
        var input = JsonSerializer.Serialize(Input(), ProposalRankCommand.Json).Replace("\"horizonBars\":1,", "", StringComparison.Ordinal);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(input));
        using var output = new StringWriter();
        Assert.Equal(1, ProposalRankCommand.Run(["proposal-rank"], stream, output, TextWriter.Null));
        Assert.Empty(output.ToString());
    }
}
