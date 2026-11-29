# Price-context versions

`TradingBot.Core.PriceContextFeatureCalculator` exposes a pure
`Calculate(input, cursor, configuration)` contract. The original
`price-context-v2` remains supported with unchanged replay behavior.
`price-context-v3` and `price-context-v4` are explicit alternatives for
conservative structural warmup recovery; neither is a default or a
strategy-validation result. All versions read no clock, network, persistence,
or execution state.

## Isolated signal-quality evidence

`CalculateStructureTimeline` exposes the existing structural transitions for
either native setup history or native HTF history. Its channel is calculated
from that same history; callers cannot accidentally attach local ATR to HTF.
`MarketStructureEvaluator` names consecutive same-kind swings HH/HL/LH/LL
(strict comparisons; equal anchors remain explicit). HH+HL is Up, LH+LL Down,
equal/mixed expanding or contracting extremes Range; insufficient pairs Unknown.
These are versioned research definitions, not validated profitability labels.

A buffered closed-price break of pre-bar structure is BOS when it agrees with
the previously available swing direction, CHoCH when it opposes it, otherwise
Break. RoleReversal is emitted only when the actual Core post-bar slot has
changed role. A later closed bar intersecting the frozen zone and holding the
anchor is a first Retest; a subsequent opposite buffered close is Reclaim.
Neither wick-only crossing nor a pivot confirmed on the breaking bar is
retroactively used as pre-bar structure.

Zones retain extremum, confirmation and availability separately. Role
availability is a separate timestamp/sequence: a broken resistance cannot be
painted as historical support before its actual reversal. Core also exports
its ATR-channel trace and prior-bar Donchian 13/21/34/55/89/144 evidence.
The SVG renderer projects those values; it does not calculate indicators.

Derived structure/channel/oscillator points use `ClosedValueAvailableAt`, the
maximum of raw availability, event time and bar close. Raw receipt metadata is
preserved unchanged; a timestamp just before exchange close cannot expose a
finished plotted value early. Closed-bar prefix and delayed-pivot fixtures cover
this boundary. Seed-loaded structure starts at its actual availability rather
than being back-painted onto historical extrema.

`MarketRegimeProjector` is partitioned by instrument/TF and explicit policy,
requires distinct closed-bar confirmations, preserves pending state across
serialization and rejects duplicate/conflicting/late progression. Compression
is a strict new normalized-width minimum over the declared prior window;
trend requires matching swing direction and center slope. Trend efficiency,
normalized ATR and nullable spread/depth remain separate observations.
Unapproved/missing window or confirmation parameters produce Unknown.
No strategy veto or order authorization consumes this shadow classification.

`StructuralTradePlanEvaluator` takes only causally eligible active zones.
The local opposite-side zone supplies the structural stop; the nearest
forward local/HTF obstacle supplies the target. A zone straddling entry is
not skipped for a more attractive target. Stop rounding increases modeled
risk; target rounding never increases modeled reward. Unknown venue ticks,
costs, applicable funding or unapproved economic limits cannot become Ready.
Net R/R divides target net return by stop distance **plus stop-side costs**.
Exit fees scale with exit/entry notional. Every percentage is an unleveraged
price-equivalent percentage of entry, not margin/equity/account performance.
The detached research contract cannot be passed as a SignalRecord/order.

`SignalQualityEvaluator` is a detached candidate-filter experiment, not a new
execution profile or an independent entry/exit backtest. Flow pullback and
countertrend reversal have different versioned hypotheses. Pullback requires a
reaction at pre-bar local structure, matching HTF swing direction and intact
eligible HTF support/resistance at both the local entry and latest closed HTF
price. A stale HH/HL label cannot admit LONG after that HTF support has broken;
SHORT is symmetric. Countertrend requires opposing HTF and a local confirmed
CHoCH instead. Regime remains an observation, not a universal hard trend gate.
Unknown local/HTF structure and mismatched current-bar entry references stay
Unknown. The offline sidecar verifies the original consumer's configuration
hash before reconstructing indicators.

`SignalResearchStrategyCandidate.SetupDetectionBar` retains the actual Core
detector's start independently from pivot anchor and confirmation: breach for
reclaim, breakout for retest, first oscillator extreme for Flow, compressed bar
for expansion. This transient field is excluded from legacy candidate JSON;
baseline formula/reason strings are unchanged. The Flow trace API returns its
current candidate from the same wave pass rather than recalculating oscillators.

