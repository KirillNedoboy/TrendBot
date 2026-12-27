namespace TradingBot.Core;

public static class FourHourUniverse
{
    public static IReadOnlyList<string> BaseSymbols { get; } =
        Array.AsReadOnly(["BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT"]);

    public static IReadOnlyList<string> AllSymbols { get; } = Array.AsReadOnly([
        "BTCUSDT", "ETHUSDT", "SOLUSDT", "BNBUSDT", "XRPUSDT",
        "DOGEUSDT", "ADAUSDT", "AVAXUSDT", "LINKUSDT", "LTCUSDT",
        "BCHUSDT", "DOTUSDT", "NEARUSDT", "SUIUSDT", "APTUSDT",
        "TRXUSDT", "AAVEUSDT", "UNIUSDT", "FILUSDT", "ETCUSDT"
    ]);

    private static readonly HashSet<string> BaseSymbolSet = new(BaseSymbols, StringComparer.Ordinal);
    private static readonly HashSet<string> AllSymbolSet = new(AllSymbols, StringComparer.Ordinal);

    public static bool IsBaseSymbol(string symbol) => BaseSymbolSet.Contains(symbol);
    public static bool IsApprovedSymbol(string symbol) => AllSymbolSet.Contains(symbol);
}

public static class FourHourStrategies
{
    public const string Prizrak = "Prizrak C 1+3+4";
    public const string Retest = "Retest";
}

public sealed record FourHourStop(DateTimeOffset AtUtc, decimal Price);

/// <summary>Closed-bar model. Percentages are in percentage points. No private fills or funding.</summary>
public sealed record FourHourSignal(string SignalId, string Symbol, string Strategy, string Side,
    DateTimeOffset DecisionUtc, DateTimeOffset ExpiresUtc, decimal Limit, decimal InitialStop, decimal CurrentStop,
    string State, DateTimeOffset? EntryUtc, DateTimeOffset? ExitUtc, decimal? ExitPrice, decimal? GrossPercent,
    decimal? NetPercent, string? Reason, IReadOnlyList<FourHourStop> Stops)
{
    public string Origin { get; init; } = "History";
    public DateTimeOffset AvailableUtc { get; init; }
    public DateTimeOffset ObservedUtc { get; init; }
}

public sealed record FourHourEvaluation(IReadOnlyList<FourHourSignal> Signals, string PrizrakState, string RetestState);

public sealed record FourHourCandle(DateTimeOffset OpenUtc, DateTimeOffset CloseUtc, DateTimeOffset AvailableUtc,
    decimal Open, decimal High, decimal Low, decimal Close, decimal Volume);

public sealed record FourHourSeries(string Symbol, string State, string? Error, DateTimeOffset? SourceCloseUtc,
    string PrizrakState, string RetestState, IReadOnlyList<FourHourCandle> Candles, IReadOnlyList<FourHourSignal> Signals)
{
    // Out-of-band: the original strict v1 journal and its checksum never change for these alternatives.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<FourHourExitAlternative> ExitAlternatives { get; init; } = [];
    public long LastSequence { get; init; }
    public string PrefixHash { get; init; } = string.Empty;
}

public sealed record FourHourBook(int Version, DateTimeOffset UpdatedUtc, string State, string MarketData,
    string Execution, IReadOnlyList<FourHourSeries> Streams);

public sealed record FourHourHeartbeat(int Version, int Pid, DateTimeOffset UpdatedUtc, string State,
    string Execution, string JournalSha256, string? Error);
