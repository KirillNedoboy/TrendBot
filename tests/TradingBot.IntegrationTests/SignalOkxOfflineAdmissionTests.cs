using System.Text.Json;
using Xunit;
using static TradingBot.App.SignalOkxOfflineAdmission;

namespace TradingBot.IntegrationTests;

public sealed class SignalOkxOfflineAdmissionTests
{
    private static readonly string[] ExpectedCalls = ["connect", "subscribe"];
    private static readonly Preflight GoodPreflight = new(true, 2, 5_503_975_424L, 0);
    private const string Btc = "BTC-USDT-SWAP";
    private static Step[] Good() =>
    [
        new(0, Kind.Connect), new(1, Kind.Subscribe),
        new(2, Kind.Ack, "books", Btc), new(3, Kind.Ack, "trades", Btc),
        new(4, Kind.Ack, "mark-price", Btc), new(5, Kind.Ack, "liquidation-orders", "SWAP"),
        new(6, Kind.Data, "books", Btc), new(DeadlineMs, Kind.Close, MeasuredLosses: 0)
    ];

    [Fact]
    public void FullyAcknowledgedTraceWithObservedZeroLossIsSmokeOnly() =>
        Assert.Equal(Outcome.SmokeOnly, Evaluate(Good(), TestContext.Current.CancellationToken));

