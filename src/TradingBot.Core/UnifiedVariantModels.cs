using System.Security.Cryptography;
using System.Text.Json;

namespace TradingBot.Core;

/// <summary>One modeled trade emitted by an approved non-legacy variant on closed OKX candles.</summary>
public sealed record UnifiedVariantTrade(
    string SignalId,
    string Symbol,
    string Family,
    string Variant,
    string Timeframe,
    string Side,
    string EntryKind,
    string ExitPolicy,
    string Origin,
    string State,
    DateTimeOffset DecisionUtc,
    DateTimeOffset AvailableUtc,
    DateTimeOffset ObservedUtc,
    DateTimeOffset ExpiresUtc,
    decimal? EntryPrice,
    decimal InitialStop,
    decimal CurrentStop,
    decimal? Target,
    DateTimeOffset? EntryUtc,
    DateTimeOffset? ExitUtc,
    decimal? ExitPrice,
    decimal? GrossPercent,
    decimal? NetPercent,
    decimal? NetR,
    decimal? MaePercent,
    decimal? MfePercent,
    decimal? DurationHours,
    string Reason,
    IReadOnlyList<FourHourStop> Stops,
    IReadOnlyList<FourHourExitAlternative> ExitAlternatives)
{
    public string Version { get; init; } = "unified-variant-models-v1";
}

/// <summary>Checksum-bound sidecar storing unified variant model trades alongside the verified FourHourBook.</summary>
public sealed record UnifiedVariantBook(
    int Version,
    string JournalSha256,
    DateTimeOffset UpdatedUtc,
    IReadOnlyList<UnifiedVariantTrade> Trades)
{
    public const string FileName = "unified-variant-models-v1.json";
    public const int MaxBytes = 32 * 1024 * 1024;
    public const int MaxTrades = 50_000;

    public string TradesSha256 { get; init; } = string.Empty;

    public static UnifiedVariantBook Create(string journalSha256, DateTimeOffset updatedUtc,
        IReadOnlyList<UnifiedVariantTrade> trades)
    {
        ArgumentNullException.ThrowIfNull(trades);
        return new(1, journalSha256, updatedUtc, trades) { TradesSha256 = Digest(trades) };
    }

    private static string Digest(IReadOnlyList<UnifiedVariantTrade> trades) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(trades)));

    public void Validate(FourHourBook book, string verifiedJournalSha256)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (Version != 1
            || !string.Equals(JournalSha256, verifiedJournalSha256, StringComparison.Ordinal)
            || Trades is null
            || Trades.Count > MaxTrades
            || !string.Equals(TradesSha256, Digest(Trades), StringComparison.Ordinal)
            || UpdatedUtc > book.UpdatedUtc)
        {
            throw new InvalidDataException("Unified variant book identity mismatch.");
        }

        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (UnifiedVariantTrade t in Trades)
        {
            if (t is null
                || t.SignalId.Length != 64
                || !t.SignalId.All(char.IsAsciiHexDigitUpper)
                || !ids.Add(t.SignalId)
                || !FourHourUniverse.IsApprovedSymbol(t.Symbol)
                || string.IsNullOrWhiteSpace(t.Family)
                || string.IsNullOrWhiteSpace(t.Variant)
                || t.Timeframe is not ("1h" or "4h")
                || t.Side is not ("Long" or "Short")
                || t.EntryKind is not ("Market" or "Limit")
                || string.IsNullOrWhiteSpace(t.ExitPolicy)
                || t.Origin is not ("Live" or "History" or "Recovery")
                || t.State is not ("Pending" or "Active" or "Closed" or "Expired" or "Rejected" or "Ambiguous")
                || t.Version != "unified-variant-models-v1"
                || t.AvailableUtc < t.DecisionUtc
                || t.AvailableUtc > book.UpdatedUtc
                || t.ObservedUtc < t.AvailableUtc
                || t.ObservedUtc > book.UpdatedUtc
                || t.ExpiresUtc < t.DecisionUtc
                || t.InitialStop <= 0m
                || t.CurrentStop <= 0m
                || t.Stops is null
                || t.ExitAlternatives is null
                || t.Stops.Count == 0
                || t.Stops[0].Price != t.InitialStop
                || t.Stops[^1].Price != t.CurrentStop)
            {
                throw new InvalidDataException("Invalid unified variant trade.");
            }

            if (t.State == "Closed" && (!t.ExitUtc.HasValue || !t.ExitPrice.HasValue || t.ExitPrice <= 0m
                || !t.GrossPercent.HasValue || !t.NetPercent.HasValue || !t.EntryUtc.HasValue || t.ExitUtc < t.EntryUtc))
            {
                throw new InvalidDataException("Invalid closed unified variant trade.");
            }

            if (t.State != "Closed" && (t.GrossPercent.HasValue || t.NetPercent.HasValue || t.ExitPrice.HasValue || t.ExitUtc.HasValue))
            {
                throw new InvalidDataException("Non-closed unified variant trade must not carry realized outcome.");
            }

            if (t.ExitAlternatives.Count > 0)
            {
                HashSet<string> models = new(StringComparer.Ordinal);
                foreach (FourHourExitAlternative alt in t.ExitAlternatives)
                {
                    if (alt is null
                        || !string.Equals(alt.SignalId, t.SignalId, StringComparison.Ordinal)
                        || alt.Model is not ("fixed-tp-1pct" or "fixed-tp-2pct" or "fixed-tp-3pct" or "fixed-tp-5pct" or "time-exit-48h")
                        || !models.Add(alt.Model)
                        || alt.Status is not ("Active" or "Closed" or "Unknown" or "Ambiguous" or "Rejected")
                        || alt.Origin is not ("Live" or "History" or "Recovery")
                        || alt.Version != "filled-signal-exits-v1"
                        || alt.AvailableAt < alt.EnteredAt
                        || alt.AvailableAt > book.UpdatedUtc
                        || (alt.Status == "Closed") != (alt.ExitReference > 0m && alt.ExitedAt.HasValue && alt.GrossPercent.HasValue)
                        || (alt.Status != "Closed" && (alt.GrossPercent.HasValue || alt.NetPercent.HasValue || alt.NetR.HasValue))
                        || alt.ReachedPercent.Concat(alt.UnknownPercent).Any(static x => x is not (1 or 2 or 3 or 5))
                        || alt.UnknownPercent.Intersect(alt.ReachedPercent).Any())
                    {
                        throw new InvalidDataException("Invalid unified variant exit alternative.");
                    }
                }
            }
        }
    }
}
