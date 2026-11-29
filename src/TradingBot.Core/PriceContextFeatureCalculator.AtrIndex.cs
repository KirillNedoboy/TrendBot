namespace TradingBot.Core;

public static partial class PriceContextFeatureCalculator
{
    /// <summary>Only monotone causal prefixes share a series. Reordered/delayed/overflowing paths use the original kernel.</summary>
    private sealed class CausalAtrIndex
    {
        private readonly ScreenerBar[] _original;
        private readonly ScreenerBar[] _ordered;
        private readonly int _period;
        private readonly PriceContextAtrMode _mode;
        private readonly decimal[]? _values;

        public CausalAtrIndex(ScreenerBar[] bars, int period, PriceContextAtrMode mode)
        {
            _original = bars;
            _ordered = OrderByCausalClose(bars);
            _period = period;
            _mode = mode;
            for (int i = 1; i < _ordered.Length; i++)
                if (_ordered[i - 1].CloseTime.Value > _ordered[i].CloseTime.Value
                    || _ordered[i - 1].AvailabilityTime.Value > _ordered[i].AvailabilityTime.Value
                    || _ordered[i - 1].StableSequence > _ordered[i].StableSequence) return;
            if (bars.Length < period) return;
            try
            {
                _values = MovingAverageSeries(TrueRanges(_ordered), period, mode == PriceContextAtrMode.Rma
                    ? PriceContextMovingAverageKind.Rma : PriceContextMovingAverageKind.Sma);
            }
            catch (OverflowException)
            {
                // A future overflow must not erase an earlier valid prefix.
                _values = null;
            }
        }

        public bool TryAt(UtcTimestamp visibleAt, long maxSequence, out decimal value)
        {
            if (_values is null) return TryAtrAt(_original, visibleAt, maxSequence, _period, _mode, out value);
            int low = 0, high = _ordered.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                ScreenerBar bar = _ordered[middle];
                if (bar.CloseTime.Value <= visibleAt.Value && bar.AvailabilityTime.Value <= visibleAt.Value
                    && bar.StableSequence <= maxSequence) low = middle + 1;
                else high = middle;
            }
            if (low < _period + 1) { value = 0m; return false; }
            value = _values[low - 1];
            return true;
        }
    }
}
