# ADR-013 — Local analytical Desktop

## Context

The owner requests a .NET 10 Avalonia/MVVM analytical terminal, not execution or
another strategy engine. The protected 48-hour PID 1128 experiment must remain
unchanged. Native OHLCV, snapshots, staged entry reasons, Bober points and
independent exit lifecycle/economics already exist in local SQLite. The later
freshness audit found that runtime had self-stopped; Desktop must distinguish
this from its independently connected display feed. Missing numeric history
must not be invented or independently calculated by the renderer.

## Decision

- Add `TradingBot.Desktop` and its own deterministic tests. Core and Infrastructure
  supply analytical contracts. The live-data correction additionally permits
  the existing Binance **public** adapter for visualization only, never App,
  Backtesting, private APIs or execution. Infrastructure still references Core only.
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
- A separate public WebSocket connection supplies display-only last-trade prices
  and forming 30m/1h candles for all five symbols. It has its own cancellation,
  bounded reconnect backoff, silence/latency state and explicit reconnect command.
  HTTP 451 blocks without retry. It never writes a ledger, snapshot or outbox,
  never starts a runtime and cannot provide Core signal input. Desktop polls
  this in-memory view at 250 ms; a lightweight price/volume layer refresh does
  not rebuild closed indicator plots. Closing Desktop stops only this channel.
- Reconstruct the full closed indicator trace from original accepted native
  receipts, their real availability/sequence cut and the exact frozen profile.
  Infrastructure invokes the same Core profile factory, Bober series, segmented
  exit series and market-structure timeline used by runtime. These are shared
  calculations, not a second decision engine or formulas in the renderer.
  Original journal points override reconstructed points. Reconstructed warmup
  history is visualization, not proof it was available at historical candle time;
  real gaps still rewarm/retain Unknown. No analytical journal is backfilled.
- Read all ten stream journals independently of chart selection. Group global
  signals by Signal ID, expose duplicate/inconsistent bindings and join entry
  outbox IDs and payload hashes with existing read-only delivery acknowledgements.
  Optional symbol/TF/strategy/status filters affect only the journal table.
  Changing source scope clears previous-scope data; changing chart does not.
- Keep native checkpoint, journal input, analytical snapshot, quarantine and
  process identity visible separately. The protected runtime fix clamps only
  effective exit-projection availability to the close and prior checkpoint;
  original receive/availability clocks remain in the native ledger. No Core
  invariant or strategy threshold is weakened. Deploying that fix requires a
  separately agreed process switch, never an implicit Desktop restart.
- The independent Desktop history service loads the latest 30 days and older
  pages using the existing Binance REST adapter and an isolated SQLite cache.
  Deduplicate venue/symbol/TF/open time; repair actual missing closed bars without
  interpolation. Preserve absolute-time viewport on prepend. Keep only one
  selected 10,000-bar chart window plus up to 600 warmup bars. Page size is 499,
  at most 12 REST requests per refresh with one-second spacing; HTTP 451 blocks
  without retry and 429 honors cooldown. Cancellation invalidates old selections.
- Bound the cache to 100,000 global/20,000 per-stream rows with LRU eviction and
  a 128 MiB SQLite main-database cap on every connection. It is not a research
  dataset or signal journal. Its own WAL/checkpoints and retrieval provenance
  cannot mutate the protected experiment. The frozen profile's approved history
  seed bounds every request/read, including warmup and left paging.
- Visual backfill invokes the same Core indicator implementations with modeled
  close-time availability and ordered bars; it is retrospective visualization,
  not historical point-in-time evidence. Original journal points override it.
  No strategy evaluator, historical alert generation or outbox writer is created.
  Gaps and unavailable pre-seed warmup remain Unknown.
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
terminal draws only one selected five-panel chart over the bounded paged history.
Actual rendering/resource evidence belongs in HANDOFF, not an assumed library
benchmark. MIT notices ship with the app.

Primary sources checked:
- https://raw.githubusercontent.com/ScottPlot/ScottPlot/main/LICENSE
- https://api.nuget.org/v3-flatcontainer/scottplot.avalonia/5.1.59/scottplot.avalonia.nuspec
- https://scottplot.net/quickstart/avalonia/
- https://scottplot.net/faq/shared-axes/
- https://scottplot.net/cookbook/5/Crosshair/
- https://api.nuget.org/v3-flatcontainer/avalonia/12.2.1/avalonia.nuspec
- https://api.nuget.org/v3-flatcontainer/avalonia.controls.datagrid/12.1.2/avalonia.controls.datagrid.nuspec

