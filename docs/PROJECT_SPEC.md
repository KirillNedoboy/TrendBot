# TradingBot project specification

This document is the indexed product/system specification for TradingBot. The verbatim supplied technical specification is preserved in [`sources/FINAL_TECH_SPEC.md`](sources/FINAL_TECH_SPEC.md) as an immutable baseline. Explicit user-approved amendments are recorded here with their scope; they do not rewrite the canonical source or waive unrelated gates. Other conflicts remain subject to the canonical baseline and must be recorded here or in an ADR.

## Architecture consolidation registration — 2026-12-22

The owner approves the existing-graph consolidation registered as P15-M09.
The current working copy, including untracked files, is the behavior baseline;
the exact source snapshot remains outside OneDrive. Preserve the four strategy
families and 13 expected variants, actual modes and the 5-vs-20 universes,
existing formulas, TTL/rearm/rounding/HTF/causal rules, BTC as an instrument,
shared History/Replay/Backtesting, warmup and gap repair, and physical archives
and databases.

The Desktop target is six chartless sections: Overview, Market, Signals, Trades,
Stats, and Settings/Diagnostics. Stop chart construction and history-render
loops, including WebView/ScottPlot-only dependencies. Keep the existing
modular-monolith logical boundaries for MarketData, strategy, signal,
model-execution, position/risk, persistence, analytics and Desktop; do not add
nine projects. Merge only proven-equivalent paths. Do not add strategy
parameters, research, scanners, binary options or real orders; retain new
variants as candidates until SL/TP, trailing, time-exit and sizing are approved.
Blocked product tasks/limits remain separate and are not a final-release
blocker, and historical research profiles are never adopted silently.

Deliver a chartless package first, then the full-scope/final package, using the
existing isolated `tools/trendbot-release.ps1` flow. No installed cutover,
process restart or database change follows without separate approval. Keep risk
math separate from fills, preserve event/exchange/receive-availability/stable
sequence causality, retain unknown values as unknown, and do not double-count
scenarios. Delivery must include baseline and after-resource evidence, canonical
docs, the variant matrix, changed files, package paths and rollback details.
Implementation was completed directly by the root agent per owner instruction,
without Luna. Baseline, intermediate/final package evidence, actual variant
readiness, resource limitations, changed files and safe rollback are canonical
in [Desktop consolidation](architecture/desktop-consolidation.md). After package
acceptance, the owner requested cleanup of outdated desktop shortcuts on
2026-12-26. The single current shortcut opens trendbot-clean-final-20261225-061025
through the guarded read-only attachment. The previous shortcuts are archived.
The owner subsequently authorized removal of superseded bot releases and
redundant generated build outputs. Retain the accepted final release, working
data, launcher-bound runtime components and frozen research evidence.
All unrelated task gates remain in force.

The owner additionally authorized physical cleanup on 2026-12-25: remove
obsolete research/report/book/source-mirror and retired chart files from the
project folder with an external recovery archive. Preserve working databases,
raw archives, shared history/replay, active strategy algorithms, configuration
contracts and frozen regression evidence. Desktop shipping code contains no
retired chart/BTC bridge implementation; its display transport is ticker-only.
The historical BTC/chart amendments below describe superseded UI capability,
not an active Desktop feature. Their independent research gates remain intact.

## BTC Desktop auto-markup pilot — 2026-12-15

The owner authorizes P15-M08-T007 for the existing read-only BTC Desktop
History/Replay view and delegates the display-model settings. This supersedes
the old MI-06 authorization blocker, not the separate all-renderer parity gate
or any MI-07+, source-acquisition, holdout, production or signal-use gate.
Use closed eligible local archive bars only. Do not change strategies,
journals, execution, current runtime, or the installed shortcut.

## Four strategies in the local Desktop — 2026-12-15

The owner requests P15-M07-T009 using Astra 6.3. Integrate Prizrak C
1+3+4 and Retest into the existing local application with Donchian Flow
and Compression. Preserve the original journal and its delivery evidence.
Run additional closed-bar research in a local companion to the hourly feed.
Unify the journal, chart selection and separate return and drawdown views
in Desktop. Keep reconstructed history distinct from observed signals.
The scope includes a local Desktop update, no orders or external publication.

## Parallel confirmed breakout observer — 2026-12-15

The owner authorizes P15-M06-T019 to create and start a new independent
local signal-only strategy alongside the existing ones. Compare it on
previously viewed history. Reuse closed bars through a read-only reader
and a separate local journal. Preserve existing running processes,
configurations, strategies, ledgers and controls. No delivery to others,
orders, exchange credentials, automatic execution or promotion.

## Prizrak C exit diagnosis and timeframe study — 2026-12-15

The owner closes P15-M06-T017 as a negative result for practical use.
P15-M06-T018 may diagnose excursions and exit timing in its 530 mask-13
trades and test rule 3 on 4H setups with 1D context using T017 economics.
Keep comparisons offline on previously viewed data. No forward wait,
promotion, live signals, order placement or change to Donchian is authorized.

## Prizrak C 4+5 research — 2026-12-15

The owner authorizes P15-M06-T017 to evaluate daily context, a sideways
market filter, structure and volume confirmation, and different long and
short entry and exit rules. Compare all subsets against unchanged C 4+5
and market-entry C using the existing historical archives and portfolio
economics. All periods are development data. No promotion, live signal,
execution, publication or deployment changes follow.

## Prizrak C comparison on disjoint history — 2026-12-14

The owner authorizes P15-M06-T016 for a separate offline comparison of C,
1+4+5 and 4+5. Freeze direction, passive price and expiry variants before
evaluating periods outside the Jan–Sep 2025 selection history. Use the same
five USD-M markets, 1h/4h signals, common initial stop, execution economics,
historical funding and portfolio limits. Report calendar and regime results.
This is out of sample relative to Prizrak C selection only. It cannot establish
project-wide prospective confirmation or change any promotion, runtime or
trading gate. Preserve all previous outputs and reservations evidence.

## Prizrak C factorial development study — 2026-12-14

P15-M06-T015 authorizes the owner-requested offline evaluation of directional
entry rules, higher-timeframe trend strength, one entry per correction,
adaptive exits and passive limits. Test all subsets on the same previously
viewed 1h/4h history, including unchanged C controls for both exit policies
and all three cost levels. Retain the existing strategy paths, unviewed
holdout, delivery, order and deployment boundaries.

## Prizrak development comparison — 2026-12-14

