namespace TradingBot.Core;

public static partial class PrizrakResearch
{
    private sealed class FlowState
    {
        private const int Normalization = 50;
        private readonly decimal[] magnitudes = new decimal[Normalization];
        private readonly FlowSide buy = new();
        private readonly FlowSide sell = new();
        private decimal volumeSum;
        private decimal wave;
        private decimal buyer;
        private decimal seller;

        public decimal NetPressure => buyer - seller;

        public Direction? Advance(IReadOnlyList<ScreenerBar> bars, int index, decimal center, decimal? atr,
            decimal tickSize, Direction? retest)
        {
            Bar bar = bars[index].Bar;
            decimal close = bar.Close.Value;
            (decimal low, decimal high) = Range(bars, index, 14);
            decimal stochastic = high - low > tickSize ? 100m * (close - low) / (high - low) : 50m;
            decimal previousWave = wave;
            wave = index == 0 ? stochastic : Ema(wave, stochastic, 3);

            volumeSum += bar.Volume.Value;
            if (index >= Normalization)
            {
                volumeSum -= bars[index - Normalization].Bar.Volume.Value;
            }
            decimal volumeFactor = index >= Normalization - 1 && volumeSum > 0m
                ? Math.Clamp(bar.Volume.Value * Normalization / volumeSum, 0.25m, 2m) : 1m;
            decimal delta = index == 0 ? 0m : close - bars[index - 1].Close.Value;
            decimal signed = (0.40m * delta + 0.35m * (close - bar.Open.Value) + 0.25m * (close - center))
                * volumeFactor / Math.Max(atr ?? tickSize, tickSize);
            magnitudes[index % Normalization] = Math.Abs(signed);
            decimal reference = magnitudes.Max();
            decimal normalized = reference > 0m ? 100m * signed / reference : 0m;
            decimal previousNet = NetPressure;
            buyer = index == 0 ? Math.Max(normalized, 0m) : Ema(buyer, Math.Max(normalized, 0m), 5);
            seller = index == 0 ? Math.Max(-normalized, 0m) : Ema(seller, Math.Max(-normalized, 0m), 5);

            // Track both sides on every bar, even if the higher regime currently vetoes a signal.
            // With a close-based EMA, the default boundary gate requires opposite signs
            // of the same EMA slope and close-minus-center, so only center retests qualify.
            bool longReady = buy.Advance(index, wave, previousWave, buyer, seller, previousNet, close,
                bar.Low.Value, atr, retest == Direction.Long);
            bool shortReady = sell.Advance(index, 100m - wave, 100m - previousWave, seller, buyer, -previousNet,
                -close, -bar.High.Value, atr, retest == Direction.Short);
            if (!atr.HasValue || (atr > 0m && Math.Abs(close - center) <= 0.6m * atr.Value))
            {
                return null;
            }

            return longReady ? Direction.Long : shortReady ? Direction.Short : null;
        }
    }

    private enum WavePhase
    {
        Neutral,
        Extreme,
        Early,
        Confirmed,
        Invalidated
    }

    // Invert wave and price on the short side to share the exact same transitions.
    private sealed class FlowSide
    {
        private WavePhase phase;
        private int lastRetest = -3;
        private decimal anchor;

        public bool Advance(int index, decimal wave, decimal previousWave, decimal pressure, decimal opposite,
            decimal previousNet, decimal close, decimal wick, decimal? atr, bool retest)
        {
            if (retest)
            {
                lastRetest = index;
            }

            if (phase is WavePhase.Confirmed or WavePhase.Invalidated)
            {
                if (wave is >= 30m and <= 70m)
                {
                    phase = WavePhase.Neutral;
                }
                return false;
            }

            if (wave < 30m)
            {
                if (phase == WavePhase.Early)
                {
                    if (close < anchor - 0.75m * atr)
                    {
                        phase = WavePhase.Invalidated;
                    }
                }
                else if (pressure > opposite && (previousNet <= 0m || pressure >= 18m))
                {
                    phase = WavePhase.Early;
                    anchor = wick;
                }
                else
                {
                    phase = WavePhase.Extreme;
                }
            }
            else if (phase != WavePhase.Neutral)
            {
                if (previousWave <= 30m && wave is > 30m and < 70m)
                {
                    phase = WavePhase.Confirmed;
                    return pressure >= 20m && index - lastRetest <= 2;
                }
                if (wave >= 70m)
                {
                    phase = WavePhase.Invalidated;
                }
            }
            return false;
        }
    }
}
