# TradingBot

Public-only Binance USD-M signal research in a .NET 10 modular monolith. The
scanner can evaluate closed 5m/15m, 15m/1h, 30m/1h and 1h/4h setup/context
profiles, commits signals locally, and can deliver them to Telegram. It does
not place orders. The supplied profiles are exploratory: profitability and
statistical validation are unknown.

## Local analytical Desktop

The .NET 10 Avalonia/MVVM terminal reads staged entry reasons and independent
exit scenarios from the existing analytical journal. A separate public Binance
WebSocket supplies current last-trade prices and forming candles; these never
enter signal analytics. The chart loads the last 30 days through the existing
public REST adapter and an isolated SQLite cache; Core supplies indicator history,
not UI formulas. Original journal points and decisions remain authoritative.
The protected experiment stays read-only; Start/Stop are disabled there.
Separate local mode uses the existing launcher without Telegram or private
exchange credentials. Closing Desktop stops its readers, not the runtime.

```powershell
$dotnet = Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'
& $dotnet restore TradingBot.slnx --locked-mode
& $dotnet publish src/TradingBot.Desktop/TradingBot.Desktop.csproj -c Release --no-restore -o artifacts/trendbot-desktop-app
pwsh -NoProfile -File tools/trendbot-desktop.ps1 -Action InstallShortcut
pwsh -NoProfile -File tools/trendbot-desktop.ps1
```

Use the **TrendBot Desktop** shortcut, choose an instrument and 30m/1h, then use
the wheel to zoom, drag to pan, and hover for a synchronized crosshair. Amber
LIVE candles and the current-price guide are visualization only. Indicator
panels use closed Core values; strategy reasons, HTF and signal levels retain
their original journal cut. Layer switches cannot change admission. **Старше**
or panning to the left edge loads earlier pages without moving the viewport;
**К рынку** restores the latest 30 days. History is capped at 10,000 visible
bars, with up to 600 warmup bars, 499-bar REST pages, a 12-request refresh budget
and one-second request spacing. The cache is separate from research datasets:
`artifacts/trendbot-desktop-cache/market-history.sqlite` (100,000 rows globally,
20,000 per stream, 128 MiB database cap). The profile's approved history seed
is a hard access floor, including warmup; earlier protected data is never read.
Insufficient warmup/gaps remain Unknown.

**Все сигналы** shows all instruments independently of the selected chart, with
optional symbol/TF/strategy/status filters and entry-delivery acknowledgements.
**Потоки** separates native intake, journal input, analytical snapshot and
quarantine state. A connected display WS is **not** evidence of working signal
analytics. **WS заново** reconnects only Desktop's public connection.

A stopped analytical runtime is not repaired by fresh chart data. Recovery
requires explicit authorization and the existing launcher over preserved state;
Desktop's protected attachment never starts or stops that runtime.
See [ADR-013](docs/decisions/ADR-013-local-analytical-desktop.md) for the measured
chart-library decision and isolated prototype commands, and [HANDOFF](HANDOFF.md)
for current evidence. All results remain **EXPERIMENTAL — EDGE NOT CONFIRMED**.

## Start the public signal bot

From the repository root in PowerShell, with the pinned .NET SDK installed:

```powershell
$dotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
& $dotnet restore .\src\TradingBot.App\TradingBot.App.csproj --locked-mode
if ($LASTEXITCODE -ne 0) { throw "Restore failed." }
& $dotnet build .\src\TradingBot.App\TradingBot.App.csproj -c Release --no-restore --warnaserror
if ($LASTEXITCODE -ne 0) { throw "Build failed." }
New-Item -ItemType Directory -Force .\artifacts\signal-only-public | Out-Null
$app = ".\src\TradingBot.App\bin\Release\net10.0\TradingBot.App.dll"
& $dotnet $app signal-only --config .\signal-only.public.example.json
```

Run only one process against those state files. `public-stream-receiving`
means a public stream update was received, not that a signal was generated.
Closed candles and real committed signals appear in the console. In another
terminal, inspect the journal without publishing:

```powershell
$dotnet = Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"
$app = ".\src\TradingBot.App\bin\Release\net10.0\TradingBot.App.dll"
& $dotnet $app signal-only render --journal .\artifacts\signal-only-public\signal-journal.sqlite --symbol BTCUSDT --format console
```

