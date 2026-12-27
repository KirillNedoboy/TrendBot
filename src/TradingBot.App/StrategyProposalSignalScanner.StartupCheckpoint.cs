using System.Text.Json;
using TradingBot.App.MarketData;
using TradingBot.Backtesting;

namespace TradingBot.App;

internal static partial class StrategyProposalSignalScanner
{
    internal sealed partial class ForwardFourFeed
    {
        // A seed is immutable for this observer directory/profile. Reducers derive their
        // pending setup from the same seed and the original contiguous post-seed inputs.
        // Restoring the prefix does not emit its historical decisions. Terminal flags
        // survive restarts (including tick-write failure which does not disable Retest).
        private const int MaxSeedCheckpoint = 320 * 1024;
        private readonly object _seedGate = new();
        private readonly HashSet<string> _checkedSeeds = new(StringComparer.Ordinal);
        private sealed record SeedPage(int Version, string Symbol, bool Retest, bool Prizrak,
            OkxProposalRetestStartupSeed.RecordedInputs Inputs);
        private sealed record StopPage(int Version, string Contract, DateTimeOffset SeedKnownAt,
            string HistoryDigest, string Arm, string Cause);
        private sealed record CheckedPage<T>(string Sha256, T Page) where T : class;

        private string SeedPath(string symbol) => Path.Combine(directory, $"prospective-4h-{symbol}.startup-seed-v1.json");

        private static byte[] Wrap<T>(T page) where T : class =>
            JsonSerializer.SerializeToUtf8Bytes(new CheckedPage<T>(
                CandidateJournal.Digest(JsonSerializer.SerializeToUtf8Bytes(page, Json)), page), Json);

        private static T Unwrap<T>(byte[] bytes) where T : class
        {
            var envelope = JsonSerializer.Deserialize<CheckedPage<T>>(bytes, Json);
            if (envelope?.Page is not { } page || envelope.Sha256 !=
                CandidateJournal.Digest(JsonSerializer.SerializeToUtf8Bytes(page, Json)))
                throw new InvalidDataException("Startup checkpoint identity mismatch.");
            return page;
        }

        private void PublishSeed(string symbol, OkxProposalRetestStartupSeed seed)
        {
            lock (_seedGate)
            {
                if (cutCommit is not null)
                {
                    var bytes = Wrap(new SeedPage(1, symbol, enableRetestStartupV1, enablePrizrakStartupV1, seed.Inputs));
                    if (bytes.Length > MaxSeedCheckpoint)
                        throw new InvalidDataException("Startup seed checkpoint exceeds size bound.");
                    CandidateJournal.WriteNew(SeedPath(symbol), bytes);
                }

                _startupTracks.TryAdd(symbol, new(seed));
            }
        }

        private bool RestoreStartupOnce(string symbol)
        {
            if (cutCommit is null || !StartupEnabled) return false;
            lock (_seedGate)
            {
                if (!_checkedSeeds.Add(symbol))
                    return _startupTracks.ContainsKey(symbol) || _startupFailure.ContainsKey(symbol);
                try
                {
                    byte[]? bytes = CandidateJournal.ReadBounded(SeedPath(symbol), MaxSeedCheckpoint);
                    if (bytes is null) return false;
                    var page = Unwrap<SeedPage>(bytes);
                    if (page.Version != 1 || page.Symbol != symbol || page.Retest != enableRetestStartupV1
                        || page.Prizrak != enablePrizrakStartupV1 || page.Inputs is null
                        || page.Inputs.Contract != OkxPublicRestClient.ToOkxInstId(symbol)
                        || page.Inputs.Available > clock.GetUtcNow())
                        throw new InvalidDataException("Startup checkpoint profile or receipt time mismatch.");
                    var track = new StartupTrack(OkxProposalRetestStartupSeed.RestoreRecorded(page.Inputs));
                    RestoreStop(track, false);
                    RestoreStop(track, true);
                    if ((!enableRetestStartupV1 || track.RetestTerminal) && (!enablePrizrakStartupV1 || track.PrizrakTerminal))
                    {
                        // The 192-row native ring may since have advanced past this retired seed.
                        // Never revive either arm merely because its old prefix rolled away.
                        _startupTracks.TryAdd(symbol, track);
                        return true;
                    }
                    foreach (var row in Load(symbol).Where(x => x.Close > track.Seed.KnownAt))
                    {
                        if (row.Observed > clock.GetUtcNow() || row.Close != track.LastClose + FourHours
                            || track.Live.Count >= 192)
                            throw new InvalidDataException("Startup post-seed input is incomplete or unavailable.");
                        var bar = ToForwardBar(symbol, row, track.Seed.Bars.Count + track.Live.Count + 1);
                        track.Live.Add(bar);
                        track.DecisionTicks.Add(row.Tick);
                        if (enablePrizrakStartupV1 && !track.PrizrakTerminal)
                            track.Ticks.Add(new(bar.SourceId, symbol, row.Close, row.TickObserved, row.Tick));
                    }

                    if (track.Live.Count > 0)
                    {
                        if (!track.RetestTerminal) track.RetestStatus = "restored-post-seed-prefix-no-signal-replay";
                        if (!track.PrizrakTerminal) track.PrizrakStatus = "restored-post-seed-prefix-no-signal-replay";
                    }
                    _startupTracks.TryAdd(symbol, track);
                    return true;
                }
                catch (Exception ex) when (IsStartupFailure(ex))
                {
                    // Neither re-seed this run nor invent missing pending setups.
                    _startupFailure[symbol] = "blocked-startup-checkpoint:" + ex.GetType().Name;
                    return true;
                }
            }
        }

        private string StopPath(StartupTrack track, bool prizrak) =>
            SeedPath(track.Seed.Contract[..^"-USDT-SWAP".Length] + "USDT") + (prizrak ? ".prizrak-stop" : ".retest-stop");

        private void RecordStartupStop(StartupTrack track, string cause, bool prizrak)
        {
            if (cutCommit is null) return;
            try
            {
                var seed = track.Seed;
                var page = new StopPage(1, seed.Contract, seed.KnownAt, seed.History.Sha256, prizrak ? "prizrak" : "retest", cause);
                CandidateJournal.WriteNew(StopPath(track, prizrak), Wrap(page));
            }
            catch (Exception ex) when (IsInputFailure(ex))
            {
                throw new ForwardCutFailure(ex);
            }
        }

        private void RestoreStop(StartupTrack track, bool prizrak)
        {
            byte[]? bytes = CandidateJournal.ReadBounded(StopPath(track, prizrak), 2048);
            if (bytes is null) return;
            var stop = Unwrap<StopPage>(bytes);
            var seed = track.Seed;
            if (stop.Version != 1 || stop.Contract != seed.Contract || stop.SeedKnownAt != seed.KnownAt
                || stop.HistoryDigest != seed.History.Sha256 || stop.Arm != (prizrak ? "prizrak" : "retest")
                || string.IsNullOrWhiteSpace(stop.Cause) || stop.Cause.Length > 128)
                throw new InvalidDataException("Startup terminal checkpoint mismatch.");
            if (prizrak) { track.PrizrakTerminal = true; track.PrizrakStatus = stop.Cause; }
            else { track.RetestTerminal = true; track.RetestStatus = stop.Cause; }
        }
    }
}
