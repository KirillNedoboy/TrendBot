using System.Text.Json;

namespace TradingBot.App;

// Offline DATA-001 contract test model. No live entry point or real transport.
internal static class SignalOkxOfflineAdmission
{
    internal const long MiB = 1L << 20;
    internal const long ReserveBytes = 5 * 1024 * MiB;
    internal const long MinimumMarginBytes = 128 * MiB;
    internal const long SessionCapBytes = MiB;

    // Values are supplied by an independent preflight, not inferred from PID count.
    internal readonly record struct Preflight(bool SharedIpBudgetVerified,
        int? CompetingConnectsPerSlidingSecond, long? FreeBytes, long? ConcurrentGrowthAndOverheadBytes);
    internal const int DeadlineMs = 30_000;
    internal const int AckDeadlineMs = 15_000;
    internal enum Kind { Connect, Subscribe, Ack, Data, Close, Gap, ServerError, Lost }
    internal enum Outcome { SmokeOnly, InvalidTrace, MissingAck, UnexpectedEof, Cancelled, InvalidClock, DataLoss, IpBudgetUnverified, IpBudgetExceeded, DiskBudgetUnverified, DiskBudgetInsufficient, DiskBudgetOverflow }
    internal readonly record struct Step(int Milliseconds, Kind Kind, string? Channel = null,
        string? Scope = null, int? MeasuredLosses = null);
    private const string Instrument = "BTC-USDT-SWAP";

    // Control-plane fixtures only; not a parser for market frames or a live transport.
    internal static Step ParseFakeControl(string json, int milliseconds)
    {
        var rejected = new Step(milliseconds, Kind.ServerError);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!UniqueObject(root) || ReadString(root, "event") != "subscribe"
                || root.TryGetProperty("code", out _) || root.TryGetProperty("data", out _)
                || !root.TryGetProperty("arg", out var arg) || !UniqueObject(arg))
                return rejected;

            var channel = ReadString(arg, "channel");
            switch (channel)
            {
                case "mark-price" or "trades" or "books":
                    return ReadString(arg, "instId") == Instrument && !arg.TryGetProperty("instType", out _)
                        ? new Step(milliseconds, Kind.Ack, channel, Instrument)
                        : rejected;
                case "liquidation-orders":
                    return ReadString(arg, "instType") == "SWAP" && !arg.TryGetProperty("instId", out _)
                        ? new Step(milliseconds, Kind.Ack, channel, "SWAP")
                        : rejected;
                default:
                    return rejected;
            }
        }
        catch (JsonException)
        {
            return rejected;
        }
    }

    private static bool UniqueObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static string? ReadString(JsonElement value, string key) =>
        value.TryGetProperty(key, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    internal readonly record struct FakeReceipt(Outcome Outcome, int ConnectAttempts, int SubscribeAttempts)
    {
        public string EvidenceKind { get; } = "synthetic";
        public bool CoverageVerified { get; }
    }

    internal static FakeReceipt RunFakeWithReceipt(Func<bool> connect, Func<bool> subscribe,
        IEnumerable<Step> inbound, Preflight preflight, CancellationToken token = default)
    {
        int connects = 0;
        int subscribes = 0;
        var outcome = RunFake(
            () => { connects++; return connect(); },
            () => { subscribes++; return subscribe(); },
            inbound, preflight, token);
        return new FakeReceipt(outcome, connects, subscribes);
    }

    internal static Outcome? EvaluatePreflight(Preflight preflight, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return Outcome.Cancelled;
        if (!preflight.SharedIpBudgetVerified || preflight.CompetingConnectsPerSlidingSecond is null or < 0)
            return Outcome.IpBudgetUnverified;
        if (preflight.CompetingConnectsPerSlidingSecond > 2)
            return Outcome.IpBudgetExceeded;
        if (preflight.FreeBytes is not long free || free < 0
            || preflight.ConcurrentGrowthAndOverheadBytes is not long growth || growth < 0)
            return Outcome.DiskBudgetUnverified;
        long margin = Math.Max(MinimumMarginBytes, growth);
        long fixedBytes = ReserveBytes + SessionCapBytes;
        if (margin > long.MaxValue - fixedBytes)
            return Outcome.DiskBudgetOverflow;
        if (free < fixedBytes + margin)
            return Outcome.DiskBudgetInsufficient;
        return null;
    }

    internal static Outcome RunFake(Func<bool> connect, Func<bool> subscribe,
        IEnumerable<Step> inbound, Preflight preflight, CancellationToken token = default)
    {
        if (EvaluatePreflight(preflight, token) is { } declined)
            return declined;
        return Evaluate(Trace(), token);

        IEnumerable<Step> Trace()
        {
            if (token.IsCancellationRequested)
                yield break;
            if (!connect())
            {
                yield return new Step(0, Kind.ServerError);
                yield break;
            }
            yield return new Step(0, Kind.Connect);
            if (token.IsCancellationRequested)
                yield break;
            if (!subscribe())
            {
                yield return new Step(1, Kind.ServerError);
                yield break;
            }
            yield return new Step(1, Kind.Subscribe);
            foreach (var step in inbound)
                yield return step;
        }
    }

    internal static Outcome Evaluate(IEnumerable<Step> fakeTransport, CancellationToken token = default)
    {
        var pending = new HashSet<(string?, string?)>
        {
            ("mark-price", Instrument), ("trades", Instrument), ("books", Instrument),
            ("liquidation-orders", "SWAP")
        };
        var subscribed = false;
        var connected = false;
        var received = false;
        var closed = false;
        var last = 0;
        if (token.IsCancellationRequested)
            return Outcome.Cancelled;

        foreach (var step in fakeTransport)
        {
            if (token.IsCancellationRequested)
                return Outcome.Cancelled;
            if (closed)
                return Outcome.InvalidTrace;
            var ms = step.Milliseconds;
            if (ms < last || ms > DeadlineMs)
                return Outcome.InvalidClock;
            last = ms;
            if (pending.Count != 0 && ms >= AckDeadlineMs)
                return Outcome.MissingAck;
            if (ms == DeadlineMs && step.Kind != Kind.Close)
                return Outcome.InvalidTrace;

            switch (step.Kind)
            {
                case Kind.Connect when !connected && ms == 0:
                    connected = true;
                    break;
                case Kind.Subscribe when connected && !subscribed:
                    subscribed = true;
                    break;
                case Kind.Ack when subscribed && pending.Remove((step.Channel, step.Scope)):
                    break;
                case Kind.Data when subscribed && pending.Count == 0 && step.Scope == Instrument
                    && step.Channel is "books" or "trades" or "mark-price" or "liquidation-orders":
                    received = true;
                    break;
                case Kind.Close when subscribed && received && ms == DeadlineMs:
                    if (step.MeasuredLosses != 0)
                        return Outcome.DataLoss;
                    closed = true;
                    break;
                case Kind.Lost or Kind.Gap:
                    return Outcome.DataLoss;
                default:
                    return Outcome.InvalidTrace;
            }
        }
        if (token.IsCancellationRequested)
            return Outcome.Cancelled;
        return closed ? Outcome.SmokeOnly : Outcome.UnexpectedEof;
    }
}