The owner authorizes P15-M06-T014, an offline experiment with independent
center retest, Flow confirmation and Donchian pullback variants. Use 1h/4h
as the primary pair and compare to unchanged Donchian on previously viewed
development history, with explicit friction, funding and portfolio drawdown.
This grants no runtime, order, deployment or blind holdout access.

## Goals

Build a C#/.NET 10 modular monolith for autonomous, deterministic, multi-lane intraday trading research and eventual execution on Binance USD-M perpetual futures. The system must support one Core decision path for replay, backtest, shadow, paper, limited-live, and production modes, with explicit gates before real orders.

## Market Intelligence planning amendment — 2026-12-06

The owner authorizes **MI-00 only** against
[`TrendBot_Market_Intelligence_Spec.md`](../TrendBot_Market_Intelligence_Spec.md):
local technical audit, ADR, formal backlog/dependencies/acceptance/test planning
and native documentation validation. The current model is explicitly selected
for this request; permanent model roles/providers/authentication stay unchanged.
The [local audit](architecture/market-intelligence.md) supersedes the draft's
outdated Desktop/project-count assumptions, not its product goal.

[ADR-014](decisions/ADR-014-market-intelligence-isolation.md) proposes isolated
History/Forecast modules inside the existing .NET 10 project graph, preserving
BCL-only Core and the existing Signal Engine. P15-M08 registers MI-00…MI-10;
registration does not authorize MI-01+, new Spot/archive access, historical
first views, source-terms assent or any implementation/runtime mutation.
Proposed symbols, macro intervals, horizons, names and UX targets remain design
candidates, not new trading parameters or approved performance thresholds.

Preserve canonical source, prior task states, strategies/parameters, active
experiments, journals, immutable research/OOS/first-view evidence and execution
gates. Keep the existing Desktop renderer unless separate measured evidence
justifies a change. New history must not replace signal inputs or use the
mutable/evictable Desktop cache as research evidence. No new packages, deploy,
push, Telegram send, order operation or protected-process control is in MI-00.
“All history” cannot bypass protected intervals: read/fetch/aggregation/warmup
and forecast continuations require an explicit access policy and separate
authorization before new data use.

### MI-01-only implementation authorization

The subsequent owner request authorizes P15-M08-T002 using the current model:
pure BCL-only History identities, case-sensitive UTC calendar/raw clocks,
immutable revisions/provenance, coverage, causal slices, hourly aggregation
and fail-closed access contracts with synthetic deterministic tests.
Existing signal contracts, strategies, parameters and runtime remain unchanged.
MI-02+ are not authorized. No SQLite/HTTP/import/data access, terms assent,
OOS first view, deployment, Telegram or order operation follows from MI-01.

### MI-02-only implementation authorization

The subsequent owner request authorizes P15-M08-T003 using the current model:
an isolated versioned Infrastructure History SQLite store, exact decimal TEXT,
append-only provenance/revisions, explicit accepted-resolution receipts, bounded
indexed keyset reads, atomic checkpoint/coverage, immutable pinned snapshots,
local export and WAL-aware backup/restore, with temporary synthetic tests.
No new package, project reference, Core/signal change or existing DB migration.
MI-03+ remain unauthorized: no import, HTTP, Desktop/App composition, live data
root selection, source-terms assent, OOS, Telegram, deployment or order operation.

### MI-03-only archive implementation and bounded pilot authorization

The owner authorizes P15-M08-T004 using the current model: prepare full available
BTCUSDT Spot and USD-M Perpetual native 1h/1d archive import, reusing MI-01/02.
Full available history is an implementation capability, not a bulk data grant.
Every whole fetched archive requires explicit allowed ranges/terms/eligibility.
No protected OOS, old archive cache, Desktop cache, Signal Engine, runtime journal
or frozen dataset is opened or changed. MI-04 remains unauthorized.

The subsequent interactive approval accepts personal non-commercial non-production
access under Vision Dataset Terms v1.0 (2026-08-26) and applicable Binance ToU.
Only [2024-03-01, 2024-04-01) UTC is approved for the four BTC native series,
including daily comparison on March 15; all viewed inputs are development.
Use LOCALAPPDATA/TrendBot/MarketIntelligence/mi03-btc-pilot, never OneDrive.
Limits: sequential official Vision only, at least 1 s pacing, 30 s request/artifact
deadline, 5 min acquisition, 20 GET / 32 MiB payloads, 64 MiB main DB / 32 MiB
archive cache inside a 512 MiB pilot disk envelope and 1 GiB free-space reserve.
No REST/WS, endpoint/proxy bypass, terms changes or wider download is implied.
Source refusal stops the pilot. The one-shot opt-in existing DataTool runner is
MI-03 diagnostics only, not the App worker/versioned public CLI of MI-04.
The archive pilot subsequently passed; the initially declined four-request REST
comparison was later explicitly authorized and passed on 2026-12-06: March 15,
Spot/Perp × 1h/1d, 50 candles, exact OHLCV/quote/trade/taker/raw-boundary parity.
No new source range follows from this acceptance.

### MI-04 implementation authorization

The owner authorizes MI-03 acceptance and P15-M08-T005 after that acceptance:
isolated product-aware REST/WS History synchronization, gap recovery, durable
checkpoints, deduplication, reconnect, pause/resume/cancel, bounded resources and
the versioned App worker/CLI of ADR-014. An interactive task-only exception
permits the current Sol model; permanent roles/providers/authentication stay
unchanged. Only the previously approved March-2024 four-series BTC development
range may be accessed. A current live subscription reveals a new interval and
requires a separate range grant before connection, even for forming previews.
Keep protected OOS, Signal Engine, strategies and all existing runtime journals
untouched. MI-05 is not authorized by this request.

### Full personal History / MI-05 authorization — subsequent owner amendment

The owner supersedes the earlier March-only and MI-05 prohibitions: BTCUSDT,
ETHUSDT, SOLUSDT, BNBUSDT and XRPUSDT, Spot and USD-M separately, full available
native 1h/1d history from each source's first available listing-era data through
the current market; derived 4h/1w/1M, archives plus bounded REST repairs/tail and
real current WS checks. Acquire and accept BTC first; only then expand other
instruments. After MI-04 proceed to MI-05 History Desktop and causal Bar Replay.
An interactive exception also permits current Sol for MI-05, without permanent
model-role/provider/authentication changes.

Formerly reserved historical T009 periods may be viewed as development.
This is an append-only scope amendment: preserve all earlier evidence,
first-view receipts, frozen manifests, journals and outcomes. Those historical
periods no longer supply untouched independent confirmation; a new prospective
sample and separately frozen confirmation protocol are required. No strategy,
Signal Engine, runtime journal or execution gate changes follow.

