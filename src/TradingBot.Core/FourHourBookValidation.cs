namespace TradingBot.Core;

/// <summary>Shared wire invariants for the read-only Desktop and the closed-bar producer.</summary>
public static class FourHourBookValidation
{
    public static void Validate(FourHourBook book)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (book is not { Version: 1, MarketData: "okx", Execution: "none", State: "running" or "degraded" }
            || book.Streams.Count is not (5 or 20) || book.Streams.Any(s => s is null)
            || book.Streams.DistinctBy(s => s.Symbol).Count() != book.Streams.Count
            || (book.State == "degraded") != book.Streams.Any(s => s.State is "error" or "stale"))
            throw new InvalidDataException("Invalid four-hour snapshot header.");

        bool requireBaseSet = book.Streams.Count == 5;
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var series in book.Streams)
        {
            bool validSymbol = requireBaseSet
                ? FourHourUniverse.IsBaseSymbol(series.Symbol)
                : FourHourUniverse.IsApprovedSymbol(series.Symbol);
            if (!validSymbol
                || series.State is not ("ready" or "warmup" or "stale" or "error")
                || (series.State is "error" or "stale") != (series.Error is not null))
                throw new InvalidDataException("Invalid four-hour series.");
            if (series.LastSequence == 0 && series.SourceCloseUtc is null && series.State == "error"
                && series.Candles.Count == 0 && series.Signals.Count == 0) continue;
            if (!KnownSetup(series.PrizrakState) || !KnownSetup(series.RetestState)
                || series.LastSequence <= 0 || series.PrefixHash.Length != 64
                || !series.PrefixHash.All(char.IsAsciiHexDigitUpper)
                || series.SourceCloseUtc is not { } last || last > book.UpdatedUtc
                || last.UtcTicks % TimeSpan.TicksPerHour != 0)
                throw new InvalidDataException("Invalid four-hour source cursor.");

            DateTimeOffset? previous = null;
            foreach (var candle in series.Candles)
            {
                if (candle is null || candle.OpenUtc.UtcTicks % (4 * TimeSpan.TicksPerHour) != 0
                    || (previous.HasValue && previous != candle.OpenUtc)
                    || candle.CloseUtc - candle.OpenUtc != TimeSpan.FromHours(4)
                    || candle.CloseUtc > last || candle.AvailableUtc < candle.CloseUtc || candle.AvailableUtc > book.UpdatedUtc
                    || candle.Low <= 0 || candle.Volume < 0 || candle.High < Math.Max(candle.Open, candle.Close)
                    || candle.Low > Math.Min(candle.Open, candle.Close))
                    throw new InvalidDataException("Invalid closed four-hour candle.");
                previous = candle.CloseUtc;
            }
            if ((previous.HasValue && last - previous >= TimeSpan.FromHours(4))
                || (series.State == "ready" && previous is null))
                throw new InvalidDataException("Four-hour history ends before the current block.");

            var available = series.Candles.ToDictionary(c => c.CloseUtc, c => c.AvailableUtc);
            foreach (var s in series.Signals)
            {
                if (s is null || s.Symbol != series.Symbol || s.SignalId.Length != 64
                    || !s.SignalId.All(char.IsAsciiHexDigitUpper) || !ids.Add(s.SignalId)
                    || s.Strategy is not (FourHourStrategies.Prizrak or FourHourStrategies.Retest)
                    || s.Side is not ("Long" or "Short") || s.Origin is not ("Live" or "History" or "Recovery")
                    || s.State is not ("Pending" or "Active" or "Closed" or "Expired" or "Rejected")
                    || !available.TryGetValue(s.DecisionUtc, out var when) || s.AvailableUtc != when
                    || s.ObservedUtc < when || s.ObservedUtc > book.UpdatedUtc
                    || s.ExpiresUtc - s.DecisionUtc != TimeSpan.FromHours(1)
                    || (s.Origin == "Live" && s.ObservedUtc >= s.ExpiresUtc)
                    || (s.State == "Pending" && last >= s.ExpiresUtc)
                    || (s.State == "Expired" && last < s.ExpiresUtc)
                    || (s.State != "Rejected" && (s.Limit <= 0 || s.InitialStop <= 0
                        || (s.Side == "Long" ? s.InitialStop >= s.Limit : s.InitialStop <= s.Limit)))
                    || s.Stops.Count == 0 || s.Stops.Any(stop => stop is null || stop.AtUtc > last || stop.AtUtc < s.DecisionUtc)
                    || s.Stops[0] != new FourHourStop(s.DecisionUtc, s.InitialStop) || s.Stops[^1].Price != s.CurrentStop
                    || (s.State is "Active" or "Closed") != s.EntryUtc.HasValue
                    || (s.EntryUtc.HasValue && (s.EntryUtc != s.ExpiresUtc || s.EntryUtc > last))
                    || (s.State == "Closed") != (s.ExitUtc.HasValue && s.NetPercent.HasValue && s.GrossPercent.HasValue && s.ExitPrice > 0)
                    || (s.State != "Closed" && (s.NetPercent.HasValue || s.GrossPercent.HasValue || s.ExitPrice.HasValue || s.ExitUtc.HasValue))
                    || s.ExitUtc > last || s.ExitUtc < s.EntryUtc)
                    throw new InvalidDataException("Invalid four-hour signal or outcome.");
                for (int i = 1; i < s.Stops.Count; i++)
                {
                    var step = s.Stops[i];
                    var prior = s.Stops[i - 1];
                    if (!s.EntryUtc.HasValue || step.AtUtc <= prior.AtUtc || !available.ContainsKey(step.AtUtc)
                        || step.AtUtc > s.ExitUtc || (s.Side == "Long" ? step.Price <= prior.Price : step.Price >= prior.Price))
                        throw new InvalidDataException("Invalid four-hour trailing stop.");
                }
            }
        }
    }

    private static bool KnownSetup(string state) => state is "warmup" or "neutral" or "watch" or "confirmed"
        or "awaiting-confirmation" or "awaiting-retest" or "cancelled" or "expired" or "filtered" or "invalid-risk";
}
