using System.Globalization;
using System.IO.Compression;
using System.Text;
using TradingBot.Core;
using TradingBot.Core.History;

namespace TradingBot.Infrastructure.History;

public sealed record HistoryArchiveParsed(ImmutableValueList<HistoryBarRevision> Bars, long CsvBytes);

public static class BinanceHistoryArchiveParser
{
    public const string Version = "binance-history-archive-v1";
    public const string AvailabilityModel = "archive-modeled-exclusive-close-v1-not-historical-observation";
    private const string Header = "open_time,open,high,low,close,volume,close_time,quote_volume,count,taker_buy_volume,taker_buy_quote_volume,ignore";

    public static async Task<HistoryArchiveParsed> ParseAsync(Stream zip, HistoryArchiveKey key, string sha256,
        DateTimeOffset retrievedAt, HistoryArchiveOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(zip); ArgumentNullException.ThrowIfNull(key); ArgumentNullException.ThrowIfNull(options);
        options.Validate(); HistoryCodec.RequireHash(sha256);
        cancellationToken.ThrowIfCancellationRequested();
        if (!zip.CanSeek || zip.Length > options.MaximumZipBytes) throw new InvalidDataException("A bounded seekable archive is required.");
        using ZipArchive archive = new(zip, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count != 1 || archive.Entries[0].FullName != key.CsvName
            || archive.Entries[0].Length > options.MaximumCsvBytes)
            throw new InvalidDataException("Unexpected archive member/count/size; extraction is forbidden.");
        ZipArchiveEntry entry = archive.Entries[0];
        await using Stream input = entry.Open();
        byte[] buffer = new byte[8192], line = new byte[options.MaximumLineBytes];
        List<HistoryBarRevision> bars = [];
        int lineLength = 0, lineNumber = 0;
        long csvBytes = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            csvBytes = checked(csvBytes + read);
            if (csvBytes > options.MaximumCsvBytes || csvBytes > entry.Length) throw new InvalidDataException("Decompressed archive exceeds its bound.");
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] == (byte)'\n')
                {
                    ParseLine(line.AsSpan(0, lineLength), ++lineNumber, bars, key, sha256, retrievedAt, options);
                    lineLength = 0;
                }
                else
                {
                    if (lineLength == line.Length) throw new InvalidDataException("Archive CSV line exceeds its byte bound.");
                    line[lineLength++] = buffer[i];
                }
            }
        }
        if (lineLength != 0) ParseLine(line.AsSpan(0, lineLength), ++lineNumber, bars, key, sha256, retrievedAt, options);
        if (csvBytes != entry.Length || bars.Count == 0) throw new InvalidDataException("Empty/truncated archive is not complete history.");
        return new(new(bars), csvBytes);
    }

    private static void ParseLine(ReadOnlySpan<byte> bytes, int number, List<HistoryBarRevision> bars,
        HistoryArchiveKey key, string sha256, DateTimeOffset retrievedAt, HistoryArchiveOptions options)
    {
        if (number == 1 && bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf) bytes = bytes[3..];
        if (bytes.Length != 0 && bytes[^1] == (byte)'\r') bytes = bytes[..^1];
        if (bytes.Length == 0) throw new InvalidDataException("Blank CSV rows are not permitted.");
        foreach (byte value in bytes) if (value > 127) throw new InvalidDataException("Archive numeric CSV must be ASCII/UTF-8.");
        string text = Encoding.ASCII.GetString(bytes);
        ReadOnlySpan<char> row = text;
        if (number == 1 && row.SequenceEqual(Header)) return;
        if (bars.Count >= options.MaximumRows || bars.Count >= key.Series.Interval.CountBars(key.Range))
            throw new InvalidDataException("Archive exceeds its row/calendar bound.");
        Span<Range> fields = stackalloc Range[13];
        if (row.Split(fields, ',') != 12) throw new InvalidDataException("Unexpected archive kline schema.");
        try
        {
            HistoryRawInterval raw = new(Integer(row[fields[0]]), Integer(row[fields[6]]),
                HistoryRawInterval.BinanceArchiveUnit(key.Series.Product, key.Date));
            HistoryBarKey barKey = new(key.Series, raw.OpenUtc);
            if (!key.Range.Contains(raw.OpenUtc) || raw.EndExclusiveUtc != key.Series.Interval.EndExclusive(raw.OpenUtc)
                || raw.EndExclusiveUtc > key.Range.EndExclusiveUtc || bars.Count != 0 && bars[^1].Key.OpenUtc >= raw.OpenUtc)
                throw new InvalidDataException("Archive timestamps/units/order escape their declared UTC artifact.");
            HistoryBarValues values = new(Number(row[fields[1]]), Number(row[fields[2]]), Number(row[fields[3]]), Number(row[fields[4]]),
                Number(row[fields[5]]), Number(row[fields[7]]), Integer(row[fields[8]]), Number(row[fields[9]]), Number(row[fields[10]]));
            _ = Number(row[fields[11]]);
            HistorySourceReceipt source = new(HistorySourceKind.Archive, key.RelativePath + "#sha256=" + sha256,
                raw, retrievedAt, retrievedAt, raw.EndExclusiveUtc, AvailabilityModel);
            bars.Add(new(barKey, values, new([source]), null));
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or OverflowException)
        {
            throw new InvalidDataException("Archive row violates exact numeric/calendar/market contracts.", exception);
        }
    }

    private static long Integer(ReadOnlySpan<char> text) => long.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);

    private static decimal Number(ReadOnlySpan<char> text)
    {
        // Official fixed-point fields only; reject decimal.Parse's otherwise silent rounding.
        decimal value = decimal.Parse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        int dot = text.IndexOf('.');
        ReadOnlySpan<char> integer = (dot < 0 ? text : text[..dot]).TrimStart('0');
        ReadOnlySpan<char> fraction = dot < 0 ? [] : text[(dot + 1)..].TrimEnd('0');
        if (integer.IsEmpty) integer = "0";
        string exact = value.ToString("0.############################", CultureInfo.InvariantCulture);
        int exactDot = exact.IndexOf('.', StringComparison.Ordinal);
        ReadOnlySpan<char> exactInteger = exactDot < 0 ? exact : exact.AsSpan(0, exactDot);
        ReadOnlySpan<char> exactFraction = exactDot < 0 ? [] : exact.AsSpan(exactDot + 1);
        if (!integer.SequenceEqual(exactInteger) || !fraction.SequenceEqual(exactFraction))
            throw new InvalidDataException("Archive decimal cannot be represented losslessly.");
        return value;
    }
}