Vision Dataset Terms v1.0, last updated 2026-08-26, were rechecked unchanged.
Prior personal non-commercial non-production eligibility/rights remain the
boundary; a changed legal requirement still needs separate interactive assent.

The owner separately approves the measured BTC resource expansion: main DB
<=1.5 GiB, whole new BTC root <=2 GiB, minimum free >=1 GiB, sequential requests
>=1 s, <=30 s/request, entire resumable campaign <=1024 GET / 32 MiB payload /
60 minutes, acquisition sub-batches <=20 GET / five minutes. Other instruments
follow BTC acceptance and actual remaining-capacity review. Do not delete user
data, relax source refusals or silently increase these budgets.

The owner subsequently accepts exhaustive acquisition of valid available rows
with explicit durable missing/invalid-source receipts: coverage remains Partial,
no synthetic candles, incomplete derived parents remain Unknown, and Desktop/
Replay must expose gaps. Such BTC acceptance may precede the other instruments.
The same campaign identity and spent reservations are retained. Only its absolute
deadline is extended once by 60 minutes to **2026-12-06 21:30:48.429148 UTC**;
GET, byte, disk and free-space bounds are unchanged.
The next interactive approval increases only this same BTC campaign's total
network cap to **64 MiB**, retaining its identity, original start, spent requests/
bytes, deadline, GET and disk/free-space limits. Earlier approval receipts remain
immutable. Validated successful REST payload sizes release unused reservations;
failed/crashed I/O reservations remain spent.

Further interactive BTC amendments raise the same retained campaign to
**1088 GET / 64 MiB**. Late resume windows preserve original StartedAt and all
spent reservations. Minimum free remains 1 GiB; after a disk guard stopped the
campaign, the owner freed space rather than authorizing deletion or a lower
reserve. The latest source-policy approval at 2026-12-07 08:04:22.594363 UTC
allows a 30-minute window from confirmation/amendment recording; execution uses
the shorter absolute deadline **09:04:22.594363 UTC**. The access grant extends
through 2026-12-08 00:00 UTC for the already approved current tail.

The owner separately approves `official-rest-priority-v1` for the five approved
instruments, Spot/USD-M separately. A valid official REST value may resolve a
valid archive disagreement only with retained original revisions, append-only
reviewed-set/decision-time evidence and a new immutable dataset/catalog.
Conflicts without REST or with multiple distinct REST revisions still stop.
Previous receipts, frozen inputs and journals are not rewritten. Partial archive
recovery retains valid original rows and raw rejected-row evidence; it does not
repair clocks or fabricate missing candles. Observed availability includes the
resolution decision time; modeled history is labeled reconstruction.

The next interactive decision explicitly limits the current execution to
**BTC tail only**; ETHUSDT/SOLUSDT/BNBUSDT/XRPUSDT acquisition is postponed.
BTC gets a new 30-minute window, recorded at **2026-12-07 12:02:34.217900 UTC**,
ending **12:32:34.217900 UTC**. The original campaign identity/StartedAt, spent
1066 GET / 34948587 bytes, total 1088 GET / 64 MiB, source-resolution policy and
all disk/free-space limits remain unchanged. No four-asset network/resource
budget was accepted by this decision. Initial BTC fixed-cutoff/desktop evidence
is retained independently of the fresh-tail result.

### Ready-made financial UI prototype correction — 2026-12-07

The owner stops further custom ScottPlot financial-interface development and
selects KLineChart **Pro** (the complete open-source UI, not just KLineChart),
with OpenCharts as the compared alternative. Implement a local WebView prototype
inside the existing Desktop History tab over the accepted real BTC History Store.
Retain ready-made drawing/control/navigation panels, shared Core calculations,
causal Bar Replay, explicit gaps and product separation. All web assets are local;
no CDN, paid data API, private chart SDK or JavaScript analytical reimplementation.
Current live checks are read-only, bounded presentation previews; no new bulk
acquisition, canonical-store/journal writes or background ingestion service.
The owner interactively grants the current Sol model a task-only implementation/
validation exception for this correction; permanent model roles remain unchanged.
**MI-06 stays blocked until the owner's separate visual approval and authorization.**
Engineering checks do not substitute for the owner's visual acceptance.

### Accepted Pro base and functional-parity gate — 2026-12-08

The owner visually accepts KLineChart **Pro as the base**, not functional parity,
and authorizes the shared market/history/signal/Replay presentation integration.
The subsequent interactive scope is **BTC only**: do not acquire other assets.
Existing non-BTC Signal views remain unchanged. Preserve both prior renderers
until the owner confirms the audited functionality; the mapping and input
limitations live in `docs/architecture/chart-indicator-parity.md`.

Continuous public live display/reconnect supersedes the prototype's ten-minute
preview. The owner explicitly selects native Binance display candles for the
coarse TFs; distinguish them from strictly derived canonical history, never
forge parent evidence or write the accepted Store. Forming data is display-only.
Indicator formulas and strategy settings stay in C# Core. Drawing/appearance/
template persistence is a separate local UI store. No paid API or external CDN.
Sol has a renewed task-only integration/audit/validation exception; permanent
roles/providers/authentication stay unchanged. **MI-06 remains unauthorized**,
even after base-UI acceptance; no new geometry, strategy or Forecast work.




## Quantitative signal-only validation amendment — 2026-12-01

The current `промт.txt` authorizes Stage 3 development, quantitative diagnostics,
offline Telegram previews, journal-derived statistics and an isolated local
public-only shadow candidate. The user selected the current model for this
request; permanent model roles and authentication remain unchanged.

The [Stage 3 evidence report](research/SIGNAL_VALIDATION_STAGE_THREE.md) separates
engineering, conditional development results and operational/statistical
acceptance. Historical viewed OOS stays development; no new untouched validation
or confirmation data may be viewed before approval of the
[draft protocol](research/SIGNAL_CONFIRMATION_PROTOCOL_DRAFT.md).
Its numerical criteria are proposals, not runtime admission thresholds.

Nearest obstacles, local/HTF objectives and dynamic exits are distinct evidence.
A farther objective behind an unbroken obstacle does not authorize entry.
Modeled per-signal net, finite-allocation scenario PnL, publication-clock outcomes
and actual execution are different quantities. Missing auxiliary data blocks only
the explicitly dependent version; no universal CVD/liquidity veto is approved.

