# Signal quality audit — 2026-11-28

Scope: `main`, baseline `ff1988c`, working tree inspected before changes. Existing user edits in HANDOFF, TASKS, operations, execution-model and untracked LimitedLive work are not this change. No deployment, exchange mutation, credential access or Telegram send is authorized. The full user requirements are in local `промт.txt`; this document records findings, not profitability.

## Confirmed findings

| Problem | Root cause / evidence | Component | Impact | Correction | Regression |
|---|---|---|---|---|---|
| Repeated checks look like new signals | `Confirm` emits Continued for the same logical SignalId; InsertOutbox enqueues every scenario event; formatter labels every event a signal | SignalScenarioProjectionEngine, SqliteSignalJournalStore, TelegramOutboxDeliveryService | Durable signal dedup exists, but notification semantics amplify checks and overlap links | Retain research events; suppress non-publication events durably at delivery; distinct new/cancel/expire and execution categories | Same setup on successive bars: one alert, preserved continuation evidence, one transport request across reopen |
| No structural target admission | CalculateValues uses E ± R × configured multiple; opposite structure is not an input | SignalPriceLevels | A mathematically ordered target may cross a nearer obstacle | New versioned structural trade plan; nearest eligible local/HTF obstacle bounds the target | Long/short wrong-side, nearby obstacle, rounding and net R/R rejection |
| Unknown levels still produce alerts | CreateSignal accepts Unknown PriceLevels; Donchian converts wrong-side model-target to unknown then commits candidate | SignalOnlyInstrumentConsumer | Publication can lack a usable SL/TP even though Demo selector later refuses it | Qualified research publication requires a complete valid plan; old records remain immutable | Unknown stop/target yields diagnostic and no new qualified outbox |
| Donchian context is declarative only | SetupOnly skips context REST and subscriptions; CreateSignal omits HTF references | NativePublicKlineFeed, SignalOnlyCommand | 30m/1h and 1h/4h config do not imply HTF use | Preserve setup-only baseline; revised isolated version consumes native closed HTF and records its exact cut | Missing/open/delayed HTF blocks only that candidate |
| HTF provenance is not a directional rule | ResearchStrategyEvaluator reads setup bars, pivots/configuration but not HtfContext direction | SignalResearchStrategyEvaluator, SignalResearchWaveEvaluator | Flow/R1/R2/compression can retain HTF evidence without a strategy-specific contextual confirmation | Explicit context evidence and independent pullback/reversal hypotheses; no universal trend veto | Same oscillator event under different causal structure/context, with reasons |
| Signal economics absent | Signal record has indicative levels, not fee/spread/slippage/funding/net-policy evidence | SignalContracts, SignalPriceLevels | Gross price geometry is not obtainable net return or portfolio risk | Versioned cost-aware plan; unknown required values stay Unknown; experimental execution denied | Target and stop costs differ; nonzero entry/exit fees; missing funding policy; threshold equality |
| Expiry is not advanced on no-setup closes | CommitDiagnostic preserves _scenarioSnapshot; projector ExpireDueEpisodes runs only on Apply | SignalOnlyInstrumentConsumer | A scenario's stored Active flag can outlive its deadline until another candidate/invalidation | Ordered observation input on every eligible cut, independent of candidate creation | No-setup bars cross expiry, reopen and replay preserve one Expired event |
| Cross-strategy overlap is not dedup | Identity intentionally includes family, timeframe, profile and anchor; OverlapLinked is not publication arbitration | SignalIdentity, SignalScenarioProjectionEngine | Related research hypotheses may create several user alerts | Keep independent research records; deterministic publication opportunity/conflict policy, separate from portfolio limits | Same-symbol same/opposite directions; distinct genuine anchors; no destruction of research evidence |
| Chart decision evidence unavailable as chart | Renderer only emits JSON/console; evidence stores references/hashes, reasons and selected scalars, not a complete plotted series | SignalOnlyJournalRenderer, SignalEvidenceRecord | Recomputing a chart from current/latest market data could repaint history | Export saved, hash-bound causal evidence using Core formulas, off ingestion path; missing input is an error, not an approximate chart | Append future bars cannot alter prior chart levels or pivot visibility |

The user's observed excess notifications is accepted as ground truth. The table identifies mechanisms in source; no production count, live-service status or exact causal contribution of each mechanism is inferred.

## Baseline families

