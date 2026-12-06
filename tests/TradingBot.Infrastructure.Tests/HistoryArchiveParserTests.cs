using TradingBot.Core.History;
using TradingBot.Infrastructure.History;
using Xunit;
using static TradingBot.Infrastructure.Tests.HistoryArchiveFixture;

namespace TradingBot.Infrastructure.Tests;

public sealed class HistoryArchiveParserTests
{
    public static IEnumerable<object[]> Formats()
    {
        foreach (HistoryMarketProduct product in Enum.GetValues<HistoryMarketProduct>())
            foreach (string interval in new[] { "1h", "1d" })
                foreach (HistoryArchivePeriod period in Enum.GetValues<HistoryArchivePeriod>())
                    foreach (bool header in new[] { false, true })
                        yield return [product, interval, period, header, 2024];
        yield return [HistoryMarketProduct.Spot, "1h", HistoryArchivePeriod.Daily, false, 2025];
        yield return [HistoryMarketProduct.Spot, "1d", HistoryArchivePeriod.Monthly, true, 2025];
        yield return [HistoryMarketProduct.UsdMPerpetual, "1h", HistoryArchivePeriod.Monthly, true, 2025];
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task HeaderlessFirstRowClocksAndAllRawNumericFieldsArePreserved(HistoryMarketProduct product,
        string interval, HistoryArchivePeriod period, bool header, int year)
    {
        HistoryArchiveKey key = Key(product, interval, period, new(year, 2, 1));
        int count = period == HistoryArchivePeriod.Daily && interval == "1d" ? 1 : 2;
        string csv = string.Join('\n', Enumerable.Range(0, count).Select(i => Row(key, i)));
        if (header) csv = "\uFEFF" + Header + "\r\n" + csv;
        byte[] zip = Zip(key, csv);
        using MemoryStream stream = new(zip);
        DateTimeOffset retrieved = key.Range.EndExclusiveUtc.AddDays(1);
        HistoryArchiveParsed parsed = await BinanceHistoryArchiveParser.ParseAsync(stream, key, Hash(zip), retrieved, Options, TestContext.Current.CancellationToken);
        Assert.Equal(count, parsed.Bars.Count);
        HistoryBarRevision first = parsed.Bars[0];
        Assert.Equal(key.Range.StartUtc, first.Key.OpenUtc);
        Assert.Equal(100.00000000000000000000000001m, first.Values.Open);
        Assert.Equal(400m, first.Values.QuoteVolume); Assert.Equal(17, first.Values.TradeCount);
        Assert.Equal(1.25m, first.Values.TakerBuyBaseVolume); Assert.Equal(125m, first.Values.TakerBuyQuoteVolume);
        HistorySourceReceipt source = Assert.Single(first.Sources);
        Assert.Equal(HistoryRawInterval.BinanceArchiveUnit(product, key.Date), source.RawInterval.Unit);
        Assert.Equal(first.EndExclusiveUtc, source.RawInterval.EndExclusiveUtc);
        Assert.Equal(retrieved, source.ObservedAt); Assert.Equal(retrieved, source.RetrievedAt);
        Assert.Equal(first.EndExclusiveUtc, source.ModeledAvailableAt);
        Assert.Contains(Hash(zip), source.ArtifactId, StringComparison.Ordinal);
        Assert.Contains(product == HistoryMarketProduct.Spot ? "/spot/" : "/futures/um/", key.RelativePath, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("reverse")]
    [InlineData("header-twice")]
    [InlineData("unknown-header")]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("outside")]
    [InlineData("close")]
    [InlineData("lossy")]
    [InlineData("negative")]
    [InlineData("trade-overflow")]
    [InlineData("extra")]
    [InlineData("missing")]
    [InlineData("wrong-unit")]
    public async Task MalformedRowsCannotBecomeAcceptedHistory(string kind)
    {
        HistoryArchiveKey key = Key();
        string row = Row(key);
        string csv = kind switch
        {
            "duplicate" => row + "\n" + row,
            "reverse" => Row(key, 1) + "\n" + row,
            "header-twice" => Header + "\n" + Header + "\n" + row,
            "unknown-header" => "open_time,unknown\n" + row,
            "empty" => "",
            "blank" => row + "\n\n",
            "outside" => Row(key, 24),
            "close" => row.Replace(",105.00000000,", ",200,", StringComparison.Ordinal),
            "lossy" => row.Replace(",105.00000000,", ",105.000000000000000000000000001,", StringComparison.Ordinal),
            "negative" => row.Replace(",4.00000000,", ",-1,", StringComparison.Ordinal),
            "trade-overflow" => row.Replace(",17,", ",9223372036854775808,", StringComparison.Ordinal),
            "extra" => row + ",0",
            "missing" => row[..row.LastIndexOf(',')],
            _ => Row(key, unit: HistoryTimestampUnit.Microseconds)
        };
        byte[] zip = Zip(key, csv);
        using MemoryStream input = new(zip);
        await Assert.ThrowsAsync<InvalidDataException>(() => BinanceHistoryArchiveParser.ParseAsync(input, key, Hash(zip),
            key.Range.EndExclusiveUtc, Options, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("../bad.csv")]
    [InlineData("/bad.csv")]
    [InlineData("folder\\bad.csv")]
    [InlineData("other.csv")]
    [InlineData("extra-member")]
    public async Task UnsafeMembersAndMultipleMembersAreRejectedWithoutExtraction(string member)
    {
        HistoryArchiveKey key = Key();
        byte[] zip = Zip(key, Row(key), member == "extra-member" ? null : member, member == "extra-member");
        using MemoryStream input = new(zip);
        await Assert.ThrowsAsync<InvalidDataException>(() => BinanceHistoryArchiveParser.ParseAsync(input, key, Hash(zip),
            key.Range.EndExclusiveUtc, Options, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("compressed")]
    [InlineData("decompressed")]
    [InlineData("line")]
    [InlineData("rows")]
    public async Task CompressedDecompressedLineAndRowLimitsAreEnforced(string bound)
    {
        HistoryArchiveKey key = Key();
        string csv = Row(key) + "\n" + Row(key, 1);
        if (bound == "line") csv = Row(key, close: "105." + new string('0', 256));
        HistoryArchiveOptions options = bound switch
        {
            "compressed" => Options with { MaximumZipBytes = 1 },
            "decompressed" => Options with { MaximumCsvBytes = 1 },
            "line" => Options with { MaximumLineBytes = 128 },
            _ => Options with { MaximumRows = 1 }
        };
        byte[] zip = Zip(key, csv);
        using MemoryStream input = new(zip);
        await Assert.ThrowsAsync<InvalidDataException>(() => BinanceHistoryArchiveParser.ParseAsync(input, key, Hash(zip),
            key.Range.EndExclusiveUtc, options, TestContext.Current.CancellationToken));
    }
}
