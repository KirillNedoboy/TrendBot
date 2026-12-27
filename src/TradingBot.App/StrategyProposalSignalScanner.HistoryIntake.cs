using System.Text;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    // Offline composition only: original receipt provenance is validated by Read.
    // Local hashes/labels do not independently authenticate an exchange or grant live admission.
    internal static Series ReadHistory(IReadOnlyList<NativeBarInputLedgerSnapshot> snapshots,
        string symbol, DateTimeOffset asOfUtc)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentException.ThrowIfNullOrWhiteSpace(symbol);
        if (snapshots.Count > 8 || asOfUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Invalid bounded history request.");
        var hours = new SortedDictionary<DateTimeOffset, ScreenerBar>();
        var originals = new Dictionary<DateTimeOffset, NativeBarInputLedgerReceipt>();
        int count = 0;
        foreach (var snapshot in snapshots)
        {
            if (snapshot is null || snapshot.Checkpoint.LastIntakeSequence < 0
                || snapshot.Receipts.Count > MaximumReceipts - count)
                throw new InvalidDataException("History receipt bound exceeded.");
            count += snapshot.Receipts.Count;
            long previous = 0;
            foreach (var receipt in snapshot.Receipts)
            {
                if (receipt.IntakeSequence <= previous || receipt.IntakeSequence > snapshot.Checkpoint.LastIntakeSequence
                    || receipt.PayloadJson is null || Encoding.UTF8.GetByteCount(receipt.PayloadJson) > 16_384)
                    throw new InvalidDataException("Invalid bounded history receipt.");
                previous = receipt.IntakeSequence;
                var verified = Read(new(snapshot.Checkpoint, [receipt]), symbol, asOfUtc, asOfUtc,
                    snapshot.Checkpoint.LastIntakeSequence);
                foreach (var bar in verified.Bars)
                {
                    if (hours.TryGetValue(bar.CloseTime.Value, out var existing))
                    {
                        if (existing != bar || originals[bar.CloseTime.Value] != receipt)
                            throw new InvalidDataException("Conflicting historical observation.");
                    }
                    else
                    {
                        hours.Add(bar.CloseTime.Value, bar);
                        originals.Add(bar.CloseTime.Value, receipt);
                    }
                }
            }
        }

        List<ScreenerBar> prefix = [];
        DateTimeOffset available = DateTimeOffset.MinValue;
        foreach (var bar in hours.Values)
        {
            if (prefix.Count > 0 && prefix[^1].CloseTime != bar.Bar.OpenTime)
            {
                prefix.Clear();
                available = DateTimeOffset.MinValue;
            }
            available = Max(available, bar.ClosedValueAvailableAt.Value);
            prefix.Add(new(bar.SourceId, bar.Bar, bar.QuoteVolume, bar.ReceiveTime,
                new(available), prefix.Count + 1));
        }
        // Separate ledgers have no common intake cursor. Sequence is deliberately zero;
        // the result is warmup history, never a live signal trigger or restart watermark.
        return new(0, prefix, CanEmit: false);
    }
}

