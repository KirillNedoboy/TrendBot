using System.Net.WebSockets;
using System.Text.Json;
using TradingBot.Exchange.Binance;

namespace TradingBot.App;

// Independently bounded signal input, not a capture producer. It never opens a private endpoint,
// publishes files, or connects until explicitly invoked by its caller.
internal static class OkxDogecoinClosedCandleStream
{
    internal const string Instrument = "DOGE-USDT-SWAP";
    internal const string Channel = "candle1H";
    private const int HourMilliseconds = 3_600_000;
    private const int MaximumBytes = 65_536;
    private static readonly Uri Endpoint = new("wss://ws.okx.com/ws/v5/business");

    internal sealed record Observation(BinanceKline Kline, DateTimeOffset ReceivedUtc);

    internal static async Task<Observation?> ReadAsync(DateTimeOffset expectedCloseUtc,
        CancellationToken cancellationToken)
    {
        if (expectedCloseUtc.Offset != TimeSpan.Zero || expectedCloseUtc.Ticks % TimeSpan.TicksPerHour != 0)
            throw new ArgumentException("Expected close must be a UTC hour boundary.", nameof(expectedCloseUtc));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (expectedCloseUtc <= now.AddSeconds(-20) || expectedCloseUtc > now.AddSeconds(20))
            return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(expectedCloseUtc.AddSeconds(20) - now);
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = Timeout.InfiniteTimeSpan;
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        using var client = new HttpMessageInvoker(handler, disposeHandler: false);
        using var abort = deadline.Token.Register(socket.Abort);
        try
        {
            await socket.ConnectAsync(Endpoint, client, deadline.Token).ConfigureAwait(false);
            await socket.SendAsync(
                """{"op":"subscribe","args":[{"channel":"candle1H","instId":"DOGE-USDT-SWAP"}]}"""u8.ToArray().AsMemory(),
                WebSocketMessageType.Text, true, deadline.Token).ConfigureAwait(false);

            var bytes = new byte[MaximumBytes];
            int used = 0;
            int total = 0;
            bool acknowledged = false;
            for (int fragment = 0; fragment < 128; fragment++)
            {
                if (used == MaximumBytes || total == MaximumBytes)
                    return null;
                ValueWebSocketReceiveResult result = await socket.ReceiveAsync(
                    bytes.AsMemory(used, Math.Min(MaximumBytes - used, MaximumBytes - total)),
                    deadline.Token).ConfigureAwait(false);
                if (result.MessageType != WebSocketMessageType.Text)
                    return null;
                used += result.Count;
                total += result.Count;
                if (!result.EndOfMessage)
                    continue;
                DateTimeOffset received = DateTimeOffset.UtcNow;
                if (!TryProcess(bytes.AsMemory(0, used), expectedCloseUtc, received, ref acknowledged, out var bar))
                    return null;
                used = 0;
                deadline.Token.ThrowIfCancellationRequested();
                if (bar is not null)
                    return new Observation(bar, received);
            }
            return null;
        }
        catch (Exception ex) when (deadline.IsCancellationRequested
            && ex is OperationCanceledException or WebSocketException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static bool TryProcess(ReadOnlyMemory<byte> bytes, DateTimeOffset expectedCloseUtc,
        DateTimeOffset receivedUtc, ref bool acknowledged, out BinanceKline? bar)
    {
        bar = null;
        if (bytes.Length is 0 or > MaximumBytes)
            return false;

        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || HasDuplicateProperties(root) ||
                !root.TryGetProperty("arg", out var arg) || arg.ValueKind != JsonValueKind.Object ||
                HasDuplicateProperties(arg) || !EqualsString(arg, "instId", Instrument) || !EqualsString(arg, "channel", Channel))
                return false;

            if (root.TryGetProperty("event", out _))
            {
                if (acknowledged || !EqualsString(root, "event", "subscribe") || root.TryGetProperty("data", out _))
                    return false;
                acknowledged = true;
                return true;
            }

            if (!acknowledged || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array ||
                data.GetArrayLength() is 0 or > 16)
                return false;

            long expectedOpen = expectedCloseUtc.ToUnixTimeMilliseconds() - HourMilliseconds;
            foreach (JsonElement row in data.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 9 ||
                    row.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                    return false;
                string? confirmed = row[8].GetString();
                if (confirmed is not ("0" or "1"))
                    return false;
                var candidate = OkxPublicRestClient.ParseCandleRow(row, "1h", HourMilliseconds);
                if (candidate.OpenTimeMilliseconds < 0 || candidate.OpenTimeMilliseconds % HourMilliseconds != 0 ||
                    candidate.Low <= 0 || candidate.High < candidate.Low || candidate.Open < candidate.Low ||
                    candidate.Open > candidate.High || candidate.Close < candidate.Low || candidate.Close > candidate.High ||
                    candidate.Volume < 0 || candidate.QuoteAssetVolume < 0)
                    return false;
                if (!candidate.IsClosed || candidate.OpenTimeMilliseconds != expectedOpen)
                    continue;
                if (bar is not null || receivedUtc < expectedCloseUtc || receivedUtc > expectedCloseUtc.AddSeconds(20))
                    return false;
                bar = candidate;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException
            or FormatException or OverflowException or InvalidDataException)
        {
            return false;
        }
    }

    private static bool HasDuplicateProperties(JsonElement value)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().Any(property => !names.Add(property.Name));
    }

    private static bool EqualsString(JsonElement value, string property, string expected) =>
        value.TryGetProperty(property, out var element) && element.ValueKind == JsonValueKind.String &&
        element.ValueEquals(expected);
}
