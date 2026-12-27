using System.Security.Cryptography;
using System.Text.Json;
using TradingBot.Backtesting;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // Escapes the per-symbol input-error handler: an uncertain durable publication must
    // stop this observer and be recovered under the next observer lease before polling.
    internal sealed class ForwardCutFailure(Exception inner)
        : IOException("Forward 4H candidate commit requires recovery.", inner);

    internal sealed class ForwardCutCommit(string directory, CandidateJournal journal, Action<string>? checkpoint = null)
    {
        internal const string Suffix = ".candidate-cut-v1.pending";
        private const int MaxIntent = 16 * 1024;
        private const int MaxHits = 16;
        private const string Owner = "trendbot-4h-candidate-cut-v1";
        private static readonly HashSet<string> SymbolsAllowed = ResearchUniverse.Catalog
            .Select(id => id[..^"-USDT-SWAP".Length] + "USDT").ToHashSet(StringComparer.Ordinal);
        private readonly object _gate = new();
        private bool _failed;
        private sealed record Cut(string Owner, string Symbol, string Before, string After,
            ForwardFourRow Row, ProposalHit[] Hits);
        private sealed record Envelope(string Digest, Cut Cut);
        private static string HashCut(Cut cut) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(cut, Json)));
        private string PathFor(string symbol) => Path.Combine(directory, "prospective-4h-" + symbol + ".json");

        // Called once under the original observer lease. Recovery only materializes
        // an originally evaluated decision in the v1 journal. It never returns live hits.
        internal void Recover()
        {
            lock (_gate)
            {
                foreach (string symbol in SymbolsAllowed.Order(StringComparer.Ordinal))
                {
                    string path = PathFor(symbol);
                    byte[]? bytes = CandidateJournal.ReadBounded(path + Suffix, MaxIntent);
                    if (bytes is null) continue;
                    var envelope = JsonSerializer.Deserialize<Envelope>(bytes, Json);
                    if (envelope?.Cut is not { } cut || envelope.Digest != HashCut(cut))
                        throw new InvalidDataException("Unknown four-hour cut intent; preserved.");
                    Validate(symbol, cut);
                    Apply(path, cut);
                }
            }
        }

        internal void Commit(string symbol, List<ForwardFourRow> rows, IReadOnlyList<ProposalHit> hits)
        {
            lock (_gate)
            {
                try
                {
                    if (_failed || !SymbolsAllowed.Contains(symbol) || rows.Count is < 1 or > 192 || hits.Count > MaxHits)
                        throw new InvalidDataException("Invalid four-hour candidate publication.");
                    string path = PathFor(symbol);
                    byte[]? before = CandidateJournal.ReadBounded(path, ForwardFourFeed.MaximumFileBytes);
                    byte[] target = ForwardFourFeed.EncodeForwardFour(symbol, rows);
                    var cut = new Cut(Owner, symbol, CandidateJournal.Digest(before), CandidateJournal.Digest(target), rows[^1], hits.ToArray());
                    Validate(symbol, cut);
                    // Reject a stale writer BEFORE it can claim the existing ledger.
                    if (!Successor(cut, before).AsSpan().SequenceEqual(target)
                        || CandidateJournal.ReadBounded(path + ".pending", ForwardFourFeed.MaximumFileBytes) is not null)
                        throw new InvalidDataException("Stale four-hour candidate base or existing staging artifact.");
                    var intent = JsonSerializer.SerializeToUtf8Bytes(new Envelope(HashCut(cut), cut), Json);
                    if (intent.Length > MaxIntent) throw new InvalidDataException("Four-hour cut intent exceeds its bound.");
                    CandidateJournal.WriteNew(path + Suffix, intent);
                    Checkpoint(cut, "intent");
                    Apply(path, cut);
                }
                catch (Exception ex) when (IsInputFailure(ex))
                {
                    _failed = true;
                    throw new ForwardCutFailure(ex);
                }
            }
        }

        private void Checkpoint(Cut cut, string step) => checkpoint?.Invoke(cut.Hits.Length == 0 ? "state-" + step : step);

        private static void Validate(string symbol, Cut cut)
        {
            if (cut.Owner != Owner || cut.Symbol != symbol || !SymbolsAllowed.Contains(symbol)
                || cut.Row is null || cut.Hits is not { Length: <= MaxHits }
                || cut.Before != "absent" && !IsDigest(cut.Before)
                || !IsDigest(cut.After) || cut.Before == cut.After
                || cut.Hits.Any(h => !CandidateJournal.IsValid(h) || h.Symbol != symbol || h.Timeframe != "4H"
                    || h.CloseUtc != cut.Row.Close || h.AvailableUtc != cut.Row.Observed
                    || h.Strategy is not ("Retest" or "Prizrak" or "Retest-Startup-v1" or "Prizrak-Startup-v1" or "Prizrak-DecisionTicks-v1")))
                throw new InvalidDataException("Four-hour intent identity, provenance or decision mismatch.");
        }

        private static bool IsDigest(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitUpper);

        private static byte[] Successor(Cut cut, byte[]? before)
        {
            List<ForwardFourRow> rows = before is null ? [] : ForwardFourFeed.DecodeForwardFour(cut.Symbol, before);
            if (!AppendForwardFour(rows, cut.Row)) throw new InvalidDataException("Four-hour cut is not a successor.");
            byte[] target = ForwardFourFeed.EncodeForwardFour(cut.Symbol, rows);
            if (target.Length > ForwardFourFeed.MaximumFileBytes || CandidateJournal.Digest(target) != cut.After)
                throw new InvalidDataException("Four-hour cut does not reproduce the bound target.");
            return target;
        }

        private void Apply(string path, Cut cut)
        {
            byte[]? current = CandidateJournal.ReadBounded(path, ForwardFourFeed.MaximumFileBytes);
            string currentHash = CandidateJournal.Digest(current);
            string stage = path + ".pending";
            byte[]? staged = CandidateJournal.ReadBounded(stage, ForwardFourFeed.MaximumFileBytes);
            if (currentHash == cut.Before)
            {
                byte[] target = Successor(cut, current);
                if (staged is null) CandidateJournal.WriteNew(stage, target);
                else if (!staged.AsSpan().SequenceEqual(target)) throw new InvalidDataException("Unexpected staging bytes; preserved.");
                Checkpoint(cut, "stage");
                File.Move(stage, path, overwrite: current is not null);
                Checkpoint(cut, "candle");
            }
            else if (currentHash != cut.After || staged is not null)
                throw new InvalidDataException("Conflicting four-hour candle publication; preserved.");
            byte[]? committed = CandidateJournal.ReadBounded(path, ForwardFourFeed.MaximumFileBytes);
            if (CandidateJournal.Digest(committed) != cut.After
                || ForwardFourFeed.DecodeForwardFour(cut.Symbol, committed!)[^1] != cut.Row)
                throw new InvalidDataException("Four-hour candidate has no matching committed candle.");
            journal.Record(cut.Hits);
            Checkpoint(cut, "journal");
            File.Delete(path + Suffix);
        }
    }
}
