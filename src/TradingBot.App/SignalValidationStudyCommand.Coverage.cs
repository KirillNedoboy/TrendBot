using System.Security.Cryptography;
using TradingBot.Core;
using TradingBot.Infrastructure;

namespace TradingBot.App;

public static partial class SignalValidationStudyCommand
{
    private static readonly string[] Timeframes = ["15m", "30m", "1h"];
    internal sealed record DirectionalFeature(decimal? Delta, decimal? UtcCvd, decimal? RollingCvd);

    private static async Task AnalyzeCoverageAsync(SignalValidationRequest request, SignalResearchObservation[] observations,
        string root, CancellationToken token)
    {
        using SignalFrozenStudyReader reader = new(request.FrozenStudyDirectory, request.KlineArchiveDirectory);
        List<object> coverage = [], ablations = [], frequency = [];
        Dictionary<(string Symbol, string Tf, DateOnly Month), ImmutableValueList<BinanceKlineDirectionalVolume>> cache = [];
        using HttpClient offline = new(new OfflineHandler());
        foreach (string symbol in request.Symbols)
            foreach (SignalResearchPeriod period in request.Periods)
                foreach (string timeframe in Timeframes)
                {
                    token.ThrowIfCancellationRequested();
                    int minutes = timeframe == "15m" ? 15 : timeframe == "30m" ? 30 : 60;
                    int expected = 2 * 24 * 60 / minutes;
                    string path = Path.Combine(request.FrozenStudyDirectory, "frozen", period.Name, symbol, timeframe, "replay.json");
                    if (!File.Exists(path))
                    {
                        coverage.Add(new
                        {
                            symbol,
                            period.Name,
                            Timeframe = timeframe,
                            State = "MISSING_FROZEN_CELL",
                            ExpectedEntryBars = expected,
                            CoveredEntryBars = 0,
                            MissingEntryBars = expected,
                            Level2 = "UNKNOWN",
                            Level3 = "UNKNOWN",
                            Level4 = "UNKNOWN"
                        });
                        continue;
                    }
                    SignalFrozenCell cell = await reader.ReadAsync(period.Name, symbol, timeframe, token).ConfigureAwait(false);
                    SignalResearchObservation[] rows = observations.Where(row => row.Instrument == symbol && row.Period == period.Name
                        && row.SetupTimeframe == timeframe && !row.Repeated).ToArray();
                    List<BinanceKlineDirectionalVolume> candles = [];
                    List<object> sources = [];
                    foreach (DateOnly month in cell.Input.SetupBars.Select(bar => new DateOnly(bar.Bar.OpenTime.Value.Year, bar.Bar.OpenTime.Value.Month, 1)).Distinct())
                    {
                        var key = (symbol, timeframe, month);
                        if (!cache.TryGetValue(key, out ImmutableValueList<BinanceKlineDirectionalVolume>? volume))
                        {
                            ArchiveCapture receipt = await BinanceArchiveKlines.CaptureAsync(offline, request.KlineArchiveDirectory, symbol, timeframe, month, token).ConfigureAwait(false);
                            string archive = Path.Combine(request.KlineArchiveDirectory, $"{symbol}-{timeframe}-{month:yyyy-MM}.zip");
                            byte[] bytes = await File.ReadAllBytesAsync(archive, token).ConfigureAwait(false);
                            if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(receipt.Sha256, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("Directional archive differs from frozen receipt.");
                            volume = BinanceArchiveKlineDirectionalVolume.Parse(bytes, symbol, timeframe, month);
                            if (cache.Count >= 12) cache.Clear();
                            cache.Add(key, volume);
                        }
                        candles.AddRange(volume);
                        sources.Add(new { Month = month, Receipt = $"{symbol}-{timeframe}-{month:yyyy-MM}.zip.receipt.json" });
                    }
                    candles.Sort((left, right) => left.OpenMilliseconds.CompareTo(right.OpenMilliseconds));
                    int covered = cell.Input.SetupBars.Count(bar => InEntryDay(bar.Bar.OpenTime.Value, period));
                    coverage.Add(new
                    {
                        symbol,
                        period.Name,
                        Timeframe = timeframe,
                        Context = cell.Input.HtfTimeframe,
                        ExpectedEntryBars = expected,
                        CoveredEntryBars = covered,
                        MissingEntryBars = expected - covered,
                        FrozenEvents = cell.Manifest.Events.Count,
                        cell.Manifest.DatasetContentHash,
                        DirectionalRows = candles.Count,
                        Sources = sources,
                        Level1 = covered == expected ? "COVERED_CONDITIONAL_DEVELOPMENT" : "INCOMPLETE",
                        Level2 = "SEPARATE_TRADE_PILOT_NOT_UNIVERSAL",
                        Level3 = "UNKNOWN_HISTORICAL_PIT",
                        Level4 = "UNKNOWN_BINANCE_HISTORY",
                        PointInTimeUniverse = "CONDITIONAL_CURRENT_SHORTLIST_NOT_HISTORICAL_UNIVERSE"
                    });
                    foreach (var cohort in rows.GroupBy(row => row.Trial))
                    {
                        SignalResearchObservation[] group = cohort.ToArray();
                        decimal days = (decimal)covered * minutes / (24m * 60m);
                        frequency.Add(new
                        {
                            symbol,
                            period.Name,
                            Timeframe = timeframe,
                            Trial = cohort.Key,
                            Opportunities = group.Length,
                            CoveredInstrumentDays = days,
                            OpportunitiesPerCoveredDay = days == 0m ? (decimal?)null : group.Length / days
                        });
                        foreach (string factor in new[] { "candle-delta-sign-v1", "candle-utc-cvd-sign-v1", "candle-rolling-hour-cvd-sign-v1" })
                        {
                            List<SignalResearchObservation> common = [], accepted = [];
                            int rejected = 0, unknown = 0;
                            foreach (SignalResearchObservation row in group)
                            {
                                DirectionalFeature feature = FeatureAt(candles, row.ConfirmedAt.Value, minutes);
                                decimal? value = factor == "candle-delta-sign-v1" ? feature.Delta : factor == "candle-utc-cvd-sign-v1" ? feature.UtcCvd : feature.RollingCvd;
                                if (value is null) { unknown++; continue; }
                                common.Add(row);
                                if ((row.Direction == Direction.Long ? value : -value) > 0m) accepted.Add(row); else rejected++;
                            }
                            foreach (SignalValidationCost cost in request.Costs)
                                ablations.Add(new
                                {
                                    symbol,
                                    period.Name,
                                    Timeframe = timeframe,
                                    Trial = cohort.Key,
                                    Factor = factor,
                                    SourceOpportunities = group.Length,
                                    Covered = common.Count,
                                    Accepted = accepted.Count,
                                    Rejected = rejected,
                                    Unknown = unknown,
                                    Cost = cost.Version,
                                    Control = SignalValidationAnalysis.Calculate(common, "ohlc-reference-FixedTarget-v1", cost),
                                    Selected = SignalValidationAnalysis.Calculate(accepted, "ohlc-reference-FixedTarget-v1", cost),
                                    EntryClockChanged = false
                                });
                        }
                    }
                }
        Write(root, "coverage.json", coverage);
        Write(root, "directional-ablations.json", ablations);
        Write(root, "signal-frequency.json", frequency);
    }

    internal static DirectionalFeature FeatureAt(IReadOnlyList<BinanceKlineDirectionalVolume> candles, DateTimeOffset cut, int minutes)
    {
        long close = cut.ToUnixTimeMilliseconds(), day = new DateTimeOffset(cut.UtcDateTime.Date, TimeSpan.Zero).ToUnixTimeMilliseconds();
        BinanceKlineDirectionalVolume? last = null;
        decimal utc = 0m, rolling = 0m;
        int utcCount = 0, rollingCount = 0;
        foreach (BinanceKlineDirectionalVolume candle in candles)
        {
            if (candle.InclusiveCloseMilliseconds + 1 > close) break;
            last = candle;
            if (candle.OpenMilliseconds >= day) { utc += candle.BaseVolumeDelta; utcCount++; }
            if (candle.OpenMilliseconds >= close - 3_600_000) { rolling += candle.BaseVolumeDelta; rollingCount++; }
        }
        if (last is null || last.InclusiveCloseMilliseconds + 1 != close) return new(null, null, null);
        return new(last.NormalizedBaseDelta,
            utcCount == (close - day) / (minutes * 60_000L) && utcCount > 0 ? utc : null,
            rollingCount == 60 / minutes ? rolling : null);
    }

    private static bool InEntryDay(DateTimeOffset open, SignalResearchPeriod period) =>
        open >= period.ValidationStart && open < period.ValidationStart.AddDays(1)
        || open >= period.OutOfSampleStart && open < period.OutOfSampleStart.AddDays(1);

    private static async Task ComparePlansAsync(SignalValidationRequest request, SignalResearchObservation[] rows, string root, CancellationToken token)
    {
        List<SignalEntryExitExperimentRow> results = [];
        foreach (string symbol in request.Symbols)
            foreach (DateOnly date in request.ExperimentDays)
            {
                string folder = Path.Combine(root, "entry-exit", symbol, date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
                Directory.CreateDirectory(folder);
                SignalMarketStudyRequest composition = new("market-volume-development-v1", symbol, date,
                    new(new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue, DateTimeKind.Utc))), TimeSpan.Zero,
                    "native-source-quantity-not-observed-base-or-notional", new(),
                    new("unused-offline-composition", MarketVolumeAnchorPolicy.UtcDay, TimeSpan.FromHours(1), TimeSpan.FromMinutes(30),
                        TimeSpan.FromHours(1), 0.1m, 0.7m, 500_000, MarketCvdResetPolicy.ResetAtWindowStart),
                    request.ObservationsPath, request.ObservationsSha256, new([]), new(Timeframes), 100, null, null,
                    request.FrozenStudyDirectory, request.KlineArchiveDirectory);
                SignalResearchObservation[] candidates = rows.Where(row => row.Instrument == symbol && !row.Repeated
                    && DateOnly.FromDateTime(row.ConfirmedAt.Value.UtcDateTime) == date).ToArray();
                results.AddRange(await SignalEntryExitExperiment.RunAsync(composition, candidates, folder, token, compareTargetHierarchy: true).ConfigureAwait(false));
            }
        Write(root, "entry-exit-comparisons.json", results);
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Only previously captured development archives are permitted; HTTP disabled.");
    }
}
