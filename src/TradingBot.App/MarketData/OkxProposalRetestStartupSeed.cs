using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App.MarketData;

// Exactly two public GETs for one catalog contract. The composition root must provide a dedicated
// redirect-disabled, credential-free HTTPS transport and schedule its aggregate request budget.
// Response digests are integrity/audit evidence, not exchange signatures or event-time proof.
internal sealed class OkxProposalRetestStartupSeed
{
    private const int RowsPerDay = 6;
    private const int Days = 30;
    private const int RowLimit = Days * RowsPerDay + RowsPerDay - 1;
    private const int MaxHistoryBytes = 128 * 1024;
    private static readonly TimeSpan Step = TimeSpan.FromHours(4);

    internal sealed record ResponseEvidence(Uri Request, int Bytes, string Sha256, DateTimeOffset ReceivedAt);

    private OkxProposalRetestStartupSeed(string contract, DateTimeOffset knownAt, ReadOnlyCollection<ScreenerBar> bars,
        ResponseEvidence listing, ResponseEvidence history, RecordedInputs inputs)
    {
        Contract = contract;
        KnownAt = knownAt;
        Bars = bars;
        Listing = listing;
        History = history;
        Inputs = inputs;
    }

    internal string Contract { get; }
    internal DateTimeOffset KnownAt { get; }
    internal ReadOnlyCollection<ScreenerBar> Bars { get; }
    internal ResponseEvidence Listing { get; }
    internal ResponseEvidence History { get; }

    // Restart uses the exact two response bodies, original clock sequence, and original
    // venue/instrument-specific route derivation, not serialized bars or invented receipt times.
    internal sealed record RecordedInputs(string Contract, DateTimeOffset Started, DateTimeOffset ListingAt,
        DateTimeOffset HistoryAt, DateTimeOffset Available, byte[] ListingBytes, byte[] HistoryBytes);
    internal RecordedInputs Inputs { get; }

    // Only instances created after successful validation can supply a verifier. A JSON file,
    // mutable caller list or set of self-issued digests cannot replace the two parsed responses.
    internal bool Verify(string contract, DateTimeOffset knownAt, IReadOnlyList<ScreenerBar> bars) =>
        contract == Contract && knownAt == KnownAt && bars.Count == Bars.Count && Bars.SequenceEqual(bars);

    internal static async Task<OkxProposalRetestStartupSeed> FetchAsync(HttpClient client, TimeProvider clock,
        string contract, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);
        if (!ResearchUniverse.Catalog.Contains(contract, StringComparer.Ordinal))
            throw new ArgumentException("Instrument is not an exact candidate contract.", nameof(contract));

