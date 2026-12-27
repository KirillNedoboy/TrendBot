using TradingBot.App;
using TradingBot.Core;
using Xunit;

namespace TradingBot.IntegrationTests;

public sealed class SignalOkxS1CandleIntegrityTests
{
    private static readonly DateTimeOffset Open = DateTimeOffset.FromUnixTimeSeconds(1800000000);
    private static readonly DateTimeOffset Received = Open.AddMinutes(5);
    private const string Channel = "candle1m";
    private const string SessionId = "offline-s1";
    private const string Instrument = "BTC-USDT-SWAP";

    private static SignalOkxS1InstrumentMetadata Metadata() => new(
        Instrument, "SWAP", "USDT", "USDT", 0.01m, 0.001m, 0.001m, 0.01m, "BTC",
        Open.AddDays(-1), "fixture/metadata", "v1", true);

    private static SignalOkxS1CandleIntegrity Parser() => new(Metadata(), Channel, SessionId);

    private static string Row(DateTimeOffset open, string baseVolume = "0.0134567890123456789012345678",
        string contractVolume = "\"1.346\"", string close = "99.99") =>
        FormattableString.Invariant($"""["{open.ToUnixTimeMilliseconds()}","100.01","101.02","99.01","{close}",{contractVolume},"{baseVolume}","134.5","1"]""");

    private static string Frame(params string[] rows) =>
        """{"arg":{"instId":"BTC-USDT-SWAP","channel":"candle1m","instType":"SWAP"},"data":["""
        + string.Join(',', rows) + "]}";

