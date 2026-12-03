# ADR-013 — Local analytical Desktop

## Context

The owner requests a .NET 10 Avalonia/MVVM analytical terminal, not execution or
another strategy engine. The existing 48-hour PID 1128 experiment must remain
running and unchanged. Native OHLCV, snapshots, staged entry reasons, Bober
points and independent exit lifecycle/economics already exist in local SQLite.
Only the last calculated feature point of each captured close is persisted in
the journal; a saved SVG can contain a longer indicator warmup trace. Missing
numeric history must not be reconstructed in Desktop or presented as zero.

## Decision

- Add `TradingBot.Desktop` and its own deterministic tests. Desktop references
  Core and Infrastructure only, never App, Backtesting, Exchange or execution.
  Core remains BCL-only; Infrastructure still references Core only.
- Move the existing `SignalOnlyJournalRenderer` and its unchanged read-model
  projection to Infrastructure, expose its view, and reuse it from both the CLI
  and Desktop. Do not copy economic grouping, lifecycle or strategy algorithms.
  This source change is not published into the running experiment directory.
- Open existing journals/native ledgers through their existing **ReadOnly** APIs,
  short deferred read transactions and one-second SQLite busy budgets. Match
  candles and saved values by source event ID, event/availability cuts and stable
  sequence. Preserve originally accepted revisions and explicit missing values.
- Refresh off the UI thread every five seconds, cache by immutable commit hash,
  serialize refreshes and discard results from obsolete instrument/TF/scope
  selections. Reuse unchanged frames; preserve manual horizontal viewport on
  refresh/layer changes. Cancelling/closing the window cancels readers only.
- The default experiment attachment permits **Status only**. Mutation is rejected
  independently by the view-model, C# launcher client and PowerShell bridge.
  Local Start/Stop uses the existing Windows/profile launcher in a separately
  owned `artifacts/trendbot-desktop-local/` workspace with byte-copied frozen
  configuration and isolated journals. Its receipt disables Telegram; inherited
  Telegram/credential-directory variables are removed. A deliberate local start
  prepares a 48-hour public-only session; restart retains its deadline until
  expiry. A subsequent explicit start after expiry records a new local receipt.
  Native journal/profile locks and existing process identity checks prevent
  duplicate writers. No private credentials or VPS are required.
- Show process identity, closed-data age and last observed WebSocket input as
  distinct facts. Persisted state is not a heartbeat; current transport state is
  **Unknown** without fresh transport evidence. Regime Unknown is not repaired by
  inventing thresholds. Entry/SL/TP and exits are modeled references, not fills.

## Chart library and license

Use **ScottPlot.Avalonia 5.1.59**, **Avalonia 12.2.1** and the separately versioned
**Avalonia.Controls.DataGrid 12.1.2**. Their official package metadata specifies
MIT. ScottPlot's pinned source supplies native candlesticks, arbitrary overlays,
linked multiplots, crosshairs, pan and wheel zoom using Skia rendering. Its
candlestick renderer skips offscreen candles and narrow candle bodies. The
terminal bounds the visible source window to 240 real closed candles and draws
only one selected five-panel chart. Actual rendering/resource evidence belongs
in HANDOFF, not an assumed library benchmark. MIT notices ship with the app.

Primary sources checked:
- https://raw.githubusercontent.com/ScottPlot/ScottPlot/main/LICENSE
- https://api.nuget.org/v3-flatcontainer/scottplot.avalonia/5.1.59/scottplot.avalonia.nuspec
- https://scottplot.net/quickstart/avalonia/
- https://scottplot.net/faq/shared-axes/
- https://scottplot.net/cookbook/5/Crosshair/
- https://api.nuget.org/v3-flatcontainer/avalonia/12.2.1/avalonia.nuspec
- https://api.nuget.org/v3-flatcontainer/avalonia.controls.datagrid/12.1.2/avalonia.controls.datagrid.nuspec

## Alternatives considered

An embedded browser/chart would add WebView deployment and a JavaScript bridge
without improving the existing .NET evidence boundary. A custom canvas would
require new axis, hit-testing, pan/zoom and synchronization code. Neither is
needed for this terminal. ScottPlot supplies these presentation capabilities
without a subscription or new analytical implementation.

## Consequences

Layer controls change visibility only. KEMAD/MTR/ATR-MTR remain diagnostic;
OBV/DI and confirmed Pivot SuperTrend are alternative-exit evidence, not new
entry vetoes. Historical numeric feature gaps stay visible as gaps/Unknown;
coverage is reported beside the selected snapshot. Signals and exit policies
retain separate denominators and Base/Elevated/Stress results; their returns are
never pooled into an account curve. The events view is bounded to the latest
500 committed records; complete evidence remains in the unchanged journal.

No strategy/parameter/research/OOS/execution/Demo/VPS change or remote push is
part of this decision. The canonical source specification remains byte-preserved.
