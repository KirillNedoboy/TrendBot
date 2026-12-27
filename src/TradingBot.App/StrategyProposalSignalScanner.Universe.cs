using TradingBot.Backtesting;
using TradingBot.Infrastructure;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // A ledger cursor proves that receipts exist, not that they came from OKX
    // or that they meet the warmup/continuity policy. Active refers to enrollment only.
    internal sealed record UniverseReadiness(string InstrumentId, string Symbol, bool Enrolled,
        long Local1HIntakeSequence, IReadOnlyList<string> Blockers);

    // Host-only boundary, never a user/CLI override. Implementations must independently
    // establish listing history, liquidity/economic approval and their time of availability.
    // A tick is for the exact ledger symbol and full historical decision window; null = unknown.
    internal interface IVerifiedObserverInputs
    {
        bool IsQualified(string instrumentId, DateTimeOffset decisionUtc);
        decimal? ReadTick(string symbol, DateTimeOffset windowOpenUtc, DateTimeOffset windowCloseUtc,
            DateTimeOffset decisionUtc);
    }

    internal static IReadOnlyList<UniverseReadiness> BuildCurrentUniverse(IEnumerable<string> controls,
        Func<string, long> readIntakeSequence, IVerifiedObserverInputs? verifiedInputs, DateTimeOffset now)
    {
        var existing = controls.ToHashSet(StringComparer.Ordinal);
        return ResearchUniverse.Catalog.Select(id =>
        {
            string symbol = id[..^"-USDT-SWAP".Length] + "USDT";
            bool control = existing.Contains(symbol);
            long sequence;
            try
            {
                sequence = readIntakeSequence(symbol);
                if (sequence < 0) throw new InvalidDataException("Invalid checkpoint.");
            }
            catch (Exception e) when (!control && IsInputFailure(e))
            {
                return new UniverseReadiness(id, symbol, false, 0, ["not-enrolled", "checkpoint-unavailable"]);
            }

            if (control)
                return new UniverseReadiness(id, symbol, true, sequence,
                    sequence == 0 ? ["no-local-1h-checkpoint"] : []);

            var blockers = new List<string>(3);
            if (verifiedInputs is null) blockers.Add("verified-qualification-provider-unavailable");
            else
            {
                try
                {
                    if (!verifiedInputs.IsQualified(id, now)) blockers.Add("instrument-qualification-unverified");
                }
                catch (Exception e) when (IsInputFailure(e)) { blockers.Add("instrument-qualification-unavailable"); }
            }

            if (sequence == 0) blockers.Add("no-local-1h-checkpoint");
            if (blockers.Count != 0) blockers.Insert(0, "not-enrolled");
            return new UniverseReadiness(id, symbol, blockers.Count == 0, sequence, blockers.ToArray());
        }).ToArray();
    }

    internal static IReadOnlyList<UniverseReadiness> BuildUniverseReadiness(SqliteNativeBarInputLedger ledger,
        IEnumerable<string> activeSymbols) =>
        BuildUniverseReadiness(activeSymbols,
            symbol => ledger.ReadCheckpoint(SignalOnlyStreamId.For(symbol, "1h")).LastIntakeSequence);

    internal static IReadOnlyList<UniverseReadiness> BuildUniverseReadiness(IEnumerable<string> activeSymbols,
        Func<string, long> readIntakeSequence)
    {
        var enrolled = activeSymbols.ToHashSet(StringComparer.Ordinal);
        return ResearchUniverse.Catalog.Select(instrumentId =>
        {
            string symbol = instrumentId[..^"-USDT-SWAP".Length] + "USDT";
            bool isEnrolled = enrolled.Contains(symbol);
            long sequence = readIntakeSequence(symbol);
            var blockers = new List<string>(3);
            if (!isEnrolled)
            {
                blockers.Add("not-enrolled");
                blockers.Add("instrument-metadata-unverified");
            }

            if (sequence == 0)
                blockers.Add("no-local-1h-checkpoint");

            return new UniverseReadiness(instrumentId, symbol, isEnrolled, sequence, blockers.ToArray());
        }).ToArray();
    }
}