The offline sidecar saves a typed `SignalSetupDetection` with source event ID,
close, effective availability, stable sequence and explicit `causal-core-replay`
clock basis. Quality construction requires exact equality with a saved causal
local frame; future, foreign or changed timestamps are rejected. Boundary and
Center use replayed Core confirmation evidence; the pinned close-only Donchian
journal identifies its trigger, not its prior channel anchor. Setup detection
can legitimately coincide with confirmation for one-bar families.
This is reconstructed algorithmic evidence, not an invented live receipt.
Unknown/unmatched detectors remain Unknown. Optional null evidence is omitted
so older detached records retain their canonical representation.

### Entry-quality observations

`SignalEntryGeometryEvaluator` saves directional close location (0..1), candle
range/setup ATR and signed entry-to-reference, stop and nearest-obstacle ATR
distances. References are family-specific: actual channel center/boundary,
pre-bar structural reaction level, frozen setup pivot, compressed-bar boundary
or prior Donchian 55. These are observations, not an added admission filter.
Negative entry distance remains negative when a wick breakout closes inside.
Missing/zero ATR, unavailable references and absent structural plans retain
nullable values and explicit reasons. Future Donchian levels are excluded;
no absolute-value conversion, ATR stop substitute or numeric threshold fills
the gaps. Values are stored in hashed decision evidence, not recalculated by
the renderer.




## Causal histories and provenance

The input contains independent closed-bar histories for setup and HTF
timeframes. Each history carries its own explicit timeframe and
`HistoryStart`; the calculator never selects, aggregates, or synthesizes HTF
bars. Caller-supplied price-volume observations are separate from both
histories.

Bars and observations retain event time, receive time, availability time, and
stable processing sequence. A value is eligible only when all causal bounds
are at or before the supplied `CausalEventCursor`. Future, late, duplicate,
conflicting, pre-history, and gapped values remain visible through stable
quality reasons. Duplicate payloads are collapsed deterministically;
conflicts and gaps block numeric readiness. Canonical ordering uses ordinal
identity fields and exact decimal values, so input permutations and current
culture do not change results.

## Explicit configuration

The configuration has no inferred periods, multipliers, timeframes, or enum
values. It explicitly selects:

| Group | Fields |
| --- | --- |
| Structural pivots | positive `PivotLeft`, `PivotRight`, `AtrPeriod`, `AtrMode`, `LevelBufferMultiplier` |
| Local channel | `CenterKind`, `CenterPeriod`, optional HLC3 smoothing (`EMA` or `RMA`), `WidthKind`, `ChannelWidthPeriod`, `ChannelWidthMultiplier` |
| HTF context | `HtfFastPeriod`, `HtfSlowPeriod`, MA kind, and confirmation count `1..3` |
| Volume features | optional `VwapWindow`, `PocWindow`, and positive `PocBinSize` |

Missing, negative, overflow-sized, unsupported, or mismatched configuration
values produce feature-local `UnknownConfiguration` output with stable
diagnostics. Checked arithmetic produces `UnknownOverflow`; no numeric
sentinel represents an unknown result.

Pivot identification is independent from ATR buffer calculation: when the
left/right window is valid but ATR buffer configuration is missing, confirmed
pivots remain `Ready` and expose nullable ATR/buffer evidence. Structural
levels still require a valid ATR mode, period, and level multiplier and remain
`UnknownConfiguration` until those fields are supplied.

## Strict pivots and structural levels

A low pivot is strictly below every available neighbor in its left and right
window. A high pivot is strictly above every neighbor. Equal extrema and
plateaus are not pivots. A pivot is unavailable until its complete right
window has closed and all observations are available. The result retains the
pivot bar, complete window, left/right periods, confirmation close time,
availability time, stable sequence, event and receive times, and the ATR
value used for its level buffer.

The latest confirmed low is support and the latest confirmed high is
resistance. A pivot whose confirmation-time history cannot produce the
configured ATR has no buffer; its evidence remains visible with nullable
ATR/buffer, while structural levels report `UnknownWarmup`. No zero buffer is
substituted. The buffer is frozen as `ATR * LevelBufferMultiplier` at pivot
confirmation. Existing levels are checked on each closed-bar close before
pivots confirmed on that close are registered. Support breaks only when
`close < anchor - buffer`; resistance breaks only when
`close > anchor + buffer`. Equality and wick-only moves do not break a
level. A break changes the same level's role while retaining its anchor,
buffer, and provenance. New confirmed lows replace support and new confirmed
highs replace resistance. A broken source slot is cleared and the opposite
slot receives the broken level. Inverted active levels are `UnknownQuality`.

