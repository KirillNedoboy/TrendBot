using System.Globalization;
using TradingBot.Core;
using TradingBot.Desktop.Models;
using TradingBot.Desktop.Services;
using TradingBot.Infrastructure;

namespace TradingBot.Desktop.ViewModels;

public sealed partial class TerminalViewModel
{
    private readonly ILocalCandleStore? _candleStore;
    private SignalChartSnapshot _signalChart = SignalChartSnapshot.Empty("Выберите сигнал в таблице — график покажет свечи, Entry, SL и TP.");
    private SignalChartSnapshot _marketChart = SignalChartSnapshot.Empty("Загрузка локальных свечей...");
    private SignalInspectorScenarioRow? _selectedInspectorScenario;
    private IReadOnlyList<ChartCandle> _signalCandles = [];
    private IReadOnlyList<ChartCandle> _marketCandles = [];
    private bool _showChartZones = true;
    private bool _showMarketSignals = true;
    private int _signalChartResetRevision;
    private int _marketChartResetRevision;
    private long _signalChartRequestId;
    private long _marketChartRequestId;

    public AsyncCommand ResetSignalChartCommand { get; private set; } = null!;
    public AsyncCommand ResetMarketChartCommand { get; private set; } = null!;

    public SignalChartSnapshot SignalChart
    {
        get => _signalChart;
        private set => Set(ref _signalChart, value);
    }

    public SignalChartSnapshot MarketChart
    {
        get => _marketChart;
        private set => Set(ref _marketChart, value);
    }

    public SignalInspectorScenarioRow? SelectedInspectorScenario
    {
        get => _selectedInspectorScenario;
        set
        {
            if (_applyingSignalRows || !Set(ref _selectedInspectorScenario, value)) return;
            RebuildSignalChartOverlayOnly();
            Raise(nameof(SignalInspector));
            Raise(nameof(SignalInspectorText));
            Raise(nameof(SignalInspectorDetailsText));
            Raise(nameof(SelectedExitSummary));
            Raise(nameof(SelectedPolicyTarget));
        }
    }

    public bool ShowChartZones
    {
        get => _showChartZones;
        set => Set(ref _showChartZones, value);
    }

    public bool ShowMarketSignals
    {
        get => _showMarketSignals;
        set
        {
            if (Set(ref _showMarketSignals, value))
            {
                RebuildMarketChartSnapshot();
            }
        }
    }

    public int SignalChartResetRevision
    {
        get => _signalChartResetRevision;
        private set => Set(ref _signalChartResetRevision, value);
    }

    public int MarketChartResetRevision
    {
        get => _marketChartResetRevision;
        private set => Set(ref _marketChartResetRevision, value);
    }

    private void InitializeChartCommands()
    {
        ResetSignalChartCommand = new(() =>
        {
            SignalChartResetRevision++;
            return Task.CompletedTask;
        }, () => SignalChart.Candles.Count > 0, ShowCommandError);
        ResetMarketChartCommand = new(() =>
        {
            MarketChartResetRevision++;
            return Task.CompletedTask;
        }, () => MarketChart.Candles.Count > 0, ShowCommandError);
    }

    private void RebuildSignalChartOverlayOnly()
    {
        if (SelectedSignal is not { } row || _signalCandles.Count == 0) return;
        ChartSignalOverlay? overlay = BuildSignalOverlay(row, _selectedInspectorScenario, _journal, _preferredPolicy);
        string subtitle = FormatSignalSubtitle(row, overlay);
        SignalChart = new SignalChartSnapshot(
            row.Symbol,
            row.Timeframe,
            subtitle,
            _signalCandles,
            overlay,
            [],
            overlay?.EntryUtc ?? overlay?.DecisionUtc ?? row.DecisionAt);
        ResetSignalChartCommand.Notify();
    }