No active service/configuration, Demo grant, credentials, account, protective
orders, production journal, canonical source, first-view receipt or remote Git
setting may change. No execution infrastructure development, real Telegram send,
deployment or persistent VPS process is authorized by this amendment.
Representative data rights/coverage, full-regression evidence, long shadow
acceptance and P15-M05-T009 remain separate unresolved gates.

## Local analytical Desktop MVP amendment — 2026-12-03

The user authorizes `TradingBot.Desktop`, a separate .NET 10 Avalonia/MVVM
terminal over existing signal-only journals, native bars, saved indicators,
snapshots and lifecycle projections. ScottPlot is a presentation dependency,
not an analytical engine. The UI must not recalculate trading indicators or
modify strategy parameters, admission, research results, execution or Demo.
Expose missing/stale/Unknown evidence and independent alternative-exit economics.

The active PID 1128 experiment is strictly read-only: do not stop, restart,
republish into its runtime directory, change its configuration or mutate its
journals. Start/stop acceptance uses an isolated local workspace and the existing
launcher contracts; Telegram and private credentials are optional. Closing the
Desktop stops only its readers. The user explicitly selects the current Sol
model for this task; permanent roles/providers/authentication stay unchanged.
Deliver a real Windows application, shortcut, interactive saved-market charts,
automatic updates, tests, resource measurements, screenshots, documentation and
a separate verified local commit. No push or untouched OOS access is authorized.

### Desktop live-data correction

The subsequent owner request adds a public-only live visualization channel:
current last-trade price and forming native klines are presentation data, never
Core signal inputs or journal writes. Reuse the existing Binance public adapter;
Desktop may reference that module for read-only subscriptions, not private or
execution APIs. Its connection/reconnect lifecycle is independent of PID 1128.
Restore complete indicator traces from the accepted closed native ledger using
the same Core calculations and frozen profile as runtime, outside UI/renderers.
Distinguish reconstructed historical visualization from original journal
evidence; do not manufacture historical point-in-time availability. Live
updates cannot change confirmed signals, exits, HTF or analytical snapshots.
Expose actual transport state, exchange/receive/update clocks and staleness;
verify real-market updates, selection changes and reconnect without interrupting
the protected experiment. No new strategy, parameter, execution or OOS scope.

### Desktop operational freshness and paged visual history

The owner authorizes a cross-instrument Signal ID journal with independent
symbol/TF/family/status filters, read-only reconciliation against the existing
Telegram outbox and acknowledgements, and explicit runtime/native/journal/
snapshot freshness. A healthy Desktop display connection cannot certify healthy
analytical workers. If the protected runtime has a defect, prepare and verify
its fix separately; do not switch, resume or modify that process without a
separate authorization.

Load the latest 30 days through the existing public REST adapter and a separate,
bounded Desktop SQLite cache; page older bars on left navigation, repair gaps,
deduplicate native identities, preserve the viewport and calculate traces only
through shared Core. Cache/backfill is visualization, never retrospective signal
publication, a journal rewrite or a new frozen research input. Do not fetch or
view untouched confirmation. The active profile's approved history seed is the
access floor, including warmup; unavailable prefixes remain explicit Unknown.

Compare free financial chart components with a local Avalonia WebView prototype,
real data, licenses and measurements. Vendor assets locally without external
CDNs or ChartsGG private APIs. Replace only the chart component if the measured
prototype establishes a sufficient advantage; preserve the analytical engine,
strategies, parameters, Telegram delivery and execution boundaries. No push.

### Authorized experiment runtime switch — 2026-12-04

The owner separately authorizes restarting the interrupted local experiment
with the verified causal-clock repair, preserving existing SQLite journals,
exit scenarios, Telegram delivery state and frozen strategy/configuration
identities. Archive the pre-switch workspace, verify recovery on an isolated
copy without Telegram, then update only the pinned local runtime and resume
through the existing duplicate-safe launcher. Retain the original absolute
deadline; do not silently create a new 48-hour observation or publish historical
entry signals. Verify all ten streams and actual closed-bar processing.
Desktop remains a read-only attachment; no execution, VPS, OOS or push scope.

### Owner-approved renewed observation — 2026-12-06

The prior resumed run was interrupted by Windows shutdown before its first
scheduled live-close verification; it is not a completed 48-hour observation.
After its original deadline expired, the owner explicitly approved a new bounded
48-hour period. Archive the previous receipt/state and renew only the absolute
run deadline/identity, preserving frozen strategy/configuration identities,
SQLite, inherited signal/scenario IDs and Telegram acknowledgements.
Verify accumulated-gap recovery on an isolated copy without delivery before
launch. Historical entries stay suppressed; inherited and new-period outcomes
must remain distinguishable. The host must stay powered on; no OS power settings,
VPS, execution, research data or private exchange permissions are changed.


## P0 recovery of the interrupted local experiment

The user authorizes saved-data crash reproduction, root-cause/regression fixes,
secret-safe full exception context, per-bar family/stage entry diagnostics and
local instrument fault isolation. Preserve the interrupted first run separately;
recover the existing SQLite state and missing public candles without publishing
historical entries. After full regression and real smoke, a new isolated local
48-hour observation may start from its actual restart time with the same frozen
strategies, Bober exits and Telegram chat. This explicitly supersedes the
previous period's deadline only for the separately recorded new run. No entry
criterion, strategy parameter, indicator, VPS, execution or untouched OOS scope
changes. Sol execution is explicitly permitted for this P0 task only; permanent
model roles/providers/authentication stay unchanged.

## Minimal local Windows controls

The user authorizes a small Windows console launcher and desktop shortcut for
the existing local experiment: start/resume, graceful stop, verified process
status and opening saved charts, statistics and logs. Reuse the pinned runtime,
configuration, original absolute deadline and existing profile launcher. Do not
stop/restart or modify the currently running experiment during implementation
or acceptance. Telegram secrets may be encrypted with Windows current-user
DPAPI outside the repository and passed only through child-process environment.
No new strategy, parameter, analytics engine, full Desktop UI or heavy dependency
is authorized. The user explicitly permits Sol execution for this task only;
permanent model roles/providers/authentication remain unchanged.

## 48-hour local experimental-live amendment

The current user request authorizes a local, signal-only 48-hour experiment on
public Binance USD-M market data using the already researched Donchian and
Failed Breakout Reclaim entries and Bober exit diagnostics. This is a separate
experimental scope; it does not change the default 15m baseline or close the
independent P15-M06-T008/T009 history, statistical, or operational gates.