Telegram is optional and explicitly enabled; see the
[operating instructions](docs/architecture/operations.md#public-signal-bot).
No OOS comparison is required to run this public research path. The process is
unbounded and has no installed supervisor or automatic startup; observe its
diagnostics, preserve its state files, and restart it if it exits.

The 12-symbol multi-timeframe profile is
[`signal-only.multitimeframe.example.json`](signal-only.multitimeframe.example.json):
it combines Lane A candidates with public Lane B/C evidence and vetoes for
each profile. After the build above, start it **instead of** the BTC-only
example, and stop any older process using the same state files first:

```powershell
New-Item -ItemType Directory -Force .\artifacts\signal-only-12 | Out-Null
& $dotnet $app signal-only --config .\signal-only.multitimeframe.example.json
```

Inspect one pair and setup timeframe without sending messages (`5m`, `15m`,
`30m`, or `1h`); omitting `--timeframe` retains the existing 15m behavior:

```powershell
& $dotnet $app signal-only render --journal .\artifacts\signal-only-12\signal-journal.sqlite --symbol ETHUSDT --format console --timeframe 5m
```

Its state is isolated under `artifacts/signal-only-12/`; do not run two writers
against the same state files. OI and trade-window warmup are required. Missing or
stale B/C evidence blocks that candidate rather than confirming it. The profile
is experimental, not statistically validated; see the [runtime details](docs/architecture/operations.md#p15-m03-t011-public-only-signal-runtime).

The v6 profile enables failed-breakout reclaim, breakout/retest continuation
and three independent Flow-recovery methods on 15m, 30m and 1h. A separate
compression/expansion hypothesis runs on 30m and 1h. The existing Boundary and
Center families remain enabled on all four timeframes. Each family has an
explicit timeframe array in `researchStrategies`; an empty array disables it.
These are research signals, not validated trading strategies.

New v6 signals include indicative SL, TP1 and TP2 derived from the closed-bar
reference and ATR. They are unrounded research levels, not orders or guaranteed
fills; older signals and unavailable inputs show `Unknown`. The per-family
parameters and formulas are in the [runtime details](docs/architecture/operations.md#p15-m03-t011-public-only-signal-runtime).

Each new signal can include a UTC-session VWAP, a POC for the observed
one-minute trade window, and the latest observed Binance liquidation snapshot.
They are context only, not extra entry filters. The liquidation stream is
sampled and a missing snapshot does not mean there were no liquidations.

The 25-symbol Flow research configuration is
[`signal-only.flow-25.example.json`](signal-only.flow-25.example.json): ATR on
15m/30m and Stochastic on 15m. Its 1h candles remain higher-timeframe context,
not a separate Flow setup. It uses risk-scaled research levels and separate
state files. Running it alongside an overlapping scanner can duplicate alerts.
The parameters are exploratory, not evidence of profitability.

The research kit runs that Flow profile and both Donchian profiles as three
independent foreground processes. After the Release build above, run one command
in each of three separate PowerShell terminals:

```powershell
& .\tools\run-research-profile.ps1 -Profile flow -DotnetPath $dotnet
```

```powershell
& .\tools\run-research-profile.ps1 -Profile donchian-30m -DotnetPath $dotnet
```

```powershell
& .\tools\run-research-profile.ps1 -Profile donchian-1h -DotnetPath $dotnet
```

Define `$dotnet` as in the build example in each terminal, or omit `-DotnetPath`
when `dotnet` is on PATH. These commands do not send Telegram messages by default.
Each profile has its own state directory and launcher lock; the lock does not
protect against direct application launches. Stop a profile with Ctrl+C and make
sure its application process has exited before restarting it. The launcher does
not supervise or restart processes. For opt-in Telegram delivery and operational
limits, see [operations](docs/architecture/operations.md#three-profile-research-kit).

The independent 1h Donchian-flow research profile covers 25 USDT perpetuals
without Lane B/C admission filters. It uses separate state files, models a fixed
13-channel stop and 89-channel target, and does not start automatically. These
are research signals, not protective orders. After the build above:

```powershell
New-Item -ItemType Directory -Force .\artifacts\donchian-flow-25-sl13-tp89 | Out-Null
& $dotnet $app signal-only --config .\signal-only.donchian-flow.example.json
```

For the separate experimental 30m profile on the same symbols:

```powershell
New-Item -ItemType Directory -Force .\artifacts\donchian-flow-30m-25-sl13-tp89 | Out-Null
& $dotnet $app signal-only --config .\signal-only.donchian-flow-30m.example.json
```

The 30m settings reuse the hourly parameters without evidence of profitability
or author-verified equivalence. The two profiles have independent journals.

The profile and its research-only exit assumptions are described in
[operations](docs/architecture/operations.md#hourly-donchian-flow-research-profile).

## Qualified signal research

Baseline profiles above remain versioned controls. The independent structural
revision is isolated; it does not inherit Demo permits or replace active services.
No qualified scenario is a normal result.

```powershell
& $dotnet $app signal-only quality-replay `
  --request .\signal-quality.retrospective.example.json `
  --output .\artifacts\signal-quality-retrospective-new
```

This bounded public-only command verifies official archive checksums, freezes
entry/exit trials and validation/OOS inputs before causal replay, and exports
comparisons plus saved Core-evidence charts. It sends no messages or orders.
Gross OHLC price-reference observations are not net executed PnL; missing
costs, liquidity, venue rules or approved admission remain `UNKNOWN`.
See [research operation and artifacts](docs/architecture/operations.md#frozen-retrospective-research).

The completed seven-window descriptive study covers 432 available cells and
31,369 observations; improvement and net profitability are **not established**.
See [actual comparisons and remaining gates](docs/research/SIGNAL_QUALITY_AUDIT.md#completed-retrospective-results).
Experimental publication/execution remains fail-closed without approved policy/data.

## Quantitative signal-only validation

Stage 3 reuses already-viewed immutable development data without opening a new
confirmation sample or changing the running bot:

```powershell
& $dotnet $app signal-only validation-study --request signal-validation.development.example.json --output artifacts/new-stage-three-development
& $dotnet $app signal-only signal-statistics --request signal-statistics.example.json --output artifacts/new-stage-three-statistics
& $dotnet $app signal-only preflight --envelope signal-only.stage-three-envelope.example.json
```

Use a new output directory for each run. These are descriptive modeled
price-reference results, not verified profitability or permission to publish
qualified signals. The [Stage 3 report](docs/research/SIGNAL_VALIDATION_STAGE_THREE.md)
records checks, data gaps, local shadow RC and actual commands. The
[confirmation protocol](docs/research/SIGNAL_CONFIRMATION_PROTOCOL_DRAFT.md)
is a numerical proposal requiring separate approval, not an active trading policy.

## Bober mathematical research

The optional bounded [Bober research](docs/research/BOBER_SOURCE_AUDIT.md) uses
only the original checksum-bound, already-viewed development cache:

```powershell
& $dotnet $app signal-only bober-study --request bober-development.example.json --output artifacts/new-bober-development
python tools/analyze-stage-three-development.py --study artifacts/new-bober-development --output artifacts/new-development-audit
```

The Python standard-library probe is offline and optional for the .NET bot; its
provenance export also requires the user-supplied local `Bober.txt`. No source
archives, new confirmation, Telegram sends or orders are opened by these commands.
Use fresh output paths. [Completion evidence and unresolved gates](docs/research/STAGE_THREE_COMPLETION_AND_BOBER.md)
separate mathematical tests, descriptive results and operational/statistical readiness.

## Current state

- SDK: .NET 10.0.401, pinned in [`global.json`](global.json); target `net10.0`.
- Research evidence, task status, and remaining gates are in [`HANDOFF.md`](HANDOFF.md) and [`docs/TASKS.md`](docs/TASKS.md).
- Public signal generation, research validation, and private/real-order authorization are separate.
- `graft/` is local service state and is ignored by Git.

## Project map

```text
src/TradingBot.Core              BCL-only shared kernel
src/TradingBot.Exchange.Binance  Binance public and private exchange boundaries
src/TradingBot.Infrastructure    File-backed SQLite journals and persistence
src/TradingBot.Backtesting       Replay and research reporting
src/TradingBot.App               Public signal and other explicit application modes
src/TradingBot.Desktop           Read-only Avalonia MVVM analytics and isolated launcher controls
tools/TradingBot.DataTool        Data-tool entry point
tests/*                           Unit and integration tests
docs/                             Specification, plan, backlog, and decisions
tools/tests/                      Built-in PowerShell validator fixtures
```

## Local checks

Documentation and planning correction checks:

```powershell
pwsh -NoProfile -File tools/tests/validate-docs.Tests.ps1
pwsh -NoProfile -File tools/validate-docs.ps1
Get-FileHash -Algorithm SHA256 docs/sources/FINAL_TECH_SPEC.md
git diff -- docs/sources/FINAL_TECH_SPEC.md
```

Bootstrap product checks remain available when a task changes the scaffold:

```powershell
$dotnet = "$env:USERPROFILE\.dotnet\dotnet.exe"
& $dotnet restore TradingBot.slnx
& $dotnet restore TradingBot.slnx --locked-mode
& $dotnet format TradingBot.slnx --verify-no-changes
& $dotnet build TradingBot.slnx -c Release --warnaserror
& $dotnet test TradingBot.slnx -c Release --no-build
```

Read [`AGENTS.md`](AGENTS.md) and [`HANDOFF.md`](HANDOFF.md) before starting a new task. Remote GitHub CI is configured for Windows and Linux but remains unverified until a remote run exists.