        var started = NowUtc(clock);
        var cutoff = new DateTimeOffset(started.UtcTicks - started.UtcTicks % Step.Ticks, TimeSpan.Zero);
        var first = new DateTimeOffset(cutoff.UtcDateTime.Date, TimeSpan.Zero).AddDays(-Days);
        var count = (int)((cutoff - first).Ticks / Step.Ticks);
        string after = cutoff.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        string limit = count.ToString(CultureInfo.InvariantCulture);
        Uri listingRequest = Route("/api/v5/public/instruments?instType=SWAP&instId=" + contract);
        Uri historyRequest = Route("/api/v5/market/history-candles?bar=4H&limit=" + limit + "&after=" + after + "&instId=" + contract);

        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        var listing = await ReadAsync(client, listingRequest, OkxInstrumentMetadataParser.MaxPayloadBytes, token).ConfigureAwait(false);
        var listingReceivedAt = NowUtc(clock);
        var point = OkxProposalTickMetadata.ParseSingleContractRest(listing, contract, listingReceivedAt);
        if (point.State != "live" || point.Tick is null)
            throw new InvalidDataException("Only a live linear OKX USDT swap can seed the policy.");
        var history = await ReadAsync(client, historyRequest, MaxHistoryBytes, token).ConfigureAwait(false);
        var historyReceivedAt = NowUtc(clock);
        var available = NowUtc(clock);
        token.ThrowIfCancellationRequested();
        return RestoreRecorded(new(contract, started, listingReceivedAt, historyReceivedAt, available, listing, history));
    }

    // Local replay of the original validated seed, not an independently authenticated
    // metadata source. Only used under the single-writer observer directory's trust boundary.
    internal static OkxProposalRetestStartupSeed RestoreRecorded(RecordedInputs input)
    {
        var (contract, started, listingReceivedAt, historyReceivedAt, available, listing, history) = input;
        if (!ResearchUniverse.Catalog.Contains(contract, StringComparer.Ordinal)
            || listing is not { Length: > 0 and <= OkxInstrumentMetadataParser.MaxPayloadBytes }
            || history is not { Length: > 0 and <= MaxHistoryBytes }
            || started.Offset != TimeSpan.Zero || listingReceivedAt.Offset != TimeSpan.Zero
            || historyReceivedAt.Offset != TimeSpan.Zero || available.Offset != TimeSpan.Zero
            || started < DateTimeOffset.UnixEpoch.AddDays(Days)
            || listingReceivedAt < started || historyReceivedAt < listingReceivedAt || available < historyReceivedAt)
            throw new InvalidDataException("Invalid recorded seed observations.");
        var cutoff = new DateTimeOffset(started.UtcTicks - started.UtcTicks % Step.Ticks, TimeSpan.Zero);
        if (available >= cutoff + Step)
            throw new InvalidDataException("The startup receipt crossed the live activation cut.");
        var first = new DateTimeOffset(cutoff.UtcDateTime.Date, TimeSpan.Zero).AddDays(-Days);
        var count = (int)((cutoff - first).Ticks / Step.Ticks);
        var listingRequest = Route("/api/v5/public/instruments?instType=SWAP&instId=" + contract);
        var historyRequest = Route("/api/v5/market/history-candles?bar=4H&limit="
            + count.ToString(CultureInfo.InvariantCulture) + "&after="
            + cutoff.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "&instId=" + contract);
        var point = OkxProposalTickMetadata.ParseSingleContractRest(listing, contract, listingReceivedAt);
        if (point.State != "live" || point.Tick is null)
            throw new InvalidDataException("Recorded seed listing is not a live linear swap.");
        var candleRows = Parse(history, first, count);
        string symbol = contract[..contract.IndexOf('-', StringComparison.Ordinal)] + "USDT";

        var bars = Array.AsReadOnly(candleRows.Select((value, i) =>
        {
            var bar = new Bar($"okx:retest-startup-v1:{contract}:{value.Open.ToUnixTimeMilliseconds()}",
                new(symbol), new(value.Open + Step), new(value.Open), new(value.Open + Step),
                new(value.O), new(value.H), new(value.L), new(value.C), new(value.Base));
            return new ScreenerBar($"okx-usdt-swap:{symbol}", bar, value.Quote, new(historyReceivedAt), new(available), i + 1);
        }).ToArray());
        return new(contract, available, bars, new(listingRequest, listing.Length, point.RawPayloadSha256, listingReceivedAt),
            new(historyRequest, history.Length, Convert.ToHexString(SHA256.HashData(history)), historyReceivedAt), input);
    }

    private static DateTimeOffset NowUtc(TimeProvider clock)
    {
        DateTimeOffset now = clock.GetUtcNow();
        if (now.Offset != TimeSpan.Zero || now < DateTimeOffset.UnixEpoch.AddDays(Days))
            throw new InvalidDataException("A valid UTC receipt clock is required.");
        return now;
    }

    private static Uri Route(string route) => new(OkxPublicRestClient.DefaultBaseUri, route);

    private static async Task<byte[]> ReadAsync(HttpClient client, Uri request, int maximum, CancellationToken token)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, request);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri != request || response.RequestMessage.Method != HttpMethod.Get
            || response.Content.Headers.ContentLength > maximum)
            throw new InvalidDataException("Unexpected effective OKX response route or oversized payload.");
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var destination = new MemoryStream();
        byte[] buffer = new byte[4096];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) return destination.ToArray();
            if (read > maximum - destination.Length)
                throw new InvalidDataException("Oversized OKX response.");
            destination.Write(buffer, 0, read);
        }
    }

    private readonly record struct Candle(DateTimeOffset Open, decimal O, decimal H, decimal L, decimal C, decimal Base, decimal Quote);

    private static Candle[] Parse(ReadOnlyMemory<byte> body, DateTimeOffset first, int count)
    {
        using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 8, AllowDuplicateProperties = false });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("code", out var code)
            || code.ValueKind != JsonValueKind.String || !code.ValueEquals("0")
            || !root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array
            || rows.GetArrayLength() != count || count is < Days * RowsPerDay or > RowLimit)
            throw new InvalidDataException("Invalid or incomplete OKX 4H history response.");

        var result = new Candle[count];
        // Require descending, consecutive, exactly requested closed bars; no reordering,
        // symbol inference from prices, padding, de-duplication or revisions.
        int i = count;
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 9
                || row.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String)
                || !row[8].ValueEquals("1") || OkxPublicRestClient.ParseDecimal(row[5]) < 0m)
                throw new InvalidDataException("Malformed, forming or negative-volume OKX history row.");
            var kline = OkxPublicRestClient.ParseCandleRow(row, "4h", (long)Step.TotalMilliseconds);
            int index = --i;
            var expectedOpen = first + index * Step;
            if (kline.OpenTimeMilliseconds != expectedOpen.ToUnixTimeMilliseconds()
                || kline.Low <= 0m || kline.High < Math.Max(kline.Open, kline.Close)
                || kline.Low > Math.Min(kline.Open, kline.Close) || kline.Volume < 0m || kline.QuoteAssetVolume < 0m)
                throw new InvalidDataException("Unexpected timestamp or invalid OHLCV seed.");
            result[index] = new(expectedOpen, kline.Open, kline.High, kline.Low, kline.Close, kline.Volume, kline.QuoteAssetVolume);
        }
        return result;
    }
}