The run may send confirmed experimental alerts and scenario updates only through
the existing Telegram outbox to the already configured chat. This does not
authorize automatic trading, orders, sizing, private exchange credentials,
changes to a VPS, acceptance of new legal terms, route/region workarounds, or
substitution of another venue. An HTTP 451 stops the run. Missing signals are
valid observations; criteria are not weakened to force alerts.

Each Donchian opportunity uses one causal entry and initial protective stop for
all independently persisted exit scenarios. Bober KEMAD/MTR remains diagnostic
only; OBV+DI and HL2 Pivot SuperTrend are alternative exits, never new admission
filters. At the 48-hour cutoff, open scenarios remain censored rather than being
closed at a synthetic last price. Any chart and statistic is experimental
evidence, not a fill, profit claim, or edge confirmation.

The subsequent completion request adds the supplied Bober mathematical audit,
finite native MTR/Kalman/Pivot/OBV research and a revised candidate historical
confirmation calendar with separate prospective shadow acceptance. These are
not new regime/admission/execution engines. The [completion report](research/STAGE_THREE_COMPLETION_AND_BOBER.md)
records full checkpoint regression, precision/access limitations and the actual
HTTP 451 operational blocker. Neither a positive viewed comparison nor the
revised unapproved protocol closes T009/T014 or promotes an experimental feature.


## Signal quality revision — 2026-11-28

The user authorized the staged audit and isolated research implementation in
`промт.txt`, with a one-request Sol execution exception; permanent model roles
are unchanged. The [source audit](research/SIGNAL_QUALITY_AUDIT.md) freezes the
existing five-profile baseline and separates confirmed defects from hypotheses.
New strategies/configurations/releases inherit no existing Demo execution grant.
Do not change the active deployment, account settings, protection or journals.

Qualified signals require a causal setup/confirmation, local structure and closed
HTF context (15m/1h, 30m/1h, 1h/4h), specific tick-valid structural SL/TP,
invalidation and a versioned cost-aware trade plan. Reject wrong-side or
insufficient structural targets instead of extending them to a risk multiple.
Cost estimates distinguish entry/target/stop fees, spread, slippage and applicable
funding. Net potential is an unlevered price-equivalent return relative to entry,
not margin/account return or a guaranteed fill. Unknown policies/costs/metadata
remain Unknown and cannot authorize experimental automatic execution.

Regimes (up/down/range/compression/transition/unknown), volatility and liquidity
start as per-instrument/timeframe shadow evidence; family/regime mappings are
research hypotheses, not automatic vetoes. Preserve independent family records,
but distinguish a new publication from continuations and execution/management/
closure notices. Existing lifecycle, replay, risk and journal boundaries remain.
Charts must use saved causal evidence/Core calculations, not visual-only
indicators or future pivots; export work stays off market ingestion.

Compare independently versioned Donchian, Flow and holding-trend exits on the
same frozen inputs, retaining rejected/unknown/overlapping opportunities and
cost/fill ambiguity. Missing multi-regime data or approval thresholds is not
evidence of improved profitability. Nautilus remains an optional independent
architecture/checker reference, not a required dependency or language migration.

The user subsequently selected structural-anchor opportunity identity: different
confirmed structural anchors remain separate opportunities; repeated confirmations
of one anchor are deduplicated without deleting family/TF research records.
The user also approved retrospective public Binance OHLCV with modeled close-time
availability, provided inputs/versions/splits are frozen before evaluation.
Actual retrieval time, unavailable historical latency/spread/depth, ambiguous
fills and unknown costs remain explicit. This approval authorizes research data
collection/comparison, not publication, economic thresholds or execution.

The completed descriptive study and engineering acceptance are distinct from
promotion. `P15-M04-T014` records the unresolved approved-economic-policy,
point-in-time cost/fill/venue/account and untouched regime-coverage prerequisites.
Negative comparisons are retained. Neither fewer signals nor higher conditional
gross return/win rate supplies an approval threshold or an execution exit policy.

## Market data and economic research amendment — 2026-11-29

The current local `промт.txt` authorizes bounded stage-two public-data and
economic research, not deployment or new Demo/live orders. Its capability,
source/terms and evidence audit is
[MARKET_ECONOMICS_STAGE_TWO.md](research/MARKET_ECONOMICS_STAGE_TWO.md).
The previous signal-quality revision is already checkpointed locally as
`f1cee34e50680507439034dad3630e63b68a786d`; unrelated dirty work is preserved.

Reuse Lane B/C capture, source quality, frozen replay, shared risk and separate
fill boundaries. Trade-derived CVD/profile/footprint are independent features,
not renamed OHLC Flow. Preserve native quantity, base, quote and notional units;
unknown source units or original availability cannot become observed facts.
Model scenario costs/fills/account equity separately from actual historical
net metrics. A print or limit touch is not a guaranteed fill. No overlapping
independent returns may be summed into an account curve.

Old viewed OOS is development evidence. Freeze single-factor hypotheses,
same-entry exit comparisons, coverage and scenario assumptions before new
evaluation. Confirmation/promotion stays blocked on unapproved economic
criteria and missing PIT data. No source archive's free access or source-code
license implies permission for commercial/production data use. No provider,
authentication, active state, journal, grant or canonical-source change follows.

## Bybit demo execution amendment — 2026-11-20

The user authorized a separate Bybit Demo Trading executor for the selected
Binance-derived public research signals. The existing signal-only mode remains
public-only; this amendment does not authorize real-money execution. The user
selected a 250 USDT target notional per position, at most 20 concurrent
positions, market entries, and SL/TP distances rebased proportionally from the
Binance reference to the actual average Bybit entry price. For Flow, close half
at TP1, move the remaining stop to the average entry price, and close the
remainder at TP2. Entry-price stops are not net breakeven after fees or funding.
Donchian's separate modeled target and opposite-channel exit remain distinct.

The user selected a maximum 10% signal-to-Bybit price discrepancy, 10% market
order slippage and 10× leverage, with isolated margin. These are permissive
demo limits, not a loss guarantee. Verify existing account settings rather than
changing them automatically. The user subsequently selected maximum ages of
200 seconds for a Binance signal, 60 seconds for a Bybit quote and 130 seconds
for the private-stream heartbeat. These permissive freshness limits are explicit
demo settings, not latency or execution guarantees. Persist intent and
capacity before dispatch; protect actual fills, reconcile uncertain results and
unfamiliar positions, and do not retry unknown submissions blindly. Partial
fills, duplicated events, concurrent signals, price rounding, restart and
protection failures must remain observable and fail closed for new entries.
The first demo order requires a separate point-of-risk confirmation. Demo evidence
does not waive any real-money gate or establish strategy profitability.