## Alternatives considered

An isolated **working** `tools/TradingBot.ChartProbe` compares the existing chart
with **KLineChart 10.1.1** and **TradingView Lightweight Charts 5.3.0**, both
Apache-2.0. **Avalonia.Controls.WebView 12.1.2** is MIT; on this host it uses the
installed WebView2 runtime with an isolated private profile, no OS SSO and no
external navigation. Local pinned scripts, license/NOTICE files and verified
npm SHA-512 integrity ship with the probe; no CDN or ChartsGG private API is used.
The bridge maps already-computed Core values, never JavaScript indicators.

On the same 1,440 real BTC 30m bars, KLineChart rendered candle overlays and five
data panels, crosshair, native horizontal drawing and a 137-bar left page down to
the approved seed. It supports draggable panels and native drawing tools.
Lightweight Charts supplies candles, linked resizable panes and custom series,
but no built-in drawing toolkit. The existing renderer retains all application
layers, live forming candles and signal/evidence interaction without a WebView.

| Component | License | Local timing | Process-tree working-set sum |
|---|---|---|---|
| ScottPlot 5.1.59 | MIT | composition 47 ms; mean of 20 warm 1280×800 rasters 42.66 ms | 432 MiB, 2 processes |
| KLineChart 10.1.1 + WebView2 | Apache-2.0 + MIT host | JS scheduling 100.5 ms; two-frame readiness 154.5 ms | 745 MiB, 8 processes |
| Lightweight Charts 5.3.0 + WebView2 | Apache-2.0 + MIT host | JS scheduling 23.1 ms; two-frame readiness 226.2 ms | 783 MiB, 8 processes |

These are different timing metrics, not a comparative FPS benchmark; working-set
sums can count shared pages more than once. KLineChart's financial interaction
advantage is real, but a net replacement advantage is **not established** on this
machine: six extra WebView processes and substantially higher working set, with
no demonstrated end-to-end speed improvement. **Keep ScottPlot in the main app**;
the WebView dependency remains isolated to the comparison tool, outside the
default solution. Do not rewrite the terminal or the analytical engine.

Run the probe independently of the analytical runtime:

```powershell
& $dotnet restore tools/TradingBot.ChartProbe/TradingBot.ChartProbe.csproj --locked-mode
& $dotnet build tools/TradingBot.ChartProbe/TradingBot.ChartProbe.csproj -c Release --no-restore --warnaserror
$probe = 'tools/TradingBot.ChartProbe/bin/Release/net10.0/TradingBot.ChartProbe.dll'
& $dotnet $probe audit
& $dotnet $probe kline       # or lightweight / scottplot
```

Additional primary sources checked:
- https://chartsgg.com/licenses
- https://github.com/klinecharts/KLineChart
- https://klinecharts.com/en-US/guide/data-integration
- https://registry.npmjs.org/klinecharts/10.1.1
- https://registry.npmjs.org/lightweight-charts/5.3.0
- https://github.com/tradingview/lightweight-charts
- https://docs.avaloniaui.net/controls/web/nativewebview
- https://api.nuget.org/v3-flatcontainer/avalonia.controls.webview/12.1.2/avalonia.controls.webview.nuspec
- https://github.com/AvaloniaUI/Avalonia.Controls.WebView/tree/3df9183123403dfb0d079f876bed03f8c8c78353

## Consequences

Layer controls change visibility only. KEMAD/MTR/ATR-MTR remain diagnostic;
OBV/DI and confirmed Pivot SuperTrend are alternative-exit evidence, not new
entry vetoes. Reconstructed indicator history is explicitly distinguished from
original journal evidence; unavailable values stay gaps/Unknown and coverage is
reported beside the selected snapshot. Signals and exit policies
retain separate denominators and Base/Elevated/Stress results; their returns are
never pooled into an account curve. The events view is bounded to the latest
500 committed records; complete evidence remains in the unchanged journal.

No strategy/parameter/research/OOS/execution/Demo/VPS change or remote push is
part of this decision. The canonical source specification remains byte-preserved.