Structural transitions, channel inputs, and ATR windows are ordered by causal
availability and stable sequence. A delayed bar enters the numeric series when
it becomes available; it is not inserted into an earlier point in the series
or used to rewrite an already replayed transition.

### Versioned structural warmup recovery

In v2, an early pivot without confirmation-time ATR leaves the structural
result `UnknownWarmup` for the entire replayed history. In v3, each affected
slot remains explicitly uncertain, with bounds on possible anchors. A later
closed bar that could break an uncertain level also makes the opposite slot
uncertain, because a break reverses the level's role. A known break or a new
ATR-backed pivot can replace a slot only when the transition is causally
determinate. Structural state becomes Ready only when neither slot remains
uncertain; no missing buffer is assigned a value.

In v4, alternatives retain correlated support/resistance identities rather
than merging each slot independently. An unknown buffer branches only where
a break is possible; a closed bar or confirmed pivot can make alternatives
converge. Ready requires every remaining alternative to be the same fully
known pair. With P confirmed pivots there are at most `(P + 1)^2` pairs; this
is a computational bound, not a trading threshold.

While HTF structure is uncertain, both recovery versions discard pending and
confirmed HTF regime state and require fresh confirmation after recovery.
Historical uncertainty is retained in pivot evidence. Each changed formula
requires new profile and manifest identities; previous frozen journals and
reports are not rewritten.

## Local channel and trend

The center is an explicit EMA or RMA of close, or HLC3 (`(high + low + close) /
3`) smoothed by the caller-selected EMA or RMA. Width is either ATR times its
explicit multiplier or population standard deviation of close times its
explicit multiplier. Width has its own period. Population standard deviation
uses a deterministic decimal square root implemented with BCL `BigInteger`
and rounds to the nearest representable decimal with ties to even.

Local trend uses the current closed bar and the current and prior centers:

* Bull when current center is greater than prior center and close is at least
  current center;
* Bear when current center is lower than prior center and close is at most
  current center;
* Neutral otherwise.

## HTF context

On each distinct closed HTF close, a candidate is Bull when
`close > support` and `FastMA > SlowMA`, Bear when `close < resistance` and
`FastMA < SlowMA`, and Neutral otherwise. A missing direction-relevant level
is `UnknownWarmup`. The explicit confirmation count is the number of
consecutive distinct closed bars required, including bars with the same close
price. A duplicate copy of one bar is deduplicated and does not increment the
count. A candidate change starts at one, unknown resets the count to zero, and
the last confirmed regime is retained. Before the first confirmation,
confirmed regime is null with pending candidate/count exposed.

The EMA, RMA, true-range, and decimal mean kernels are shared with
`RollingIndicatorCalculator`; their operation order remains unchanged for
`rolling-v1` consumers. Price-context contracts live separately from the
calculator, and population standard deviation uses its own deterministic
`BigInteger` square-root routine.

## Exact price-volume features

VWAP and POC consume only the exact caller-supplied price-volume observations.
OHLCV bars are never converted into a typical-price substitute. VWAP uses the
configured observation window and exact price-volume products. POC uses the
configured positive bin size and deterministic lower-bin tie breaking.

All outputs retain state, nullable values, warmup counts, completeness,
canonical provenance, and stable reasons. Strict `CoreJsonSerializer` output
round-trips without unknown properties. This contract adds no strategy,
risk, execution, ranking, or persistence behavior.

## Independent structural setup research

`RevisedSignalSetupEvaluator` consumes the same closed Core local/HTF timelines,
not a renderer's indicator reconstruction. Its snapshot contains only pending
pattern evidence: detected/extreme bars, frozen level/opportunity anchor,
retest bounds, compression width, causal cursor and duplicate-input hash.
It is not a second order/position lifecycle. Confirmed events feed the existing
`SignalScenarioProjectionEngine`; Observe advances expiry even without a setup.
The explicit `IndependentStructuralAnchors` rearm policy permits distinct
confirmed anchors while retaining same-anchor suppression after restart/terminal.
Legacy policy JSON omits the false flag and keeps family-level rearm unchanged.