Notation: O/H/L/C are the closed setup bar. All short rules mirror long unless stated. Ready is rule confirmation, not statistical validation or execution authorization.

| Family / version | Setup → confirmation and anchor | HTF / regime | Baseline levels / cancellation |
|---|---|---|---|
| Boundary / boundary-rejection-v1 | Each bar: local Bull + HTF Bull, L ≤ lower, C > lower, full channel width ≥ explicit minimum. Publication anchor: latest confirmed same-direction pivot, not the current bar | Actual confirmed HTF direction required; no independent RANGE classifier | ATR/wick policy below; passive expiry/opposite direction. Evaluator Invalidated is an observation, not by itself a committed cancellation |
| Center / center-retest-v1 | Each bar: local Bull + HTF Bull, L ≤ center, O/C ≥ center, C > O. Anchor: latest confirmed low | Actual HTF required; no separate trend-efficiency regime | ATR/wick; passive expiry/opposite direction |
| Failed reclaim / failed-breakout-reclaim-v1 | Known pivot before breach open and sequence; O ≥ support, C ≤ support, L < support; strictly later C > frozen support. Anchor = pivot; triggering breach ID retained in reasons | No family-specific HTF direction or regime rule | ATR/wick; unfinished detector episode resets after maximum age; published episode follows passive policy |
| Breakout retest / breakout-retest-continuation-v1 | Prior C ≤ resistance then C > resistance; later touch and hold; a further bar closes above retest high. Anchor = pre-break pivot | No family-specific HTF direction/regime | ATR/wick; detector resets on close back through level or maximum age; published passive policy separate |
| Flow ATR / flow-atr-recovery-v1 | clip(50 + 50(C − EMA(N))/(RMA(TR,N) × scale)); EMA smoothing. First strict lower extreme anchors; later lower < wave < upper confirms and clears anchor | HTF input readiness/provenance is not an alignment rule. No structural price reaction requirement | ATR/wick with scaled stop on selected profiles; published passive expiry/opposite direction |
| Flow Stochastic / flow-stochastic-recovery-v1 | clip(100(C − min L)/(max H − min L)) over N; EMA smoothing; same extreme→return event | Same contextual gap; this is OHLC transformation, not measured order flow | Same selected scaled policy |
| Flow RSI / flow-rsi-recovery-v1 | clip(100 × RMA(gains)/(RMA(gains)+RMA(losses))); EMA smoothing; same extreme→return event | Same contextual gap | Unscaled ATR/wick in current examples |
| Compression / volatility-compression-expansion-v1 | Previous normalized full ATR-channel width strictly below preceding window minimum; current width expands and C > previous H. Anchor = compressed prior bar | No independent persistent compression/transition classifier or HTF-specific confirmation | ATR/wick; passive lifecycle |
| Donchian / donchian-flow-55-v1 | H > prior-55 high, WMA9 > WMA34 of C × flow/SMA10(flow), V > 1.5 × inclusive SMA20(V). Flow = V/max(abs(C−O),bodyFloor). Both-side breakout gives no direction. Anchor = prior extreme bar | Deliberately setup-only baseline; MA direction is not HH/HL structure | Optional fixed prior-channel 13/21 stop and 89/144 target; reverse 55, fixed stop/target, same-bar conflict is ambiguous; no fill claim |

### Shared baseline level formula

Base long stop = min(E − minimumStopAtr × ATR, signalLow − wickBufferAtr × ATR); short = max(E + minimumStopAtr × ATR, signalHigh + wickBufferAtr × ATR). R = abs(E − baseStop) × explicit stopDistanceMultiplier (legacy multiplier absent means the legacy formula, not a new default). SL = E ∓ R; TP1/2 = E ± R × configured ratios. No nearest structural obstacle, venue rounding or costs enters this formula. Keep this named baseline for comparisons; never reinterpret its old hashes as structural plans.

### Selected five profiles

| Profile | Actual enabled candidate | Context | Baseline policy / expiry |
|---|---|---|---|
| Flow ATR 15m | N14, EMA3, extremes 30/70, scale2 | closed 1h loaded; no family direction gate | entire original ATR/wick risk ×2, TP1=1R, TP2=2R; 24h |
| Flow ATR 30m | Same bar-count formula, independent stream | closed 1h loaded; no family direction gate | same scaled policy; 48h |
| Flow Stochastic 15m | N14, EMA3, extremes 30/70 | closed 1h loaded; no family direction gate | same scaled policy; 24h |
| Donchian 30m | prior55, normalized flow WMA9/34, inclusive volume20 ×1.5 | declared 1h unused | fixed13/89 model, reverse55; 96h |
| Donchian 1h | same counts, not equivalent elapsed horizon | declared 4h unused | fixed13/89 model, reverse55; 96h |