Public source availability is candidate-local. Missing or stale unrelated
pair/timeframe streams must not veto an otherwise eligible signal. Its own
committed checkpoint and exact active scenario remain subject to the existing
freshness limits and are revalidated across asynchronous entry preflight and
approval. Partial availability must be reported rather than presented as full
market readiness. The user waived waiting for an observed first Demo order;
this does not waive explicit activation consent or any entry safety guard.

Autonomous server operation requires a distinct, explicitly selected service
entry gate: read-only monitoring may start before order approval, but entries
require a revocable operator-managed receipt bound to the exact immutable
release, effective strategy/configuration scope and Demo credential identity.
Key-storage consent is not order consent. A new release/scope/key requires a
new grant; revoking entry approval must not disable owned-position protection.
No receipt can authorize production endpoints or waive real-money gates.

Bybit does not support the explicit market-order slippage-tolerance parameter
on conditional TP/SL orders. A triggered conditional market target can fill
partially or at a worse price; it must be reconciled and cannot be represented
as having the entry's 10% tolerance guarantee. This limitation does not remove
the requirement to protect any remaining position.

## Primary public research strategies — 2026-11-20

The user selected Flow ATR Recovery on 15m/30m, Flow Stochastic Recovery on
15m, and the separate Donchian-flow 30m and 1h profiles as primary research
strategies. The Flow shortlist is based on exploratory historical results;
Donchian-flow is a separate user-selected hypothesis, not a demonstrated
profitable result. The 25-symbol Flow configuration now enables only the
selected Flow timeframes, retaining 1h candles as context rather than a setup.
Each Donchian profile uses its own 25-symbol state. This is a research
priority, not proof of profitability, permission to trade, or a change to
previously recorded signals. Other strategy implementations and their independent
configurations are retained.

## Independent Donchian-flow research profile — 2026-11-20

