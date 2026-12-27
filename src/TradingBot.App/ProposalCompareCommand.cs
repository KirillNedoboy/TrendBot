using System.Text.Json;
using System.Text.Json.Serialization;
using TradingBot.Backtesting;
using TradingBot.Core;

namespace TradingBot.App;

/// <summary>Offline comparison of supplied, explicitly source-labeled decisions; no archive, runtime or account access.</summary>
internal static class ProposalCompareCommand
{
    internal const string Name = "proposal-compare";
    internal sealed record Arm(string Strategy, string Variant, string Timeframe, bool Ready,
        StrategyProposalSignalScanner.ProposalHit[] Candidates);
    internal sealed record Quote(string Id, DateTimeOffset EventUtc, DateTimeOffset AvailableUtc,
        long StableSequence, decimal Bid, decimal Ask);
    internal sealed record Input(string OpportunityId, string Instrument, string Source,
        DateTimeOffset CloseUtc, DateTimeOffset CoverageStartUtc, DateTimeOffset? CompleteThroughUtc,
        Arm[] Arms, Quote[] Quotes, TimeSpan Latency, TimeSpan EntryLifetime, TimeSpan HoldingTime,
        TimeSpan ExitWait, decimal? TakerFeeRate, decimal? AdverseSlippagePerBaseUnit);
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    internal static int Run(string[] args, Stream stdin, TextWriter output, TextWriter error)
    {
        if (args is not [Name]) { error.WriteLine("Usage: proposal-compare < input.json"); return 2; }
        try
        {
            const int max = 2 * 1024 * 1024;
            var buffer = new byte[max + 1];
            int n = stdin.ReadAtLeast(buffer, buffer.Length, false);
            if (n > max) throw new InvalidDataException("Request exceeds 2 MiB.");
            var doc = JsonSerializer.Deserialize<Input>(buffer.AsSpan(0, n), Json) ?? throw new JsonException();
            if (doc.Source is not ("synthetic" or "okx-usdt-swap") || string.IsNullOrWhiteSpace(doc.OpportunityId)
                || !ResearchUniverse.Catalog.Contains(doc.Instrument, StringComparer.Ordinal)
                || doc.CloseUtc.Offset != TimeSpan.Zero || doc.CloseUtc.UtcTicks % TimeSpan.TicksPerHour != 0
                || doc.Arms.Length is < 1 or > 32 || doc.Quotes.Length > 16000 || doc.Arms.Any(a => a is null
                    || a.Candidates.Any(h => h is null || h.Strategy != a.Strategy
                        || !StrategyProposalSignalScanner.ArmIncludesVariant(a.Strategy, a.Variant, h.Variant)))
                || doc.Quotes.Any(q => q is null))
                throw new InvalidDataException("Invalid identity, decision cut or arm bounds.");
            var inst = new InstrumentId(doc.Instrument[..^10] + "USDT");
            var cut = new UtcTimestamp(doc.CloseUtc);
            var rows = StrategyProposalSignalScanner.CompareClosedCut(new(doc.OpportunityId, inst, cut),
                doc.Arms.Select(a => new StrategyProposalSignalScanner.ComparisonInput(a.Strategy, a.Variant, a.Timeframe,
                    cut, a.Candidates, a.Ready)).ToArray(),
                doc.Quotes.Select(q => new ProposalEntryQuote(q.Id, inst, new(q.EventUtc), new(q.AvailableUtc),
                    q.StableSequence, q.Bid, q.Ask)).ToArray(),
                new(inst, new(doc.CoverageStartUtc), doc.CompleteThroughUtc is { } end ? new(end) : null),
                doc.Latency, doc.EntryLifetime, doc.HoldingTime, doc.ExitWait,
                new("fixed-cut-input", EconomicSpreadSource.ObservedBook, null, doc.AdverseSlippagePerBaseUnit, null, doc.TakerFeeRate),
                CancellationToken.None);
            output.WriteLine(JsonSerializer.Serialize(new
            {
                model = "fixed-horizon-quote-markout-per-base-unit",
                scope = "independent-entries-no-funding-no-portfolio-no-orders",
                sourceLabel = doc.Source,
                sourceAuthenticated = false,
                baselineControlsCompared = false,
                includedArms = doc.Arms.Select(a => new { a.Strategy, a.Variant, a.Timeframe, a.Ready }),
                doc.Instrument,
                doc.CloseUtc,
                rows
            }, Json));
            return 0;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or IOException or InvalidDataException or OverflowException or InvalidOperationException)
        {
            error.WriteLine($"Comparison rejected ({ex.GetType().Name})."); return 1;
        }
    }
}