    [Fact]
    public void PreservesCausalityUnitsAndContentFingerprints()
    {
        var parser = Parser();
        string json = Frame(Row(Open), Row(Open.AddMinutes(1), contractVolume: "null"));
        var result = parser.Process(json, Received, Received.AddTicks(5), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(result.Reason);
        Assert.Collection(result.Rows, first =>
        {
            Assert.Equal("OKX", first.Venue);
            Assert.Equal("SWAP", first.Product);
            Assert.Equal(Instrument, first.InstId);
            Assert.Equal(Channel, first.Channel);
            Assert.Equal("1m", first.Timeframe);
            Assert.Equal(SessionId, first.SessionId);
            Assert.Equal(Open, first.OpenUtc);
            Assert.Equal(Open.AddMinutes(1).AddMilliseconds(-1), first.InclusiveCloseUtc);
            Assert.Equal(Open.AddMinutes(1), first.ExclusiveCloseUtc);
            Assert.Equal(Received, first.ReceiveUtc);
            Assert.Equal(Received.AddTicks(5), first.AvailabilityUtc);
            Assert.Null(first.ExchangePublicationUtc);
            Assert.Null(first.SourceSequence);
            Assert.Equal(0, first.StableSequence);
            Assert.Equal(1.346m, first.ContractVolume);
            Assert.Equal(0.0134567890123456789012345678m, first.BaseVolume);
            Assert.Equal(134.5m, first.QuoteVolume);
            Assert.True(first.Synthetic);
            Assert.NotEqual(first.RevisionSha256, first.MetadataSha256);
            Assert.NotEqual(first.RevisionSha256, first.RawFrameSha256);
        }, second =>
        {
            Assert.Null(second.ContractVolume);
            Assert.Equal(1, second.StableSequence);
            Assert.Equal(result.Rows[0].MetadataSha256, second.MetadataSha256);
            Assert.Equal(result.Rows[0].RawFrameSha256, second.RawFrameSha256);
            Assert.NotEqual(result.Rows[0].RevisionSha256, second.RevisionSha256);
        });
    }

    [Theory]
    [InlineData("0.12345678901234567890123456789")]
    [InlineData("1e-6")]
    [InlineData("NaN")]
    [InlineData(" 1.02")]
    public void RejectsRoundedOrAmbiguousDecimals(string malformed)
    {
        var parser = Parser();
        var result = parser.Process(Frame(Row(Open, baseVolume: malformed)), Received, Received, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("malformed-candle", result.Reason);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public void RejectsWholeConflictingBatchWithoutAdvancingSequence()
    {
        var parser = Parser();
        var contradictory = parser.Process(Frame(Row(Open), Row(Open, close: "100.03")), Received, Received, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("conflicting-revision", contradictory.Reason);
        Assert.Empty(contradictory.Rows);
        var accepted = parser.Process(Frame(Row(Open)), Received, Received, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, Assert.Single(accepted.Rows).StableSequence);
        var retry = parser.Process(Frame(Row(Open, close: "99.990")), Received, Received, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("duplicate-candle", retry.Reason);
        Assert.Empty(retry.Rows);
        var next = parser.Process(Frame(Row(Open.AddMinutes(1))), Received, Received, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, Assert.Single(next.Rows).StableSequence);
    }

    [Fact]
    public void DistinguishesInvalidMetadataAndLateEffectiveMetadata()
    {
        var valid = Metadata();
        Assert.True(SignalOkxS1CandleIntegrity.IsValidMetadata(valid));
        Assert.False(SignalOkxS1CandleIntegrity.IsValidMetadata(valid with { InstId = "BTC-USD-SWAP" }));
        Assert.False(SignalOkxS1CandleIntegrity.IsValidMetadata(valid with { SettlementCurrency = "BTC" }));
        Assert.False(SignalOkxS1CandleIntegrity.IsValidMetadata(valid with { SourceIdentity = "" }));
        Assert.False(SignalOkxS1CandleIntegrity.IsValidMetadata(valid with { MinimumQuantity = 0.0001m }));
        Assert.False(SignalOkxS1CandleIntegrity.IsValidMetadata(valid with { ContractValueCurrency = "ETH" }));
        var parser = new SignalOkxS1CandleIntegrity(valid with { EffectiveUtc = Open.AddTicks(1) }, Channel);
        var result = parser.Process(Frame(Row(Open)), Received, Received, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("metadata-not-effective", result.Reason);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public void LegacyCandleAdapterDoesNotChooseLastContradictoryIdentity()
    {
        string valid = Frame(Row(Open));
        var now = new UtcTimestamp(Received);
        Assert.Single(OkxPublicWebSocketClient.ParseCandleMessage(valid, "BTCUSDT", SessionId, 0, now));
        string duplicate = valid.Replace("\"instId\":\"BTC-USDT-SWAP\"",
            "\"instId\":\"ETH-USDT-SWAP\",\"instId\":\"BTC-USDT-SWAP\"", StringComparison.Ordinal);
        Assert.Empty(OkxPublicWebSocketClient.ParseCandleMessage(duplicate, "BTCUSDT", SessionId, 0, now));
    }

    [Fact]
    public void RejectsTransportAndTimestampAmbiguity()
    {
        var parser = Parser();
        var data = Frame(Row(Open));
        Assert.Equal("invalid-clock", parser.Process(data, Received, Received.AddTicks(-1), cancellationToken: TestContext.Current.CancellationToken).Reason);
        Assert.Equal("close-after-receive", parser.Process(data, Open.AddSeconds(59), Received, cancellationToken: TestContext.Current.CancellationToken).Reason);
        Assert.Equal("invalid-frame", parser.Process(data.Replace(
            "\"instId\":\"BTC-USDT-SWAP\"", "\"instId\":\"ETH-USDT-SWAP\",\"instId\":\"BTC-USDT-SWAP\"",
            StringComparison.Ordinal), Received, Received, cancellationToken: TestContext.Current.CancellationToken).Reason);
        Assert.Equal("frame-too-large", parser.Process(new string('a', SignalOkxS1CandleIntegrity.MaximumFrameBytes + 1),
            Received, Received, cancellationToken: TestContext.Current.CancellationToken).Reason);
        var withSequence = data.Insert(1, "\"seqId\":101,");
        Assert.Equal(101L, Assert.Single(parser.Process(withSequence, Received, Received, cancellationToken: TestContext.Current.CancellationToken).Rows).SourceSequence);
    }
}

