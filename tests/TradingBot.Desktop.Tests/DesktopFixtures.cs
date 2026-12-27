using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Tests;

internal static class DesktopFixtures
{
    public static DateTimeOffset Origin { get; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    public static DesktopSelection Selection(string symbol = "BTCUSDT", string timeframe = "30m", DesktopScope scope = DesktopScope.Experiment) => new(symbol, timeframe, scope);
    public static DesktopFrame Frame(DesktopSelection? selection = null)
    {
        DesktopSelection selected = selection ?? Selection();
        SignalJournalSnapshot snapshot = new(null, null, new([]), new([]), new([]), new([]));
        DesktopCandle[] candles = Enumerable.Range(0, 20).Select(i => new DesktopCandle("bar:" + i,
            Origin + selected.Interval * i, Origin + selected.Interval * (i + 1), 100 + i, 103 + i, 98 + i, 101 + i,
            1000 + i, Origin + selected.Interval * (i + 1), i + 1)).ToArray();
        return new(selected, new string('a', 64), SignalOnlyJournalRenderer.CreateView(selected.StreamId, snapshot),
            snapshot, candles, candles.Select(c => new SavedOverlayPoint(c.EventId, c.ClosedAt, null, null, [])).ToArray(), null);
    }

    public static SignalExitScenarioData Scenario(string key, bool closed)
    {
        string signal = new('b', 64);
        UtcTimestamp created = new(Origin);
        UtcTimestamp updated = new(Origin.AddHours(1));
        return new(SignalExitScenarioData.ComputeScenarioId(signal, key, "frozen-v1"), signal, key, "frozen-v1",
            Direction.Long, closed ? SignalExitScenarioState.Closed : SignalExitScenarioState.Active,
            created, updated, updated, 2, "bar:1", 90m, 95m, key == "fixed-target" ? 120m : null,
            100m, created, closed ? updated : null, closed ? 20m : null, closed ? 19m : null,
            closed ? 18m : null, closed ? 17m : null, -2m, 20m, closed ? 1m : null,
            closed ? "ModeledClosed" : "ObservedOpen", closed ? "target-touched" : null);
    }

    public static PublicSignalProfileConfiguration Profile(string timeframe)
    {
        PublicSignalTimeframeConfiguration Timing(string tf, int warmup) => new(tf,
            PublicSignalDataSource.BinanceUsdMNativeKlines, "native-fixture-v1", Origin,
            "history-fixture-v1", warmup, "seed-fixture-v1", warmup, "warmup-fixture-v1", "freshness-fixture-v1",
            TimeSpan.FromHours(2), TimeSpan.FromHours(2));
        PublicSignalIndicatorConfiguration indicators = new("price-context-v4", "feature-quality-v1", "lane-a-v1",
            2, 2, 14, PriceContextAtrMode.Rma, PublicSignalValueUnit.Price, PriceContextChannelCenterKind.Ema, 20,
            PriceContextMovingAverageKind.Ema, PublicSignalValueUnit.Price, PriceContextChannelWidthKind.Atr, 14, 1m,
            PublicSignalValueUnit.Price, PublicSignalMultiplierUnit.Dimensionless, 1m, PublicSignalMultiplierUnit.Dimensionless,
            9, 21, PriceContextMovingAverageKind.Ema, 2, PublicSignalValueUnit.Price, .1m, PublicSignalValueUnit.Price);
        return new(2, "native-closed-history-fixture", Timing(timeframe, 56), Timing(timeframe == "30m" ? "1h" : "4h", 23),
            indicators, new("fixture-universe-v1", 1, 5));
    }
}

internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan span) => _now += span;
}

internal sealed class TestReader(Func<DesktopSelection, CancellationToken, Task<DesktopFrame>>? read = null) : ISavedStateReader
{
    private readonly Dictionary<DesktopSelection, DesktopFrame> _frames = [];
    public bool Unavailable { get; set; }
    public Task<DesktopFrame> ReadAsync(DesktopSelection selection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Unavailable) throw new FileNotFoundException("Isolated missing journal fixture.");
        if (read is not null) return read(selection, cancellationToken);
        if (!_frames.TryGetValue(selection, out DesktopFrame? frame)) _frames[selection] = frame = DesktopFixtures.Frame(selection);
        return Task.FromResult(frame);
    }
}

internal sealed class TestRuntime : IRuntimeControl
{
    public RuntimeStatus Status { get; set; } = new("Running", 1128, MatchingProcessCount: 1);
    public int Starts { get; private set; }
    public int Stops { get; private set; }
    public Task<RuntimeStatus> StatusAsync(DesktopScope scope, CancellationToken cancellationToken) => Task.FromResult(Status);
    public Task<RuntimeStatus> StartAsync(DesktopScope scope, CancellationToken cancellationToken) { Starts++; return Task.FromResult(Status); }
    public Task<RuntimeStatus> StopAsync(DesktopScope scope, CancellationToken cancellationToken) { Stops++; return Task.FromResult(new RuntimeStatus("Stopping", 1, MatchingProcessCount: 1)); }
}

internal sealed class TestLiveFeed : ILiveMarketFeed
{
    private readonly Dictionary<(string Symbol, string Timeframe), LiveMarketView> _views = [];
    public int Reconnects { get; private set; }
    public bool Disposed { get; private set; }
    public void Set(LiveMarketView view) => _views[(view.Symbol, view.Timeframe)] = view;
    public LiveMarketView Read(string symbol, string timeframe, DateTimeOffset now) =>
        _views.GetValueOrDefault((symbol, timeframe)) ?? LiveMarketView.Empty(symbol, timeframe);
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }
    public void RequestReconnect() => Reconnects++;
    public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
}

internal sealed class TestJournalReader : IDesktopJournalReader
{
    private readonly Dictionary<DesktopScope, DesktopJournalState> _states = [];
    public bool Unavailable { get; set; }
    public static TestJournalReader WithFrames(params DesktopFrame[] frames)
    {
        var reader = new TestJournalReader();
        foreach (var group in frames.GroupBy(frame => frame.Selection.Scope))
            reader.Set(new(group.Key,
                group.Select(frame => new DesktopStreamJournal(frame.Selection, frame.Snapshot, frame.View,
                    frame.LastClosedAt, null, null)).ToArray(), [], DesktopFixtures.Origin, null));
        return reader;
    }
    public void Set(DesktopJournalState state) => _states[state.Scope] = state;
    public Task<DesktopJournalState> ReadAsync(DesktopScope scope, CancellationToken cancellationToken) =>
        Unavailable ? Task.FromException<DesktopJournalState>(new IOException("Synthetic unavailable journal."))
            : Task.FromResult(_states.GetValueOrDefault(scope) ?? DesktopJournalState.Empty(scope));
}

internal sealed class TestHistoryService : IDesktopHistoryService
{
    public Task<DesktopFrame> ReadAsync(DesktopFrame frame, CancellationToken cancellationToken) => Task.FromResult(frame);
    public Task<DesktopFrame> LoadOlderAsync(DesktopFrame frame, CancellationToken cancellationToken) => Task.FromResult(frame);
    public Task<DesktopFrame> ReturnToLatestAsync(DesktopFrame frame, CancellationToken cancellationToken) => Task.FromResult(frame);
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
