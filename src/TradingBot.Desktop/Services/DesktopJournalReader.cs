using System.Text.Json;
using Microsoft.Data.Sqlite;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Services;

public interface IDesktopJournalReader
{
    Task<DesktopJournalState> ReadAsync(DesktopScope scope, CancellationToken cancellationToken);
}

public sealed class DesktopJournalReader(string repositoryRoot, TimeProvider clock) : IDesktopJournalReader, IDisposable
{
    private static IReadOnlyList<string> Symbols => FourHourUniverse.AllSymbols;
    private static readonly string[] Timeframes = ["30m", "1h"];
    private readonly Dictionary<DesktopSelection, DesktopStreamJournal> _cache = [];
    private readonly FourHourBookReader _fourHour = new(repositoryRoot);
    private readonly SemaphoreSlim _serial = new(1, 1);
    private CachedReadSnapshot? _lastReadCache;

    private readonly record struct FileStamp(bool Exists, long Length, long LastWriteTicks);
    private sealed record CachedReadSnapshot(
        DesktopScope Scope,
        string StampKey,
        IReadOnlyList<DesktopStreamJournal> Streams,
        IReadOnlyList<SignalOutboxDeliverySnapshot> Deliveries,
        string? DeliveryError);

    public async Task<DesktopJournalState> ReadAsync(DesktopScope scope, CancellationToken cancellationToken)
    {
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(() => Read(scope, cancellationToken), cancellationToken).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    private DesktopJournalState Read(DesktopScope scope, CancellationToken cancellationToken)
    {
        string directory = DesktopPaths.StateDirectory(repositoryRoot, scope);
        string stampKey = ComputeStampKey(directory);
        if (_lastReadCache is { } lastSnapshot
            && lastSnapshot.Scope == scope
            && StringComparer.Ordinal.Equals(lastSnapshot.StampKey, stampKey)
            && lastSnapshot.Streams.Count > 0
            && lastSnapshot.DeliveryError is null
            && lastSnapshot.Streams.All(static s => s.ReadError is null))
        {
            return _fourHour.Attach(new(scope, lastSnapshot.Streams, lastSnapshot.Deliveries, clock.GetUtcNow(), null));
        }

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
        _lastReadCache = new CachedReadSnapshot(scope, stampKey, streams, deliveries, deliveryError);
        return _fourHour.Attach(new(scope, streams, deliveries, clock.GetUtcNow(), deliveryError));
    }

    private static string ComputeStampKey(string directory)
    {
        static string Format(string path)
        {
            FileInfo info = new(path);
            FileStamp stamp = info.Exists
                ? new(true, info.Length, info.LastWriteTimeUtc.Ticks)
                : new(false, 0, 0);
            return $"{(stamp.Exists ? 1 : 0)}:{stamp.Length}:{stamp.LastWriteTicks}";
        }

        return string.Join('|',
            Format(Path.Combine(directory, "signal-journal.sqlite")),
            Format(Path.Combine(directory, "signal-journal.sqlite-wal")),
            Format(Path.Combine(directory, "native-bars.sqlite")),
            Format(Path.Combine(directory, "native-bars.sqlite-wal")),
            Format(Path.Combine(directory, "telegram-delivery.sqlite")),
            Format(Path.Combine(directory, "telegram-delivery.sqlite-wal")),
            Format(Path.Combine(directory, "signal-journal.sqlite.runtime-faults.jsonl")));
    }

    private static Dictionary<string, (string Stage, DateTimeOffset At)> ReadFaults(string path)
    {
        Dictionary<string, (string Stage, DateTimeOffset At)> result = new(StringComparer.Ordinal);
        if (!File.Exists(path)) return result;
        try
        {
            using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int maximumBytes = 256 * 1024;
            bool partial = file.Length > maximumBytes;
            if (partial) file.Seek(-maximumBytes, SeekOrigin.End);
            using StreamReader reader = new(file);
            if (partial) reader.ReadLine();
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using JsonDocument document = JsonDocument.Parse(line);
                    JsonElement root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object
                        || !root.TryGetProperty("disposition", out JsonElement disposition)
                        || disposition.ValueKind != JsonValueKind.String
                        || disposition.GetString() != "instrument-quarantined"
                        || !root.TryGetProperty("context", out JsonElement context)
                        || context.ValueKind != JsonValueKind.Object
                        || !context.TryGetProperty("symbol", out JsonElement symbolEl)
                        || symbolEl.ValueKind != JsonValueKind.String
                        || symbolEl.GetString() is not { Length: > 0 } symbol
                        || !root.TryGetProperty("occurredUtc", out JsonElement occurredEl)
                        || occurredEl.ValueKind != JsonValueKind.String
                        || !occurredEl.TryGetDateTimeOffset(out DateTimeOffset occurredUtc))
                    {
                        continue;
                    }
                    string stage = context.TryGetProperty("stage", out JsonElement stageEl)
                        && stageEl.ValueKind == JsonValueKind.String
                        && stageEl.GetString() is { Length: > 0 } stageText
                        ? stageText : "runtime";
                    result[symbol] = (stage, occurredUtc);
                }
                catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException) { }
            }
        }
        catch (Exception e) when (IsReadFailure(e)) { }
        return result;
    }

    public void Dispose()
    {
        _serial.Dispose(); _cache.Clear(); _lastReadCache = null; GC.SuppressFinalize(this);
    }

    private static bool IsReadFailure(Exception error) => error is IOException or InvalidDataException
        or SqliteException or JsonException or UnauthorizedAccessException;
}
