using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.Desktop.Models;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Services;

public interface IDesktopJournalReader
{
    Task<DesktopJournalState> ReadAsync(DesktopScope scope, CancellationToken cancellationToken);
}

public sealed class DesktopJournalReader(string repositoryRoot, TimeProvider clock) : IDesktopJournalReader, IDisposable
{
    private static readonly string[] Symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
    private static readonly string[] Timeframes = ["30m", "1h"];
    private readonly Dictionary<DesktopSelection, DesktopStreamJournal> _cache = [];
    private readonly SemaphoreSlim _serial = new(1, 1);

    public async Task<DesktopJournalState> ReadAsync(DesktopScope scope, CancellationToken cancellationToken)
    {
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(() => Read(scope, cancellationToken), cancellationToken).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    private DesktopJournalState Read(DesktopScope scope, CancellationToken cancellationToken)
    {
        string directory = DesktopPaths.StateDirectory(repositoryRoot, scope);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.OpenReadOnly(Path.Combine(directory, "signal-journal.sqlite"), 1);
        using SqliteNativeBarInputLedger? native = File.Exists(Path.Combine(directory, "native-bars.sqlite"))
            ? SqliteNativeBarInputLedger.OpenReadOnly(Path.Combine(directory, "native-bars.sqlite"), 1) : null;
        Dictionary<string, (string Stage, DateTimeOffset At)> faults = ReadFaults(Path.Combine(directory, "signal-journal.sqlite.runtime-faults.jsonl"));
        List<DesktopStreamJournal> streams = [];
        List<SignalOutboxDeliverySnapshot> deliveries = [];
        string? deliveryError = null;
        foreach (string symbol in Symbols)
            foreach (string timeframe in Timeframes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DesktopSelection selection = new(symbol, timeframe, scope);
                try
                {
                    var current = journal.ReadCurrentState(selection.StreamId);
                    if (current.Checkpoint is null) continue;
                    if (!_cache.TryGetValue(selection, out DesktopStreamJournal? cached)
                        || cached.Snapshot.Checkpoint?.CommitHash != current.Checkpoint.CommitHash)
                    {
                        SignalJournalSnapshot snapshot = journal.Read(selection.StreamId);
                        cached = new(selection, snapshot, SignalOnlyJournalRenderer.CreateView(selection.StreamId, snapshot), null, null, null);
                    }
                    DesktopStreamJournal read = cached with
                    {
                        NativeThrough = native?.ReadCheckpoint(selection.StreamId).LastTriggerEventTime?.Value,
                        FaultStage = faults.TryGetValue(symbol, out var fault) && current.Checkpoint.AvailabilityTime.Value <= fault.At
                            ? fault.Stage : null,
                        ReadError = null
                    };
                    _cache[selection] = read;
                    streams.Add(read);
                }
                catch (Exception e) when (IsReadFailure(e))
                {
                    if (_cache.TryGetValue(selection, out DesktopStreamJournal? cached))
                        streams.Add(cached with { ReadError = e.GetType().Name });
                    else
                    {
                        SignalJournalSnapshot empty = new(null, null, new([]), new([]), new([]), new([]));
                        streams.Add(new(selection, empty, SignalOnlyJournalRenderer.CreateView(selection.StreamId, empty), null,
                            faults.TryGetValue(symbol, out var fault) ? fault.Stage : null, e.GetType().Name));
                    }
                }
                try
                {
                    string path = Path.Combine(directory, "telegram-delivery.sqlite");
                    if (File.Exists(path)) deliveries.AddRange(SqliteSignalOutboxDeliveryStore.ReadReadOnly(path, selection.StreamId, 1));
                }
                catch (Exception e) when (IsReadFailure(e)) { deliveryError = e.GetType().Name; }
            }
        return new(scope, streams, deliveries, clock.GetUtcNow(), deliveryError);
    }

    private static Dictionary<string, (string Stage, DateTimeOffset At)> ReadFaults(string path)
    {
        Dictionary<string, (string Stage, DateTimeOffset At)> result = new(StringComparer.Ordinal);
        if (!File.Exists(path)) return result;
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        const int maximumBytes = 256 * 1024;
        bool partial = file.Length > maximumBytes;
        if (partial) file.Seek(-maximumBytes, SeekOrigin.End);
        using StreamReader reader = new(file);
        if (partial) reader.ReadLine();
        while (reader.ReadLine() is { } line)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement root = document.RootElement;
                if (root.GetProperty("disposition").GetString() == "instrument-quarantined")
                {
                    JsonElement context = root.GetProperty("context");
                    if (context.GetProperty("symbol").GetString() is { } symbol)
                        result[symbol] = (context.GetProperty("stage").GetString() ?? "runtime",
                            root.GetProperty("occurredUtc").GetDateTimeOffset());
                }
            }
            catch (JsonException) when (reader.EndOfStream) { }
        }
        return result;
    }

    public void Dispose()
    {
        _serial.Dispose(); _cache.Clear(); GC.SuppressFinalize(this);
    }

    private static bool IsReadFailure(Exception error) => error is IOException or InvalidDataException
        or SqliteException or JsonException or UnauthorizedAccessException;
}
