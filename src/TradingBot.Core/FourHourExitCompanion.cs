namespace TradingBot.Core;

/// <summary>One model observation for an established H4 passive fill. Percentages are percentage points.</summary>
public sealed record FourHourExitAlternative(string SignalId, string Model, string Status, string Origin,
    decimal Entry, decimal InitialStop, decimal? Target, DateTimeOffset EnteredAt,
    DateTimeOffset? ExitedAt, decimal? ExitPrice, DateTimeOffset? MarkedAt, decimal? MarkPrice, decimal? MtmPercent,
    decimal? GrossPercent, decimal? NetPercent, decimal? NetR, decimal? MfePercent, decimal? MaePercent,
    decimal? DurationHours, string Reason, IReadOnlyList<int> ReachedPercent, IReadOnlyList<int> UnknownPercent)
{
    public string TickBasis { get; init; } = "native-four-hour-modeled-symbol-filters-v1-not-exchange-metadata";
    public decimal? ExitReference { get; init; }
    public DateTimeOffset AvailableAt { get; init; }
    public string Version { get; init; } = "filled-signal-exits-v1";
}

/// <summary>Optional additive artifact. Must match exact legacy journal bytes and known filled signal identity.</summary>
public sealed record FourHourExitCompanion(int Version, string JournalSha256, IReadOnlyList<FourHourExitAlternative> Rows)
{
    public string RowsSha256 { get; init; } = string.Empty;
    public static FourHourExitCompanion Create(string journalSha256, IReadOnlyList<FourHourExitAlternative> rows) =>
        new(1, journalSha256, rows) { RowsSha256 = Digest(rows) };
    private static string Digest(IReadOnlyList<FourHourExitAlternative> rows) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(rows)));

    public const string FileName = "four-hour-filled-exits-v1.json";
    public const int MaxBytes = 32 * 1024 * 1024;

    public FourHourBook Bind(FourHourBook book, string verifiedJournalSha256)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (Version != 1 || JournalSha256 != verifiedJournalSha256 || Rows.Count > 200_000 || RowsSha256 != Digest(Rows))
            throw new InvalidDataException("Four-hour exit companion identity mismatch.");
        var signals = book.Streams.SelectMany(s => s.Signals).ToDictionary(s => s.SignalId, StringComparer.Ordinal);
        HashSet<(string SignalId, string Model)> seen = [];
        foreach (var r in Rows)
        {
            if (r is null || !signals.TryGetValue(r.SignalId, out var s)
                || s.EntryUtc != r.EnteredAt || r.Entry != s.Limit || r.InitialStop != s.InitialStop
                || r.TickBasis != "native-four-hour-modeled-symbol-filters-v1-not-exchange-metadata"
                || s.State is not ("Active" or "Closed") || r.Version != "filled-signal-exits-v1"
                || r.Model is not ("fixed-tp-1pct" or "fixed-tp-2pct" or "fixed-tp-3pct" or "fixed-tp-5pct" or "time-exit-48h")
                || !seen.Add((r.SignalId, r.Model)) || r.Origin is not ("History" or "Recovery")
                || r.Status is not ("Active" or "Closed" or "Unknown" or "Ambiguous" or "Rejected")
                || r.AvailableAt < r.EnteredAt || r.AvailableAt > book.UpdatedUtc
                || r.ExitedAt < r.EnteredAt || r.ExitedAt > book.UpdatedUtc || r.MarkedAt > book.UpdatedUtc
                || (r.Status == "Closed") != (r.ExitReference > 0 && r.ExitedAt.HasValue && r.GrossPercent.HasValue)
                || r.Status != "Closed" && (r.GrossPercent.HasValue || r.NetPercent.HasValue || r.NetR.HasValue)
                || r.ReachedPercent.Concat(r.UnknownPercent).Any(x => x is not (1 or 2 or 3 or 5))
                || r.UnknownPercent.Intersect(r.ReachedPercent).Any())
                throw new InvalidDataException("Invalid four-hour filled exit observation.");
        }
        var byId = Rows.ToLookup(r => r.SignalId, StringComparer.Ordinal);
        if (signals.Values.Any(s => s.EntryUtc.HasValue && byId[s.SignalId].Count() != 5))
            throw new InvalidDataException("Missing four-hour filled exit observation.");
        return book with
        {
            Streams = book.Streams.Select(s => s with
            {
                ExitAlternatives = s.Signals.SelectMany(signal => byId[signal.SignalId]).ToArray()
            }).ToArray()
        };
    }
}
