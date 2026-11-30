# Market data and economic research — stage two

Research only. This amendment covers bounded public-data analysis, not a runtime trading release. No active service, Demo grant/configuration, private endpoint, protection, Telegram sender or remote repository is in scope. Canonical specification remains immutable.

## Checkpoint and evidence boundary

The completed previous engineering revision is already the local commit `f1cee34e50680507439034dad3630e63b68a786d` (`feat: add causal signal-quality research pipeline`, 69 files). Creating the same checkpoint again would duplicate completed work. Remaining pre-existing changes in HANDOFF, TASKS, operations, execution-model and untracked LimitedLive modules are not stage-two ownership. Books, Pine archive, private state and raw research archives are excluded from commits.

The complete original report and observations were parsed, not just their Markdown summary:

| Input | SHA-256 | Content |
|---|---|---|
| `artifacts/signal-quality-retrospective-compute-v3/report.json` | `0b0b0f131c6e34ef18ff913390d6287816e05d16c929e95059956e6bece7d2fe` | 770 comparisons; 108625 detailed metric cells |
| `artifacts/signal-quality-retrospective-compute-v3/observations.json` | `33de57242f8f86b2e3582e3afdbae18b123c0d12561631c3847fa1c11eda76a6` | 31369 rows; 27600 unique; 3769 repeated |

There are 432/525 available cells and 93 explicit exclusions. Unique reference geometry: 18875 Ready, 8167 Rejected, 558 Unknown. All aggregate historical net expectancy/PnL/drawdown fields are null. Saved `frozen/*/*/*/study.json`, `replay.json` and `oos-view.json` preserve their original inputs and first views. The viewed OOS is development evidence now, never fresh confirmation. The overwritten earlier prompt is not recoverable from the current untracked `промт.txt`; its implemented requirements and evidence remain in the previous audit, task rows and checkpoint.

## Existing capability audit

| Capability | Existing component/source | Historical / live coverage | Quality / replay | Gap and change boundary |
|---|---|---|---|---|
| Native OHLCV | `BinancePublicRestClient`, `BinanceKlineIngestion`, `NativePublicKlineFeed`, `BinanceArchiveKlines` | Public REST/WS; checksum-verified monthly archive windows, not whole-market PIT universe | Closed/available bar cuts, revision ledger, source timestamps, immutable frozen replay | Legacy archive projection omits taker-buy volumes; retain baseline DTO/hash and add separate directional projection |
| Aggressor trades | Binance aggregate-trade parser; `LaneCHistoryCapturePipeline` | Bounded observed live windows; old OHLC research has no print history | `Trade.Side`, source/session IDs, raw payload, availability/stable sequence; Parquet capture and replay | Daily official archive acquisition and explicit aggregate-vs-raw count/coverage semantics |
| Delta / aggressor imbalance | `LaneCFeatureEvaluator` | Observed trade windows only | Checked base-quantity buy/sell sums and normalized difference, causal capture cuts | Anchored/rolling CVD, profile, footprint and derived hypotheses; no renaming OHLC Flow into CVD |
| VWAP / POC | `SignalMarketContextCalculator`, `SignalMarketContextCapture` | UTC-session exchange kline base/quote VWAP; observed one-minute trade POC | Nullable coverage and saved optional context; no admission authority | Exact trade VWAP, tick bins, VAH/VAL, anchored/rolling profiles and explicit incomplete coverage |
| OI / funding | `LaneBInput`, `LaneBJoinSnapshot`, `SignalOpenInterestMarkSample` | Live current OI/mark forecasts; historical study lacks them | Explicit source/units/kind, causal joins, freshness and quality; OI alone cannot confirm | Normalized/rolling OI and price/OI descriptors; realized funding kept distinct from forecasts |
| Liquidations | `LaneBLiquidationObservation`, Binance `forceOrder` parser | Sampled Binance snapshots, not a complete tape | Missing coverage is unknown, not zero; causal Lane B joins | Bybit allLiquidation is a separate venue/source; its position side and bankruptcy price must not be interpreted as trade aggressor and execution price |
| L2 recovery | `BinanceLocalOrderBookRecovery`, `LaneCHistoryCapturePipeline` | Snapshot plus observed diff history; not historical L2 in OHLC archives | Snapshot bridge, `U/u/pu`, bounded buffers, recovery generation, gap/disconnect invalidation | Reuse this synchronization, not a second local-book engine |
| Liquidity features | `LaneCFeatureEvaluator` | Bounded valid local-book history | Spread/top-N depth/imbalance, per-level adds/removals, persistence/replenishment/withdrawal candidates, causal replay | Mid-banded depth, OFI, source-backed history/heatmap; no order identity or proven spoofing claim |
| Lifecycle / publication | `SignalScenarioProjectionEngine`, existing SQLite journal/outbox | Immutable independent family/TF records | Observe/expiry, anchor arbitration, attempts/receipts, terminal unknown delivery | Preserve unchanged; research outputs cannot become new messages |
| Risk / fills / portfolio | Core shared risk; `SimulatedRiskSimulator`; `LocalPaperExecutor` and store | Existing explicit synthetic models, not actual historical accounts | Reservation-before-side-effect, fail-closed risk, durable local-paper ledger, independent fill boundary | Add versioned economic research scenarios without modifying execution grants or equating modeled PnL with actual net |
| Exits / evidence | `SignalHoldingOutcomeObserver`, existing saved-evidence SVG renderer | Five reference exits on frozen observations | Initial geometry, monotonic trailing, reverse55 next open, ambiguous intrabar ordering; hash-bound charts | Preserve baseline; pair exact same entries and report unmatched/ambiguous paths |

