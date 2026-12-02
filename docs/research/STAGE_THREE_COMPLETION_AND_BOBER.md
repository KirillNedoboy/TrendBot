# Stage 3 completion и Bober research

**Разрешённая локальная инженерная работа и конечный development-эксперимент выполнены. Весь Stage 3 НЕ принят.** Независимое подтверждение, права/доступ к новой истории и реальная shadow-приёмка остаются открытыми. Прибыльность не доказана. P15-M05-T009 / P15-M04-T014 остаются BLOCKED.

## 1. Checkpoint и инженерная проверка

Stage 3 уже находился в отдельном локальном checkpoint **`4d06c5e4d09615152ef8284b477b42a0b945edd1`**, parent `8b182659e2`. Поэтому повторный пустой checkpoint не создавался. Bober не смешивается с этим коммитом. Прежние пользовательские изменения HANDOFF/TASKS/operations/execution-model, LimitedLive, книги, архивы и raw Pine не присваиваются текущей работе.

| Проверка | Наблюдаемый результат |
|---|---|
| Locked restore solution | PASS |
| Release solution build, warnings as errors | PASS |
| Полный unfiltered Stage 3 regression **до добавления Bober** | **1379/1379 PASS**, failed=0, skipped=0 |
| Последние affected Release builds | Core, Replay, Integration/App PASS, warnings=0/errors=0 |
| После последней правки: Core / Replay / Integration | **84/84, 31/31, 13/13** |
| Дополнительные native/retrospective callers, предыдущий scoped run | 82/82; не прибавляются как новые уникальные тесты |
| Python numerical/protocol fixtures | 4/4 PASS |
| Последний scoped full format verification | PASS |
| Полный tree format verification | FAIL: 7486 ENDOFLINE, 7 CHARSET, 6 IMPORTS в прежних файлах вне scope; сохранены |
| Docs validation / native fixtures | PASS / 11 cases; итоговые receipts — `documentation-checks-v2.json` |

1379 старых тестов не выдаются за полный unfiltered suite новой Bober-ревизии. Новая ревизия проверена непосредственно затронутыми тестами/callers. Первый запуск с неподдерживаемым для SDK10 MTP флагом `--logger trx` обнаружил ноль тестов и сохранён как failure; штатная команда CI без VSTest-флага прошла. Менять runner/providers/authentication не потребовалось.

Текущая полная регрессия не обнаружила новых поведенческих дефектов baseline. В новой research-реализации исправлен первый TR: без известного PreviousClose, в том числе после gap, он остаётся Unknown и не входит в MTR; MTR(N) требует N известных TR и N+1 последовательных свечей. ATR-control сохраняет baseline seed convention. Контракт признаков — v2; до расчёта заморожены hashes всех пяти engine assemblies. Собственные analyzer/format исправления не выдаются за прежние торговые дефекты. Подтверждённые проблемы описания Pine — в [source audit](BOBER_SOURCE_AUDIT.md).

Проверка 441 protected inputs, исходных first-view receipts, canonical source и baseline-конфигураций дала ноль изменений. Финальная проверка — `preservation-final.json`. SQLite/Parquet/manifests покрыты полным исходным suite; новые признаки не меняют их схемы. Execution-код сохранён; public/research composition не активирует private transport, account, order intents или reservations.

## 2. История, contamination и revised protocol

[Revised draft T009](SIGNAL_CONFIRMATION_PROTOCOL_DRAFT.md) заменяет обязательное ожидание октября 2027 на **кандидатный historical confirmation 2026-01-01 — 2026-11-01**, UTC half-open. Development 2024; validation первое полугодие 2025; walk-forward второе полугодие 2025. Это предложение, НЕ утверждение об untouched-статусе дат и НЕ разрешение первого просмотра. Prospective 30-day shadow отделён от statistical confirmation.

`development-audit-final-v2/history-contamination.json` содержит 60 partition×symbol×TF строк, metadata/coverage/guard статусы и инвентарь известных cached-month receipts. Консервативно development-contaminated целые ранее прочитанные месяцы: 2020-03, 2021-05, 2022-06, 2023-07/08/10, 2024-03/11. Тренировочный warmup, follow-up labels и просмотренный OOS не превращаются обратно в untouched.