Recovery for all families reuses the native receipt ledger and committed scenario snapshot. Exact input retries are idempotent; conflicting payloads fail closed. Recursive waves are reconstructed from declared seed history; no new anchor is manufactured from restart time. Missing historical B/C evidence during partial recovery produces a diagnostic rather than a reconstructed old alert. Donchian reloads original immutable exit levels. Formula/profile changes require isolated identities/stores. Current Bybit selector admits only the five selected family/timeframe combinations, requires active/fresh committed evidence and ready levels, then independently checks account/private state, quantities and protection. Existing permission does not admit revised strategies.

## Structure and source limitations

Confirmed pivots require the entire strict left/right window; visibility is max(right-window close, all window availability times), with maximum window sequence. Equal extrema are not pivots. Existing structural support/resistance and role reversal use frozen confirmation-time ATR buffers. Those causal semantics are reusable; there is no need to replace them with a second visual-only indicator.

PriceContextHtfContext contains MA/close/support/resistance and a confirmed regime but no HH/HL/LH/LL classification, BOS/CHoCH contract, persistent range/compression/transition model or nearest-obstacle plan. These are missing capabilities, not proof that one particular extra filter improves returns. Flow's extreme→return rule already is event-based; replacing it with a cooldown would not address structural validity.

`Prizrak_v2.1.zip:Prizrak_v2.1.pine` is an independent toolkit, not an authenticated original Donchian author script. Its stop/target and oscillator FSM differ from Core; no Pine numerical parity is claimed. See PRIZRAK_V21_ALGORITHM_AUDIT.md. Historical OHLC cannot establish within-bar target/stop ordering or actual fill quality. Funding forecasts are not realized payments. Existing local captures are short exploratory windows; coverage across sustained bear/bull, wide/narrow range, high volatility, compression and transitions is not established.

## Research protocol and Nautilus

Freeze identical data, PIT universe, availability tuple, baseline/new formula hashes, costs, splits, trials and outcome conventions before comparison. Reuse HistoricalReplayRunner, SignalStudyManifest/OOS first-view guard and existing fill/risk boundaries; do not invent reconciliation evidence. Keep all NoSetup/Blocked/Unknown cells and overlapping opportunities. Report unique/repeated/rejected counts, net expectancy/PnL, PF, win rate, average win/loss, drawdown, MAE/MFE, median/tails, duration, ambiguity/unknown fractions and execution limitations by symbol/family/TF/regime. Monetary and portfolio metrics remain Unknown without sizing, fill and portfolio assumptions. Cluster correlated instruments/time-overlapping episodes; do not treat them as independent samples. Fewer alerts is not evidence of edge.

Donchian trials are independent: flow vs price WMA; wick vs close breakout; close location; ATR distance; direct vs retest; HTF; reverse55 vs trailing13/21; fixed vs partial runner; bodyFloor sensitivity; 30m vs1h. Flow studies separate price reaction, structure, HTF and trend-pullback vs countertrend reversal. Regime classification starts shadow-only; no regime veto is promoted without comparative evidence. Holding-trend exit studies retain fixed exits as control and declare their trailing, partial-fill, costs and same-bar assumptions before evaluation.

