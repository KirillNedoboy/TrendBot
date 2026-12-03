using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using TradingBot.Exchange.Binance;

namespace TradingBot.App;

internal sealed record SignalOnlyProcessingContext(string Symbol, string? SetupTimeframe,
    string Stage, string? InputEventId = null, long? IntakeSequence = null,
    string? SignalId = null);

internal sealed record SignalOnlyExceptionDetail(string Type, string Message, string StackTrace);
internal sealed record SignalOnlyRuntimeFault(string Kind, DateTimeOffset OccurredUtc,
    string Disposition, SignalOnlyProcessingContext Context,
    IReadOnlyList<SignalOnlyExceptionDetail> Exceptions,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? Code = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? ExtendedCode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Operation = null);

/// <summary>Persists complete exception chains without arguments, arbitrary Data, credentials or environment dumps.</summary>
internal sealed class SignalOnlyRuntimeDiagnostics
{
    private const string ContextKey = "TradingBot.SignalOnlyProcessingContext";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private readonly object _sync = new();
    private readonly string _path;
    private readonly TextWriter _output;
    private readonly string[] _secrets;

    public SignalOnlyRuntimeDiagnostics(string path, TextWriter output, params string?[] secrets)
    {
        _path = Path.GetFullPath(path);
        _output = output;
        _secrets = secrets.Where(static value => !string.IsNullOrEmpty(value))
            .Select(static value => value!).Distinct(StringComparer.Ordinal).ToArray();
    }

    public static void Attach(Exception exception, SignalOnlyProcessingContext context)
    {
        if (!exception.Data.Contains(ContextKey)) exception.Data[ContextKey] = context;
    }

    public SignalOnlyRuntimeFault Report(Exception exception,
        SignalOnlyProcessingContext fallback, string disposition)
    {
        SignalOnlyProcessingContext context = exception.Data[ContextKey] as SignalOnlyProcessingContext ?? fallback;
        List<SignalOnlyExceptionDetail> details = [];
        HashSet<Exception> seen = new(ReferenceEqualityComparer.Instance);
        Visit(exception);
        SqliteException? sqlite = seen.OfType<SqliteException>().FirstOrDefault();
        string? operation = sqlite is null ? null : new StackTrace(sqlite, false).GetFrames()
            .Select(static frame => frame.GetMethod())
            .Where(static method => method?.DeclaringType?.Namespace?.StartsWith("TradingBot.", StringComparison.Ordinal) == true)
            .Select(static method => $"{method!.DeclaringType!.Name}.{method.Name}").FirstOrDefault();
        SignalOnlyRuntimeFault fault = new(sqlite is null ? "signal-runtime-fault" : "signal-sqlite-failure",
            DateTimeOffset.UtcNow, disposition, context, details, sqlite?.SqliteErrorCode, sqlite?.SqliteExtendedErrorCode, operation);
        string line = JsonSerializer.Serialize(fault, JsonOptions);
        lock (_sync)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.AppendAllText(_path, line + Environment.NewLine, new UTF8Encoding(false));
            _output.WriteLine(line);
        }
        return fault;

        void Visit(Exception error)
        {
            if (!seen.Add(error)) return;
            details.Add(new(error.GetType().FullName ?? error.GetType().Name,
                Redact(error.Message), Redact(new StackTrace(error, true).ToString())));
            if (error is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions) Visit(inner);
            }
            else if (error.InnerException is { } inner) Visit(inner);
        }
    }

    private string Redact(string value)
    {
        foreach (string secret in _secrets)
            value = value.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length != 0) value = value.Replace(home, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        value = Regex.Replace(value, @"\b[0-9]{5,}:[A-Za-z0-9_-]{20,}\b", "[REDACTED]");
        return Regex.Replace(value, @"(?i)(authorization|api[-_]?key|token|password|secret)\s*[:=]\s*[^\s,;]+", "$1=[REDACTED]");
    }

    internal static bool RequiresGlobalStop(Exception exception) =>
        exception is SqliteException or OutOfMemoryException
        || exception is BinanceApiException api && (int)api.StatusCode == 451
        || exception is AggregateException aggregate && aggregate.InnerExceptions.Any(RequiresGlobalStop)
        || exception.InnerException is { } inner && RequiresGlobalStop(inner);

    internal static async Task SuperviseAsync(Func<CancellationTokenSource, Task> worker,
        SignalOnlyProcessingContext context, CancellationTokenSource runtimeStop,
        SignalOnlyRuntimeDiagnostics diagnostics)
    {
        using CancellationTokenSource localStop = CancellationTokenSource.CreateLinkedTokenSource(runtimeStop.Token);
        try
        {
            await worker(localStop).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runtimeStop.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            localStop.Cancel();
            bool fatal = RequiresGlobalStop(exception);
            diagnostics.Report(exception, context, fatal ? "runtime-stopped" : "instrument-quarantined");
            if (fatal)
            {
                runtimeStop.Cancel();
                throw;
            }
        }
    }
}