    [Fact]
    public void MissingAckAtDeadlineAndUnexpectedEofCannotPass()
    {
        var trace = Good();
        Assert.Equal(Outcome.MissingAck, Evaluate([.. trace[..5], trace[^1]], TestContext.Current.CancellationToken));
        Assert.Equal(Outcome.UnexpectedEof, Evaluate(trace[..^1], TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0)] // Connect
    [InlineData(1)] // Subscribe
    [InlineData(4)] // Close
    [InlineData(6)] // ServerError
    public void RepeatedAttemptsOrUnexpectedControlAreRejected(int kind)
    {
        var trace = Good();
        Assert.Equal(Outcome.InvalidTrace, Evaluate([.. trace[..^1], new(7, (Kind)kind), trace[^1]], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void WrongOrDuplicateAcknowledgementIsRejected()
    {
        var trace = Good();
        Assert.Equal(Outcome.InvalidTrace, Evaluate([.. trace[..3], trace[2]], TestContext.Current.CancellationToken));
        Assert.Equal(Outcome.InvalidTrace, Evaluate([.. trace[..2], trace[2] with { Scope = "SOL-USDT-SWAP" }], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DeadlineAndTimestampAreStrict()
    {
        var trace = Good();
        Assert.Equal(Outcome.InvalidTrace, Evaluate([.. trace[..^1], trace[^1] with { Milliseconds = DeadlineMs - 1 }], TestContext.Current.CancellationToken));
        Assert.Equal(Outcome.InvalidClock, Evaluate([.. trace[..^1], trace[^1] with { Milliseconds = DeadlineMs + 1 }], TestContext.Current.CancellationToken));
        Assert.Equal(Outcome.InvalidClock, Evaluate([.. trace[..^1], new(2, Kind.Gap)], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void UnknownLossOrGapDoesNotBecomeSuccess()
    {
        var trace = Good();
        Assert.Equal(Outcome.DataLoss, Evaluate([.. trace[..^1], trace[^1] with { MeasuredLosses = null }], TestContext.Current.CancellationToken));
        Assert.Equal(Outcome.DataLoss, Evaluate([.. trace[..^1], new(7, Kind.Gap)], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void CancellationBeforeOrDuringTraceCannotPass()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var trace = Good();
        IEnumerable<Step> Interrupt()
        {
            foreach (var step in trace[..^1])
                yield return step;
            cancelled.Cancel();
            yield return trace[^1];
        }

        Assert.Equal(Outcome.Cancelled, Evaluate(Interrupt(), cancelled.Token));
        Assert.Equal(Outcome.Cancelled, Evaluate(trace, cancelled.Token));
    }

    [Fact]
    public void FakeOrchestrationCallsConnectAndSubscribeOnceOnSuccessOrMalformedAck()
    {
        var calls = new List<string>();
        bool Connect() { calls.Add("connect"); return true; }
        bool Subscribe() { calls.Add("subscribe"); return true; }
        var trace = Good();
        Assert.Equal(Outcome.SmokeOnly, RunFake(Connect, Subscribe, trace[2..], GoodPreflight, TestContext.Current.CancellationToken));
        Assert.Equal(ExpectedCalls, calls);
        calls.Clear();
        Assert.Equal(Outcome.InvalidTrace,
            RunFake(Connect, Subscribe, [trace[2], trace[2], .. trace[3..]], GoodPreflight, TestContext.Current.CancellationToken));
        Assert.Equal(ExpectedCalls, calls);
    }

    [Theory]
    [InlineData(true, false, 0, 0, true)]
    [InlineData(false, false, 1, 0, false)]
    [InlineData(false, true, 1, 1, false)]
    public void FakePreCancellationAndTransportFailureDoNotRetry(
        bool preCancel, bool connectOk, int connects, int subscribes, bool cancelled)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        if (preCancel)
            source.Cancel();
        var c = 0;
        var s = 0;
        Assert.Equal(cancelled ? Outcome.Cancelled : Outcome.InvalidTrace, RunFake(() => { c++; return connectOk; },
            () => { s++; return false; }, Good()[2..], GoodPreflight, source.Token));
        Assert.Equal(connects, c);
        Assert.Equal(subscribes, s);
    }

    [Fact]
    public void ParsedControlFramesRequireAllDistinctAcknowledgements()
    {
        var trace = Good();
        Step[] ack =
        [
            ParseFakeControl("""{"event":"subscribe","arg":{"channel":"books","instId":"BTC-USDT-SWAP"}}""", 2),
            ParseFakeControl("""{"event":"subscribe","arg":{"channel":"trades","instId":"BTC-USDT-SWAP"}}""", 3),
            ParseFakeControl("""{"event":"subscribe","arg":{"channel":"mark-price","instId":"BTC-USDT-SWAP"}}""", 4),
            ParseFakeControl("""{"event":"subscribe","arg":{"channel":"liquidation-orders","instType":"SWAP"},"connId":"synthetic"}""", 5)
        ];
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(Outcome.SmokeOnly, RunFake(() => true, () => true, [.. ack, .. trace[6..]], GoodPreflight, token));
        Assert.Equal(Outcome.MissingAck, RunFake(() => true, () => true, [.. ack[..3], trace[^1]], GoodPreflight, token));
        Assert.Equal(Outcome.InvalidTrace, RunFake(() => true, () => true, [ack[0], ack[0], .. ack[1..], .. trace[6..]], GoodPreflight, token));
    }

    [Theory]
    [InlineData("""{"event":"error","code":"60012","msg":"fake"}""")]
    [InlineData("""{"event":"subscribe","arg":{"channel":"funding-rate","instId":"BTC-USDT-SWAP"}}""")]
    [InlineData("""{"event":"subscribe","arg":{"channel":"books","instId":"SOL-USDT-SWAP"}}""")]
    [InlineData("""{"event":"subscribe","arg":{"channel":"books","instId":7}}""")]
    [InlineData("""{"event":"subscribe","arg":{"channel":"liquidation-orders","instType":"SPOT"}}""")]
    [InlineData("""{"event":"subscribe","arg":{"channel":"liquidation-orders","instType":"SWAP","instId":"BTC-USDT-SWAP"}}""")]
    [InlineData("""{"event":"subscribe","arg":{"channel":"books","instId":"BTC-USDT-SWAP","instId":"BTC-USDT-SWAP"}}""")]
    [InlineData("""{"event":"error","event":"subscribe","arg":{"channel":"books","instId":"BTC-USDT-SWAP"}}""")]
    [InlineData("""{"event":"subscribe","arg":{"channel":"books","instId":"BTC-USDT-SWAP"},"code":"60012"}""")]
    [InlineData("""{"event":"subscribe","arg":[]}""")]
    [InlineData("{")]
    public void InvalidOrAmbiguousControlFailsTheFakeSession(string frame)
    {
        var control = ParseFakeControl(frame, 2);
        Assert.Equal(Kind.ServerError, control.Kind);
        Assert.Equal(Outcome.InvalidTrace,
            RunFake(() => true, () => true, [control], GoodPreflight, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void UnverifiedOrExceededIpBudgetCannotCallTransport()
    {
        AssertDenied(GoodPreflight with { SharedIpBudgetVerified = false }, Outcome.IpBudgetUnverified);
        AssertDenied(GoodPreflight with { CompetingConnectsPerSlidingSecond = null }, Outcome.IpBudgetUnverified);
        AssertDenied(GoodPreflight with { CompetingConnectsPerSlidingSecond = -1 }, Outcome.IpBudgetUnverified);
        AssertDenied(GoodPreflight with { CompetingConnectsPerSlidingSecond = 3 }, Outcome.IpBudgetExceeded);
    }

    [Fact]
    public void UnknownDiskInputsCannotCallTransport()
    {
        AssertDenied(GoodPreflight with { FreeBytes = null }, Outcome.DiskBudgetUnverified);
        AssertDenied(GoodPreflight with { FreeBytes = -1 }, Outcome.DiskBudgetUnverified);
        AssertDenied(GoodPreflight with { ConcurrentGrowthAndOverheadBytes = null }, Outcome.DiskBudgetUnverified);
        AssertDenied(GoodPreflight with { ConcurrentGrowthAndOverheadBytes = -1 }, Outcome.DiskBudgetUnverified);
    }

    [Fact]
    public void DiskBudgetDeniesOneByteShortAndOverflowBeforeTransport()
    {
        AssertDenied(GoodPreflight with { FreeBytes = GoodPreflight.FreeBytes - 1 }, Outcome.DiskBudgetInsufficient);
        AssertDenied(GoodPreflight with { ConcurrentGrowthAndOverheadBytes = MinimumMarginBytes + 1 }, Outcome.DiskBudgetInsufficient);
        AssertDenied(GoodPreflight with { FreeBytes = long.MaxValue, ConcurrentGrowthAndOverheadBytes = long.MaxValue },
            Outcome.DiskBudgetOverflow);
        Assert.Equal(Outcome.SmokeOnly, RunFake(() => true, () => true, Good()[2..],
            GoodPreflight with { FreeBytes = long.MaxValue, ConcurrentGrowthAndOverheadBytes = long.MaxValue - ReserveBytes - SessionCapBytes },
            TestContext.Current.CancellationToken));
    }

    private static void AssertDenied(Preflight preflight, Outcome expected)
    {
        var count = 0;
        bool Attempt() { count++; return true; }
        Assert.Equal(expected, RunFake(Attempt, Attempt, Good()[2..], preflight, TestContext.Current.CancellationToken));
        Assert.Equal(0, count);
    }

    [Fact]
    public void SyntheticReceiptDistinguishesDenialMalformedAckAndPass()
    {
        var trace = Good();
        var token = TestContext.Current.CancellationToken;
        var denial = RunFakeWithReceipt(() => true, () => true, trace[2..],
            GoodPreflight with { FreeBytes = 0 }, token);
        var malformed = RunFakeWithReceipt(() => true, () => true,
            [ParseFakeControl("{", 2)], GoodPreflight, token);
        var pass = RunFakeWithReceipt(() => true, () => true, trace[2..], GoodPreflight, token);
        Assert.Equal((Outcome.DiskBudgetInsufficient, 0, 0), (denial.Outcome, denial.ConnectAttempts, denial.SubscribeAttempts));
        Assert.Equal((Outcome.InvalidTrace, 1, 1), (malformed.Outcome, malformed.ConnectAttempts, malformed.SubscribeAttempts));
        Assert.Equal((Outcome.SmokeOnly, 1, 1), (pass.Outcome, pass.ConnectAttempts, pass.SubscribeAttempts));
        Assert.Equal("synthetic", pass.EvidenceKind);
        Assert.False(pass.CoverageVerified);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(pass));
        Assert.Equal("synthetic", json.RootElement.GetProperty("EvidenceKind").GetString());
        Assert.False(json.RootElement.GetProperty("CoverageVerified").GetBoolean());
    }
}
