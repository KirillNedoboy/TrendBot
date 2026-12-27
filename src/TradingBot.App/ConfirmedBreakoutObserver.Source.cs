using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TradingBot.Core;
using TradingBot.Exchange.Binance;
using TradingBot.Infrastructure;

namespace TradingBot.App;

internal static partial class ConfirmedBreakoutObserver
{
    // The desktop OKX adapter persists the existing native-kline wire contract and stream identifiers.
    private sealed record Payload(int FormatVersion, string Symbol, BinanceKline Kline,
        BinanceKlineSourceMetadata SourceMetadata);

    private sealed record Series(long Sequence, string PrefixHash, int HourlyCount, DateTimeOffset SourceCloseUtc,
        Dictionary<DateTimeOffset, DateTimeOffset> AvailableAt, IReadOnlyList<ScreenerBar> Bars,
        IReadOnlyList<ConfirmedBreakoutFrame> Frames);

    private sealed record ClosedHours(long Sequence, string PrefixHash, List<ScreenerBar> Bars,
        Dictionary<DateTimeOffset, DateTimeOffset> AvailableAt, IReadOnlySet<DateTimeOffset> LiveFourHourCloses);

    private static SqliteNativeBarInputLedger OpenSource(string path)
    {
        using var launch = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "launch.json")),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        bool Matches(string name, string expected) =>
            launch.RootElement.TryGetProperty(name, out var value) && value.ValueEquals(expected);
        if (!Matches("marketData", "okx") || !Matches("execution", "none")
            || !Matches("kind", "desktop-isolated-public-signal-only-launch"))
            throw new SourceException("unexpected-profile");

        return SqliteNativeBarInputLedger.OpenReadOnly(Path.Combine(path, "native-bars.sqlite"), commandTimeoutSeconds: 1);
    }

    private static Series ReadSeries(SqliteNativeBarInputLedger ledger, string symbol, ConfirmedBreakoutMode mode,
        DateTimeOffset now, Cursor? prior, List<Signal> signals, Dictionary<string, Series> cache)
    {
        string stream = SignalOnlyStreamId.For(symbol, "1h");
        if (cache.TryGetValue(symbol, out Series? existing)
            && existing.Sequence == ledger.ReadCheckpoint(stream).LastIntakeSequence
            && existing.AvailableAt[existing.SourceCloseUtc] <= now)
            return existing;

        var source = ReadHours(ledger, symbol, now, prior);
        var modeled = source.Bars;
        var availability = source.AvailableAt;
        var bars = ConfirmedBreakoutStrategy.AggregateFourHour(modeled);
        var frames = ConfirmedBreakoutStrategy.Evaluate(bars, mode);
        if (prior is not null)
        {
            if (bars.LastOrDefault(b => b.CloseTime.Value <= prior.SourceCloseUtc)?.CloseTime.Value != prior.FourHourCloseUtc
                || (prior.BootstrapUtc.HasValue && !bars.Any(b => b.CloseTime.Value == prior.BootstrapUtc)))
                throw new SourceException("cursor-mismatch");

            // A valid source prefix must reproduce every decision committed after warmup.
            var committed = signals.Where(s => s.Symbol == symbol).ToDictionary(s => s.CloseUtc);
            for (int i = 0; i < bars.Count && bars[i].CloseTime.Value <= prior.FourHourCloseUtc; i++)
            {
                DateTimeOffset at = bars[i].CloseTime.Value;
                if (at <= prior.BootstrapUtc || frames[i].Signal is not { } side) continue;
                if (!committed.Remove(at, out var saved) || saved.Side != side.ToString()
                    || saved.AvailableUtc != availability[at] || saved.Limit != frames[i].Limit || saved.Stop != frames[i].InitialStop)
                    throw new SourceException("journal-mismatch");
            }
            if (committed.Count != 0) throw new SourceException("journal-mismatch");
        }
        return cache[symbol] = new(source.Sequence, source.PrefixHash, modeled.Count,
            modeled[^1].CloseTime.Value, availability, bars, frames);
    }

    private static ClosedHours ReadHours(SqliteNativeBarInputLedger ledger, string symbol, DateTimeOffset now, Cursor? prior,
        bool modelCloseOrder = false)
    {
        string stream = SignalOnlyStreamId.For(symbol, "1h");
        var snapshot = ledger.Read(stream);
        long sequence = snapshot.Checkpoint.LastIntakeSequence;
        if (sequence < prior?.Sequence) throw new SourceException("source-rewound");

        List<(Bar Bar, decimal Quote, DateTimeOffset Available, long Sequence, bool Streamed)> hours = [];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var receipt in snapshot.Receipts)
        {
            if (receipt.Status is NativeBarInputReceiptStatus.Invalid or NativeBarInputReceiptStatus.Correction)
                throw new SourceException("invalid-or-corrected-receipt");
            hash.AppendData(Encoding.UTF8.GetBytes(receipt.PayloadJson));
            hash.AppendData([0]);
            if (receipt.IntakeSequence == prior?.Sequence && Convert.ToHexString(hash.GetCurrentHash()) != prior.PrefixHash)
                throw new SourceException("source-replaced");
            var input = JsonSerializer.Deserialize<Payload>(receipt.PayloadJson, Json);
            if (input is not { FormatVersion: 1 } || input.Symbol != symbol || input.Kline.Timeframe is not ("1h" or "4h")
                || input.SourceMetadata.AvailabilityTime is not { } available
                || input.SourceMetadata.StableSequence != receipt.IntakeSequence)
                throw new SourceException("invalid-receipt");
            var result = BinanceKlineIngestionBoundary.Evaluate(symbol, input.Kline, input.SourceMetadata);
            if (result.CoreBar is not { } bar || result.Identity.EventId != receipt.EventId
                || result.RevisionHash != receipt.RevisionHash)
                throw new SourceException("invalid-revision");
            if (input.Kline.Timeframe == "4h" || receipt.Status == NativeBarInputReceiptStatus.Duplicate) continue;
            if (bar.CloseTime.Value > now || available.Value > now)
                throw new SourceException("not-yet-available");
            if (receipt.IntakeSequence > prior?.Sequence && bar.CloseTime.Value <= prior.SourceCloseUtc)
                throw new SourceException("late-history-change");
            var close = bar.CloseTime.Value;
            bool streamed = input.SourceMetadata is { Kind: BinanceKlineSourceKind.WebSocket, ExchangeEventTimeMilliseconds: not null }
                && available.Value - close < TimeSpan.FromHours(1)
                && (available.Value >= close || IsConfirmedOkxCloseClockSkew(input, receipt, close, available.Value));
            hours.Add((bar, input.Kline.QuoteAssetVolume, available.Value, receipt.IntakeSequence, streamed));
        }

        if (hours.Count == 0) throw new SourceException("no-hourly-bars");
        hours.Sort((left, right) => left.Bar.OpenTime.Value.CompareTo(right.Bar.OpenTime.Value));
        List<ScreenerBar> modeled = new(hours.Count);
        Dictionary<DateTimeOffset, DateTimeOffset> availability = new(hours.Count);
        HashSet<DateTimeOffset> liveFourHourCloses = [];
        DateTimeOffset latest = DateTimeOffset.MinValue;
        long latestSequence = 0;
        int streamedHours = 0;
        foreach (var hour in hours)
        {
            if (modeled.Count > 0 && modeled[^1].CloseTime != hour.Bar.OpenTime)
                throw new SourceException("hourly-gap");
            var close = hour.Bar.CloseTime.Value;
            if (hour.Available > latest) latest = hour.Available;
            if (close > latest) latest = close;
            latestSequence = Math.Max(latestSequence, hour.Sequence);
            availability.Add(close, latest);
            streamedHours = hour.Streamed ? streamedHours + 1 : 0;

            // Four punctual WS hours are necessary but not sufficient: every earlier required
            // hour must already have been admitted when the final WS hour arrived.
            if (streamedHours >= 4 && close.UtcDateTime.Hour % 4 == 0
                && latest == (hour.Available < close ? close : hour.Available) && latestSequence == hour.Sequence)
                liveFourHourCloses.Add(close);
            // The legacy shadow sees the native receipt sequence. The Desktop's modeled
            // close-time evaluator needs event order; keep the true receipt order for eligibility above.
            long modelSequence = modelCloseOrder ? modeled.Count + 1L : hour.Sequence;
            modeled.Add(new(stream, hour.Bar, hour.Quote, hour.Bar.CloseTime, hour.Bar.CloseTime, modelSequence));
        }

        if (prior is not null && hours.LastOrDefault(h => h.Sequence <= prior.Sequence).Bar?.CloseTime.Value != prior.SourceCloseUtc)
            throw new SourceException("cursor-mismatch");
        return new(sequence, Convert.ToHexString(hash.GetHashAndReset()), modeled, availability, liveFourHourCloses);
    }

    private static bool IsConfirmedOkxCloseClockSkew(Payload input, NativeBarInputLedgerReceipt receipt,
        DateTimeOffset close, DateTimeOffset available)
    {
        // The OKX stream consumer waits for the exclusive close before accepting its setup
        // trigger. A narrow lead in the stored transport clock is not early availability.
        // Require the canonical feed identity and the durable trigger for this exact close.
        if (close - available > TimeSpan.FromSeconds(1)
            || input.SourceMetadata.ReceiveTime?.Value != available
            || input.SourceMetadata.ExchangeEventTimeMilliseconds != input.Kline.CloseTimeMilliseconds
            || receipt.TriggerEventTime?.Value != close
            || !StringComparer.Ordinal.Equals(receipt.TriggerEventId, receipt.EventId))
            return false;
        string prefix = $"{BinanceSubscription.Kline(input.Symbol, "1h").StreamName}:okx-business-{input.Symbol}-";
        return input.SourceMetadata.SourceId.StartsWith(prefix, StringComparison.Ordinal)
            && int.TryParse(input.SourceMetadata.SourceId.AsSpan(prefix.Length),
                NumberStyles.None, CultureInfo.InvariantCulture, out int generation) && generation > 0;
    }

    private static SymbolStatus Advance(string symbol, Series series, Cursor? prior, Journal journal,
        DateTimeOffset now, DateTimeOffset started)
    {
        var frame = series.Frames.Count == 0 ? null : series.Frames[^1];
        DateTimeOffset? close = series.Bars.Count == 0 ? null : series.Bars[^1].CloseTime.Value;
        DateTimeOffset? bootstrap = prior is null ? close : prior.BootstrapUtc;
        if (prior is not null && prior.FourHourCloseUtc != close)
        {
            // Replay each intervening close, including expired candidates missed during an outage.
            for (int i = 0; i < series.Bars.Count; i++)
            {
                DateTimeOffset at = series.Bars[i].CloseTime.Value;
                if (at <= prior.FourHourCloseUtc || series.Frames[i].Signal is not { } side) continue;
                DateTimeOffset expires = at.AddHours(1);
                string disposition = now >= expires ? "expired" : at < started ? "missed" : "active";
                journal.Signals.Add(new(symbol, at, series.AvailableAt[at], now, side.ToString(),
                    series.Frames[i].Limit!.Value, series.Frames[i].InitialStop!.Value, expires, disposition));
            }
        }
        journal.Cursors[symbol] = new(series.Sequence, series.SourceCloseUtc, close, bootstrap, series.PrefixHash);

        string dispositionNow = "none";
        if (frame?.Signal is not null)
        {
            dispositionNow = close == bootstrap ? "bootstrap"
                : CurrentDisposition(journal.Signals.Last(s => s.Symbol == symbol && s.CloseUtc == close), now);
        }
        bool stale = now - series.SourceCloseUtc >= TimeSpan.FromHours(1);
        string state = stale ? "stale" : frame is null or { State: "warmup" } ? "warmup" : "ready";
        return new(symbol, state, stale ? "hourly-stale" : null, series.SourceCloseUtc,
            series.AvailableAt[series.SourceCloseUtc], close, series.HourlyCount, series.Bars.Count,
            frame?.State, frame?.Signal?.ToString(), frame?.Limit, frame?.InitialStop,
            frame?.Signal is null ? null : close?.AddHours(1), dispositionNow);
    }
}