## Official free-source matrix

Documentation reviewed 2026-11-29. Availability below is a documented contract, not proof that every symbol/day is downloadable here. New schema changes must be verified again before widening capture.

| Source | Units / sequence / coverage | Limits and recovery | Research use |
|---|---|---|---|
| [Binance public archives](https://github.com/binance/binance-public-data) | USD-M klines: base, quote, taker-buy base/quote; futures aggTrades: ID, price, source-native quantity, first/last IDs, millisecond time, buyer-maker | Daily next day, monthly first Monday; individual SHA-256 `.CHECKSUM`; archives can be corrected later | Retain original bytes/checksum/retrieval receipt. Historical availability and aggregate-quantity unit binding are explicit assumptions, not observed latency or instrument metadata. The SPOT microsecond change does not justify changing USD-M timestamps |
| [Binance REST market-data contract](https://developers.binance.com/en/docs/catalog/core-trading-derivatives-trading-usd-s-m-futures/api/rest-api/market-data#compressed-aggregate-trades-list) | `GET /fapi/v1/aggTrades`: same price/taking side aggregated over 100 ms; buyer-maker true means SELL aggressor; RPI included, newer response also has normal quantity `nq` | Weight 20; max 1000; latest 48 h; a supplied start/end span <1 h; inclusive fromId. Insurance-fund/ADL trades excluded | Aggregate count is not raw trade count; never assume full exchange volume equality. Fetch by one paging mode only |
| Same Binance contract: klines | Open-time identity; base volume and taker-buy base volume, distinct quote fields | Interval-dependent weights/limits; use existing bounded adapter and closed-bar ledger | Sell=base−takerBuyBase; delta=2×takerBuyBase−base; zero total makes normalized delta unknown |
| Same Binance contract: OI / OI history | `/fapi/v1/openInterest`; `/futures/data/openInterestHist` includes base OI, notional OI value and period-end milliseconds | History latest one month, max 500, 1000 requests/5 min; no-trade periods may be absent | No invented backfill and no direction of new positions inferred from OI alone |
| Same Binance contract: realized funding / mark | `/fapi/v1/fundingRate`: settled rate/time and associated mark, ascending; forecasts from live mark are separate | Max 1000; weight policy differs above 200 and is shared with fundingInfo below that | Funding charged only across settlement according to explicit holding-boundary model; missing actual history cannot become zero |
| [Binance local-book recovery](https://developers.binance.com/en/docs/products/derivatives-trading-usds-futures/websocket-market-streams/How-to-manage-a-local-order-book-correctly) | `/public/stream`, diff absolute quantities; bridge `U <= lastUpdateId <= u`, then `pu == previous u`; quantity zero removes | Buffer before REST snapshot; reinitialize on chain break; deletes of unknown prices are normal | Existing implementation remains authoritative; snapshots alone are not replay history |
| [Binance WS streams](https://developers.binance.com/en/docs/catalog/core-trading-derivatives-trading-usd-s-m-futures/api/ws-streams) | bookTicker/depth/mark/forceOrder have different source semantics; forceOrder is sampled, not a complete liquidation tape | Use current routed stream contracts; no heartbeat/freshness invented | Missing sample does not imply zero liquidation; no synthetic liquidation map |
| [Bybit catalogue API](https://www.bybit.com/x-api/quote/public/support/download/list-products), [orderbook options](https://www.bybit.com/x-api/quote/public/support/download/list-options?bizType=contract&productId=orderbook), and [dated file manifest](https://www.bybit.com/x-api/quote/public/support/download/list-files?bizType=contract&productId=orderbook&symbols=BNBUSDT&interval=daily&startDay=2023-08-13&endDay=2023-08-13) | Anonymous official metadata resolves the historical native `ob500` ZIP with `ts`, snapshot/delta, absolute sizes, native `u` and cross-sequence `seq` | Actual BNBUSDT 2023-08-13 ZIP: 4149905 compressed / 33808828 decompressed bytes; locally computed SHA-256, not a provider digest | Bounded actual Bybit book replay is now verified separately; it cannot qualify a Binance candidate or establish original receive latency, complete tape continuity or commercial data entitlement |
| [Bybit public trades](https://bybit-exchange.github.io/docs/v5/websocket/public/trade) | Taker side; trade timestamp/ID, source batch timestamp, base quantity for linear contracts | Preserve every record in a batch and actual availability; apply documented duplicate semantics | No private Demo credentials required |
| [Bybit orderbook](https://bybit-exchange.github.io/docs/v5/websocket/public/orderbook) | New snapshot replaces book; delta size zero removes, otherwise replace/insert; `u=1` means restart; `seq` orders generation, not guaranteed contiguous source IDs | Linear depths 1/50/200/1000 at 10/20/100/200 ms; L1 snapshots only; RPI excluded | Do not apply Binance `pu`/contiguous-ID rules to Bybit or silently fabricate them |
| [Bybit OI](https://bybit-exchange.github.io/docs/v5/market/open-interest) | Linear units base asset; inverse USD; current docs distinguish both-side `openInterest` and single-side `singleOpenInterest` | Max 200, interval/cursor paging; delivery may be delayed under volatility | Preserve unit and definition across versions; not comparable to a different venue by symbol alone |
| [Bybit funding history](https://bybit-exchange.github.io/docs/v5/market/history-fund-rate) | Settled rate/time; symbol-specific interval from instrument metadata | Max 200; startTime alone invalid, endTime paging supported | No fixed eight-hour assumption |
| [Bybit allLiquidation](https://bybit-exchange.github.io/docs/v5/websocket/public/all-liquidation) | `allLiquidation.symbol`, 500 ms batches, `S` is liquidated POSITION side (Buy=long), `p` bankruptcy price, `v` executed size | Provider claims all liquidations; disconnect/local drops still make our coverage incomplete | Separate from sampled Binance feed; bankruptcy price is not the observed execution price |

No OKX/Hyperliquid/Tardis dependency is introduced: Binance public prints/klines plus existing capture are sufficient to test the bounded foundation. Additional providers would add schemas/venue comparability costs without yet demonstrating incremental benefit.

### Dataset terms and geography

The source repository's MIT code license is NOT a license to use every dataset commercially. The current [Vision dataset terms](https://raw.githubusercontent.com/binance/binance-public-data/master/TERMS_AND_CONDITIONS.md), version 1.0 dated 2026-08-26, restrict these archives to non-commercial research and distinguish commercial licensing. This stage remains personal non-production research, with Binance Vision attribution and retained source links. A future production/commercial use needs a separate terms review; no legal assent or commercial entitlement is inferred here. Existing REST HTTP 451 is an availability/geographic boundary, not permission to add a proxy or change credentials.

## Flow diagnosis and experimental separation

`signal-only quality-diagnose` adds a bounded, hash-checked offline analysis of every saved observation. It retains total/unique/repeated and rejected/unknown denominators, reports ordered-geometry medians separately, and groups by family/version/TF/split, instrument, direction, actual causal regime and period. It pairs exit effects only on the same entry where both reference paths close. A detector-key comparison rejects many-to-one matches and is explicitly a combined entry/exit effect, not an entry-only ablation.

The hypotheses remain separate: far stop, close target, late entry/confirmation, pullback versus reversal mixing, opportunity selection and exit effects. Opposite-side/rejected targets must not enter an absolute-distance median as if they were a valid target. A shorter setup-confirmation median on a different selected cohort does not prove earlier economic entry. Whole-bar MAE/MFE are bounds, not executed excursions.

A full causal entry×exit cross experiment must freeze each plan at its own entry cut; a later structural stop/obstacle cannot be projected backward onto a baseline entry. Same-entry exit pairs are available from saved observations; earlier-cut structural-plan ablations require actual causal Core evidence at that cut. Missing CVD/footprint/OI/L2 coverage is a missing cohort, never a negative feature or an implicit approval.

## Research and state-machine invariants

- Acquisition: Declared → Downloading → checksum/schema Verified → immutable raw/receipt; missing is explicit. Cancellation/size/hash/schema failure cannot produce Verified. Repeated capture must bind the same identity/hash; crash residue must never be silently adopted as verified.
- Features: Unknown/Missing/Incomplete/Stale/Conflict/Gap → Ready only with sufficient causal source coverage; no universal veto or order authority follows from Ready. CVD reset/anchor and profile window/bin/tie rules are part of versioned input identity.
- Existing connection/snapshot synchronization, setup lifecycle and publication state machines remain authoritative. An old or gapped book cannot confirm a candidate. Other instruments may continue.
- Economics: scenario declaration → causal entry eligibility → finite allocation/reservation → modeled fills/fees/funding/equity → closed/censored/ambiguous/rejected. Market/limit, partials, settlement boundaries and stable simultaneous-event ordering must be explicit. Historical actual net and modeled scenario PnL are different fields.
- Study: preregister inputs/trials/cost scenarios/splits → freeze/replay → immutable descriptive artifacts. Existing manifest/OOS view journals guard confirmation. Unknown required criteria/data keep that gate blocked; observed OOS is never reset.
- Charts render saved causal Core/analytics values only, in separate panels/optional overlays. No renderer recomputes trading indicators or adds future data to prior evidence.

## Acceptance boundary

Software implementation, bounded public data evidence, descriptive strategy comparisons and trading acceptance are independent. Improved profitability, representative regime coverage, market-impact/queue parity, observed Demo fills, commercial data permission and production promotion cannot be inferred from synthetic tests or one small capture. Negative results and UNKNOWN/BLOCKED prerequisites remain visible. No new execution strategy, threshold, exit or release inherits an existing Demo grant.

## Delivered research surfaces

| Component | Files / command | Boundary |
|---|---|---|
| Full saved-data diagnosis | `SignalStageTwoAudit*`; `signal-only quality-diagnose` | Hash-checked 128 MiB / 100000-row ceiling; full cohort denominators and exact-entry exit pairing |
| Historical trades / directional klines | Infrastructure `BinanceArchiveTrades`, `PublicResearchCapture` | Official host/path, ZIP member/schema/checksum, finite bytes/rows/deadline; incomplete cache is never adopted; read-only replay verifies original bytes |
| Delta/CVD/profile/VWAP/footprint | Core `MarketVolumeAnalytics` | Declared UTC/rolling/caller anchor and reset; observed aggressor side, checked arithmetic; no OHLC-to-trade substitution |
| Derivatives | Core `DerivativeVolumeAnalytics`; public Bybit allLiquidation parser | OI changes/price-OI descriptors, funding semantics and liquidation clusters remain separate evidence; sampled coverage is not zero activity |
| Synchronized liquidity | Core `LaneCFeatureEvaluator.EvaluateWithHistory`, `LiquidityHistoryAnalytics` | The existing reconstruction supplies complete book samples, not raw deltas masquerading as full books; retained history starts after the latest recovery invalidation |
| Economic scenarios | Backtesting `ModeledEconomicReplay*`; `signal-only economic-study` | Explicit costs, fills, funding, finite unlevered allocation and equity; no private client, account journal or execution capability |
| Causal experiments | App `SignalMarketStudyCommand*`, `SignalFrozenStudyReader`, `SignalEntryExitExperiment` | Original frozen bars/quote volumes checked against original cache; each counterfactual plan uses its own entry cut |
| Regime coverage | `signal-only regime-coverage` | All predeclared six-day development closes, unchanged causal Core classifier, no return-driven date selection |
| Saved charts | `SignalMarketVolumeChartRenderer`, `SignalManagementChartRenderer`, `signal-only liquidity-chart` | Saved values and hashes only; optional volume panels, causal stop steps, full-book sample heatmap with no interpolation across unobserved time |

No new packages or distributed storage were added. Existing SQLite state/outbox and Parquet capture remain unchanged. Raw daily prints are kept as immutable ZIP plus receipts; the measured bounded workload did not justify adding DuckDB or a second historical storage convention.

### Formulas and execution assumptions

- Trade delta is aggressive buy quantity minus aggressive sell quantity; normalized delta divides by total observed quantity, with a zero denominator UNKNOWN. CVD has a declared initial/reset value. Rolling CVD expires old contributions with a linear two-pointer pass.
- Trade VWAP is `sum(price × quantity) / sum(quantity)`. Profiles use declared tick-aligned bins and observed trades. POC ties choose the lower price; value-area expansion compares adjacent occupied bins and resolves equal-volume neighbors downward. VAL is the lower included edge; VAH is the exclusive upper edge. The profile is not an OHLC distribution.
- UTC-day anchoring, rolling windows and Core caller-supplied causal anchors are distinct. Missing coverage never becomes Ready merely because a few trades exist. HVN/LVN, divergence, stacked imbalance, exhaustion, failed auction and absorption are named configurable hypotheses; absent thresholds or causal reaction/location evidence remain UNKNOWN.
- Modeled gross PnL uses signed reference-price differences over filled quantities. Fees use modeled execution notional; half-spread, adverse slippage and adverse tick rounding are separately attributed. Net subtracts those costs and signed funding. No cost is silently assumed zero in the example economic profile.
- Economic observations process by availability, event time, stable sequence. Unsupported late price-path availability fails explicitly. Entry/exit latency is additional to the declared historical publication latency. Pending entries, open/partial positions, closed, ambiguous, rejected and missing-path states are distinct.
- Quantity floors, tick rounding, minimum quantity/notional, cash collateral, gross exposure, concurrent positions and marked loss/drawdown caps apply before an entry fill. Rejecting a remaining partial entry never erases already-filled exposure or its protection.
- Market fills are an explicit full-fill scenario, not observed market impact. Limit participation is bounded per print across candidates; maker status additionally requires a nonmarketable observed book. Neither method proves exchange queue priority.
- Realized funding uses quantities held strictly before settlement, excludes exits at/before settlement and preserves delayed funding availability. Forecast funding is not charged as realized funding. Required missing funding coverage keeps closed net UNKNOWN. `AssumeNoPayment` means a hypothetical no-additional-payment scenario, never historical zero funding.
- The scenario account reserves full notional rather than simulating Binance leverage/margin liquidation. Equity is cash plus remaining collateral plus marked gross unrealized PnL. Drawdown is sampled at every replay observation; exported display samples are deterministically thinned only after accounting.
- Management variants are fixed target, half target plus trailing13, trailing13, trailing21 and reverse55. They use native closed bars and a 55-bar pre-day seed. Stops cannot loosen; delayed amendments cannot change earlier bars. Unordered OHLC stop/target or latency-inside-bar paths remain ambiguous. Pure trailing/reverse exits do not use the reference target as an active take profit.

## Actual bounded development evidence

Final artifacts are separate from earlier smoke outputs; earlier immutable results were not deleted or overwritten:

| Artifact root | Result |
|---|---|
| `artifacts/signal-quality-stage-two-audit-checked-v2/` | Full 31369-row / 27600-unique audit; all families, directions, instruments, regimes and periods; matched Donchian is included |
| `artifacts/signal-market-stage-two-v1/raw/` | Actual official BNBUSDT 2023-08-13 aggTrades download; original receipt/checksum |
| `artifacts/signal-market-stage-two-checked-v3/` | Read-only replay of that verified cache; 29 opportunities, 20 declared entry/TF cohorts, 6 explicitly empty cohorts, 70 single-feature rows |
| `artifacts/signal-economic-stage-two-checked-v3/` | 70 separate version/TF/management scenario accounts; no addition of alternative account curves |
| `artifacts/signal-regime-stage-two-v1/` | Eight expanded six-day causal range-coverage cells; zero exclusions |
| `artifacts/signal-liquidity-stage-two-final-synthetic/` | Explicit SYNTHETIC fixture: two reconstructed books and a saved heatmap; renderer/resource proof only, not market coverage |

The source ZIP SHA-256 is `028fd3de3b0857649581997eec0f6202c40aba7d0f747366df1a471bd862f2ba`; 897165 compressed bytes, 4106965 decompressed bytes and 64757 normalized aggregate trades. The independent 24-bar hourly projection has source ZIP SHA-256 `d25a7f97f870374facd7d54b61b40956eed1dac3898f2afb7773896ca2a62966`. Daily aggregate-native buy/sell sums are 160689.99 / 166628.71 and match kline base taker-buy/sell sums exactly. This is a numerical cross-source diagnostic, not a PIT instrument-metadata binding or proof of all-market completeness.

The five-family shortlist is Donchian, Failed Breakout Reclaim, Boundary Rejection, Flow Stochastic and Flow ATR. Baseline, available structural versions and the separately named Flow ATR reversal remain distinct trials. Declared combinations without any source opportunity appear as `NO_OBSERVED_OPPORTUNITY` in `trial-coverage.json`; they are not omitted or counted as successful filters.

### Flow diagnosis

Full Ready-only geometry contradicts a blanket “structural stops became farther” explanation:

| Version / TF | Ordered geometry | Median stop % | Median target % | Median gross R/R |
|---|---:|---:|---:|---:|
| ATR baseline / 15m | 939 | 2.9626 | 5.9252 | 2 |
| ATR structural / 15m | 74 | 1.5553 | 0.3703 | 0.3439 |
| Stochastic baseline / 15m | 1232 | 2.9325 | 5.8650 | 2 |
| Stochastic structural / 15m | 77 | 1.2201 | 0.2135 | 0.2025 |

Structural targets are much closer relative to risk on those selected cohorts. The different denominators, rejected/unknown geometry, setup-confirmation clocks, HTF/regime and next-open displacement prevent interpreting these medians as a causal entry effect. On paired closed 30m validation entries the combined structural entry/exit difference is adverse: ATR −1.0532 percentage points over 14 pairs; Stochastic −0.6049 over 22. On previously viewed OOS the same differences reverse sign (+0.9418 / +1.9931 over 21 / 25 pairs), but both structural means remain negative. Selection and previously viewed OOS do not establish improvement.

`entry-exit-experiments.json` contains 40 factorial reference rows from only two admissible one-to-one detector keys: Flow Stochastic 30m short and Donchian 30m long, each with two entry clocks × two own-cut geometry policies × five holding exits. Eight saved stop amendments are exported. Ambiguous/unmatched detector keys remain in matching receipts, not arbitrarily chosen pairs. Detector identities serialize named primitive fields, never empty JSON value tuples. Post-run identity checking confirmed no cross-family collision.

### Donchian and single-factor results

All five factors are independent: UTC CVD sign, rolling CVD sign, trade-VWAP side, value-area breakout side and last complete footprint delta. Entry and exit stay fixed within each comparison. Covered controls, accepted/rejected/unknown counts and every negative result are retained.

For the day's four baseline Donchian 30m reference opportunities, the first four factors accept all four and therefore change nothing: mean fixed-target reference return −0.1531%. Footprint accepts three with mean −0.5140%, worse on this tiny viewed sample. The 30m ATR rolling-CVD slice selects two of three and has a positive reference mean, while UTC CVD/VWAP/value-area select one with a negative mean. This disagreement and the tiny correlated samples do not support selecting a universal filter.

Illustrative fixed-target scenario results use the explicit unapproved profile, USDT 1000 starting equity, nonzero fees/spread/slippage, 250 ms additional execution latency and hypothetical no additional funding:

| Trial / TF | Source candidates | Geometry exclusions | Closed | Open | Modeled account net USDT |
|---|---:|---:|---:|---:|---:|
| Failed Breakout Reclaim baseline / 30m | 2 | 0 | 2 | 0 | 0.3340352 |
| Boundary Rejection baseline / 30m | 2 | 0 | 2 | 0 | −0.1987188 |
| Donchian baseline / 30m | 4 | 2 | 2 | 0 | −0.6089484 |
| Donchian structural / 30m | 2 | 1 | 1 | 0 | −0.6939332 |
| Flow ATR baseline / 30m | 3 | 0 | 1 | 2 | UNKNOWN |
| Flow Stochastic baseline / 30m | 5 | 0 | 2 | 2 | UNKNOWN |

Zero-eligible portfolios have unchanged cash and zero modeled ledger PnL, not successful trades or edge. Unknown/open portfolios are not ranked as losing or profitable closed samples. Donchian baseline partial/trailing13, trailing13, trailing21 and reverse55 net are −0.85485, −1.1007516, −1.1007516 and −1.1007516 respectively for two eligible candidates. These are scenario observations with different selected geometries, not a causal ranking against the single structural candidate. Every actual historical net field remains UNKNOWN.

Shortlist disposition: retain these five families and their baseline controls as research comparisons, not approved strategies. The two closed positive Failed Breakout observations are insufficient for promotion. Flow ATR structural/reversal requires geometry/coverage review; rejected geometry is not repaired by a favorable volume feature. No feature, parameter or exit is promoted from these development results.

### Regime coverage and confirmation

The expanded coverage evaluates 288 native 30m closes or 144 hourly closes per six-day cell, using all preceding frozen causal seed bars and the unchanged classifier. Wide/narrow is a period name, not the classifier output.

| Period | Symbol / TF | Evaluated bars | Confirmed Range bars | Longest Range run | Median normalized Range width |
|---|---|---:|---:|---:|---:|
| wide | BNB / 30m | 288 | 62 | 16 | 0.063003 |
| wide | BNB / 1h | 144 | 38 | 20 | 0.114500 |
| wide | BTC / 30m | 288 | 100 | 19 | 0.045293 |
| wide | BTC / 1h | 144 | 28 | 14 | 0.075486 |
| narrow | BNB / 30m | 288 | 69 | 18 | 0.004859 |
| narrow | BNB / 1h | 144 | 47 | 15 | 0.006313 |
| narrow | BTC / 30m | 288 | 97 | 20 | 0.004796 |
| narrow | BTC / 1h | 144 | 46 | 10 | 0.006356 |

The earlier one-day BTC hourly zero-Range observation does not describe the expanded six-day window, which has 28 Range bars. This is increased descriptive coverage, not representative-regime acceptance or a tuned numeric definition of “wide range.”

Before calculating new features, `study-manifest.json` freezes the archive/configuration/engine/seed/label/horizon/latency/exclusion hashes, all declared single-factor/control trials, primary estimand, null, rejection and multiplicity policy using the existing manifest machinery. `confirmation-gate.json` deliberately remains UNKNOWN: precision policy, approved economic criteria, PIT universe/cost inputs and validation/walk-forward/untouched-confirmation schedule are not approved or supplied. No new confirmation was viewed and no old OOS receipt was reset.

Before a real confirmation, separately approve and freeze: the exact untouched temporal/instrument inputs; PIT universe/instrument rules and source coverage; account/cost/funding/latency assumptions; primary net estimand and precision; overlap/temporal/instrument clustering, label-derived purge/embargo and multiplicity; acceptance/rejection criteria and all trial versions. Then use the existing first-view journal once. Missing inputs leave this dependent task BLOCKED; software readiness cannot supply those facts.

### Liquidity coverage and resource limits

The initial catalogue-only uncertainty was resolved through the page's official public `list-products`, `list-options` and `list-files` APIs, without login, legal assent, credentials or geographic bypass. The dated manifest supplied [the actual native archive](https://quote-saver.bycsi.com/orderbook/linear/BNBUSDT/2023-08-13_BNBUSDT_ob500.data.zip). A streaming download enforced an 8 MiB cap, exact advertised length and finite deadline before adopting the file. Historical Bybit L2 is therefore available for this bounded proof; historical Binance book coverage, original receive latency, actual fees/funding/fills/account allocation and PIT venue rules remain absent.

The heatmap renderer uses the existing synchronized engine's reconstructed full books. Unchanged levels survive a delta; invalidation clears prior reconstruction history. It draws saved sample columns by actual availability, not a continuous inferred wall, and rejects future/out-of-order samples. Sample-count persistence is not time-weighted persistence. The reported OFI is explicitly an absolute-depth-change proxy, not queue-level order flow. Missing levels do not prove spoofing or absorption.

| Measured profile | Wall ms | CPU ms | Peak working set MiB | Output bytes at measurement |
|---|---:|---:|---:|---:|
| Verified offline public-trade development, one symbol/day | 6236.17 | 7968.75 | 476.82 | 19183254 |
| Seventy separate scenario accounts, same bounded day | 9109.74 | 11359.38 | 257.59 | 41025244 |
| SYNTHETIC L2 math probe, 200 × three envelopes / two books | 189.95 | 250.00 | 39.95 | — |
| Actual Bybit archive validation and bounded 34-book replay | 1751.63 | 1890.63 | 123.46 | 9181673 |

Public trade download traffic was 897165 ZIP bytes plus the small checksum response; the separate Bybit book ZIP added 4149905 bytes. CPU can exceed wall time due to runtime parallel work. Output sizes exclude subsequently written receipts. These measurements establish neither 25-symbol real-time capacity nor production retention cost. The trade profile stays one symbol/day and one connection, 32 MiB compressed, 128 MiB decompressed, 500000 rows and a 30-second HTTP deadline. The new book reader caps compressed/decompressed data at 8/64 MiB, one million scanned rows, 128 KiB per line, 500 levels per side and 100 selected replay samples. Do not widen exchange/depth/frequency/symbol count without further observed capture and recovery measurements.

## Reproduction and verification

Run from repository root with the pinned SDK. Each study output must be a new directory; do not erase an old study to rerun it.

```powershell
$d = Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'
$env:DOTNET_ROOT = Split-Path $d
$env:DOTNET_HOST_PATH = $d
$app = 'src/TradingBot.App/bin/Release/net10.0/TradingBot.App.dll'
# First acquisition: official public HTTP, no private endpoint.
& $d $app signal-only market-study --request signal-market-study.example.json --output artifacts/new-public-market-study
# Reuse the original checksum-bound cache without HTTP.
& $d $app signal-only market-study --request signal-market-study.cached.example.json --output artifacts/new-cached-market-study
& $d $app signal-only economic-study --market-study artifacts/new-cached-market-study --scenario signal-economic-scenario.example.json --output artifacts/new-economic-study
& $d $app signal-only regime-coverage --request signal-regime-coverage.example.json --output artifacts/new-regime-coverage
& $d $app signal-only quality-diagnose --observations artifacts/signal-quality-retrospective-compute-v3/observations.json --sha256 33de57242f8f86b2e3582e3afdbae18b123c0d12561631c3847fa1c11eda76a6 --output artifacts/new-full-diagnosis
# Saved L2 renderer only; this particular input is explicitly synthetic.
& $d $app signal-only liquidity-chart --input artifacts/signal-liquidity-stage-two-final-synthetic/analysis.json --sha256 aa79f63da0a0297bcdcbca7435b68f6f0a00658f0180835a6066f4df994431a0 --output artifacts/new-synthetic-heatmap.svg
```

Observed checks: four affected test-project Release builds with `--no-restore --warnaserror`, zero warnings/errors; Core selected 21/21, Infrastructure 9/9, Replay/holding 27/27 and Integration selected 17/17. After the last cohort/identity edits, the affected Integration files passed 6/6; after the last liquidity contract edit, its Core/caller files passed 11/11 and 4/4. No whole suite or old 432-cell research rerun was used.

Selected classes: Core `MarketVolumeAnalyticsTests`, `DerivativeVolumeAnalyticsTests`, `LiquidityHistoryAnalyticsTests`, `LaneCFeatureTests`; Infrastructure `BinanceArchiveTradesTests`, `PublicResearchCaptureTests`; Replay `ModeledEconomicReplayTests`, `SignalHoldingOutcomeTests`; Integration `SignalMarketStudyTests`, `SignalStageTwoAuditTests`, `SignalRetrospectiveReportTests`, `SignalRetrospectiveReplayTests`, `SignalMicrostructureChartTests`, `SignalMultiLaneMarketDataTests`. The direct xUnit runner uses repeated `-class` filters, not mixed class/method filters.

Actual Chromium screenshots inspected the combined saved Core/volume SVG, a closed retrospective trailing21 path with two saved stop changes, and the L2 fixture heatmap with visible synthetic provenance. No page state was changed to fabricate analytical readiness. Temporary smoke-probe sources were removed; their explicitly synthetic evidence remains isolated. Final locked restore, scoped formatting and docs-validator results are recorded in HANDOFF.

### Observed historical L2 continuation

`signal-book-study.example.json` and `signal-only book-study` add a read-only bounded native-archive study. Source bytes and the original download receipt are in `artifacts/bybit-l2-source-probe-v1/`; the final normalized manifest, selected capture, analysis, resources and inspected heatmap are in `artifacts/signal-book-stage-two-observed-v3/`.

The full 189479-row, 33808828-byte native member was schema-validated while retaining only the declared first-five-second prefix: 34 real snapshot/delta messages and 34 reconstructed book samples. ZIP SHA-256: `07ead0e0eba4e905a3a1b694e4d9b34350f424218cd74f3216ba7c622b949ea3`. The provider API does not supply a cryptographic digest; the receipt explicitly says local SHA-256. Native first/last generation timestamps are 1691884800543 / 1691971200543. Five trailing records belong to the next UTC day; they remain in raw input/coverage counts but cannot enter the selected prefix. A daily archive filename is not silently treated as an exact event-time partition.

`CaptureDepthMetadata.SequenceModel` distinguishes the legacy Binance range/previous-ID chain from native Bybit monotonic updates. The Bybit projection never fabricates a previous ID or contiguous range. Snapshot replaces the book, zero size deletes, and source models cannot be mixed in one reconstruction. The new default-valued field is omitted from legacy JSON; exact old metadata bytes and existing Parquet/manifest callers remain compatible. No second book reconstruction engine was added.

The actual result remains WarmingUp / InsufficientCoverage: no matching Bybit trade tape was loaded and original receive availability is UNKNOWN. Generation time plus 250 ms is explicitly modeled. There is no cross-venue Binance confirmation, zero-filled trade imbalance, observed historical net, complete archive-continuity claim or execution permission. Noncommercial research access does not establish commercial reuse rights.

Actual rendering exposed a dense-depth geometry issue: fixed-height price cells overlapped and erased quantity intensity at 500 levels. Cells now fit the minimum observed price separation; the dense nonoverlap regression passed, and the corrected actual chart was inspected in Chromium.

```powershell
& $d $app signal-only book-study --request signal-book-study.example.json --output artifacts/new-observed-book-study
```

Continuation checks: three relevant Release builds with warnings as errors; Core capture/reconstruction 14/14, Infrastructure native archive/Parquet/manifests/quality 19/19, Integration chart/capture callers 7/7. After the partition/restart additions, native archive tests passed 4/4, including `u=1` snapshot replacement followed by the new update epoch; after the dense-price rendering correction, chart regressions passed 3/3. The actual final book-study CLI exited 0. No previous immutable output was overwritten. Final source/check/output bindings: `artifacts/signal-stage-two-native-book-verification.json`. T010 is closed for this bounded observed archive proof; T009 independent economic confirmation still needs explicit approved criteria and untouched sufficient PIT inputs.


## Closeout decision

The user explicitly selected completion of the current engineering/research stage with independent economic confirmation `P15-M05-T009` left BLOCKED. No new validation/OOS calendar, acceptance/precision criterion or trading policy was approved, and no new untouched confirmation was viewed. This decision closes the current authorized scope without relabeling missing evidence as success. A later confirmation requires its own fully frozen approved protocol and sufficient inputs before first view.

