using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using TradingBot.Core;

namespace TradingBot.App;

/// <summary>Local-only observer. Never composes a transport, stream consumer or execution service.</summary>
internal static partial class ConfirmedBreakoutObserver
{
    private const string Strategy = "confirmed-breakout-v1";
    internal const string SourceDirectory = "artifacts/trendbot-desktop-local/artifacts/trendbot-bober-experimental-local";
    internal const string OutputDirectory = "artifacts/confirmed-breakout-shadow-v1";
    private static readonly string[] Symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"];
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private sealed record Journal(int Version, string Strategy, string Mode,
        Dictionary<string, Cursor> Cursors, List<Signal> Signals);

    private sealed record Cursor(long Sequence, DateTimeOffset SourceCloseUtc, DateTimeOffset? FourHourCloseUtc,
        DateTimeOffset? BootstrapUtc, string PrefixHash);

    private sealed record Signal(string Symbol, DateTimeOffset CloseUtc, DateTimeOffset AvailableUtc,
        DateTimeOffset ObservedUtc, string Side, decimal Limit, decimal Stop, DateTimeOffset ExpiresUtc, string Disposition);

    private sealed record SymbolStatus(string Symbol, string State, string? Error = null,
        DateTimeOffset? SourceCloseUtc = null, DateTimeOffset? AvailableUtc = null, DateTimeOffset? FourHourCloseUtc = null,
        int HourlyCount = 0, int FourHourCount = 0, string? SetupState = null, string? Side = null,
        decimal? Limit = null, decimal? Stop = null, DateTimeOffset? ExpiresUtc = null, string? Disposition = null);

    public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
        => RunAtRootAsync(args, output, error, Directory.GetCurrentDirectory(), TimeProvider.System, cancellationToken);

