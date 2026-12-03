using System.Diagnostics;
using System.Text.Json;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Desktop.ViewModels;
using TradingBot.Infrastructure;

namespace TradingBot.ChartProbe;

internal static class DesktopAudit
{
    public static async Task RunAsync(string repository)
    {
        string output = Path.Combine(repository, "artifacts", "desktop-history-acceptance");
        Directory.CreateDirectory(output);
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(45));
        using DesktopJournalReader reader = new(repository, TimeProvider.System);
        DesktopJournalState overview = await reader.ReadAsync(DesktopScope.Experiment, stop.Token);
        List<object> signals = [];
        foreach (DesktopStreamJournal stream in overview.Streams)
        {
            DesktopFrame frame = new(stream.Selection, stream.Snapshot.Checkpoint!.CommitHash, stream.View, stream.Snapshot, [], [], null);
            foreach (SignalRow row in TerminalPresentation.Signals(frame))
            {
                var entry = stream.Snapshot.Outbox.Where(o => o.ScenarioEvent.SignalId == row.SignalId
                    && o.ScenarioEvent.Kind == TradingBot.Core.SignalScenarioEventKind.AlertCreated).ToArray();
                var delivery = entry.Length == 1 ? overview.Deliveries.SingleOrDefault(d => d.StreamId == stream.Selection.StreamId
                    && d.OutboxId == entry[0].OutboxId) : null;
                signals.Add(new
                {
                    row.SignalId,
                    row.Symbol,
                    row.Timeframe,
                    row.Family,
                    row.State,
                    entryRows = entry.Length,
                    entryDelivery = delivery?.Status.ToString(),
                    matchesPayload = entry.Length == 1 && delivery?.PayloadHash == entry[0].PayloadHash
                });
            }
        }
        using SavedStateReader saved = new(repository);
        await using DesktopHistoryService history = new(repository, TimeProvider.System);
        List<object> streams = [];
        Stopwatch total = Stopwatch.StartNew();
        foreach (DesktopStreamJournal stream in overview.Streams)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            DesktopFrame original = await saved.ReadAsync(stream.Selection, stop.Token);
            DesktopFrame chart = await history.ReadAsync(original, stop.Token);
            if (chart.Candles.Count <= 240 || chart.History!.MissingBars != 0)
                throw new InvalidDataException("Real Desktop history is incomplete.");
            streams.Add(new
            {
                symbol = stream.Selection.Symbol,
                timeframe = stream.Selection.Timeframe,
                analyticalAt = original.CapturedAt,
                journalAt = original.Snapshot.Checkpoint?.EventTime.Value,
                nativeAt = stream.NativeThrough,
                faultStage = stream.FaultStage,
                candles = chart.Candles.Count,
                first = chart.Candles[0].OpenAt,
                latestClosed = chart.LastClosedAt,
                chart.History.WarmupBars,
                chart.History.MissingBars,
                chart.History.Requests,
                chart.History.SeedAt,
                chart.History.Issue,
                milliseconds = elapsed.Elapsed.TotalMilliseconds,
                numeric = new
                {
                    atr = chart.Overlays.Count(p => p.Features?.Atr8 is not null),
                    mtr = chart.Overlays.Count(p => p.Features?.Mtr8 is not null),
                    ratio = chart.Overlays.Count(p => p.Features?.AtrMtr is not null),
                    kemad = chart.Overlays.Count(p => p.Features?.KemadMtr is not null),
                    obv = chart.Overlays.Count(p => p.ExitFeatures is not null),
                    hma = chart.Overlays.Count(p => p.ExitFeatures?.ObvHma22 is not null),
                    di = chart.Overlays.Count(p => p.ExitFeatures?.PlusDi60 is not null),
                    pivot = chart.Overlays.Count(p => p.ExitFeatures?.OriginalPivotLower is not null),
                    donchian = chart.Overlays.Count(p => p.Donchian.Any(d => d.Period == 55 && d.Upper is not null))
                },
                originalSnapshotUnchanged = ReferenceEquals(original.Snapshot, chart.Snapshot),
                originalViewUnchanged = ReferenceEquals(original.View, chart.View)
            });
        }
        total.Stop();
        using Process process = Process.GetCurrentProcess();
        var result = new
        {
            atUtc = DateTimeOffset.UtcNow,
            source = "Read-only existing experiment plus isolated public REST Desktop cache",
            signals,
            signalIds = overview.Streams.SelectMany(s => s.View.Signals).Select(s => s.SignalId).ToArray(),
            outboxEvents = overview.Streams.Sum(s => s.Snapshot.Outbox.Count),
            acknowledgedEvents = overview.Deliveries.Count(d => d.Status == SignalOutboxDeliveryStatus.Acknowledged),
            streams,
            totalMilliseconds = total.Elapsed.TotalMilliseconds,
            workingSetBytes = process.WorkingSet64,
            requestedMode = "reader-only; no signal evaluator or delivery service"
        };
        await File.WriteAllTextAsync(Path.Combine(output, "desktop-history-real-market.json"),
            JsonSerializer.Serialize(result, Program.OutputJson), stop.Token);
    }
}