Отсутствие локальной receipt не доказывает отсутствия прежнего доступа. Глобального исчерпывающего access ledger для всех источников/удалённого состояния нет; интервалы 2025/2026 остаются **NOT CERTIFIED**, а не автоматически чистыми. Приватное состояние, действующие сервисы и `graft/` для такого аудита не открывались.

Continuous history, PIT tick/listing metadata, funding/OI/liquidations/book coverage, latency и fills не установлены. Native 15m/30m/1h и 1h/4h context mappings сохранены. 5m/4h setup-профили не добавлялись. Перед confirmation необходимы exact seed timestamps, RequiredBars, recursive initialization, max holding horizon и availability/pivot dependencies; недостаточный прогрев остаётся Unknown.

### Precision pilot

Development only; три primary hypotheses объявлены в коде до расчёта: FBR30m, Donchian30m/1h, fixed-target control. P2/P3 и остальные exits — отдельно exploratory. Python MT19937 seed 20261202, 10000 whole-block draws, opportunity-weighted sum/count ratio, marginal percentile 95% CI. Same-time instruments остаются вместе; гарантированная независимость блоков НЕ заявляется.

| Primary | Nonduplicated opportunities | Удержанные недельные блоки | Purged closed | CI half-width, п.п. |
|---|---:|---:|---:|---:|
| FBR 30m | 132 | 6 | 96 | 3.3720 |
| Donchian 30m | 156 | 6 | 53 | 2.1340 |
| Donchian 1h | 79 | 2 | 28 | 0.7925 |

Все три ниже предварительных floors 200 opportunities / 30 blocks и не достигают 0.10 п.п. Fixed two-week sensitivity также сохранена. Conservative guard — max 96h holding плюс pivot-right dependency 25 native bars; purge не подбирался под прибыльность. Connected-component diagnostic даёт 9–11 components для P1, крупнейший включает около 20–22% opportunities, а не обязательно всю выборку. Однако этого мало для независимого подтверждения. Rough block-count extrapolation в JSON — нестабильная planning diagnostic малой выборки, не гарантированный календарь сбора.

Marginal pilot не является simultaneous CI / Holm-corrected proof. Полная selection-policy efficacy UNKNOWN при отсутствии полного setup census и unresolved counterfactuals; условное среднее выбранных resolved opportunities не подменяет её. Критерии не ослаблялись после просмотра новой validation/confirmation — новая выборка вообще не открывалась.

### Доступ и условия источника

