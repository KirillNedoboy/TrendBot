// Standalone, synthetic-only test. Compile with the two checked-in offline sources.
global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.Threading;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using TradingBot.App;
using static TradingBot.App.SignalOkxOfflineAdmission;

internal static class WireFixture
{
    const string Instrument = "BTC-USDT-SWAP";
    const long Floor = ReserveBytes + MinimumMarginBytes + SessionCapBytes;
    const long ReceiptMs = 1700000000100;
    static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    static void Save(string path, byte[] data)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(data);
        stream.Flush(true);
    }

    static int Main(string[] args)
    {
        // Invoked only in a fresh directory created by the test runner.
        var fault = args[0];
        var pin = args[1];
        var directory = Path.GetFullPath(Environment.CurrentDirectory);
        var disk = new DriveInfo(Path.GetPathRoot(directory)!);
        if (disk.AvailableFreeSpace < Floor || Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException("Unsafe test directory or insufficient space");
        long Free() => fault == "disk" ? Floor - 1 : disk.AvailableFreeSpace;
        var budget = new Preflight(fault != "egress", 0, Free(), MinimumMarginBytes);
        var decoder = new SignalOkxSyntheticFrames();
        var decoded = new List<object>();
        using var stop = new CancellationTokenSource();
        int early = 0, messages = 0;
        byte[] wire = [];
        string digest = "";
        string[] channels = ["books", "mark-price", "liquidation-orders", "trades"];
        const string session = "test1";
        string? connected = null;
        Dictionary<string, string>? subscriptions = null;
        bool Subscribe()
        {
            if (connected != session) return false;
            subscriptions = channels.ToDictionary(c => c, c => c == "liquidation-orders" ? "SWAP" : Instrument);
            return true;
        }

        IEnumerable<Step> Inbound()
        {
            for (int i = 0; i < channels.Length; i++)
            {
                if (fault == "missing" && i == 3) continue;
                var channel = fault == "duplicate" && i == 3 ? "books" : channels[i];
                var sid = fault == "otherSession" && i == 2 ? "other" : session;
                var ack = ParseFakeControl(JsonSerializer.Serialize(new
                {
                    id = sid, @event = "subscribe",
                    arg = (object)(channel == "liquidation-orders"
                        ? (object)new { channel, instType = "SWAP" }
                        : new { channel, instId = Instrument })
                }), fault == "late" && i == 3 ? AckDeadlineMs : i + 2);
                if (sid != connected || ack.Channel is null ||
                    !subscriptions!.TryGetValue(ack.Channel, out var scope) || scope != ack.Scope)
                    ack = new Step(i + 2, Kind.ServerError);
                yield return ack;
                if (fault == "early" && i == 1)
                {
                    early++;
                    yield return new Step(3, Kind.Data, "trades", Instrument);
                }
            }
            if (fault == "gap") yield return new Step(6, Kind.Gap);
            var px = fault == "mutate" ? "999" : "101";
            wire = JsonSerializer.SerializeToUtf8Bytes(new
            {
                arg = new { channel = "trades", instId = Instrument },
                data = new[]
                {
                    new { tradeId = "17", ts = "1700000000000", px = "100", sz = "2", side = "buy" },
                    new { tradeId = "18", ts = "1700000000001", px, sz = "3", side = "sell" }
                }
            });
            if (wire.Length > 4096) yield break;
            digest = Hash(wire);
            using var doc = JsonDocument.Parse(wire);
            var root = doc.RootElement;
            var arg = root.GetProperty("arg");
            var lane = arg.GetProperty("channel").GetString()!;
            var symbol = arg.GetProperty("instId").GetString();
            if (connected != session || !subscriptions!.TryGetValue(lane, out var expected) || expected != symbol)
                yield break;
            yield return new Step(100, Kind.Data, lane, symbol);
            // Iterator resumes only after the actual admission gate accepts this message.
            messages++;
            var rows = root.GetProperty("data");
            if (rows.GetArrayLength() != 2) yield break;
            foreach (var row in rows.EnumerateArray())
            {
                string one = JsonSerializer.Serialize(new { arg, data = new[] { row } });
                var value = decoder.Observe(one, DateTimeOffset.FromUnixTimeMilliseconds(ReceiptMs));
                if (value is not { Channel: SignalOkxSyntheticFrames.Lane.Trades } obs) yield break;
                decoded.Add(new { id = row.GetProperty("tradeId").GetString(),
                    exchangeMs = obs.ExchangeTime.ToUnixTimeMilliseconds(),
                    price = obs.PriceUsdtPerBtc, contracts = obs.SizeContracts });
            }
            yield return new Step(DeadlineMs, Kind.Close, MeasuredLosses: fault == "unknownLoss" ? null : 0);
        }

        var receipt = RunFakeWithReceipt(() => { connected = session; return true; },
            Subscribe, Inbound(), budget, stop.Token);
        string outcome = receipt.Outcome.ToString();
        if (receipt.Outcome == Outcome.SmokeOnly && messages == 1 && decoded.Count == 2)
        {
            var summary = JsonSerializer.SerializeToUtf8Bytes(new
            {
                format = "synthetic-wire-v1", coverageVerified = receipt.CoverageVerified,
                session, connects = receipt.ConnectAttempts, subscribes = receipt.SubscribeAttempts,
                channels, early, messages, rows = decoded.Count, intake = 1, lane = "trades",
                instrument = Instrument, receiptMs = ReceiptMs, monotonicMs = 100,
                availableMs = ReceiptMs + 1, wireSha256 = digest, decoded
            });
            long limit = fault == "cap" ? wire.Length : SessionCapBytes;
            if (wire.Length + summary.Length > limit) outcome = "Cap";
            else if (Free() < Floor) outcome = "Disk";
            else
            {
                Save("message.raw", wire);
                Save("receipt.pending", summary);
                if (fault == "cancel") stop.Cancel();
                if (stop.IsCancellationRequested) outcome = "Cancelled";
                else if (fault == "diskAtSeal" || Free() < Floor) outcome = "Disk";
                else if (Hash(summary) != pin || !File.ReadAllBytes("message.raw").SequenceEqual(wire)
                    || !File.ReadAllBytes("receipt.pending").SequenceEqual(summary)) outcome = "Mismatch";
                else
                {
                    stop.Token.ThrowIfCancellationRequested();
                    File.Move("receipt.pending", "receipt.json");
                    outcome = "PublishedSynthetic";
                }
            }
        }
        Console.WriteLine($"{outcome}:{receipt.ConnectAttempts}:{receipt.SubscribeAttempts}:{early}");
        return 0;
    }
}