The user authorized an isolated hourly public-only strategy based on the
author's description. Its formula, assumptions and operational limits are
documented in [operations](architecture/operations.md#hourly-donchian-flow-research-profile).
This is not verified parity with the author's unavailable source, evidence of
profitability, permission for orders, or authorization to change the existing
service. The example uses separate stores; operators must not reuse existing
strategy streams. A frozen OOS study remains subject to its own data and research gates.
The user subsequently requested 25 instruments. The example retains the
existing scanner's 12 symbols, adds 13 public perpetuals, and uses separate
25-symbol stores without changing the running service.
The user also authorized a separate 30m public-only Donchian-flow experiment
on the same 25 instruments, with the same bar-count parameters and isolated
stores. The author's 1h guidance does not validate the 30m transfer; no research
or execution gate is waived.

## Indicative public signal price levels — 2026-11-14

The user requested TP and SL for every active strategy and setup timeframe and
delegated the research-parameter choices. Public signal-only format v6 adds
explicit per-family ATR/wick rules and two targets to newly committed signal
records. The values are indicative research hypotheses, not fills, exchange
orders, position sizing, portfolio approval, or evidence of profitability.
Missing inputs remain Unknown. Prior signal records and their hashes are not
rewritten; OOS and private-execution gates remain unchanged.

## Multi-strategy public research amendment — 2026-11-13

The user requested additional strategies on the existing 12 symbols and
delegated timeframe selection. The public-only scanner keeps the existing
Boundary Rejection and Center Retest, and adds independently versioned
failed-breakout reclaim, breakout/retest continuation, three Flow recovery
methods, and compression/expansion hypotheses. Strategy/timeframe switches and
experimental parameters are explicit configuration, not a claim of
profitability or Pine numerical parity. All candidates retain the existing
Lane B/C policy, causal input cuts, durable signal journal and research label.
No OOS comparison, private execution or order authority follows from this
amendment; the canonical source and prior signal records remain unchanged.

## Optional public market context — 2026-11-13

The user authorized UTC-session VWAP, observed-trade POC and sampled Binance
liquidation snapshots as explanatory context for the existing signal scanner.
They do not alter Lane A/B/C admission, create signals by themselves, or grant
trading authority. Missing, stale or incomplete context remains explicitly
unknown; a lack of liquidation snapshots is not evidence of no liquidations.
Existing signal IDs, prior evidence hashes, journals and execution gates remain
unchanged. Formulas and source limitations are documented in
[operations](architecture/operations.md#p15-m03-t011-public-only-signal-runtime).

## Approved multi-timeframe amendment — 2026-11-13

The user authorized four concurrent public research profiles for the same 12
USD-M perpetual contracts: 5m/15m, 15m/1h, 30m/1h and 1h/4h (setup/context).
This supersedes the single-timeframe limitation below without changing the
immutable canonical source or any existing OOS or execution gate. Each setup
uses only closed, causally available inputs and has an independent identity,
cursor, scenario and journal stream; the original 15m stream remains compatible.
Lane A generates candidates and public Lane B/C can confirm, remain neutral or
block them. Shared market feeds do not make one timeframe's decision valid for
another. Profiles and parameter choices are exploratory, not validated edge.

## Approved current scope — 2026-11-06

The user changed the current target from a 5-minute local setup to **15-minute primary signals**, with **no order opening**. The immediate deliverable is a public-market-data signal system, not limited-live execution. The revised [signal and strategy research plan](../additional-strategy-research-plan.md) defines the proposed implementation sequence and evidence boundaries.

- This explicitly supersedes the `local setup: 5m` target in canonical source §4 for the new signal profile; existing 5-minute evidence is not validation of the 15-minute profile. The canonical file remains byte-preserved.
- Final signals use closed, causally available 15-minute bars. A 1-hour context is the initial research profile; 4-hour context and lower-timeframe/order-flow additions are separate experiments, not proven mandatory filters. All indicator periods, freshness policies, horizons, and quality criteria remain explicit research configuration.
- Signal-only composition uses public inputs and stops at passive evidence, durable signal records, notifications, and outcome observation. It must not compose a private executor or create exchange orders, including test/demo orders, order intents, portfolio reservations, or positions. Telegram is output-only.
- Software readiness, signal-quality/OOS evidence, and execution approval are separate conclusions. Research-labelled signals do not imply edge or authority to trade. Missing private reconciliation, account limits, or exchange-test evidence must not become fabricated signal prerequisites or be marked satisfied.
- This planning amendment registers the public signal-only branch in formal tasks P15-M03-T001–T031 after GOV-01.1/01.2 verification. Signal tasks remain BLOCKED pending their dependencies and separate implementation authorizations; this registration does not authorize runtime changes or trading.

## Architecture/research audit — 2026-11-09

The [evidence-based architecture review](research/TRENDBOT_FINAL_ARCHITECTURE_REVIEW.md), [Pine algorithm audit](research/PRIZRAK_V21_ALGORITHM_AUDIT.md), [research decision register](research/STRATEGY_RESEARCH_DECISIONS.md), and [signal-only roadmap](research/SIGNAL_ONLY_IMPLEMENTATION_ROADMAP.md) refine the already approved 15m/1h public-only scope. They do not approve indicator parameters, trading edge, execution, or Phase 17.

Signal contracts must distinguish closed-bar rule confirmation, RESEARCH/statistical validation, delivery acknowledgments, and separately observed outcomes. The signal-only work is formally mapped in `TASKS.md`; all 31 SR tasks remain BLOCKED. Native PowerShell 7 fixtures and docs validator passed after registration, including graph and requirement checks. No canonical-source bytes, runtime, prior task evidence/statuses, or P17 blockers were changed.



## Non-goals for Phase 0–1

The original bootstrap contained no domain contracts, strategy logic, Binance calls, market-data ingestion, Lane A/B/C behavior, Risk Engine, order execution, credentials, or production deployment. Phase 2 now defines passive BCL-only Core domain contracts; behavior and integration for the other items remain future work. Docker, Kafka, Kubernetes, ML-before-dataset, and a third-party Binance runtime SDK remain outside V1.

## Stable requirements

| ID | Requirement |
|---|---|
| REQ-ARCH-001 | Use C# on .NET 10 LTS with a modular-monolith layout. |
| REQ-ARCH-002 | Keep `TradingBot.Core` BCL-only and deterministic. |
| REQ-ARCH-003 | Keep project dependencies acyclic: Exchange, Infrastructure, and Backtesting depend on Core; App composes them; DataTool depends on Infrastructure and Backtesting. |
| REQ-ARCH-004 | Use centralized package versions, lock files, nullable reference types, analyzers, deterministic builds, and warnings as errors. |
| REQ-MARKET-001 | Initial venue is Binance USD-M perpetual futures. |
| REQ-MARKET-002 | Own a thin REST/WebSocket adapter; do not make a Binance SDK a Core runtime dependency. |
| REQ-MARKET-003 | Before implementation, verify the current official Binance Algo Service surface, including the `ALGO_UPDATE` user-data event, endpoint URL, fields, authentication, rate weight, errors, and freshness behavior. |
| REQ-EVENT-001 | Process immutable, timestamped, deterministic event streams with explicit duplicate, ordering, gap, and recovery behavior. |
| REQ-EVENT-002 | Preserve event time, exchange time when supplied, receive/availability time, and a stable processing sequence as distinct causal fields; replay must order equal-time events by the recorded stable sequence without lookahead. |
| REQ-DATA-001 | Use SQLite for operational state/journal and Parquet for high-frequency/research datasets. |
| REQ-DATA-002 | Capture a bounded, versioned research slice early enough to test Lane C assumptions before live activation, with explicit retention, provenance, gaps, and exclusions. |
| REQ-DATA-003 | Emit data-quality observability for freshness, sequence gaps, duplicates, missing fields, clock skew, coverage, and stale-provider state; quality failures remain visible to replay and runtime gates. |
| REQ-STRAT-001 | Target intraday/scalping behavior: HTF context, local setup, and realtime confirmation. |
| REQ-STRAT-002 | Stage Lane A price/structure, Lane B derivatives/behavior, and Lane C microstructure/research. |
| REQ-DECISION-001 | Introduce a distinct Decision Engine in Phase 8 with ALLOW/BLOCK/SHADOW outcomes. |
| REQ-RISK-001 | Keep the Risk Engine independent from strategy and execution; enforce exposure, sizing, stops, and kill switches. |
| REQ-RISK-002 | Use one deterministic risk-math contract across replay, backtest, shadow, paper, and execution planning; fill simulation remains a separate research component with explicit assumptions. |
| REQ-REPLAY-001 | Before the full Risk Engine, Phase 9 must provide deterministic simulated risk, TP/SL, time-exit, and fill assumptions for replay/backtest. |
| REQ-REPLAY-002 | Replays must be causally ordered by event time, receive/availability time, and stable processing sequence, with the ordering tuple persisted in every replay envelope. |
| REQ-EXEC-001 | Add private API, idempotent execution, reconciliation, and protective orders only after shadow/paper gates. |
| REQ-EXEC-002 | Persist order intents and execution outcomes durably before side effects; reconcile open orders, fills, and positions after restart or unknown responses before retrying. |
| REQ-EXEC-003 | Reserve portfolio capacity atomically, protect partial fills with reduce-only logic, and make unknown/manual positions explicit blocks requiring reconciliation. |
| REQ-EXEC-004 | Keep private execution development and test-environment operation separate from the real-money activation gate; no real order may activate without the documented gate and an explicit user command. |
| REQ-OPS-001 | Target a Linux VPS managed by systemd. |
| REQ-OPS-002 | Emit structured JSON logs to journald and expose operational health/metrics in later phases. |
| REQ-OPS-003 | Make data-quality, reconciliation, gate, and zero-real-order signals observable in operational health and audit evidence. |
| REQ-CI-001 | Run restore, format, build, tests, and documentation validation on Windows and Linux GitHub Actions. |
| REQ-SEC-001 | Keep secrets out of source, docs, logs, fixtures, and Git; use environment/secret stores. |
| REQ-VAL-001 | Require deterministic replay regression: identical historical events produce identical setup IDs, states, decisions, risk results, and execution plans. |
| REQ-VAL-002 | Freeze out-of-sample inputs and predeclare promotion criteria before evaluating a strategy; criteria remain evidence-backed and do not invent numeric thresholds. |
| REQ-BOOT-001 | Phase 0–1 creates project memory, architecture decisions, the .NET solution scaffold, tests, and CI without product behavior. |
| REQ-DOC-001 | Every implementation task has a stable ID, dependencies, acceptance criteria, validation, and a current handoff. |
| REQ-GIT-001 | Keep local Git on `main`, ignore `graft/`, and do not create or push a remote during bootstrap. |
| REQ-SIGNAL-001 | The public signal profile consumes only public market data and stops at passive evidence; it does not compose private execution, place exchange orders, or create risk/execution state. |
| REQ-SIGNAL-002 | Signal inputs preserve timeframe identity, closed-bar eligibility, event/exchange/receive/availability times, and stable sequence; gaps, revisions, coverage, and recovery remain explicit and replay-causal. |
| REQ-SIGNAL-003 | Signal/scenario records have stable identity and provenance; rule confirmation, research validation, delivery, and outcomes remain separate, and unknown required configuration never becomes ready. |
| REQ-SIGNAL-004 | User-visible JSON/console and Telegram output are output-only; durable attempts/acknowledgments, expiry, bounded retries, ambiguous delivery, and secret redaction are explicit. |
| REQ-SIGNAL-005 | Signal outcomes and studies use frozen inputs and predeclared boundaries; opportunity coverage, unknowns, uncertainty, and causal publication timing remain visible and do not imply execution results. |
| REQ-SIGNAL-006 | Prospective public operation is bounded and restart/replay-verifiable; software readiness is separate from statistical evidence, and private/order activity remains absent. |
| REQ-MI-GOV-001 | Register the Market Intelligence audit and proposed stages in the existing 00–18 graph; preserve canonical bytes, prior task evidence, Signal Engine, strategies, parameters, journals and independent authorization gates; MI-01+ requires separate approval. |
| REQ-MI-DATA-001 | Isolate long-lived market history from signal ledgers and visual caches; retain exact decimals, source receipts, immutable revisions, explicit conflict resolution, coverage, versioned SQLite/snapshots, bounded sync and crash/backup recovery without silent replacement. |
| REQ-MI-CLOCK-001 | Distinguish venue/product/native-derived series and case-sensitive fixed/calendar intervals, raw ms/us clocks and end-exclusive UTC; preserve causal availability/sequence and enforce access exclusions before fetch/read/warmup/aggregation/forecast dependencies. |
| REQ-MI-UI-001 | Extend the existing Desktop with bounded range/LOD queries, offline history, explicit source/quality, stable viewport and causal Bar Replay without future leakage or implicit writers; keep original signal views and runtime isolation. |
| REQ-MI-ANALYTICS-001 | Reuse compatible causal MarketStructure and implement separately versioned deterministic geometry/Fibonacci/analogs and optional Elliott; confirmed anchors, quality, bounded candidates and abstention remain explicit, independent of viewport and signal admission. |
| REQ-MI-FORECAST-001 | Persist immutable dataset/config/model-bound forecasts and idempotent scenario/outcome events; distinguish heuristic evidence from calibrated probabilities, ambiguity/censoring and source quality from market invalidation; no signal veto, sizing or execution integration. |
| REQ-MI-VAL-001 | Validate forecasts against same-cut baselines with frozen train/calibration/OOS splits, purging/embargo, interval contamination/first-view controls, dependence-aware metrics and separate engineering/research/edge verdicts; new OOS and promotion need separate approval. |

## Planning invariants

- The canonical source is immutable. Amendments to it are recorded as explicit working-document requirements or ADR decisions.
- A replay envelope carries event time, exchange time if available, receive/availability time, and a monotonic stable processing sequence. Causal order is deterministic even when timestamps tie or messages arrive late; receive time is never silently substituted for event time.
- Risk math is shared across research and runtime paths. Local paper simulation may model fills separately, with declared assumptions and limitations; a fill simulator cannot authorize private or real orders.
- Private execution development, local paper simulation, and an exchange test environment are separate verification lanes. Real-money activation is a later gate requiring evidence, manual review, and an explicit user command.
- Order intents, reservations, fills, positions, and reconciliation checkpoints are durable. Capacity reservations are atomic; partial fills are protected; unknown exchange state and manual positions remain explicit fail-closed conditions until reconciled.
- Binance private API tasks must re-check current official documentation, including the Algo Service and `ALGO_UPDATE`, immediately before implementation. Unknown parameters and missing external sources remain documented constraints.
- Bounded Lane C/research capture and data-quality observability start before private execution and do not depend on it. Missing, stale, duplicate, or gapped inputs remain visible to every affected gate.
- Out-of-sample datasets and promotion criteria are frozen and declared before evaluation. No undocumented or invented trading threshold is a completion criterion.

## Functional direction after bootstrap

The long-term trading path is universe selection → HTF market context → local ATR/channel structure → Lane A setup → setup lifecycle → Lane B derivatives context → Lane C confirmation/veto/research → Decision Engine → shared Risk Engine math → execution plan → exchange execution → position management → replay/research. The initial V1 setups are Boundary Rejection and Center Retest; older setup families remain separate experiments. The approved current signal-only scope instead ends at signal publication and outcome observation, before risk/order authorization; the long-term execution path is not a dependency of that deliverable.

Lane C capture is an evidence/research path that can run from public market data and bounded local datasets before private execution exists. It may confirm, veto, or remain shadow-only, but it cannot place orders. Local paper simulation and exchange test-environment execution are separate gates with separate evidence.

## Constraints and quality

- Core stores Price, Quantity, and signed Money in decimal without implicit rounding. Price is positive, Quantity is non-negative, and each Money carries a currency identifier; exchange tick/step quantization is deferred to venue metadata work.
- Event time, exchange time, receive/availability time, and monotonic ordering must not be conflated.
- No lookahead, survivorship bias, selection bias, or unvalidated parameter tuning is acceptable in research.
- Unknown parameters stay unknown until evidence exists: ATR period, channel multiplier, MA lengths beyond research seeds, HTF combination, holding time, Lane B thresholds, Lane C veto thresholds, FDV/token-age/social providers, exact POC window, promotion thresholds, and production risk above limited-live.
- Official current Binance documentation and current API catalogs outrank examples, legacy code, and reference implementations. Each endpoint task must verify URL, fields, rate weight, auth, errors, and freshness. The current Algo Service and `ALGO_UPDATE` contract are part of that verification.
- A task is not made complete by a profitable result, a guessed threshold, a live order, or a remote CI claim that has not run. Local validation and remote GitHub CI status are reported separately.

## External references

The source spec records the supplied Binance, Microsoft/.NET, xUnit, research, and reference implementation links. NautilusTrader is an architecture reference only. Some user-provided videos/notes have no URL, and provider choices for FDV, token age, and social data are absent; these are explicit future-task constraints.

## Completion criteria

The final product is complete only when deterministic causal replay, persistence, all staged data lanes, independent decision/risk/execution boundaries, durable intents and reconciliation/recovery, shadow and separate paper/test evidence, limited-live gates, observability, and production operations are verified by the applicable tests and datasets. Bootstrap completion means only that Phase 0–1 documents and scaffold pass local checks; the remote CI run remains unverified until a repository exists.