    private void RebuildMarketChartSnapshot()
    {
        if (_marketCandles.Count == 0) return;
        ChartMarker[] markers = _showMarketSignals
            ? Signals
                .Where(s => s.Symbol == SelectedSymbol && s.DecisionAt.HasValue)
                .Select(s => new ChartMarker(
                    s.DecisionAt!.Value,
                    ParseDecimal(s.SignalPrice) ?? 0m,
                    s.Direction.Equals("Long", StringComparison.OrdinalIgnoreCase),
                    s.Family))
                .ToArray()
            : [];
        string subtitle = $"{SelectedSymbol} · {SelectedTimeframe} · {_marketCandles.Count} свечей"
            + (markers.Length > 0 ? $" · сигналов: {markers.Length}" : string.Empty);
        MarketChart = new SignalChartSnapshot(
            SelectedSymbol,
            SelectedTimeframe,
            subtitle,
            _marketCandles,
            null,
            markers,
            null);
        ResetMarketChartCommand.Notify();
    }

    private async Task LoadSignalChartAsync(SignalRow? row)
    {
        if (_candleStore is null) return;
        long requestId = Interlocked.Increment(ref _signalChartRequestId);
        if (row is null)
        {
            _signalCandles = [];
            await _dispatch(() =>
            {
                if (requestId != Interlocked.Read(ref _signalChartRequestId)) return;
                SignalChart = SignalChartSnapshot.Empty("Выберите сигнал в таблице — график покажет свечи, Entry, SL и TP.");
                ResetSignalChartCommand.Notify();
            }).ConfigureAwait(false);
            return;
        }

        string symbol = row.Symbol;
        string timeframe = string.IsNullOrWhiteSpace(row.Timeframe) ? "1h" : row.Timeframe;
        DesktopScope scope = Selection.Scope;
        FourHourBook? fourHour = _journal.FourHour;

        try
        {
            IReadOnlyList<ChartCandle> candles = await _candleStore
                .ReadCandlesAsync(scope, symbol, timeframe, fourHour, _lifetime.Token)
                .ConfigureAwait(false);

            await _dispatch(() =>
            {
                if (requestId != Interlocked.Read(ref _signalChartRequestId)) return;
                if (SelectedSignal?.SignalId != row.SignalId) return;
                _signalCandles = candles;
                if (candles.Count == 0)
                {
                    SignalChart = SignalChartSnapshot.Empty($"Локальные свечи {symbol} {timeframe} пока недоступны.");
                }
                else
                {
                    ChartSignalOverlay? overlay = BuildSignalOverlay(row, _selectedInspectorScenario, _journal, _preferredPolicy);
                    SignalChart = new SignalChartSnapshot(
                        symbol,
                        timeframe,
                        FormatSignalSubtitle(row, overlay),
                        candles,
                        overlay,
                        [],
                        overlay?.EntryUtc ?? overlay?.DecisionUtc ?? row.DecisionAt);
                }

                ResetSignalChartCommand.Notify();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsReadFailure(error))
        {
            await _dispatch(() =>
            {
                if (requestId != Interlocked.Read(ref _signalChartRequestId)) return;
                SignalChart = SignalChartSnapshot.Empty($"Не удалось загрузить свечи {symbol} {timeframe}.");
                ResetSignalChartCommand.Notify();
            }).ConfigureAwait(false);
        }
    }

    private async Task LoadMarketChartAsync()
    {
        if (_candleStore is null) return;
        long requestId = Interlocked.Increment(ref _marketChartRequestId);
        DesktopSelection sel = Selection;
        FourHourBook? fourHour = _journal.FourHour;
        try
        {
            IReadOnlyList<ChartCandle> candles = await _candleStore
                .ReadCandlesAsync(sel.Scope, sel.Symbol, sel.Timeframe, fourHour, _lifetime.Token)
                .ConfigureAwait(false);

            await _dispatch(() =>
            {
                if (requestId != Interlocked.Read(ref _marketChartRequestId)) return;
                if (Selection != sel) return;
                _marketCandles = candles;
                if (candles.Count == 0)
                {
                    MarketChart = SignalChartSnapshot.Empty($"Локальные свечи {sel.Symbol} {sel.Timeframe} пока недоступны.");
                    ResetMarketChartCommand.Notify();
                }
                else
                {
                    RebuildMarketChartSnapshot();
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsReadFailure(error))
        {
            await _dispatch(() =>
            {
                if (requestId != Interlocked.Read(ref _marketChartRequestId)) return;
                MarketChart = SignalChartSnapshot.Empty($"Не удалось загрузить свечи {sel.Symbol} {sel.Timeframe}.");
                ResetMarketChartCommand.Notify();
            }).ConfigureAwait(false);
        }
    }

    internal static ChartSignalOverlay? BuildSignalOverlay(
        SignalRow row,
        SignalInspectorScenarioRow? selectedScenario,
        DesktopJournalState journal,
        string? preferredPolicy = null)
    {
        if (row.IsCandidate)
        {
            DateTimeOffset decision = row.DecisionAt ?? row.AvailableAt ?? DateTimeOffset.UtcNow;
            return new ChartSignalOverlay(
                row.SignalId,
                row.Symbol,
                row.Timeframe,
                $"Кандидат · {row.Variant}",
                row.Direction,
                row.State,
                decision,
                null,
                null,
                ParseDecimal(row.SignalPrice),
                ParseDecimal(row.Stop),
                ParseDecimal(row.Stop),
                null,
                null,
                null,
                null,
                null,
                row.Variant,
                row.Reason,
                []);
        }

        if (row.VariantTrade is { } vt)
        {
            if (selectedScenario is not null
                && !StringComparer.Ordinal.Equals(selectedScenario.Policy, vt.ExitPolicy)
                && vt.ExitAlternatives.FirstOrDefault(a => StringComparer.Ordinal.Equals(a.Model, selectedScenario.Policy)) is { } alt)
            {
                return new ChartSignalOverlay(
                    vt.SignalId,
                    vt.Symbol,
                    vt.Timeframe,
                    $"{vt.Family} / {vt.Variant}",
                    vt.Side,
                    alt.Status,
                    vt.DecisionUtc,
                    alt.EnteredAt,
                    alt.Entry,
                    vt.EntryPrice,
                    alt.InitialStop,
                    alt.InitialStop,
                    alt.Target,
                    null,
                    alt.ExitedAt,
                    alt.ExitPrice,
                    alt.NetPercent,
                    alt.Model,
                    alt.Reason,
                    []);
            }

            ChartStopStep[] steps = vt.Stops
                .OrderBy(static s => s.AtUtc)
                .Select(static s => new ChartStopStep(s.AtUtc, s.Price))
                .ToArray();
            return new ChartSignalOverlay(
                vt.SignalId,
                vt.Symbol,
                vt.Timeframe,
                $"{vt.Family} / {vt.Variant}",
                vt.Side,
                vt.State,
                vt.DecisionUtc,
                vt.EntryUtc,
                vt.EntryUtc.HasValue ? vt.EntryPrice : null,
                vt.EntryPrice,
                vt.InitialStop,
                vt.CurrentStop,
                vt.Target,
                null,
                vt.ExitUtc,
                vt.State == "Closed" ? vt.ExitPrice : null,
                vt.State == "Closed" ? vt.NetPercent : null,
                vt.ExitPolicy,
                vt.Reason,
                steps);
        }

        if (row.FourHour is { } fh)
        {
            FourHourSeries? stream = journal.FourHour?.Streams.FirstOrDefault(s => s.Symbol == row.Symbol);
            FourHourSignal saved = fh;
            if (stream is not null && journal.FourHour is { } book)
            {
                DateTimeOffset cut = book.UpdatedUtc;
                saved = FourHourJournalProjection.VisibleSignals(stream, cut)
                    .FirstOrDefault(s => s.SignalId == row.SignalId) ?? fh;
            }

            if (selectedScenario is not null
                && !StringComparer.Ordinal.Equals(selectedScenario.Policy, "Динамический SL")
                && stream is not null
                && journal.FourHour is { } fhBook)
            {
                FourHourExitAlternative? alt = FourHourJournalProjection
                    .VisibleAlternatives(stream, fhBook.UpdatedUtc, saved)
                    .FirstOrDefault(a => StringComparer.Ordinal.Equals(a.Model, selectedScenario.Policy));
                if (alt is not null)
                {
                    return new ChartSignalOverlay(
                        saved.SignalId,
                        saved.Symbol,
                        "4h",
                        saved.Strategy,
                        saved.Side,
                        alt.Status,
                        saved.DecisionUtc,
                        alt.EnteredAt,
                        alt.Entry,
                        saved.Limit,
                        alt.InitialStop,
                        alt.InitialStop,
                        alt.Target,
                        null,
                        alt.ExitedAt,
                        alt.ExitPrice,
                        alt.NetPercent,
                        alt.Model,
                        alt.Reason ?? alt.Status,
                        []);
                }
            }

            ChartStopStep[] steps = saved.Stops
                .OrderBy(static s => s.AtUtc)
                .Select(static s => new ChartStopStep(s.AtUtc, s.Price))
                .ToArray();
            return new ChartSignalOverlay(
                saved.SignalId,
                saved.Symbol,
                "4h",
                saved.Strategy,
                saved.Side,
                saved.State,
                saved.DecisionUtc,
                saved.EntryUtc,
                saved.EntryUtc.HasValue ? saved.Limit : null,
                saved.Limit,
                saved.InitialStop,
                saved.CurrentStop,
                null,
                null,
                saved.ExitUtc,
                saved.State == "Closed" ? saved.ExitPrice : null,
                saved.State == "Closed" ? saved.NetPercent : null,
                "Динамический SL",
                saved.Reason ?? saved.State,
                steps);
        }

        // Core 1h / 30m journal signal — look up directly across all loaded streams.
        DesktopStreamJournal? streamJournal = journal.Streams
            .FirstOrDefault(s => s.Selection.Symbol == row.Symbol && s.Selection.Timeframe == row.Timeframe);
        SignalOnlySignalCard? signal = streamJournal?.View.Signals.FirstOrDefault(s => s.SignalId == row.SignalId);
        if (streamJournal is not null && signal is not null
            && DateTimeOffset.TryParse(signal.DecisionAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset decisionUtc))
        {
            SignalScenarioEvent[] events = streamJournal.Snapshot.ScenarioEvents
                .Where(e => e.SignalId == row.SignalId)
                .OrderBy(e => e.AvailabilityTime.Value)
                .ThenBy(e => e.StableSequence)
                .ToArray();

            SignalExitScenarioData[] scenarios = events
                .Where(e => e.ExitScenario is not null)
                .Select(e => e.ExitScenario!)
                .Concat(streamJournal.View.ExitScenarios.Select(x => x.Data).Where(x => x.SignalId == row.SignalId))
                .OrderBy(x => x.AvailabilityTime.Value)
                .ThenBy(x => x.StableSequence)
                .ToArray();

            SignalExitScenarioData? chosen = null;
            if (selectedScenario is not null)
            {
                chosen = scenarios
                    .Where(s => StringComparer.Ordinal.Equals(s.PolicyKey, selectedScenario.Policy))
                    .LastOrDefault();
            }

            SignalExitScenarioData[] distinctScenarios = scenarios
                .GroupBy(s => s.ScenarioId, StringComparer.Ordinal)
                .Select(g => g.Last())
                .ToArray();
            if (chosen is null && distinctScenarios.Length > 0)
            {
                string? defaultPolicy = ExitPresentation.SelectPolicy(
                    distinctScenarios.Select(static s => s.PolicyKey), preferredPolicy);
                chosen = defaultPolicy is null
                    ? distinctScenarios[0]
                    : distinctScenarios.FirstOrDefault(s => StringComparer.Ordinal.Equals(s.PolicyKey, defaultPolicy))
                        ?? distinctScenarios[0];
            }

            string policyLabel = chosen?.PolicyKey ?? "Базовый сигнал";
            List<ChartStopStep> dedupedStops = [];
            if (chosen is not null)
            {
                decimal? lastStopPrice = null;
                foreach (SignalScenarioEvent e in events)
                {
                    if (e.ExitScenario is { CurrentStop: { } stopPrice } es && es.ScenarioId == chosen.ScenarioId
                        && lastStopPrice != stopPrice)
                    {
                        dedupedStops.Add(new ChartStopStep(e.AvailabilityTime.Value, stopPrice));
                        lastStopPrice = stopPrice;
                    }
                }
            }

            ChartStopStep[] stopSteps = [.. dedupedStops];

            decimal? entryPrice = chosen is not null && ExitPresentation.HasModeledEntry(chosen)
                ? chosen.Entry
                : ExitPresentation.CommonEntry(scenarios);
            decimal? initialStop = chosen?.InitialStop ?? signal.PriceLevels.StopLoss;
            decimal? currentStop = chosen?.CurrentStop ?? initialStop;
            decimal? tp1 = chosen?.Target ?? signal.PriceLevels.TakeProfit1;
            decimal? tp2 = chosen is null ? signal.PriceLevels.TakeProfit2
                : (signal.PriceLevels.TakeProfit2 is { } rawTp2 && rawTp2 != tp1 ? rawTp2 : null);
            DateTimeOffset? entryUtc = chosen?.EnteredAt?.Value
                ?? scenarios.FirstOrDefault(ExitPresentation.HasModeledEntry)?.EnteredAt?.Value;
            DateTimeOffset? exitUtc = chosen is not null && ExitPresentation.Realized(chosen)
                ? chosen.ExitedAt?.Value ?? chosen.UpdatedAt.Value : null;
            decimal? exitPrice = chosen is not null ? ExitPresentation.Exit(chosen) : null;
            decimal? netPercent = chosen is not null && ExitPresentation.Realized(chosen) ? chosen.NetBasePercent : null;

            return new ChartSignalOverlay(
                signal.SignalId,
                signal.Instrument,
                signal.SetupTimeframe,
                TerminalPresentation.Family(signal.Family),
                signal.Direction,
                chosen?.State.ToString() ?? row.State,
                decisionUtc,
                entryUtc,
                entryPrice,
                signal.ReferencePrice.Price,
                initialStop,
                currentStop,
                tp1,
                tp2,
                exitUtc,
                exitPrice,
                netPercent,
                policyLabel,
                chosen?.TerminalReason ?? row.Reason,
                stopSteps);
        }

        // Fallback from SignalRow string fields if stream snapshot is still loading.
        return row.DecisionAt is { } fallbackDecision
            ? new ChartSignalOverlay(
                row.SignalId,
                row.Symbol,
                row.Timeframe,
                row.Family,
                row.Direction,
                row.State,
                fallbackDecision,
                null,
                ParseDecimal(row.DisplayEntry),
                ParseDecimal(row.SignalPrice),
                ParseDecimal(row.DisplayStop),
                ParseDecimal(row.DisplayStop),
                ParseDecimal(row.DisplayTarget),
                null,
                null,
                null,
                null,
                row.Variant,
                row.Reason,
                [])
            : null;
    }

    private static string FormatSignalSubtitle(SignalRow row, ChartSignalOverlay? overlay)
    {
        if (overlay is null) return $"{row.Symbol} · {row.Timeframe} · {row.Family}";
        string side = overlay.Side.ToUpperInvariant();
        string entry = overlay.EntryPrice is { } e ? e.ToString("0.#####", CultureInfo.InvariantCulture) : "—";
        string sl = overlay.InitialStop is { } s ? s.ToString("0.#####", CultureInfo.InvariantCulture) : "—";
        string tp = overlay.Tp1 is { } t ? t.ToString("0.#####", CultureInfo.InvariantCulture) : "—";
        return $"{row.Symbol} · {row.Timeframe} · {side} · {overlay.PolicyLabel} · Entry {entry} / SL {sl} / TP {tp} · {overlay.State}";
    }

    private static decimal? ParseDecimal(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text is DisplayText.Unknown or "—") return null;
        return decimal.TryParse(text.Replace("%", string.Empty, StringComparison.Ordinal).Trim(),
            NumberStyles.Any, CultureInfo.InvariantCulture, out decimal value)
            ? value
            : null;
    }
}
