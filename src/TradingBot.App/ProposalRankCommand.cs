using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

/// <summary>Bounded stdin/stdout batch annotation only; never changes strategy eligibility or publications.</summary>
internal static class ProposalRankCommand
{
    internal const string Name = "proposal-rank";
    internal const int MaximumBytes = 4 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal sealed record Input(DateTimeOffset CommonCloseUtc, DateTimeOffset DecisionUtc,
        ResearchRelativeStrengthOptions Options, StrategyProposalSignalScanner.ProposalHit[] Candidates,
        ResearchContractSnapshot[] Metadata, ResearchClose[] Closes);
    internal sealed record Annotation(StrategyProposalSignalScanner.ProposalHit Candidate, int? Rank,
        string Status, double? Beta, double? RelativeStrength, double? ResidualVolatility, double? DirectionalScore);
    internal sealed record Result(DateTimeOffset CommonCloseUtc, DateTimeOffset DecisionUtc,
        ResearchRelativeStrengthOptions Options, IReadOnlyList<Annotation> Annotations);

    internal static int Run(string[] args, Stream input, TextWriter output, TextWriter error)
    {
        if (args is not [Name]) { error.WriteLine("Usage: proposal-rank < input.json"); return 2; }
        try
        {
            // Stream is deliberately not disposed: the caller owns stdin.
            var buffer = new byte[MaximumBytes + 1];
            var length = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length > MaximumBytes) throw new InvalidDataException("Input exceeds 4 MiB.");
            var request = JsonSerializer.Deserialize<Input>(buffer.AsSpan(0, length), Json)
                ?? throw new InvalidDataException("Missing decision batch.");
            var reply = JsonSerializer.Serialize(Annotate(request), Json);
            output.WriteLine(reply);
            return 0;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or OverflowException)
        {
            error.WriteLine($"Rejected proposal-rank batch: {e.GetType().Name}.");
            return 1;
        }
    }

    internal static Result Annotate(Input input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var (cut, decision, options, hits, metadata, closes) = input;
        if (cut == default || cut.Offset != TimeSpan.Zero || decision.Offset != TimeSpan.Zero || cut > decision
            || options is null || options.Interval <= TimeSpan.Zero || options.MaxCloseAge < TimeSpan.Zero
            || decision - cut > options.MaxCloseAge || options.HorizonBars < 1 || options.CalibrationReturns < 3
            || options.WarmupBars < 0 || (cut.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) % options.Interval.Ticks != 0
            || hits is not { Length: <= 512 } || metadata is not { Length: <= 1024 } || closes is not { Length: <= 20000 }
            || metadata.Any(row => row is null) || closes.Any(row => row is null))
            throw new InvalidDataException("Invalid common decision cut, comparison options or input bounds.");

        var timeframe = options.Interval == TimeSpan.FromHours(1) ? "1H"
            : options.Interval == TimeSpan.FromHours(4) ? "4H" : throw new InvalidDataException("Expected 1H or 4H.");
        var byKey = new Dictionary<string, StrategyProposalSignalScanner.ProposalHit>(StringComparer.Ordinal);
        var signals = new List<ResearchRankSignal>(hits.Length);
        foreach (var h in hits)
        {
            if (h is null || !ValidToken(h.Strategy) || !ValidToken(h.Variant) || !ValidToken(h.Symbol)
                || h.Timeframe != timeframe || h.AnchorUtc == default || h.AnchorUtc > cut || h.CloseUtc != cut
                || h.AvailableUtc < cut || h.AvailableUtc > decision || h.Side is not (Direction.Long or Direction.Short)
                || !h.Symbol.EndsWith("USDT", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid, mixed-cut, or not-yet-observed candidate.");

            string instrument = h.Symbol[..^4] + "-USDT-SWAP";
            if (!ResearchUniverse.Catalog.Contains(instrument, StringComparer.Ordinal))
                throw new InvalidDataException("Outside proposal universe.");
            // Reuse the candidate journal identity, independent of ordering and observed time.
            string key = FormattableString.Invariant($"{h.Strategy}|{h.Variant}|{h.Symbol}|{h.Timeframe}|{h.Side}|{h.AnchorUtc.UtcTicks}|{h.CloseUtc.UtcTicks}");
            if (!byKey.TryAdd(key, h)) throw new InvalidDataException("Duplicate candidate identity.");
            signals.Add(new(key, instrument, h.Side == Direction.Long));
        }

        var ranked = ResearchUniverse.Rank(decision, signals, metadata, closes.Where(c => c.CloseTime <= cut), options);
        var scores = ranked.Where(x => x.Status == ResearchMarketStatus.Eligible && x.LastClose == cut
            && x.DirectionalScore is { } score && double.IsFinite(score)).ToArray();
        var ranks = scores.Select((x, i) => (x.Signal.SignalId, Rank: i + 1)).ToDictionary(x => x.SignalId, x => x.Rank, StringComparer.Ordinal);
        var result = ranked.Select(x =>
        {
            bool found = ranks.TryGetValue(x.Signal.SignalId, out int rank);
            string status = !found && x.Status == ResearchMarketStatus.Eligible ? "MissingCommonClose" : x.Status.ToString();
            return new Annotation(byKey[x.Signal.SignalId], found ? rank : null, status,
                found ? x.Beta : null, found ? x.RelativeStrength : null, found ? x.ResidualVolatility : null,
                found ? x.DirectionalScore : null);
        }).OrderBy(x => x.Rank ?? int.MaxValue).ThenBy(x => x.Candidate.Symbol, StringComparer.Ordinal)
          .ThenBy(x => x.Candidate.Strategy, StringComparer.Ordinal).ThenBy(x => x.Candidate.Variant, StringComparer.Ordinal).ToArray();
        return new(cut, decision, options, result);
    }

    private static bool ValidToken(string? token) => token is { Length: > 0 and <= 128 }
        && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ' ' or '/');
}
