## Owner scope amendment — 2026-12-06

The owner explicitly releases the formerly reserved historical T009 periods
for development-only Market Intelligence across BTCUSDT, ETHUSDT, SOLUSDT,
BNBUSDT and XRPUSDT, Spot/USD-M separately. The historical table below is
preserved as the previous draft, not a current untouched-data promise.
No earlier evidence, first-view receipt, frozen manifest or journal is rewritten.
Independent confirmation must use a new prospective sample under a separately
predeclared/frozen protocol; its sample, criteria and observation are not
silently supplied by this access authorization. T009 is not statistically DONE.

# Signal-only confirmation protocol — DRAFT, NOT APPROVED

No first view, filter promotion, publication permission or execution grant follows from this proposal. P15-M05-T009 and P15-M04-T014 remain BLOCKED. Previously viewed validation/OOS, including all Stage 1/2 windows, is development evidence forever. Existing first-view receipts are retained.

## Sources and population

- Conditional research universe: BTCUSDT, ETHUSDT, SOLUSDT, BNBUSDT, XRPUSDT Binance USD-M perpetuals. Historical listing/delisting, contract identifiers, quantity units, tick/step and source revisions must be bound at each cut. A current five-symbol list is not a reconstructed exchange universe.
- Level 1: official native 15m/30m/1h and closed 1h/4h context; taker-buy base/quote fields. Level 2: same-venue aggregate trades with UTC/rolling/caller-declared anchors. Level 3: settled funding, PIT OI and observed liquidation coverage. Level 4: synchronized Binance book with source sequence/recovery and original availability.
- Optional missing levels do not veto controls. A version explicitly requiring a level remains Unknown when it is unavailable. Bybit books cannot confirm Binance candidates without a separate cross-venue hypothesis.
- Binance Vision attribution and non-commercial research restrictions apply. Source-code licensing does not license production data use. New dataset access/legal assent and any commercial distribution need explicit approval. No geographic bypass.

## Proposed calendar (UTC, half-open)

| Partition | Proposed interval | Rules |
|---|---|---|
| Existing development | The seven already-viewed 2020–2024 windows recorded in signal-quality.retrospective.example.json | Sparse development only; not continuous years of coverage |
| New development pilot | 2024-01-01 to 2025-01-01 | Begin one symbol/week, then five symbols/month; inventory and checksum receipts before calculation; not yet fetched/approved under new access terms |
| Validation | 2025-01-01 to 2025-07-01 | Must remain unavailable to tuning until this protocol is approved and frozen |
| Walk-forward | 2025-07-01 to 2026-01-01 | Two chronological three-month blocks; no backdated tuning |
| Untouched historical confirmation | 2026-01-01 to 2026-11-01 | Candidate interval only: exclude every prior access, warmup and label dependency before approval; no price/return first view in this task |
| Prospective shadow | 30 consecutive UTC days after the selected release/configuration freeze | Separate operational acceptance; not a statistical confirmation substitute |

No new validation, walk-forward or confirmation input is viewed by the Stage 3 development commands. This revised historical calendar is NOT APPROVED and does not certify those dates untouched. Audit evidence, cache metadata, exclusion intervals and the precision pilot are in `artifacts/signal-stage-three-completion/`; unknown access history is not proof of no access. Prior inspected warmup, follow-up labels and whole cached months are conservatively development-contaminated. Missing dates, inadequate regimes or insufficient precision cannot justify optional stopping on profitability.

## Trial registry and outcomes

Freeze source/configuration/engine hashes, seed start, temporal cuts, each entry and exit version, opportunity identity, timeframe/context mapping, costs and exclusions before evaluation. Keep baseline controls and all adverse/empty/Unknown cohorts.

Primary shortlist: Donchian 30m/1h; Failed Breakout Reclaim 30m; Boundary Rejection 30m/1h; Flow Stochastic 30m; Flow ATR 15m/30m geometry diagnostic. This is research priority, not acceptance. Each family/TF is a separate hypothesis. Trend pullback and countertrend reversal are never pooled as one entry.

Exit controls: fixed target, half-target/trailing13, trailing13, trailing21, reverse55-close/next-open. Initial SL is frozen. Trailing cannot loosen. Dynamic reference objectives are not fixed take-profit orders. A farther objective behind an unbroken obstacle requires a new breakout confirmation, not an invented TP. Each entry×exit plan uses its own causal entry cut. Matching is one-to-one by detector/family/direction; ambiguous/unmatched keys remain reported.

Primary conditional estimand: opportunity-weighted mean modeled net unlevered price-equivalent return among eligible resolved scenarios, with all rejected, Unknown, ambiguous and censored denominators disclosed. Separate selection-policy estimand: declared accepted contribution per all detected opportunities (rejected known opportunities contribute no selected exposure; unavailable counterfactual outcomes remain Unknown). Do not describe this as independent publication profit, assign missing outcomes zero, or sum overlapping returns into an account curve. Actual execution is absent in signal-only.

