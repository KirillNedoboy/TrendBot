using System.Text.Json;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.Services;

public interface ISavedStateReader
{
    Task<DesktopFrame> ReadAsync(DesktopSelection selection, CancellationToken cancellationToken);
}
public sealed class SavedStateReader(string repositoryRoot) : ISavedStateReader, IDisposable
{
    private readonly Dictionary<DesktopSelection, DesktopFrame> _cache = [];
    private readonly Dictionary<(DesktopScope Scope, string Timeframe), PublicSignalProfileConfiguration> _profiles = [];
    private readonly SemaphoreSlim _serial = new(1, 1);

    public async Task<DesktopFrame> ReadAsync(DesktopSelection selection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(selection);
        await _serial.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await Task.Run(() => Read(selection, cancellationToken), cancellationToken).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    private DesktopFrame Read(DesktopSelection selection, CancellationToken cancellationToken)
    {
        string directory = DesktopPaths.StateDirectory(repositoryRoot, selection.Scope);
        using SqliteSignalJournalStore journal = SqliteSignalJournalStore.OpenReadOnly(
            Path.Combine(directory, "signal-journal.sqlite"), commandTimeoutSeconds: 1);
        SignalJournalCurrentState current = journal.ReadCurrentState(selection.StreamId);
        if (current.Checkpoint is null) throw new InvalidDataException("No committed analytical state exists for this stream.");
        if (_cache.TryGetValue(selection, out DesktopFrame? cached) && cached.CommitHash == current.Checkpoint.CommitHash)
            return cached;
        cancellationToken.ThrowIfCancellationRequested();
        SignalJournalSnapshot snapshot = journal.Read(selection.StreamId);
        SignalOnlyJournalView view = SignalOnlyJournalRenderer.CreateView(selection.StreamId, snapshot);
        SignalJournalMarketState market = view.CurrentMarketState
            ?? throw new InvalidDataException("The selected journal has no saved experimental market snapshot.");
        using SqliteNativeBarInputLedger ledger = SqliteNativeBarInputLedger.OpenReadOnly(
            Path.Combine(directory, "native-bars.sqlite"), commandTimeoutSeconds: 1);
        NativeBarInputLedgerSnapshot native = ledger.Read(selection.StreamId);
        NativeClosedHistory history = NativeClosedIndicatorHistory.Read(native, selection.StreamId,
            selection.Symbol, selection.Timeframe, market.Cursor, cancellationToken);
        DesktopCandle[] candles = history.Bars.Select(static b => new DesktopCandle(
            b.Bar.EventId, b.Bar.OpenTime.Value, b.CloseTime.Value, b.Bar.Open.Value, b.Bar.High.Value,
            b.Bar.Low.Value, b.Close.Value, b.Bar.Volume.Value, b.AvailabilityTime.Value, b.StableSequence, b.QuoteVolume)).ToArray();
        ClosedIndicatorHistory calculated = NativeClosedIndicatorHistory.Calculate(history, ReadProfile(selection), market.Cursor,
            LoadResearchPolicy(repositoryRoot, selection.Scope));
        SavedOverlayPoint[] overlays = ReadOverlays(snapshot, candles, market.Cursor, calculated);
        DesktopFrame frame = new(selection, snapshot.Checkpoint!.CommitHash, view, snapshot, candles, overlays, history.LastWebSocketObservation);
        _cache[selection] = frame;
        return frame;
    }

    private PublicSignalProfileConfiguration ReadProfile(DesktopSelection selection)
    {
        var key = (selection.Scope, selection.Timeframe);
        if (_profiles.TryGetValue(key, out PublicSignalProfileConfiguration? cached)) return cached;
        PublicSignalProfileConfiguration profile = LoadProfile(repositoryRoot, selection);
        _profiles.Add(key, profile);
        return profile;
    }

    public static PublicSignalProfileConfiguration LoadProfile(string repositoryRoot, DesktopSelection selection)
    {
        string path = Path.Combine(DesktopPaths.Workspace(repositoryRoot, selection.Scope), "signal-only.experimental-local.example.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        IEnumerable<JsonElement> profiles = new[] { document.RootElement.GetProperty("profile") };
        if (document.RootElement.TryGetProperty("additionalProfiles", out JsonElement additional))
            profiles = profiles.Concat(additional.EnumerateArray().Select(static item => item.GetProperty("profile")));
        PublicSignalProfileConfiguration[] loaded = profiles.Select(static element =>
            CoreJsonSerializer.Deserialize<PublicSignalProfileConfiguration>(element.GetRawText())).ToArray();
        PublicSignalProfileConfiguration? exact = loaded.SingleOrDefault(p => p.Setup?.Timeframe == selection.Timeframe);
        if (exact is not null) return exact;
        PublicSignalProfileConfiguration template = loaded.FirstOrDefault(static p => p.IsReady)
            ?? throw new InvalidDataException("Approved display-history profile is unavailable.");
        if (selection.Timeframe == "4h")
            return loaded.FirstOrDefault(static p => p.IsReady && p.Context?.Timeframe == "4h") ?? template;
        if (selection.Timeframe == "1d") return template;
        string contextTimeframe = PublicSignalTimeframes.ContextForSetup(selection.Timeframe)
            ?? throw new InvalidDataException("Unsupported display timeframe.");
        PublicSignalTimeframeConfiguration setup = new(selection.Timeframe, template.Setup!.Source, template.Setup.SourceVersion,
            template.Setup.HistoryStartUtc, template.Setup.HistoryVersion, template.Setup.SeedHistoryBars,
            template.Setup.SeedVersion, template.Setup.WarmupBars, template.Setup.WarmupVersion,
            template.Setup.FreshnessVersion, template.Setup.MaximumMarketDataAge, template.Setup.MaximumAvailabilityAge);
        PublicSignalTimeframeConfiguration context = new(contextTimeframe, template.Context!.Source, template.Context.SourceVersion,
            template.Context.HistoryStartUtc, template.Context.HistoryVersion, template.Context.SeedHistoryBars,
            template.Context.SeedVersion, template.Context.WarmupBars, template.Context.WarmupVersion,
            template.Context.FreshnessVersion, template.Context.MaximumMarketDataAge, template.Context.MaximumAvailabilityAge);
        return new(PublicSignalProfileConfiguration.MultiTimeframeFormatVersion,
            template.ProfileVersion + ":display-" + selection.Timeframe, setup, context, template.Indicators, template.Universe);
    }

    public static SignalResearchStrategyPolicy? LoadResearchPolicy(string repositoryRoot, DesktopScope scope)
    {
        string path = Path.Combine(DesktopPaths.Workspace(repositoryRoot, scope), "signal-only.experimental-local.example.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.TryGetProperty("researchStrategies", out JsonElement research) && research.ValueKind == JsonValueKind.Object
            ? CoreJsonSerializer.Deserialize<SignalResearchStrategyPolicy>(research.GetRawText()) : null;
    }

    public static SavedOverlayPoint[] ReadOverlays(SignalJournalSnapshot snapshot,
        IReadOnlyList<DesktopCandle> candles, CausalEventCursor cut, ClosedIndicatorHistory? reconstructed = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(candles);
        Dictionary<string, BoberResearchPoint> features = [];
        Dictionary<string, BoberExitResearchPoint> exits = [];
        Dictionary<string, ImmutableValueList<DonchianChannelEvidence>> channels = [];
        HashSet<string> savedFeatures = [], savedExits = [];
        var indicatorValues = reconstructed is null ? [] : FinancialCoreSeries.Values(reconstructed);
        if (reconstructed is not null)
        {
            foreach (BoberResearchPoint point in reconstructed.Features) features[point.SourceEventId] = point;
            foreach (BoberExitResearchPoint point in reconstructed.Exits) exits[point.SourceEventId] = point;
            foreach (DonchianChannelStep point in reconstructed.Channels) channels[point.SourceEventId] = point.Channels;
        }
        foreach (SignalJournalDiagnostic diagnostic in snapshot.Diagnostics)
        {
            if (diagnostic.BoberFeatures is { } point && point.AvailableAt.Value <= cut.AsOf.Value
                && point.StableSequence <= cut.MaxStableSequence)
            { features[point.SourceEventId] = point; savedFeatures.Add(point.SourceEventId); }
            if (diagnostic.BoberExitFeatures is { } exit && exit.AvailableAt.Value <= cut.AsOf.Value
                && exit.StableSequence <= cut.MaxStableSequence)
            { exits[exit.SourceEventId] = exit; savedExits.Add(exit.SourceEventId); }
            if (diagnostic.MarketState is { } market && market.Cursor.AsOf.Value <= cut.AsOf.Value
                && market.Cursor.MaxStableSequence <= cut.MaxStableSequence && market.LocalRegime.SourceEventId is { } source)
                channels[source] = market.Donchian;
        }
        return candles.Select(c => new SavedOverlayPoint(c.EventId, c.ClosedAt,
            features.GetValueOrDefault(c.EventId), exits.GetValueOrDefault(c.EventId),
            channels.TryGetValue(c.EventId, out var saved) ? saved : Array.Empty<DonchianChannelEvidence>(),
            reconstructed is not null && (features.ContainsKey(c.EventId) && !savedFeatures.Contains(c.EventId)
                || exits.ContainsKey(c.EventId) && !savedExits.Contains(c.EventId)), indicatorValues.GetValueOrDefault(c.EventId))).ToArray();
    }


    public void Dispose()
    {
        _serial.Dispose();
        _cache.Clear();
        GC.SuppressFinalize(this);
    }
}