[Binance public-data catalogue](https://github.com/binance/binance-public-data) документирует бесплатные monthly/daily archives и checksums. [Vision Dataset Terms v1.0](https://raw.githubusercontent.com/binance/binance-public-data/master/TERMS_AND_CONDITIONS.md), проверенные в этом задании: §1.4 access/attempted access означает assent; §3–4 CC BY-NC-SA, personal non-production research и ограничения коммерческого использования/платных сигналов. Новые datasets не запрашивались, условия от имени пользователя не принимались.

Оценка OHLCV для пяти символов × 15m/30m/1h/4h, январь 2024 — октябрь 2026: **680 monthly ZIP + 680 checksum files**, около **900450 native rows**, без дополнительного warmup. Это рассчитанная оценка количества, не измеренный download size. Byte-budget до источника неизвестен: разумный первый разрешённый шаг — один symbol/month с жёстким существующим capture cap, затем согласованный expansion. PIT prints/book существенно крупнее и этим расчётом не покрыты.

Допустимая бесплатная альтернатива без новых соглашений — уже разрешённый локальный cache, но он не даёт untouched history. [Официальные Bybit public trades](https://bybit-exchange.github.io/docs/v5/websocket/public/trade), [funding](https://bybit-exchange.github.io/docs/v5/market/history-fund-rate) и [orderbook](https://bybit-exchange.github.io/docs/v5/websocket/public/orderbook) — отдельная venue/terms review, не замена Binance confirmation и не обход 451. Бесплатность не означает подтверждённые права или PIT coverage.

## 3. Существующие стратегии и Entry/SL/TP

Baseline/research версии сохранены. На 6519 пятиинструментных nonduplicated development observations сохранены **350 trial×TF×exit descriptive strata**: `existing-strategy-results.json`. Все отрицательные, rejected и missing cohorts остаются видимыми. Предыдущие условные means не объявляются новыми OOS-результатами. P1/P2/P3 не удалены, победитель не выбран; Structural Flow и countertrend reversal не объединены с baseline.

Проверен существующий `StructuralTargetMap`, без второй реализации. В 128 сохранённых own-entry-cut maps: **15 Ready, 107 Rejected, 6 Unknown**. В 22 случаях препятствие требует отдельного подтверждения пробоя; 85 wrong-side/touching targets, 5 missing targets, 1 missing invalidation. Reference Ready не означает qualified publication. Nearest obstacle, local/HTF/Donchian objective и initial stop остаются разными ролями. Стоп/цель ради R/R не расширялись. Delay/displacement и own-cut comparisons сохранены в исходном `development-v4`; mirrored/wrong-side/future/geometry regressions прошли после последней правки.

## 4. Bober: ограниченный конечный результат

[Source audit/provenance, математические выводы, licensing и mapping](BOBER_SOURCE_AUDIT.md). Два независимых аналитических задания выполнены на дешёвом tier `smol`; решения торгового runtime не используют LLM/ML.

Авторитетный run: `bober-development-final-v2/`; **102 available / 105 declared cells**, 6519 source opportunities, 11928 channel-admission records, 7540 dynamic-exit rows. Это зависимые версии/модели, НЕ столько независимых сделок. Original protected receipts проверяются до открытия frozen cell. Network handler offline; новых confirmation first views нет.

| Variant | Механизм | Direction flips на наблюдаемых entry windows |
|---|---|---:|
| B | EMA14 + ATR8 | 42 |
| C | Kalman + EMA14 + ATR8 | 120 |
| D | EMA14 + MTR8 | 113 |
| E | Kalman + EMA14 + MTR8 | 171 |
| F | EMA30 lag-matched + ATR8 | 91 |
| G | EMA30 lag-matched + MTR8 | 133 |

Начальная асимметрия одинаковая: upper 2.0 / lower 2.7. Median dimensionless **cell-wise** MTR/ATR width ratio — **0.9035**, min 0.7690, max 1.0051. Поэтому более частые переключения MTR нельзя приписывать только устойчивости к аномалиям: меняется типичная ширина. После просмотра результатов width-matched parameter search не выполнялся. Short-return ≤3-bar whipsaw proxy в этих разреженных entry windows равен нулю; это не proof of no false signals. Независимая empirical transition-delay разметка отсутствует — INCONCLUSIVE.

A-control — существующий saved causal MarketRegime на одинаковых opportunity cuts, а не искусственно сведённый к двум направлениям новый classifier. `bober-channel-comparison.json` содержит 156 version/TF/variant strata, selected/excluded/Unknown conditional outcomes и исходные regime counts. 3039 opposed и 151 Unknown records не спрятаны; 8738 alignment records не объявлены допущенными реальными сигналами. Никакой mandatory veto не включён.

### Динамические exits

Donchian 30m/1h; initial SL и entry cuts неизменны. Основной paired fixed-target common cohort: **78 на 30m**, **37 на 1h**. Динамический выход может иметь валидный stop при непригодном fixed target, поэтому larger all-entry cohorts нельзя напрямую ранжировать против fixed closed subset.

| Alternative | 30m paired Δ modeled net, п.п. | 1h paired Δ modeled net, п.п. |
|---|---:|---:|
| OBV crossover | +0.1822 | +1.1307 |
| OBV + DI | +1.4517 | +3.4327 |
| HL2 Pivot model | +1.1860 | +3.5268 |
| Existing structural Pivot control | +0.3095 | −0.0588 |
| KEMAD reversal | +0.8864 | +1.9865 |

Это **просмотренные условные модельные сравнения**, не независимое преимущество и не разрешение поменять exit. Например all-entry OBV 1h mean отрицателен (−0.6088%), хотя matched-subset difference положителен: selection/coverage меняют вывод. `bober-dynamic-exit-comparison.json` сохраняет все 100 strata, common-covered comparisons со всеми пятью прежними exits, Base/Elevated/Stress, holding duration, MFE-capture bound, giveback, lower tail и protective exits. OHLC extremes не становятся точными executed MFE/MAE. Полноценная метка premature exit и independent delay остаётся UNKNOWN; она не выдумана из будущего favorable path.

Допущения: zero-additional-latency next-open reference; PIT tick rounding не установлен; гипотетическое отсутствие funding payment отдельно от UNKNOWN actual required funding. В Signal-only нет фактического исполнения и account equity curve. Реализация не заменяет initial protection reversal-условием.

HMA использует explicit integer windows 11/22/4; Pine builtin/plateau exact parity UNVERIFIED. Это ограничение уже было в preregistration, а не добавлено ради положительных результатов. Native HL2 pivot, подтверждённый structural pivot и existing MarketStructure не отождествляются.

### Проверка и ресурсы

Детерминированные cases: constant, linear, step, single shock, sustained volatility, zero-range, missing observation/gap, odd/even median, scalar/order-6 equivalence, hysteresis, right-25 pivot clocks, OBV equality, restart/batch/replay/future-prefix и multi-symbol isolation. Дополнительно проверены **77 реальных saved OBV crossings** без пересчёта индикатора renderer-ом.

Финальный offline run: **11.665 s wall**, 14.297 s process CPU, **772.453 MiB peak**, 27870739 output bytes на момент receipt, HTTP bytes=0. CPU и peak относятся к offline process, не live ingestion. Это не доказательство 25-symbol capacity и не соблюдение live shadow budget 512 MiB.

Три реальные SVG 15m/30m/1h просмотрены в Chromium: saved KEMAD/bands/state, ATR/MTR, confirmed Pivot, OBV/HMA и saved causal exit markers. `visual-proof-v2.json` связывает их хеши с просмотренной surface; final/v1 numeric and chart parity — `final-v2-result-parity.json`. Experimental-маркировка и unknown/parity limitations видимы. Существующие 26 offline Telegram previews сохранены, не превращены в новые qualified alerts.

## 5. Shadow, Telegram, statistics и RC

Настоящий isolated BTC bounded-run **выполнен и остановлен с failure**, а не заменён offline preflight. Public metadata `https://fapi.binance.com/fapi/v1/exchangeInfo` вернул **HTTP 451**. Runtime receipt: `BinanceApiException`, setup/context closes=0. Другой host, proxy или venue для обхода не использовались. Переход к пяти/25 инструментам и feed→closed native/HTF→features→confirmation→plan→qualification→journal→preview→outcome приёмка поэтому **BLOCKED**, не PASS. Искусственных сигналов нет.

Reconnect, recovery, restart, duplicate suppression, stale/missing, expiry, candidate-local degradation и journal consistency покрыты deterministic полным Stage 3 suite и scoped callers. Это не заменяет наблюдаемый live drill. Новый долговременный сервис/VPS не запущен.

`signal-only signal-statistics` повторно выполнен read-only на том же изолированном T019 journal, as-of исходного request: **1 signal / 0 acknowledged Telegram publications**. Published returns отсутствуют, не нулевая доходность. Actual acknowledged publication, offline preview, decision-clock и published-clock outcomes различаются. Новых сообщений не отправлялось.

Final signal-only RC — **сохранённый curated `release-candidate-v3`**, с повторно проверенными hashes и отдельным новым offline envelope. Experimental research engine сохранён отдельно в `research-engine-v2/`, не подменяет baseline RC и не активируется. Он собран из текущего дерева, включая сохранённые чужие untracked модули; их наличие в shared assembly не является авторством текущего изменения, private composition или sandbox isolation. Бинарные артефакты и эти пользовательские source files в research-коммит не включаются.

## 6. План 30-day prospective shadow и масштабирования

Это предложенный acceptance plan, не пройденная приёмка и не команда запуска постоянного процесса.

1. После lawful source availability и отдельного freeze: bind source/binary/configuration/protocol hashes, actual start clock, public endpoint contracts, metadata snapshot и независимые state paths. Не backdate freeze. Политики qualification, lifecycle/outcome clock и permitted output заранее утверждаются; Telegram остаётся offline.
2. BTC bounded smoke должен наблюдать минимум объявленных RC closed native/HTF bars и настоящий pipeline. Разрешён no-qualified outcome. Проверить реальный pause/resume/restart и reconnect; редкие состояния дополнить существующими fixtures, не искусственными trading alerts.
3. Пять инструментов — следующий отдельный envelope; 25 — только существующая universe, без новых TF. Перед запуском подтвердить multi-symbol runner capability: нынешний bounded-run имеет single-symbol budget guard. Preflight scale-25 configuration не доказывает поддержку такого bounded-run. Не обходить guard и не расширять runtime в этом задании при заблокированном upstream.
4. Измерять **live отдельно**: event-to-availability/closed-candle latency, queues/backpressure, reconnect/gaps/duplicates, candidate-local readiness, CPU/core utilisation, working-set/GC peak, SQLite/disk growth, RX bytes, journal/outcome consistency и retention. Offline replay throughput измерять другим процессом и другой строкой отчёта. Никакой линейной экстраполяции 1→25 без наблюдения.
5. Утвердить измеренные SLO/resource/retention limits до 30-day run. Нынешние 512 MiB/64 MiB bounds относятся к bounded BTC smoke, не объявляются достаточными для 30 дней/25 symbols. Неожиданное превышение/стоп фиксируется как failure; не сбрасывать evidence.
6. 30 **последовательных UTC days** непрерывного prospective coverage после freeze; короткие повторные smoke не считаются 30-day continuity. Сохранять daily manifests, uptime/gaps, real closed counts, sources, lifecycle/outcomes, restart/drill receipts и zero-private/order/send audit. Interrupted acceptance не переименовывается успешной. Регистрация extension/maximum end — до новых данных, не до получения прибыли.

## 7. Независимые readiness статусы

| Уровень | Состояние |
|---|---|
| Engineering Ready | Changed components VERIFIED; whole-tree format gate NOT GREEN |
| Historical Validation Ready | BLOCKED: rights, continuous/PIT history, approval/access audit |
| Statistical Edge Confirmed | NO / INCONCLUSIVE |
| Shadow Operational Ready | BLOCKED: HTTP 451; real closed pipeline и 30-day acceptance не получены |
| Experimental Notification Ready | OFFLINE PREVIEW ONLY; реальная доставка не разрешена/не проверена |
| Qualified Signal-only Ready | BLOCKED |

Bober: mathematical components Implemented/verified; empirical results Descriptive evidence / Inconclusive; Independently confirmed — **ни один**. MLMA production — Not implemented/deferred hypothesis; coefficient probe verified отдельно.

## 8. Воспроизведение

Из корня проекта, pinned .NET SDK. Для каждого output нужен новый путь; старые frozen data, first views и failed receipts не удалять.

```powershell
$d = Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'
$env:DOTNET_ROOT = Split-Path $d
$env:DOTNET_HOST_PATH = $d
$env:TESTINGPLATFORM_TELEMETRY_OPTOUT = '1'
& $d restore TradingBot.slnx --locked-mode
& $d build TradingBot.slnx -c Release --no-restore --warnaserror
# Full Stage 3 acceptance command (MTP: no --logger trx).
& $d test TradingBot.slnx -c Release --no-build --no-restore
# Offline research only; no new archives or confirmation first views.
$app = 'src/TradingBot.App/bin/Release/net10.0/TradingBot.App.dll'
& $d $app signal-only bober-study --request bober-development.example.json --output artifacts/new-bober-development
python tools/analyze-stage-three-development.py --study artifacts/new-bober-development --output artifacts/new-development-audit
python tools/tests/test_stage_three_development.py
& $d $app signal-only signal-statistics --request signal-statistics.example.json --output artifacts/new-signal-statistics
pwsh -NoProfile -File tools/tests/validate-docs.Tests.ps1
pwsh -NoProfile -File tools/validate-docs.ps1
```

Полные selectors, exit codes, logs и source/output hashes: `phase-a/`, `final-v2-checks/checks.json`, final RC/evidence manifests. Сохранённый authoritative engine: `artifacts/signal-stage-three-completion/research-engine-v2/TradingBot.App.dll`; использовать его с тем же request для повторения frozen исследования, а не менять работающий сервис.

## 9. Консолидированные решения, требующие пользователя

1. **Revised confirmation protocol**: конкретные чистые intervals/access exclusions; primary registry/estimands; CI/weighting/weekly versus two-week guard; seed/multiplicity; proposed 200/30/95%/Unknown≤5%/ambiguity≤2%/native coverage≥99%; precision/max-horizon и accept/reject/inconclusive rules. Pilot показывает, что 0.10 п.п. пока не достигнуто; автоматически утверждать или ослаблять его нельзя.
2. **New historical source assent и lawful availability**: пользователь самостоятельно рассматривает точные [Vision terms](https://raw.githubusercontent.com/binance/binance-public-data/master/TERMS_AND_CONDITIONS.md) и [incorporated Terms of Use](https://www.binance.com/en/about-legal/terms), подтверждает применимый non-commercial scope и разрешённый bounded download budget. Для commercial/paid signal use требуется отдельная правовая основа. 451 не обходится; нужен законно доступный источник/окружение, а не смена host/proxy.
3. **Operational gate**: freeze точного prospective release/scope и измеримых SLO после доступного BTC/5/25 smoke; отдельное разрешение любых persistent VPS/deployment/service actions. Сейчас разрешения на них нет.
4. **Real Telegram и qualified policy**: точный destination/payload/research labelling и явное разрешение отправки — отдельно, непосредственно перед внешним действием. Это не одобрение economic edge, execution или Bober promotion.

Не требуется одобрять execution, account changes или Bybit Demo: они вообще вне текущей задачи.

## 10. Индекс итоговых evidence

Все пути ниже относительно `artifacts/signal-stage-three-completion/`, если не указан полный путь.

| Артефакт задания | Evidence |
|---|---|
| Checkpoint / full regression / defects | `phase-a/acceptance.json`, `phase-a/ci-test.log`; §1 |
| Revised protocol / history / pilot / primary registry | `docs/research/SIGNAL_CONFIRMATION_PROTOCOL_DRAFT.md`; `development-audit-final-v2/` |
| Existing strategies / geometry | `existing-strategy-results.json`, `geometry-results.json`; §3 |
| Bober source / math / component mapping | `docs/research/BOBER_SOURCE_AUDIT.md`; `development-audit-final-v2/bober-source-provenance.json`, `mathematical-probe.json` |
| ATR/MTR / KEMAD/EMA / exits | `bober-development-final-v2/`; `bober-channel-comparison.json`, `width-ratio-diagnostic.json`, `bober-dynamic-exit-comparison.json` |
| Deterministic regressions / resources | `final-v2-checks/`; `bober-development-final-v2/resources.json` |
| Representative charts | `bober-development-final-v2/chart-*.svg`, matching saved JSON, `visual-proof-v2.json` |
| Shadow smoke / scale/30-day plan | `shadow/result.json`, `metadata-status.json`, `bounded-run.log`; §6 |
| Telegram preview / signal statistics | Original `artifacts/signal-stage-three/development-v4/telegram-previews.txt`; `statistics-final/` |
| RC / preservation / final statuses | `signal-only-rc-manifest-v2.json`, `preservation-final.json`, `completion-manifest-v2.json` |
| HANDOFF / TASKS / reproduce / blockers / approvals | Repository docs; §7–9 |

Предыдущие descriptive aggregates используют retained v1 outputs; `final-v2-result-parity.json` подтверждает побайтное равенство всех relevant numeric/chart artifacts финальному engine run. Исправление first-TR warmup не меняет поздние entry-window результаты после полного прогрева. Это не новый OOS и не пересчёт сохранённых торговых решений.
