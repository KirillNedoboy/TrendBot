using System.Globalization;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Services;

public interface ISavedStateReader
{
    Task<DesktopFrame> ReadAsync(DesktopSelection selection, CancellationToken cancellationToken);
}
public sealed class SavedStateReader(string repositoryRoot) : ISavedStateReader, IDisposable
{
    public const int MaximumVisibleCandles = 240;
    private readonly Dictionary<DesktopSelection, DesktopFrame> _cache = [];
    private readonly SemaphoreSlim _serial = new(1, 1);

    public async Task<DesktopFrame> ReadAsync(DesktopSelection selection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(() => Read(selection, cancellationToken), cancellationToken).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    private DesktopFrame Read(DesktopSelection selection, CancellationToken cancellationToken)
    {
        string directory = DesktopPaths.StateDirectory(repositoryRoot, selection.Scope);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.OpenReadOnly(
            Path.Combine(directory, "signal-journal.sqlite"), commandTimeoutSeconds: 1);
        SignalJournalCurrentState current = journal.ReadCurrentState(selection.StreamId);
        if (current.Checkpoint is null) throw new InvalidDataException("No committed analytical state exists for this stream.");
        if (_cache.TryGetValue(selection, out DesktopFrame? cached) && cached.CommitHash == current.Checkpoint.CommitHash)
            return cached;
        cancellationToken.ThrowIfCancellationRequested();
        SignalJournalSnapshot snapshot = journal.Read(selection.StreamId);
        SignalOnlyJournalView view = SignalOnlyJournalRenderer.CreateView(selection.StreamId, snapshot);
        SignalJournalMarketState market = view.CurrentMarketState
            ?? throw new InvalidDataException("The selected journal has no saved experimental market snapshot.");
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.OpenReadOnly(
            Path.Combine(directory, "native-bars.sqlite"), commandTimeoutSeconds: 1);
        NativeBarInputLedgerSnapshot native = ledger.Read(selection.StreamId);
        (DesktopCandle[] candles, DateTimeOffset? observed) = ReadCandles(native, selection, market.Cursor, cancellationToken);
        SavedOverlayPoint[] overlays = ReadOverlays(snapshot, candles, market.Cursor);
        DesktopFrame frame = new(selection, snapshot.Checkpoint!.CommitHash, view, snapshot, candles, overlays, observed);
        _cache[selection] = frame;
        return frame;
    }

    public static (DesktopCandle[] Candles, DateTimeOffset? Observed) ReadCandles(
        NativeBarInputLedgerSnapshot native, DesktopSelection selection, CausalEventCursor cut,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(selection);
        List<DesktopCandle> candles = [];
        DateTimeOffset? observed = null;
        foreach (NativeBarInputLedgerReceipt receipt in native.Receipts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using JsonDocument document = JsonDocument.Parse(receipt.PayloadJson);
            JsonElement root = document.RootElement;
            if (root.GetProperty("formatVersion").GetInt32() != 1)
                throw new InvalidDataException("Unsupported saved native candle payload.");
            JsonElement metadata = root.GetProperty("sourceMetadata");
            DateTimeOffset? availability = metadata.ValueKind == JsonValueKind.Object
                && metadata.TryGetProperty("availabilityTime", out JsonElement time) && time.ValueKind == JsonValueKind.Object
                ? time.GetProperty("value").GetDateTimeOffset() : null;
            if (metadata.ValueKind == JsonValueKind.Object && metadata.TryGetProperty("kind", out JsonElement kind)
                && kind.ValueKind == JsonValueKind.String && kind.GetString() == "webSocket"
                && receipt.IntakeSequence <= cut.MaxStableSequence && availability is { } observation
                && observation <= cut.AsOf.Value && (observed is null || observation > observed)) observed = observation;
            if (receipt.Status != NativeBarInputReceiptStatus.Accepted || receipt.EventId is null
                || receipt.IntakeSequence > cut.MaxStableSequence || availability is null || availability > cut.AsOf.Value)
                continue;
            JsonElement kline = root.GetProperty("kline");
            if (kline.ValueKind != JsonValueKind.Object || !kline.GetProperty("isClosed").GetBoolean()
                || kline.GetProperty("timeframe").GetString() != selection.Timeframe) continue;
            DateTimeOffset closed = DateTimeOffset.FromUnixTimeMilliseconds(checked(kline.GetProperty("closeTimeMilliseconds").GetInt64() + 1));
            if (closed > cut.AsOf.Value) continue;
            candles.Add(new(receipt.EventId,
                DateTimeOffset.FromUnixTimeMilliseconds(kline.GetProperty("openTimeMilliseconds").GetInt64()), closed,
                Decimal(kline, "open"), Decimal(kline, "high"), Decimal(kline, "low"), Decimal(kline, "close"),
                Decimal(kline, "volume"), availability.Value, receipt.IntakeSequence));
        }
        return (candles.OrderBy(static c => c.OpenAt).TakeLast(MaximumVisibleCandles).ToArray(), observed);
    }

    public static SavedOverlayPoint[] ReadOverlays(SignalJournalSnapshot snapshot,
        IReadOnlyList<DesktopCandle> candles, CausalEventCursor cut)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(candles);
        Dictionary<string, BoberResearchPoint> features = [];
        Dictionary<string, BoberExitResearchPoint> exits = [];
        Dictionary<string, ImmutableValueList<DonchianChannelEvidence>> channels = [];
        foreach (SignalJournalDiagnostic diagnostic in snapshot.Diagnostics)
        {
            if (diagnostic.BoberFeatures is { } point && point.AvailableAt.Value <= cut.AsOf.Value
                && point.StableSequence <= cut.MaxStableSequence) features[point.SourceEventId] = point;
            if (diagnostic.BoberExitFeatures is { } exit && exit.AvailableAt.Value <= cut.AsOf.Value
                && exit.StableSequence <= cut.MaxStableSequence) exits[exit.SourceEventId] = exit;
            if (diagnostic.MarketState is { } market && market.Cursor.AsOf.Value <= cut.AsOf.Value
                && market.Cursor.MaxStableSequence <= cut.MaxStableSequence && market.LocalRegime.SourceEventId is { } source)
                channels[source] = market.Donchian;
        }
        return candles.Select(c => new SavedOverlayPoint(c.EventId, c.ClosedAt,
            features.GetValueOrDefault(c.EventId), exits.GetValueOrDefault(c.EventId),
            channels.TryGetValue(c.EventId, out var saved) ? saved : Array.Empty<DonchianChannelEvidence>())).ToArray();
    }

    private static decimal Decimal(JsonElement parent, string property)
    {
        JsonElement value = parent.GetProperty(property);
        return value.ValueKind == JsonValueKind.String
            ? decimal.Parse(value.GetString()!, CultureInfo.InvariantCulture) : value.GetDecimal();
    }

    public void Dispose()
    {
        _serial.Dispose();
        _cache.Clear();
        GC.SuppressFinalize(this);
    }
}
