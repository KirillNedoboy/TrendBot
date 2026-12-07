using System.Text;
using TradingBot.Core;
using TradingBot.Infrastructure.History;

namespace TradingBot.App.History;

public static class HistoryReadCommands
{
    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (args.Length != 4 || args[0] != "history" || args[1] != "query" || args[2] != "--catalog")
                throw new ArgumentException("Expected explicit History query/catalog.");
            HistoryLibraryCatalog catalog = HistoryLibraryCatalog.Read(args[3]);
            StringBuilder json = new();
            char[] one = new char[1]; bool terminated = false;
            while (await input.ReadAsync(one.AsMemory(), cancellationToken).ConfigureAwait(false) != 0)
            {
                if (one[0] == '\n') { terminated = true; break; }
                if (json.Length >= 16384) throw new InvalidDataException("History read request exceeds its bound.");
                json.Append(one[0]);
            }
            if (!terminated) throw new InvalidDataException("History query requires one complete JSONL request.");
            HistoryReadRequest request = CoreJsonSerializer.Deserialize<HistoryReadRequest>(json.ToString());
            HistoryReadResponse response = HistoryReadService.Read(catalog, request, cancellationToken);
            await output.WriteLineAsync(CoreJsonSerializer.Serialize(new HistoryReadEnvelope(HistoryReadService.Version, "data", response, null))).ConfigureAwait(false);
            return 0;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or InvalidOperationException
            or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException or OperationCanceledException)
        {
            await output.WriteLineAsync(CoreJsonSerializer.Serialize(new HistoryReadEnvelope(HistoryReadService.Version, "error", null,
                exception.GetType().Name))).ConfigureAwait(false);
            return 2;
        }
    }
}