Costs per leg (fee / half-spread / slippage): Base 4/1/1 bps; Elevated 6/2/3 bps; Stress 10/5/10 bps. Fees use corresponding entry/exit notional; latency, tick rounding and settled funding boundaries are explicit. A no-payment funding scenario is hypothetical, never observed historical zero. Required missing funding produces Unknown. These are sensitivity assumptions, not approved admission thresholds. Use ModeledEconomicReplay for finite-allocation scenarios, separately from per-signal returns.

## Proposed numerical criteria and rationale

All numbers below are proposals; no runtime admission uses them.

| Criterion | Proposed value | Rationale / interpretation |
|---|---:|---|
| Primary cluster-robust CI | 95% | Report estimation uncertainty, not IID trade-count precision |
| Net expectancy CI half-width | ≤0.10 percentage point | Precision target of 10 bps of entry price; revise before freeze if economically irrelevant |
| Dependence blocks per primary family/TF | ≥30 eligible UTC time blocks, with one/two-week sensitivity | Coverage proposal, not a guarantee of independence; the precision criterion can require more |
| Nonduplicated opportunities per primary family/TF | ≥200 | A coverage floor, explicitly not 200 independent trades; never substitutes for independent blocks |
| Mean net expectancy | Lower simultaneous CI >0 | Evidence against nonpositive net expectation under declared scenario only |
| Primary net PF | Lower simultaneous CI >1 | Avoid accepting high win rate with adverse payoff |
| Stress scenario expectancy | ≥0 point estimate, all outcomes disclosed | Cost robustness screen, not a guarantee |
| Required-input Unknown fraction | ≤5% | Denominator includes every declared opportunity; a missing source cannot disappear |
| Unordered SL/TP ambiguity | ≤2% | Above this level, obtain detailed paths or report inconclusive |
| Covered native entry intervals | ≥99% per primary symbol/TF block | Prevent selective date/instrument coverage; no forward-filled gaps |
| Signed directional robustness | No claim from only one side or one instrument | Report every dimension; missing or adverse strata cannot be silently pooled away |
| Prospective isolated reliability | 30 consecutive UTC days | Operational gate only, independent of statistical edge |

Connected components of overlapping setup-to-end label intervals across instruments, also linking observations in the same UTC week, are a conservative diagnostic. They may chain many weeks into one block; report the largest component and its sample fraction, never split it merely to pass a floor. The candidate primary construction is fixed UTC-week blocks, all instruments and paired variants together; remove boundary-crossing labels plus a guard of the frozen maximum horizon/availability dependency. Compare fixed two-week blocks with the same rule. Report purged counts and sensitivity to residual serial dependence; these blocks are NOT guaranteed independent. Development-only pilot: deterministic Python MT19937 seed 20261202, 10,000 whole-block resamples; opportunity-weighted ratio of block return sums to resolved counts; percentile 95% marginal intervals. Simultaneous confirmation intervals and Holm FWER 0.05 are separate requirements, not inferred from the marginal pilot. Freeze the exact CI implementation, seed, weighting, economic policy and an immutable trial registry before any held-out view. Proposed maximum confirmation horizon is the stated historical end; if the approved coverage/precision floor fails, verdict INCONCLUSIVE, not extension until profitable. Any extension is separately registered before its data become available, with a maximum calendar end and no interim profitability peeking.

Multiplicity: freeze the primary family/TF registry before first view; Holm familywise 0.05 across all primary hypotheses. Exit/feature variants outside that registry are exploratory and cannot become confirmatory after looking. No universal CVD, HTF or liquidity veto is assumed. Single-factor comparisons use the same covered opportunities and unchanged entry/exit; report excluded winners and losers, delay/displacement, MAE/MFE and cost sensitivity.

Purging removes training labels intersecting any later evaluation label/dependency interval, across instruments, not just within a symbol. Embargo is at least the greatest declared holding horizon (currently up to 96 hours), plus observed/modeled availability delay and any feature-confirmation right-window dependency. Warmup (including recursive EMA/Kalman seeds and 25-bar pivot confirmation) is read only from the prior development side; if it was inspected it is excluded from untouched claims. Freeze the exact source units, PIT tick metadata, latency/tick rounding, required funding coverage and all guards. Late revisions invalidate affected evidence, not rewrite previous decisions. Parameter changes require a new study and new untouched interval.

Accept a hypothesis only when every approved criterion, source/rights requirement and untouched-data gate passes. Reject when the simultaneous upper CI is nonpositive or the predeclared economic hypothesis fails. Otherwise INCONCLUSIVE. Software tests, a positive development slice, fewer signals or a build cannot close T009.

## Decisions requiring separate approval

1. This exact calendar, registry, estimand, numeric precision/economic/Unknown limits, clustering, multiplicity and stop rules.
2. New source terms/legal assent, intended non-commercial use and any later distribution rights.
3. Production signal admission parameters and selected exits after independent results; no inherited Demo approval.
4. Real Telegram destination/send, persistent shadow/VPS service or deployment. None is authorized by this draft.