[NautilusTrader](https://github.com/nautechsystems/nautilus_trader), reviewed from its primary repository, provides an event-driven Rust engine with Python control plane, multi-venue simulation and explicit live/backtest differences. Existing .NET replay/risk/fill contracts already cover the current integration boundary at lower migration cost. Decision: no runtime dependency or language migration. A future independent checker can consume versioned market-event/availability, signal, plan, instrument and cost exports; its results cannot substitute for actual exchange evidence.

## Baseline fingerprints

SHA-256 captured before any source modification:

| File | SHA-256 |
|---|---|
| signal-only.flow-25.example.json | 9f81077411b7e4a1c56cc7e011cb02dd046b01537cb05a390f9d40318a21767f |
| signal-only.donchian-flow-30m.example.json | a56060fcaf6a4b183c8100d0d18bfc70d7470c8f2fa13c2cfc733f719f30ee71 |
| signal-only.donchian-flow.example.json | 857ff84fad2970ab7ddd3e1081a06ff988c151daff7c631aa4bcd25a4aff4ba5 |
| SignalResearchStrategyEvaluator.cs | 1b34e9d6b9f4445c2db1fda3253903493ba1b498a3e055e1d7b0bf0959b89f68 |
| SignalResearchWaveEvaluator.cs | 31fd208964745a4eaa327e3a70c1dd73fe0bef076e79355d3112e493bc84b8e9 |
| SignalPriceLevels.cs | 31f024eb3aed33cb98095da040562780ddbe9333c50de86303b0c45fd539781b |
| DonchianFlowSignalEvaluator.cs | 6d8c727edb414af796b0534aa5f2808d1e5548cea331952423f7c49734fab3bd |
| BoundaryRejectionSetupEvaluator.cs | cf564939306a9e780a51061c484cf19d1bf710c33d586409d7597f9710c34ec5 |
| CenterRetestSetupEvaluator.cs | 47104a8d79911a232cdfb968f88051eb92d77c529893ad2a395e53b68e2a520e |

Baseline source remains recoverable from the named commit; dirty deployment notes are not a clean release artifact. Canonical FINAL_TECH_SPEC.md is not an amendment target.

## Implemented engineering evidence and remaining scope

| Area | Local result | Boundary / unresolved work |
|---|---|---|
| Lifecycle / delivery | Ordered Observe advances expiry; Continued/OverlapLinked remain journaled but unsent rows become terminal Suppressed | No historical journal rewrite or deployed-service cutover |
| Structure / regime | Existing Core exports independent local/HTF timelines, zones, HH/HL/LH/LL, breaks/retests and actual channel/oscillator values; regimes retain hysteresis and causal state | Regime tuning and family admission effects are unapproved research, not production vetoes |
| Trade plans | Detached versions use local structural stops, nearest local/HTF obstacles, conservative ticks and separate target/stop cost estimates | No account sizing, portfolio authorization, venue quantity approval or automatic order authority |
| Flow context | Separate pullback/reversal hypotheses; all three families and directions tested against intact vs broken HTF structure even when swing direction lags | Candidate filtering is not an independent revised-entry replay or evidence of better expectancy |
| Evidence / charts | Read-only bounded sidecar verifies source revisions and exact baseline profile hash; immutable JSON/SVG/text, actual Chromium preview, typed setup event separate from anchor/confirmation | Reconstructed detector time is explicitly Core replay, not a historical live processing receipt; unmatched detectors remain UNKNOWN |
| Telegram | Explicit scoped worker uses existing durable leases/attempts/receipts, verifies exact Core SVG and pins payload/destination; Ready-only sendDocument and typed scenario/position categories | Only fake-API acknowledgment/lost-response tests and actual dry-run were performed; no external Telegram acknowledgment or production integration is claimed |
| Comparative research | Ten Donchian dimensions, Flow ablations and fixed/runner exits have distinct predeclared questions | All comparative trading results remain UNKNOWN; seven-period frozen data, costs/fills/portfolio assumptions and acceptance declarations are not established |

Targeted Release builds of Core.Tests and IntegrationTests passed with zero
warnings/errors. Core structure/plan/price-context/strategy callers passed
114/114. Telegram/journal profiles passed 63/63, selected persistence/recovery
consumers 10/10, and offline/native/DONCHIAN/timeframe callers 16/16 (the latter
overlaps the consumer selection; these counts must not be summed as unique).
Changed-file format verification passed. Tests include source-config mismatch,
artifact corruption, conservative level equality, causal close availability,
lost response without resend, restart and all three Flow families LONG/SHORT.
Core setup-clock changes passed the 114-case profile and Release builds.
The entry-geometry continuation passed the 63-case Telegram/journal and
16-case native/offline profiles, zero-warning Release build and scoped format.
Detector fixtures retain the actual breach/breakout/extreme/compression bar and reject future clock
tampering without changing the source journal.

Actual local smoke: `artifacts/signal-quality-entry-geometry-1896126107/study.json`.
On the existing BTCUSDT CenterRetest 15m/1h public capture it reconstructed one
unique baseline candidate, zero repeats, one applicable structural-plan
decision: Ready 0, Rejected 0, Unknown 1. Venue/economic policy is deliberately
unapproved. Comparison remains UNKNOWN and automatic execution false.
The actual SVG was viewed in Chromium. Unknown SL/TP are labeled, not invented.
An earlier immutable export correctly rejected changed effective close
availability; the final run used a new directory without replacing old evidence.
The CenterRetest detector event is the 14:45 UTC closed bar, distinct from the
older structural anchor; detection and confirmation legitimately coincide.
Its `causal-core-replay` clock is persisted and plotted separately from anchor
availability. Original journal hashes remain identical; no live clock was
fabricated or original record amended.
`signal-entry-geometry-v1` now stores family-specific reference/ATR distances,
directional close quality and candle range/ATR without adding a filter. LONG
and SHORT tests preserve negative Donchian distance inside a channel, reject
future reference levels and keep missing ATR Unknown. The initial Donchian
test fixture incorrectly used 15m/HTF provenance; it was corrected to native
30m/setup-only provenance without weakening the production contract. The
real CenterRetest sample retains unknown stop/obstacle distances because its
venue/economic policy is unapproved; geometry is not an execution permission.

Actual scoped `quality-telegram --dry-run` returned eligible 0, sent 0,
credentialsRead false; the requested isolated delivery database was not created.
No private endpoint, account, Demo grant, active configuration/service, protection,
remote repository or real Telegram destination was changed. These are software
and local-data observations, not seven-regime backtests, portfolio statistics,
improved profitability, original-Pine parity or authorization to execute.

State machines remain separate: setup/confirmation baseline episodes;
Observe/expiry/cancel/rearm projection; per-symbol/TF pending/confirmed regime;
Unknown/Rejected/Ready detached plans; and Pending/Leased/Sending plus durable
transport outcomes. Ambiguous delivery is terminal, not a retryable success.
Neither a chart nor a Ready research plan can mutate a position or protection.

T010/T011 extend this beyond the original candidate-filter export: atomic shared
publication identity; independent pending setup/price-confirmation snapshots;
actual local family-specific invalidations; HTF-aware Donchian provenance;
and explicit, separately versioned holding observations. Legacy baselines and
policy defaults remain readable and unchanged.

Latest software proof: Core 113/113, Integration 66/66, selected native
persistence callers 8/8 and holding replay 5/5 passed. Release builds have zero
warnings/errors; scoped format and targeted locked restores passed.
Fresh actual spread/depth is now required for qualified publication. Synthetic
transport fixtures identify their book evidence as synthetic; no actual order
book, fill, venue rule or account budget is invented in retrospective data.

The seven-window `quality-replay` request is predeclared in
`signal-quality.retrospective.example.json`. Official ZIP/CHECKSUM capture,
all entry/holding trials, code/configuration hashes, frozen split/replay input
and first OOS views precede calculation. Its output directory is
`artifacts/signal-quality-retrospective-v1`; original archives/manifests/views
remain intact. T013's computation-only amendment in
`artifacts/signal-quality-retrospective-compute-v3` completed with exit 0.
T012/T005/T007 accept software/descriptive results, not an economic edge.
T014 separately records missing promotion prerequisites.

Holding observations distinguish fixed structural target, partial target with
13-channel runner, trailing 13, trailing 21 and reverse-55 observed-at-close
then next-open exit. Stops are monotonic, initial invalid geometry is rejected,
missing paths and open remainders are censored, and same-bar SL/TP ordering is
ambiguous. Entry uses the immediate next open under the explicit zero-latency
model, not a guaranteed fill at signal close. MAE/MFE fields are whole-OHLC-bar
extremum bounds; the intrabar exit bar may include post-exit prices. They must
not be described as exact executed-position excursions.

No profitable threshold, automatic execution policy, current-shortlist
survivorship correction, observed historical latency/fill parity or original
Donchian Pine equivalence has been established. Net PnL and account drawdown
remain unknown without their actual cost/fill/allocation inputs; overlapping
independent price-reference returns are not an account equity curve.

T013 retains identical public price-context contracts on eight original
SMA/RMA serialized hashes. Causal ATR/prefix caches avoid per-pivot recomputation;
regime fingerprints hash actual used inputs rather than whole histories.
Legacy regime checkpoints preserve their old fingerprint convention.
Full-input `At` and consumer-prefix `ObservedAt` have distinct diagnostic
semantics. An intermediate compute-v2 incorrectly used the former and was
stopped; outputs were retained rather than accepted or relabeled unseen.
After correction, original BTC 15m/30m/1h cumulative observation counts
83/222/286 and pattern/guard/lifecycle event/episode/regime semantics match.

Chart export now retains bounded actual Core visible evidence plus full frozen
dataset hash, not independently reconstructed indicators. A saved BTC 1h/4h
SVG (80,551 bytes) was inspected in Chromium: actual candles, stepped local/HTF
levels, zones, ATR center/channel and setup/confirmation clocks are visible.
Unavailable venue/economic plan values are explicitly UNKNOWN, not fake trading
levels or an executable signal. Trial/TF representatives are chosen first in
frozen input order, not by subsequent performance; compact observations and
all-bar regime/quality/rejection diagnostics are retained for every cell.

## Completed retrospective results

Source: `artifacts/signal-quality-retrospective-compute-v3/report.json` and
`report.md`, with immutable `observations.json`, per-cell diagnostics and frozen
receipts. There are 29 entry versions, five separately versioned holding models,
770 aggregate comparisons and 108,625 per-period/split/instrument/family/TF/
direction/regime/exit metric cells. Zero-opportunity comparisons are retained.
The same original OOS views were reused, not presented as fresh validation.

### Coverage and denominators

| Predeclared window | Available cells | Observations | Unique |
|---|---:|---:|---:|
| strong-fall | 57 | 4446 | 3969 |
| strong-rise | 72 | 5240 | 4632 |
| wide-range | 54 | 4033 | 3415 |
| narrow-range | 72 | 5440 | 4832 |
| high-volatility | 33 | 2112 | 1819 |
| compression | 72 | 5142 | 4520 |
| transition | 72 | 4956 | 4413 |

Total: 432 of 525 cells, 93 explicit missing archives, 31,369 observations,
27,600 unique and 3,769 repeated. Of unique observations, 18,875 have ordered
unrounded reference geometry, 8,167 are rejected and 558 unknown. Geometry Ready
is **not** venue/economic/publication readiness. Across all five holding models:
94,179 closed, 106 ambiguous and 90 rejected next-open references; this capture
has no censored/missing paths. These are dependent model observations, not 94,179
independent executed trades. Baseline counts are formulas, not unavailable live
Lane B/C/OI/prints/book admission.

The window names are manual selection labels. Actual entry-window shadow
diagnostics include all five known regimes in each window, not a homogeneous
label. For example, the wide-range window contains 1,934 Range and 1,262
TrendDown evaluations; narrow-range contains 3,123 Range evaluations. This does
not prove verified broad/narrow-sideways coverage or justify regime vetoes.
The shortlist is conditional, not a reconstructed historical full universe.

### Five selected profiles

OOS fixed-target **conditional gross price-reference means**, in percent of
entry price, without costs/funding/fills. Structural Flow is the separate
pullback version; reversal records remain separate in the full report.
Unique and resolved are distinct denominators; means exclude unresolved paths.

| Profile | Baseline unique / resolved | Revised unique / resolved | Baseline gross mean % | Revised gross mean % |
|---|---:|---:|---:|---:|
| Flow ATR 15m | 939 / 939 | 140 / 71 | 0.3114 | -0.4837 |
| Flow ATR 30m | 485 / 485 | 45 / 30 | 0.9856 | -0.7111 |
| Flow Stochastic 15m | 1232 / 1232 | 244 / 75 | 0.0533 | -0.0945 |
| Donchian + Flow 30m | 227 / 138 | 167 / 47 | -0.1159 | 0.7124 |
| Donchian + Flow 1h | 94 / 59 | 81 / 11 | 0.5301 | -1.7913 |

No general improvement is demonstrated. In particular, fewer Flow opportunities
did not improve this fixed-target observation model. New Flow ATR 15m has gross
PF 0.3793 despite 60.56% wins; average win 0.4880% versus loss -1.9760%.
New Stochastic 15m has gross PF 0.7236 despite 78.67% wins. These observations
cannot supply a profitable net-RR threshold. The 30m Donchian positive subset
does not prove an execution edge or transfer to 1h. All validation results and
negative/non-selected families remain available in the full report.

### Donchian one-factor comparisons

Each row is its own version relative to `donchian-structural-space-v1`, not a
combined tuned strategy. OOS fixed-target means use resolved paths only.
`baseline` retains the described original entry reconstruction, not verified
author Pine parity or a complete author exit system.

| Version (all v1) | 30m resolved | 30m gross mean % | 1h resolved | 1h gross mean % |
|---|---:|---:|---:|---:|
| baseline-DonchianFlowBreakout | 138 | -0.1159 | 59 | 0.5301 |
| donchian-structural-space | 47 | 0.7124 | 11 | -1.7913 |
| donchian-price-wma | 78 | 0.4713 | 17 | -2.9108 |
| donchian-close | 31 | 0.5654 | 7 | -2.9971 |
| donchian-retest | 15 | -0.0873 | 1 | 0.4063 |
| donchian-htf-aligned | 19 | 0.5523 | 1 | 0.9298 |
| donchian-floor-tenth | 49 | 0.7242 | 11 | -1.7913 |
| donchian-floor-tenfold | 48 | 0.8028 | 11 | -1.8060 |
| donchian-stop21 | 50 | 0.8678 | 11 | -3.4116 |
| donchian-stop34 | 50 | 0.8479 | 11 | -3.6875 |

The absolute bodyFloor is price-scale-sensitive: on 1000PEPE 30m the control
has 7 observations/5 unique, tenth 6/5, tenfold 10/6. Differences also occur on
ADA/DOGE/TRX/XRP; no universal floor was selected. Close quality and signed
entry-from-55/ATR are retained, not used as post-hoc cutoffs. Control OOS
close/return correlations are 0.1653 (30m) and 0.2529 (1h); distance/return
correlations are 0.0100 and -0.0279. Correlations use non-null resolved pairs;
the association `samples` field counts unique opportunities, not independent
pair observations. Confounding, small samples and overlapping markets prevent
causal/admission claims. Retest/HTF-aligned 1h each has one resolved path.

### Holding extended trends

Same Donchian structural-control entries, OOS; different explicit exit versions.
Partial fraction 0.5 remains an unapproved research assumption. Initial stops
and monotonic trailing are frozen; reverse55 confirms at close then uses the
immediate next open under the stated zero-latency model.

| Exit (ohlc-reference-v1) | 30m gross mean % | 30m mean hours | 1h gross mean % | 1h mean hours |
|---|---:|---:|---:|---:|
| FixedTarget | 0.7124 | 2.8061 | -1.7913 | 11.0000 |
| PartialTargetTrailing13 | 0.7690 | 11.8265 | 0.5723 | 21.9091 |
| Trailing13 | 0.6368 | 11.8265 | 2.5123 | 21.9091 |
| Trailing21 | 1.2981 | 16.3980 | 6.5266 | 43.0000 |
| Reverse55 | -0.1195 | 25.8367 | 10.4270 | 64.9091 |

30m fixed/partial have 47 resolved and 2 ambiguous paths; other 30m models
have 49 resolved. All 1h models have only 11 resolved. Holding longer can
capture different paths, but this is not an approved winner: reverse55 is
negative on 30m, while its 1h result is based on a small dependent subset.
No universal exit or automatic strategy cutover was selected.

### Regimes, overlaps, economics and release gate

Flow pullback requires intact aligned HTF; reversal separately requires local
CHoCH in opposing HTF. Regime-specific records are preserved. Across TFs,
reversal ATR/RSI/Stochastic have only 4/3/1 resolved OOS fixed-target paths.
No family/regime veto is justified by those samples. Both successful and
rejected setup/geometry records remain available; nothing was tuned after OOS.

The predeclared 96-hour overlap diagnostic counts 1,301,158 same-instrument,
26,691,919 cross-instrument and 593,683 opposite-direction pairs. These count
overlap, not estimated return correlations or an executable portfolio. No IID
confidence/p-values, independent-sample total, additive equity or account
drawdown is inferred. MAE/MFE remain whole-bar bounds, not exact excursions
before intrabar exits. PF/win/average win-loss/median/tail/duration and explicit
ambiguous/unknown fractions are in report.json.

Net expectancy, net PnL and maximum account drawdown remain UNKNOWN/null:
approved thresholds/cost policies, historical spread/depth/funding/fills,
PIT venue rules and account allocation are absent. P15-M04-T014 is BLOCKED on
those inputs, verified regime coverage and an untouched predeclared confirmation
set. The old OOS journal is not reset. No automatic publication/execution grant,
current service/configuration change or profitability claim follows.

### Final chart surface

All 51 saved decisions were rendered separately into `charts-layout-v2/`.
`render-amendment.json` binds source JSON, evidence and SVG hashes and the new
renderer assembly. Only labels/full UTC dates changed; no indicator or strategy
was recomputed. Actual Donchian SVG in Chromium shows separated Entry/SL/TP,
ATR and six Donchian legends, stepped structure and price-WMA panel.
Research plans with missing venue rules still show UNKNOWN SL/TP; these are not
published trading signals. Temporary rendering/measurement helpers were removed.

## Conditional checks and range coverage — T015

The six remaining checks are resolved as checks, not silently promoted into
successful trading acceptance. Missing inputs produce an explicit UNKNOWN
outcome; T014 retains the separately blocked approval/data work.

| Check | Observed outcome |
|---|---|
| SL side/tick/risk/uncertainty/budget/venue | Existing structural and shared-risk guards pass; absent account/capacity evidence blocks shared risk. Detached quality geometry/publication has no order-size or execution authority. |
| Fixed/partial/trailing/opposite exit | Five explicit versioned reference policies remain separate; mirrored reverse55-next-open and trailing21 regressions pass. No production winner/exit was selected. |
| Broad range | Actual 30m Range widths are larger in the existing wide window for BTC/ETH; BTC 1h has no classified Range bars there. Whole-window/multi-market acceptance is not established. |
| Narrow range | Actual Core Range widths and denominators are measured in the existing narrow window, not inferred solely from its name. |
| Net expectancy / PnL when costs/fills are known | Known-cost and partial-cost paths are regression-tested. Historical costs/fills are not known, so actual net expectancy/PnL stay UNKNOWN/null. |
| Maximum account drawdown with explicit portfolio model | No approved allocation/equity path exists for these overlapping research records. Drawdown stays UNKNOWN/null even when individual net price returns are known; never fabricated as zero. |

`artifacts/signal-quality-range-coverage-v1/report.json` is an explicitly
post-study descriptive audit, not untouched OOS. It uses the first two frozen
symbols (BTC/ETH), existing 30m/1h cells and the two already registered range
windows. Native OHLCV/quote volume is reloaded from checksum-verified cached
archives, with networking disabled. Input hashes and exact price configuration
are retained. `MarketStructureSeries.ObservedAt` and `MarketRegimeProjector`
use the same warmup/cuts/shadow policy as the completed study; all 16 per-split
Range counts match its saved diagnostics.

Width is the actual Core channel width divided by its center, times 100;
the following values are medians over classified Range bars, not arbitrary
broad/narrow trading thresholds. Zero Range bars mean unavailable, not width zero.

| Instrument / TF / split | Wide Range bars / all | Wide width % | Narrow Range bars / all | Narrow width % |
|---|---:|---:|---:|---:|
| BTC 30m validation | 21 / 48 | 4.0608 | 35 / 48 | 0.3960 |
| BTC 30m OOS | 27 / 48 | 3.4176 | 18 / 48 | 0.1301 |
| BTC 1h validation | 0 / 24 | UNKNOWN | 13 / 24 | 0.4785 |
| BTC 1h OOS | 0 / 24 | UNKNOWN | 3 / 24 | 0.2026 |
| ETH 30m validation | 2 / 48 | 3.8732 | 15 / 48 | 0.4623 |
| ETH 30m OOS | 12 / 48 | 5.5233 | 11 / 48 | 0.1379 |
| ETH 1h validation | 4 / 24 | 6.9277 | 7 / 24 | 0.6731 |
| ETH 1h OOS | 0 / 24 | UNKNOWN | 6 / 24 | 0.3293 |

The 30m contrast is observed, not a causal strategy improvement. Small/zero
1h samples and the unapproved shadow classifier prevent a complete broad-range
claim. No data or threshold was selected after seeing returns, no fee/account
input was invented, and original studies/OOS journals remain unchanged.

Final T015 verification: Release Replay/Integration builds have zero warnings;
47/47 risk/geometry, 10/10 holding and 3/3 statistics tests pass, as does scoped
format. Known net price-return averages are not account PnL; partial cost
coverage cannot become a full-sample net expectation. Temporary coverage helper
is removed; this audit records the Core method, inputs and coverage limits.

