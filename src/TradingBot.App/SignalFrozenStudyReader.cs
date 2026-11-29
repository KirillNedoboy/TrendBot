using TradingBot.Backtesting;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

internal sealed record SignalFrozenCell(FrozenResearchManifest Manifest, PriceContextFeatureInput Input,
    PriceContextFeatureConfiguration Configuration);

/// <summary>Read-only composition over the existing manifest and official kline cache; network is deliberately unavailable.</summary>
internal sealed class SignalFrozenStudyReader : IDisposable
{
    private readonly string _source;
    private readonly string _archives;
    private readonly SignalOnlyConfiguration _baseline;
    private readonly SignalOnlyConfiguration _donchian;
    private readonly HttpClient _offline = new(new OfflineOnlyHandler());
    private readonly Dictionary<(string Symbol, string Timeframe, DateOnly Month), ImmutableValueList<ArchiveKline>> _cache = [];

    public SignalFrozenStudyReader(string source, string archives)
    {
        _source = Path.GetFullPath(source);
        _archives = Path.GetFullPath(archives);
        _baseline = SignalOnlyConfiguration.Load(Path.Combine(_source, "source-configuration.json"));
        _donchian = SignalOnlyConfiguration.Load(Path.Combine(_source, "donchian-configuration.json"));
    }

    public SignalOnlyConfiguration Baseline => _baseline;
    public SignalOnlyConfiguration Donchian => _donchian;

    public async Task<SignalFrozenCell> ReadAsync(string period, string symbol, string timeframe, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(period) || period.Length > 32 || period.Any(c => !char.IsAsciiLetterLower(c) && c != '-')
            || !_baseline.Symbols.Contains(symbol) || timeframe is not ("15m" or "30m" or "1h"))
            throw new ArgumentException("A declared frozen period/symbol/native timeframe is required.");
        string context = PublicSignalTimeframes.ContextForSetup(timeframe)!;
        FrozenResearchManifest manifest = FrozenResearchManifestJournal.Read(Path.Combine(_source, "frozen", period, symbol, timeframe, "replay.json"));
        if (manifest.StreamId != $"retrospective:{period}:{symbol}:{timeframe}" || manifest.Events.Count is < 1 or > 20_000)
            throw new InvalidDataException("Original bounded frozen-cell identity changed.");
        Dictionary<string, ArchiveKline> quoted = new(StringComparer.Ordinal);
        foreach (var partition in manifest.Events.Select(envelope => envelope.CausalEvent.Payload is Bar bar ? bar
                : throw new InvalidDataException("A native frozen cell must contain only bars."))
            .Select(bar => (Timeframe: bar.CloseTime.Value - bar.OpenTime.Value == Duration(timeframe) ? timeframe : context,
                Month: new DateOnly(bar.OpenTime.Value.Year, bar.OpenTime.Value.Month, 1))).Distinct())
        {
            var key = (symbol, partition.Timeframe, partition.Month);
            if (!_cache.TryGetValue(key, out ImmutableValueList<ArchiveKline>? rows))
            {
                if (_cache.Count >= 16) _cache.Clear();
                rows = (await BinanceArchiveKlines.CaptureAsync(_offline, _archives, symbol, partition.Timeframe,
                    partition.Month, cancellationToken).ConfigureAwait(false)).Rows;
                _cache.Add(key, rows);
            }
            foreach (ArchiveKline row in rows) quoted.Add($"archive:{row.Symbol}:{row.Timeframe}:{row.OpenMilliseconds}", row);
        }
        List<ScreenerBar> setup = [], higher = [];
        foreach (ReplayEnvelope envelope in manifest.Events)
        {
            CausalMarketEvent causal = envelope.CausalEvent;
            if (causal.Payload is not Bar bar || bar.InstrumentId.Value != symbol || !quoted.TryGetValue(bar.EventId, out ArchiveKline? row)
                || bar.Open.Value != row.Open || bar.High.Value != row.High || bar.Low.Value != row.Low
                || bar.Close.Value != row.Close || bar.Volume.Value != row.Volume
                || bar.OpenTime.Value.ToUnixTimeMilliseconds() != row.OpenMilliseconds
                || bar.CloseTime.Value.ToUnixTimeMilliseconds() != row.ExchangeCloseMilliseconds + 1)
                throw new InvalidDataException("Frozen events no longer match the original checksum-verified native archive.");
            ScreenerBar value = new("official-binance-archive", bar, row.QuoteVolume, causal.ReceiveTime, causal.AvailabilityTime, causal.StableSequence);
            (row.Timeframe == timeframe ? setup : higher).Add(value);
        }
        if (setup.Count == 0 || higher.Count == 0) throw new InvalidDataException("Frozen cell lacks its declared native context.");
        PublicSignalProfileConfiguration profile = _baseline.ProfilesForSymbol(symbol)
            .FirstOrDefault(item => item.Profile.Setup!.Timeframe == timeframe)?.Profile ?? _donchian.Profile;
        PriceContextFeatureConfiguration configuration = NativePublicKlineFeed.CreatePriceConfiguration(profile.Setup, profile.Context, profile.Indicators);
        if (configuration.SetupTimeframe != timeframe) throw new InvalidDataException("Exact frozen timeframe configuration is missing.");
        return new(manifest, new("official-binance-archive", new(symbol), timeframe, setup[0].Bar.OpenTime, setup,
            context, higher[0].Bar.OpenTime, higher, []), configuration);
    }

    public void Dispose() => _offline.Dispose();
    private static TimeSpan Duration(string timeframe) => timeframe switch
    { "15m" => TimeSpan.FromMinutes(15), "30m" => TimeSpan.FromMinutes(30), "1h" => TimeSpan.FromHours(1), _ => throw new ArgumentException("Unsupported timeframe.", nameof(timeframe)) };
    private sealed class OfflineOnlyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("This study requires the original verified offline kline cache; network access is disabled.");
    }
}
