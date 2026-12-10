using System.Text;
using TradingBot.Core;

namespace TradingBot.App.History;

public sealed record HistoryWorkerCommand(string Version, string CommandId, string JobId, string Command);
public sealed record HistoryWorkerReply(string Version, string Kind, string? CommandId, string JobId,
    HistorySyncProgress Progress, string? ErrorCode);

public static class HistoryWorkerProtocol
{
    public const string Version = "history-worker-v1";

    public static async Task<int> RunAsync(HistoryCoordinator coordinator, TextReader input, TextWriter output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(coordinator); ArgumentNullException.ThrowIfNull(input); ArgumentNullException.ThrowIfNull(output);
        Dictionary<string, HistoryWorkerCommand> commands = new(StringComparer.Ordinal);
        Task<HistorySyncProgress>? run = null;
        await ReplyAsync("hello", null, null).ConfigureAwait(false);
        try
        {
            while (true)
            {
                string? line = await ReadLineAsync(input, cancellationToken).ConfigureAwait(false);
                if (line is null) break;
                HistoryWorkerCommand command = CoreJsonSerializer.Deserialize<HistoryWorkerCommand>(line);
                if (command.Version != Version || command.JobId != coordinator.JobId
                    || string.IsNullOrWhiteSpace(command.CommandId) || command.CommandId.Length > 64)
                    throw new InvalidDataException("Invalid History worker command identity/version.");
                if (commands.TryGetValue(command.CommandId, out HistoryWorkerCommand? prior))
                {
                    if (prior != command) throw new InvalidDataException("Conflicting History command identity.");
                    await ReplyAsync("duplicate", command.CommandId, null).ConfigureAwait(false);
                    continue;
                }
                if (commands.Count == 1000) throw new InvalidDataException("History worker command budget exceeded.");
                commands.Add(command.CommandId, command);
                switch (command.Command)
                {
                    case "start":
                    case "resume":
                        if (run is null || run.IsCompleted)
                        {
                            if (run is not null) await run.ConfigureAwait(false);
                            run = coordinator.RunAsync(cancellationToken);
                        }
                        break;
                    case "pause":
                    case "cancel":
                        bool cancel = command.Command == "cancel";
                        if (run is { IsCompleted: false })
                        {
                            coordinator.RequestStop(cancel);
                            await run.ConfigureAwait(false);
                        }
                        else
                        {
                            if (run is not null) await run.ConfigureAwait(false);
                            coordinator.StopIdle(cancel);
                        }
                        break;
                    case "status": break;
                    default: throw new InvalidDataException("Unsupported History worker command.");
                }
                await ReplyAsync("status", command.CommandId, null).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException or OperationCanceledException)
        {
            await StopAsync().ConfigureAwait(false);
            await ReplyAsync("error", null, exception is OperationCanceledException ? "cancelled-input" : "invalid-protocol").ConfigureAwait(false);
            return 2;
        }
        finally
        {
            await StopAsync().ConfigureAwait(false);
        }
        await ReplyAsync("exit", null, null).ConfigureAwait(false);
        return ExitCode(coordinator.Current.State);

        async Task ReplyAsync(string kind, string? commandId, string? error)
        {
            await output.WriteLineAsync(CoreJsonSerializer.Serialize(new HistoryWorkerReply(Version, kind, commandId,
                coordinator.JobId, coordinator.Current, error))).ConfigureAwait(false);
            await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        async Task StopAsync()
        {
            if (run is { IsCompleted: false }) coordinator.RequestStop(cancel: false);
            if (run is not null) await run.ConfigureAwait(false);
        }
    }

    public static int ExitCode(HistoryJobState state) => state switch
    {
        HistoryJobState.Completed or HistoryJobState.CompletedWithGaps => 0,
        HistoryJobState.Cancelled => 4,
        HistoryJobState.Failed => 3,
        _ => 5
    };

    private static async Task<string?> ReadLineAsync(TextReader input, CancellationToken token)
    {
        StringBuilder text = new();
        char[] one = new char[1];
        while (await input.ReadAsync(one.AsMemory(), token).ConfigureAwait(false) != 0)
        {
            if (one[0] == '\n') return text.ToString().TrimEnd('\r');
            if (text.Length == 4096) throw new InvalidDataException("History command line byte envelope exceeded.");
            text.Append(one[0]);
        }
        return text.Length == 0 ? null : throw new InvalidDataException("Truncated History command at EOF.");
    }
}