- Boundary rejection: a closed boundary touch/reclaim plus reaction at a
  pre-bar confirmed structural level; range/aligned context or confirmed CHoCH.
- Center retest: closed center reaction at local structure in intact matching HTF.
- Failed breakout/reclaim: closed buffered structural breach, then later closed
  reclaim; stop behind the observed false-break extreme plus the configured
  wick buffer. Reclaim is not inferred from an oscillator.
- Breakout/retest/continuation: buffered closed structural break, later price
  retest, then close beyond that retest's extreme; breaking the retest invalidates
  the pending entry. Stop belongs to that retest, not a universal ATR substitute.
- Flow ATR/Stochastic/RSI: a pre-existing structural level and an actual extreme,
  recovery into the interior and a later closed price reaction. Trend pullback
  requires intact matching HTF structure; countertrend reversal separately
  requires opposing HTF and local confirmed CHoCH since detection.
- Compression/expansion: a newly compressed actual channel width relative to
  the configured past window, then expansion and close beyond the frozen range.
- Donchian: original described Flow versus price-WMA, wick versus close,
  immediate versus later retest, HTF alignment, bodyFloor and stop 13/21/34 are
  separate trial versions. The opportunity anchor is confirmed local structure;
  the stop source is separately retained. Rolling channel extrema do not create
  new opportunity identities merely because another candle closed.

Every buffered synthetic structural observation becomes available at the
confirmation bar where its ATR/buffer is known; older extreme timestamps do not
backdate that availability. Gaps reset pending patterns; duplicates are inert,
conflicting identities and late cuts cannot advance state, expiry is explicit.
No regime label by itself is a publication trigger.

`StructuralTradePlanEvaluator` shares stop/nearest-obstacle selection with
unrounded `ObserveGeometry`. The latter explicitly has `IsVenueValidated=false`
and never grants an order or publication admission. Donchian 89/144 are additional
actual Core obstacles, not permission to skip a nearer local/HTF zone.
`EvaluateCurrent` omits only historical Donchian plotting points; current channel
values, extrema sources, structure and cuts equal full evidence. Saved chart
exports request full history from that same Core timeline.

HTF-aware Donchian research uses provenance format 4 with actual closed context
references; original format-3 setup-only records remain unchanged. All source
and derived structural references carry causal times/sequences and hashes.
Qualified publication additionally requires a fresh actual spread/depth
observation. OHLCV and estimated spread costs do not satisfy that requirement;
order-size, account budget and private execution gates remain separate.

## Exact offline prefix caching and visible evidence

`CausalAtrIndex` shares one identical SMA/RMA operation sequence across monotone
causal pivot prefixes; delayed/reordered eligibility or arithmetic overflow uses
the original per-cut kernel. No pivot is exposed before its right confirmation
window. Eight original public-contract JSON hashes cover both ATR modes.

`MarketStructureSeries` caches full actual Core calculations only for contiguous
native closed bars with equal event/receive/availability/close clocks. Each cut
still selects confirmed pivots/events, actual prefix zones and channel provenance;
future/noneligible reasons and completeness match the ordinary calculator.
`At` matches a full input with future/noneligible diagnostics; `ObservedAt`
matches the already received replay-consumer prefix and does not invent future-
archive diagnostics. The retrospective consumer uses the latter. Both paths
are compared against ordinary Core at closed local and HTF cuts.
Warmup, uncertain/inverted levels, unsupported clocks and future data-quality
problems use ordinary per-cut calculation. This is an offline acceleration, not
permission to use modeled clocks in live ingestion.

New shadow-regime snapshots identify `regime-used-inputs-v1` fingerprints of the
actual scalar features and efficiency history used by classification. Legacy
snapshots without that field retain their original full-evidence fingerprint,
including omission of the new optional channel ATR field. Neither classification
nor persistence recovery is silently migrated to another input-hash convention.

`SignalDecisionVisibleEvidence` trims plotting history, not indicator computation:
the chart keeps actual Core levels/trace points and current scalar evidence.
`SignalEvidenceWindow` binds visible starts to the full frozen dataset hash.
Donchian price-WMA variants plot actual price WMA, not substituted baseline Flow.
The compact window is display evidence, never a new replay dataset or a source
from which to recompute recursive indicators.