    internal static async Task<int> RunAtRootAsync(string[] args, TextWriter output, TextWriter error,
        string root, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (args is not ["signal-only", "confirmed-breakout", "--mode", "Expansion" or "Continuation" or "Retest",
            "--observer", "once" or "watch"])
        {
            error.WriteLine("Usage: signal-only confirmed-breakout --mode <Expansion|Continuation|Retest> --observer <once|watch>");
            return 2;
        }

        string directory = Path.Combine(root, OutputDirectory);
        string journalPath = Path.Combine(directory, "journal.json");
        string stopPath = Path.Combine(directory, "stop.request");
        var mode = Enum.Parse<ConfirmedBreakoutMode>(args[3]);
        bool watch = args[5] == "watch";
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void Stop(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            shutdown.Cancel();
        }

        if (watch) Console.CancelKeyPress += Stop;
        try
        {
            Directory.CreateDirectory(directory);
            using var lease = new FileStream(Path.Combine(directory, "observer.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            DateTimeOffset started = clock.GetUtcNow();
            Journal journal = LoadJournal(journalPath, args[3], started);
            var cache = new Dictionary<string, Series>(StringComparer.Ordinal);
            var rows = new List<SymbolStatus>(Symbols.Length);
            bool Stopping() => shutdown.IsCancellationRequested || File.Exists(stopPath);

            void Publish(string state, string? diagnostic)
            {
                DateTimeOffset now = clock.GetUtcNow();
                string json = JsonSerializer.Serialize(new
                {
                    journal.Version,
                    journal.Strategy,
                    journal.Mode,
                    observer = args[5],
                    pid = Environment.ProcessId,
                    updatedUtc = now,
                    state,
                    error = diagnostic,
                    marketData = "okx",
                    execution = "none",
                    signalCount = journal.Signals.Count,
                    symbols = rows,
                    recentSignals = journal.Signals.OrderByDescending(s => s.CloseUtc).Take(25)
                        .Select(s => s with { Disposition = CurrentDisposition(s, now) })
                }, Json);
                Replace(Path.Combine(directory, "status.json"), json);
                Replace(Path.Combine(directory, "status.js"), "window.trendBotBreakout = " + json + ";");
            }

            while (!Stopping())
            {
                rows.Clear();
                string? diagnostic = null;
                bool dirty = false;
                try
                {
                    using var ledger = OpenSource(Path.Combine(root, SourceDirectory));
                    foreach (string symbol in Symbols)
                    {
                        if (Stopping()) break;
                        try
                        {
                            DateTimeOffset now = clock.GetUtcNow();
                            journal.Cursors.TryGetValue(symbol, out Cursor? prior);
                            Series series = ReadSeries(ledger, symbol, mode, now, prior, journal.Signals, cache);
                            SymbolStatus row = Advance(symbol, series, prior, journal, clock.GetUtcNow(), started);
                            dirty |= prior != journal.Cursors[symbol];
                            rows.Add(row);
                        }
                        catch (Exception ex) when (SourceFailure(ex))
                        {
                            cache.Remove(symbol);
                            rows.Add(new(symbol, "error", Diagnostic(ex)));
                        }
                    }
                }
                catch (Exception ex) when (SourceFailure(ex))
                {
                    cache.Clear();
                    diagnostic = Diagnostic(ex);
                }

                // A cursor and all newly observed candidates commit together before publication.
                if (dirty) Replace(journalPath, JsonSerializer.Serialize(journal, Json));
                if (Stopping()) break;
                bool degraded = diagnostic is not null || rows.Exists(s => s.State is "stale" or "error");
                string state = degraded ? "degraded" : watch ? "running" : "completed";
                Publish(state, diagnostic);
                if (!watch)
                {
                    output.WriteLine($"confirmed-breakout {mode} {state} signals={journal.Signals.Count}");
                    return degraded ? 1 : 0;
                }

                for (int step = 0; step < 12 && !Stopping(); step++)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), clock, shutdown.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }

            Publish("stopped", null);
            return 0;
        }
        catch (Exception ex) when (SourceFailure(ex))
        {
            error.WriteLine($"confirmed-breakout stopped ({Diagnostic(ex)}). Check observer lock, mode, journal and output directory.");
            return 1;
        }
        finally
        {
            if (watch) Console.CancelKeyPress -= Stop;
        }
    }

    private static Journal LoadJournal(string path, string mode, DateTimeOffset now)
    {
        if (!File.Exists(path)) return new(1, Strategy, mode, new(StringComparer.Ordinal), []);
        var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(path), Json);
        if (journal is not { Version: 1, Strategy: Strategy } || journal.Mode != mode
            || journal.Cursors.Any(p => !Symbols.Contains(p.Key, StringComparer.Ordinal) || p.Value is null
                || p.Value.Sequence <= 0 || p.Value.PrefixHash.Length != 64 || !p.Value.PrefixHash.All(char.IsAsciiHexDigitUpper)
                || p.Value.SourceCloseUtc > now || p.Value.FourHourCloseUtc > p.Value.SourceCloseUtc
                || (p.Value.BootstrapUtc.HasValue && (p.Value.FourHourCloseUtc is null || p.Value.BootstrapUtc > p.Value.FourHourCloseUtc)))
            || journal.Signals.Any(s => s is null || !journal.Cursors.TryGetValue(s.Symbol, out Cursor? cursor)
                || cursor.FourHourCloseUtc is null || s.CloseUtc > cursor.FourHourCloseUtc || s.CloseUtc <= cursor.BootstrapUtc
                || s.Side is not ("Long" or "Short") || s.Limit <= 0 || s.Stop <= 0
                || (s.Side == "Long" ? s.Limit <= s.Stop : s.Limit >= s.Stop)
                || s.ExpiresUtc != s.CloseUtc.AddHours(1) || s.AvailableUtc < s.CloseUtc
                || s.AvailableUtc > s.ObservedUtc || s.ObservedUtc > now
                || (s.ObservedUtc >= s.ExpiresUtc ? s.Disposition != "expired" : s.Disposition is not ("active" or "missed")))
            || journal.Signals.DistinctBy(s => (s.Symbol, s.CloseUtc)).Count() != journal.Signals.Count)
        {
            throw new InvalidDataException();
        }
        return journal;
    }

    private static string CurrentDisposition(Signal signal, DateTimeOffset now) =>
        signal.Disposition == "active" && now >= signal.ExpiresUtc ? "expired" : signal.Disposition;

    internal static void Replace(string path, string value, bool retryWindowsSharing = false)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(value));
                stream.Flush(flushToDisk: true);
            }
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when (retryWindowsSharing && OperatingSystem.IsWindows() && attempt < 8
                    && ex is IOException or UnauthorizedAccessException
                    && (ex.HResult & 0xffff) is 5 or 32 or 33)
                {
                    // Windows can reject overwrite while even a delete-sharing reader holds the target.
                    // Keep the already-flushed temp and the previous snapshot until replacement succeeds.
                    Thread.Sleep(200);
                }
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static bool SourceFailure(Exception ex) => ex is IOException or UnauthorizedAccessException
        or SqliteException or InvalidDataException or JsonException or ArgumentException or OverflowException
        or InvalidOperationException or InvalidCastException or FormatException;

    private static string Diagnostic(Exception ex) => ex switch
    {
        FileNotFoundException or DirectoryNotFoundException => "source-missing",
        SqliteException { SqliteErrorCode: 5 or 6 } => "source-busy",
        IOException or UnauthorizedAccessException => "storage-unavailable",
        SourceException source => source.Code,
        _ => "invalid-data"
    };

    private sealed class SourceException(string code) : InvalidOperationException(code)
    {
        public string Code { get; } = code;
    }
}
