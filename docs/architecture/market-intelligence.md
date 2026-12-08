# TrendBot Market Intelligence — аудит MI-00

Дата: 2026-12-06. Основание: [проект ТЗ v0.1](../../TrendBot_Market_Intelligence_Spec.md),
текущий локальный checkout и прямое поручение владельца **только MI-00**.
Технический план не является разрешением MI-01+, доступа к новым данным,
согласия с условиями источника или исследовательского promotion.
[ADR-014](../decisions/ADR-014-market-intelligence-isolation.md) фиксирует решение;
[формальные строки](../TASKS.md#market-intelligence-work-item-mapping) — единственный
источник статусов, зависимостей, acceptance и evidence.

## 1. Проверенная база и границы аудита

- Remote идентифицирует `KirillNedoboy/TrendBot`. Локальная `main`, HEAD
  `1cc26331ccca1f2c4238034a26c06e9fb03587fa`, ahead 5 относительно **локального**
  `origin/main`; fetch и проверка актуальности remote не выполнялись.
  ТЗ ссылается на другую ревизию `95c737dfd332ff7d5c88e59267ad9eb7651bd26d`.
- До работы уже изменены HANDOFF, README, PROJECT_SPEC, EXECUTION_PLAN, TASKS,
  execution-model и operations; присутствуют untracked LimitedLive source/tests
  и пользовательские материалы. Они не часть MI-00. Приложенное ТЗ untracked;
  его содержание сохранено без редактирования. Индекс Git не изменяется.
- Исходный граф: 19 фаз 00–18, 47 milestones, 198 задач: 171 DONE,
  26 BLOCKED, одна IN_PROGRESS, ноль READY. Текущее поручение разрешает
  зарегистрировать и выполнить отдельный MI-00, не выбирать заблокированные
  торговые или исследовательские задачи. На старте P15-M07-T006 была IN_PROGRESS;
  историческое обещание проверки live close не закрывается этим аудитом.
- Во время регистрации параллельная работа добавила T007 и обновила runtime
  rows T006/T007 до BLOCKED. Её HANDOFF сообщает об HTTP 451 при отдельном
  isolated recovery; в MI-00 этот отказ не воспроизводился. Эти две строки
  сохранены без наших изменений; остальные 197 non-MI rows совпадают с baseline.
  Process/data inventory относится к моменту аудита, не всей длительности работы.
- В момент read-only проверки процессов `TradingBot.App` и `TradingBot.Desktop`
  не найдено. Это не вывод об успешном завершении эксперимента или причине
  остановки. Ничего не запускалось, не останавливалось и не публиковалось.
- SQLite исследовались через `mode=ro&immutable=1`, после проверки пустых WAL;
  запросы только схемы и диапазонных агрегатов. Обычный cache `Read` не вызывался:
  он обновляет LRU. Новые исторические цены, OOS и archive payload не открывались.
  Архивный inventory читает только существующие receipt metadata.
- До изменений зафиксированы SHA-256 canonical, профиля, launch receipt,
  трёх экспериментальных SQLite, трёх pinned App/Core/Infrastructure DLL
  и Desktop cache. Итоговая сверка и результаты docs gate — в HANDOFF.
  Аудит не является новой верификацией старых ZIP/checksum или результатов studies.

## 2. Фактическая архитектура

`Directory.Build.props` задаёт `net10.0`, nullable, analyzers, deterministic,
warnings-as-errors и lock files. `global.json` фиксирует SDK 10.0.401 без
roll-forward и Microsoft.Testing.Platform. Эти настройки прочитаны, SDK/build
в MI-00 не запускались. В solution шесть production и шесть test projects,
плюс DataTool и T008Capture; ChartProbe вне default solution.

```mermaid
flowchart BT
  Exchange[Exchange.Binance] --> Core[Core · BCL-only]
  Infra[Infrastructure] --> Core
  Backtesting[Backtesting] --> Core
  App[App · composition / CLI] --> Exchange
  App --> Infra
  App --> Backtesting
  App --> Core
  Desktop[Desktop · Avalonia / MVVM] --> Core
  Desktop --> Infra
  Desktop --> Exchange
  DataTool[DataTool] --> Infra
  DataTool --> Backtesting
```

Граф показывает прямые project references основных модулей, а не runtime calls.
Desktop **не** ссылается на App или Backtesting. DataTool не становится новым
composition root для Exchange.

| Поверхность | Фактический путь и поведение |
|---|---|
| UI composition | `src/TradingBot.Desktop/App.axaml.cs`: собирает readers, launcher bridge, display WS и history service; MainWindow/TerminalViewModel, существующая Avalonia/MVVM |
| График | `Charts/TerminalChartControl.cs`, `TerminalChartDocument.cs`, `.Live.cs`: ScottPlot.Avalonia 5.1.59, пять связанных панелей, свечи/volume/сохранённые Core overlays/crosshair/pan/zoom; decimal преобразуется в double только для показа |
| Analytical source | `Services/SavedStateReader.cs`: read-only signal journal и native ledger, committed cut/hash; Infrastructure `SignalOnlyJournalRenderer` и `NativeClosedIndicatorHistory` используют существующий Core; saved points приоритетнее реконструкции |
| Read model | `Models/DesktopFrame.cs`: Experiment/Local scopes, пять фиксированных символов, UI TF только 30m/1h; `DesktopSelection.Interval` всё кроме 30m трактует как 1h — не macro-календарь |
| Refresh | `ViewModels/TerminalViewModel*.cs`: off-thread чтение каждые 5 секунд, serial refresh, selection version и history cancellation; obsolete result не применяется. Live presentation отдельно обновляется каждые 250 ms |
| Display market feed | `Services/LiveMarketFeed.cs`: независимый публичный Binance WS для пяти символов и двух TF, forming bars/цена/transport health; без journal writes и signal evaluation |
| Chart history | `Services/DesktopHistoryService.cs`: публичный REST, seed из frozen signal profile, самостоятельный SQLite cache и retrospective Core projection; не research dataset |
| Global journal | `Services/DesktopJournalReader.cs`, `TerminalViewModel.Journal.cs`: cross-stream Signal IDs/delivery/status, фильтры отдельно от chart; не Forecast journal |
| Process control | `Services/LauncherClient.cs` и существующий Windows bridge: Experiment только Status, Local Start/Stop изолирован. Новая MI-история не получает этот lifecycle или его пути |

Пакеты уже доступны: Avalonia 12.2.1, DataGrid 12.1.2, ScottPlot 5.1.59,
Microsoft.Data.Sqlite 10.0.12, Parquet.Net 6.1.0. ADR-013 уже сравнивал WebView
варианты и оставил ScottPlot; новые MI требования сами по себе не отменяют это
решение. В MI-00 нет замены renderer, UI prototype или новых performance claims.

## 3. Точная причина 720 и глубина на диске

Цепочка в `DesktopHistoryService.cs:16–18, 66–92, 186–212`:
`InitialDays=30`; `latest` — open последнего закрытого native бара;
`start=max(profile seed, latest+interval−30 days)`; `end=latest`.
При полном диапазоне на 1h получается **30 × 24 = 720** видимых закрытых свечей,
на 30m — 1440. Warmup до 600 баров читается отдельно и не входит в visible.
Это начальный диапазон сервиса, а не глобальный предел источника/store/renderer.
Существующий `DesktopHistoryServiceTests.InitialThirtyDaysHaveCompleteCoreWarmupAndNeverChangeAnalyticalDecisions`
прямо содержит оба случая; это source evidence, не новый запуск этого теста.

`LoadOlderAsync` сдвигает начало на 499 баров; кнопка «Старше» и left-edge event
в `TerminalChartControl.RequestOlderIfNeeded` уже подключены. VM передаёт весь
`ChartFrame.Candles`; ScottPlot получает все эти свечи без `Take(720)`.
Реальные ограничения: seed **2026-11-01 00:00 UTC**, включая warmup;
скользящее окно 10 000 visible + 600 warmup; 12 REST запросов/refresh,
499 строк/запрос с интервалом 1 s; cache 20 000/series, 100 000 глобально,
128 MiB main DB (не суммарный лимит DB+WAL+backup). REST adapter допускает до
1500 строк/запроса, но Desktop сознательно запрашивает меньше.
Замена 720 на большое число не решает ни доступ, ни долговременное хранение.

Read-only срез 2026-12-06, все времена UTC и end-exclusive:

| Symbol | Cache 30m: rows / end | Cache 1h: rows / end |
|---|---|---|
| BTCUSDT | 1596 / 2026-12-04 06:00 | 798 / 2026-12-04 06:00 |
| ETHUSDT | 1577 / 2026-12-03 20:30 | 798 / 2026-12-04 06:00 |
| SOLUSDT | 1577 / 2026-12-03 20:30 | 788 / 2026-12-03 20:00 |
| BNBUSDT | 1577 / 2026-12-03 20:30 | 788 / 2026-12-03 20:00 |
| XRPUSDT | 1596 / 2026-12-04 06:00 | 798 / 2026-12-04 06:00 |

Все cache ranges начинаются 2026-11-01; distinct keyed rows совпадают с
expected count внутри каждого показанного span. Это не непрерывная история
до сегодняшнего дня. `artifacts/trendbot-desktop-cache/market-history.sqlite`:
11 893 строки, 3 297 280 bytes, WAL отсутствует.

`artifacts/trendbot-bober-experimental-local/native-bars.sqlite`: 19 005 440 bytes,
WAL пуст. В каждой из пяти setup-30m series принято 1597 уникальных 30m баров
от 2026-11-01 до 2026-12-04 06:30; в setup-1h — 798 часовых до 06:00.
Контекст отдельно: 602 часовых от 2026-11-09 04:00 до 06:00 и 150 четырёхчасовых
до 04:00. Это persisted accepted inputs, не доказательство обработанного
analytical checkpoint, freshness или успешного исхода эксперимента.

В известном `artifacts/signal-quality-retrospective-v1/archives/` обнаружено
800 receipts: metadata помечают 672 Verified и 128 Missing404. Для 1h пяти
выбранных символов указаны разрозненные месяцы 2020-03, 2021-05, 2022-06,
2023-07/08/10, 2024-03/11; SOL без 2020-03. Это уже viewed development,
не полные годы, не доказанное listing начало и не новый untouched dataset.
Payload и checksum повторно не проверялись; полная инвентаризация всех backup
copies за пределами этих рабочих источников не заявляется.

## 4. Переиспользование и расхождения с ТЗ

| Компонент / требование | Подтверждение в коде | Решение / недостающий контракт |
|---|---|---|
| Desktop «исходники отсутствуют», пять projects | Локальные Desktop source и шестой production/test project существуют | Локальный checkout имеет приоритет над выборочным remote audit ТЗ; сохранить solution и ADR-013 |
| Binance REST/WS | `BinancePublicRestClient.GetKlinesAsync` использует `/fapi/v1/klines`, exact-decimal DTO с trade/taker fields; thin WS/reconnect уже есть | Переиспользовать USD-M transport/DTO где совместимы. Не менять BaseAddress для выдачи USD-M за Spot: нужны отдельные product-aware routes/schema/options и fixtures в том же Exchange project |
| Старые IDs и TF | `BinanceKlineIdentity` v2 жёстко USD-M; `PublicSignalTimeframes` 5m/15m/30m/1h/4h | Новая MarketSeriesKey/BarInterval рядом, не расширение старых identity/seed/sequence и не переписывание persisted IDs |
| Опасный `1M` | `PriceContextFeatureCalculator.cs:1767–1804` lowercases suffix: `1M` становится `m`, то есть **одна минута**. Generic parser умеет positive fixed d/w, но не календарный месяц | Case-sensitive MI календарь: 1M не 1m, UTC Monday/week и month boundaries без modulo. Месячные бары нельзя передать старому calculator под строкой 1M; calendar-aware pivot path с parity, не маскировка под 30d |
| Archive loader | `BinanceArchiveKlines.cs`: только monthly USD-M 15m/30m/1h/4h; ZIP 16 MiB, CSV 32 MiB, ≤4000 rows; exact member/no extraction/SHA-256; весь ZIP копируется в память | Новый History import contract в Infrastructure для Spot/USD-M, monthly/daily 1h/1d, bounded parsing и atomic staging. Использовать проверяемые safety primitives без смены старого API/cache. Не скачивать ticks/L2 |
| Архивные поля/404 | `ArchiveKline` теряет trade count/taker columns; Missing404 receipt навсегда возвращает отсутствие без HTTP; unreceipted ZIP после сбоя отвергается | MI сохраняет все доступные raw fields, units и версии; nullable только действительно missing. Отдельный TTL negative-cache и crash recovery; не менять старые receipts. Checksum не равен coverage или PIT availability |
| Native ledger/feed | append-only per-stream receipts + атомарный checkpoint; feed запускает существующий Signal Engine по closed inputs | Оставить полностью прежними. Не применять его для общей истории и не запускать ради MI feed/evaluation: независимый consumer/coordinator, без signal/outbox/private composition |
| SQLite | `SqliteDesktopHistoryCache.Put` делает conflict UPSERT; `Read` пишет accessed_ticks; LRU удаляет rows | Это disposable cache, не revision journal. Переиспользовать пакет, exact TEXT и transaction patterns; новая schema/file/owner для immutable revisions/accepted selection/coverage/jobs. Не мигрировать cache или signal DB |
| MarketStructure | `StructuralSwing`, `MarketStructureEvaluator`, `MarketStructureSeries` содержат confirmed pivots, BOS/CHoCH/zones/ATR/Donchian | Reuse evidence/evaluator на совместимом timeline. `ObservedAt` имеет prefix semantics, `At` может добавить future diagnostics; cache fast path требует contiguous close-clock ATR history, иначе fallback. Macro/calendar/observed-delay parity ещё не доказана |
| Replay/freeze | `ReplayCausalVisibility` internal в Backtesting; `ResearchFreeze` связан с ReplayEnvelope/BacktestReport; `FrozenOosEvaluation` требует promotion criteria и reconciliation | Reuse replay clock/public runners и подход к canonical hashes, не переносить internal helper в Core/UI и не ослаблять execution gates ради forecast. Нужен forecast-specific freeze/evaluation |
| Temporal split / first view | `SignalStudyTemporalSplitPlan` имеет Training/Development/Validation/OOS, label purge/availability embargo; view journal keyed по dataset hash | Переиспользовать совместимые primitives; calibration role и cross-dataset interval contamination требуют отдельного MI protocol. Новый hash не делает ранее увиденный interval untouched |
| UI→App общий orchestration | Предложение ТЗ может провоцировать Desktop→App/Backtesting, запрещённые ADR-013 | Явно запускаемый versioned JSON CLI boundary App; Desktop читает Infrastructure read models. Нет нового project reference, второй sync implementation или неявного writer при просмотре |
| «All» vs защищённые даты | Signal confirmation draft резервирует 2025/2026, Desktop enforced seed остаётся 2026-11-01 | До загрузки, чтения, LOD, warmup, bootstrap 1d, parent aggregation и analog continuations проверять access manifest. Заблокированные ranges видны как blocked/Unknown, не скачиваются и не объявляются full history |

## 5. Предлагаемый контракт и изоляция

Это план MI-01+, не новые типы/API в текущем коде.

1. `MarketSeriesKey`: venue/product/instrument/interval/Native-or-Derived/calendarVersion.
   Canonical instrument metadata и listing evidence отделены от display symbol;
   Spot/Perp никогда не склеиваются. 1h base и native-1d bootstrap — разные datasets;
   derived 4h/1d/1w/1M сохраняют parent revision hashes и aggregation version.
2. `HistoryBarRevision`: exact decimal OHLCV, quote/trade/taker поля, raw open/close
   и explicit ms/us unit; end-exclusive UTC; source receipt, revision hash;
   retrievedAt отдельно от nullable реально observedAt и modeledAvailableAt.
   Stable sequence локальна frozen dataset, не native-ledger sequence. Inclusive
   close +1 выполняется в raw unit **до** понижения precision; непредставимые
   границы/overflow отвергаются, timestamp heuristic отсутствует.
3. `HistoryCoverage/HistorySlice`: half-open range, expected/actual, gaps,
   Conflict/Corrupt/NotApplicable и evidence листинга; AsOf + sequence + availability
   model + ordered accepted revision set + access-policy ID. Derived availability
   не раньше close и последнего доступного parent. Нет synthetic gap candles.
4. Раздельные `market-history.sqlite`, `forecast-journal.sqlite`, archive cache
   и immutable research snapshots в явно выбранном data root вне Git. Запрет
   записи в реальные пути защищённых DB, включая alias/symlink/hardlink.
   Не использовать существующий Desktop cache с тем же basename. Локальная
   OneDrive-папка checkout не доказывает пригодность WAL: future data root должен
   пройти FS/WAL/backup тест. При осмотре volume свободно 11 246 002 176 bytes;
   этого недостаточно для объявления полного storage budget без pilot.
5. Один явный writer на DB, process lock, короткие transactions, bounded queries,
   busy/deadline/cancel/disk budgets. Между DB только immutable dataset references:
   manifest/файлы публикуются атомарно до forecast commit, ссылки проверяются
   при чтении; orphan recovery и retention pin сохраняют все inputs committed
   forecasts. Межфайловой atomic transaction не предполагается.
6. App владеет History/Forecast coordinators, CLI и явными job commands;
   Desktop использует versioned JSON subprocess boundary и read-only query models.
   На MI-04 зафиксировать handshake, command/job identity, cancel/EOF/exit codes
   и recovery; закрытие read-only окна не меняет Signal runtime, просмотр сам
   не стартует writer. Долгоживущий сервис или новая service installation не нужны.
7. Forecast input/evidence, scenario predicates, outcomes и readiness отделены
   от signal/admission/risk. Geometry/Fibonacci/Elliott scores не вероятности;
   calibration IDs/support обязательны для чисел вероятности. Научный результат
   не зависит от viewport/LOD или ручных рисунков. Неподдерживаемое — Unsupported,
   недостаток history — InsufficientHistory, не ноль/ложный Ready.

## 6. Автоматы и recovery, подлежащие формализации

| Автомат | События, guards и persistence boundary |
|---|---|
| Sync job | Queued→Discovering→Backfilling→Verifying→CatchingUp→Completed для фиксированного cutoff. Pause/cancel/retry/failure сохраняют последний committed checkpoint; crash не означает Completed. Resume/retry idempotent; обновление cutoff — новый job. До start обязательны access/terms/budget и writer guard |
| Coverage | Unknown/Partial/Complete/Conflict/Corrupt независимо от job/connection; Complete только range+revision, 404 не listing proof. Новый conflicting revision сохраняется, accepted не заменяется без явного resolution/new dataset |
| Connection | Offline/Connecting/Streaming/Recovering/Stale/Failed отдельно от Signal health. WS overlap вокруг fixed cutoff и REST repair после reconnect; open bar только preview. Global request budget, bounded attempts/Retry-After; 429/418 cooldown, 451 остановка без обхода |
| Viewport / Bar Replay | Live vs manual viewport; запрос привязан к series/dataset/version token, stale result отменяется. Replay step/play/pause/seek/rewind создаёт causal cut; ни chart overlays, ни модели не получают future rows/поздние pivot confirmations |
| Forecast | Draft→Committed→Observing→Resolved/Expired/Unresolved; append-only events, повтор commit/event idempotent. Superseded — связь, не replacement; invalidation market predicate отдельно от source quality. Horizon expiry не выдумывает Neither: ambiguous/censored остаются explicit. Точная terminal table фиксируется MI-07 до writer |

## 7. План изменений по файлам

Все новые имена ниже **предлагаемые**, файлов/директорий реализации MI нет.
Существующие стратегии, параметры, signal source paths и journals — вне diff.

| Этап | Предлагаемые новые пути / ограниченная интеграция |
|---|---|
| MI-01 | `src/TradingBot.Core/History/MarketSeriesKey.cs`, `BarInterval.cs`, `HistoryBarRevision.cs`, `HistoryCoverage.cs`, `HistorySlice.cs`, `HistoryAggregation.cs`, `HistoryAccessPolicy.cs`; `tests/TradingBot.Core.Tests/HistoryCalendarTests.cs`, `HistoryIdentityTests.cs`, `HistoryAggregationTests.cs`, `HistoryAccessPolicyTests.cs`. Не менять PublicSignalTimeframes/BinanceKlineIdentity/старый timeframe parser |
| MI-02 | `src/TradingBot.Infrastructure/History/SqliteHistoryStore.cs`, `HistorySchema.cs`, `HistorySnapshotStore.cs`; scoped Infrastructure tests для нового store/backup/paths; прежние schemas untouched |
| MI-03 | `src/TradingBot.Infrastructure/History/BinanceHistoryArchiveImporter.cs`, `HistoryArchiveReceiptStore.cs`; новые archive tests; старый BinanceArchiveKlines API/cache остаётся совместимым |
| MI-04 | `src/TradingBot.Exchange.Binance/History/` product-aware adapters; `src/TradingBot.App/History/HistoryCoordinator.cs`, `HistoryCommands.cs`, `HistoryWorkerProtocol.cs`; ограниченная регистрация public history CLI в существующем App `Program.cs`; config с явным data root, без production defaults |
| MI-05 | `src/TradingBot.Desktop/Services/HistoryClient.cs`, `HistoryQueryReader.cs`, отдельный History VM и range/LOD projection; ограниченные вкладки в MainWindow, интеграция с текущим Charts component без rewrite Signal workspace. Bar Replay coordinator в App/History и causal read DTOs в Core/History, не Desktop→Backtesting |
| MI-06 | `src/TradingBot.Core/Forecast/Geometry/`, `Fibonacci/`, calendar-aware confirmed-swing adapter с parity; presentation overlays в существующем Charts component |
| MI-07 | `src/TradingBot.Core/Forecast/` request/snapshot/scenario/outcome; `Infrastructure/Forecast/` journal; `App/Forecast/` coordinator/CLI; `Backtesting/Forecast/` freeze/splits/baselines/outcome harness |
| MI-08 | `src/TradingBot.Core/Forecast/Fractals/` within-asset analog search; bounded candidate/feature cache и development reports в Backtesting/Forecast, не viewport-driven search |
| MI-09 | `Core/Forecast/Elliott/`, отдельно versioned ensemble study; optional, только отдельное разрешение после MI-08 и доказанной полезности |
| MI-10 | отдельный Forecast/Research VM и read-only journal/evidence panels Desktop; Backtesting/Forecast reports/CLI; OOS acquisition/evaluation не следует из UI acceptance |

## 8. Тестовый план, не результаты запуска MI-01+

| Gate / будущие test projects | Обязательные consumer-visible случаи |
|---|---|
| MI-01 / Core.Tests | Spot≠Perp; Native≠Derived; 1m≠1M; UTC Monday и месяц, 28/29/30/31 день, leap/year rollover; Spot ms до 2025/us с 2025, inclusive→exclusive до conversion, overflow/precision rejection; exact OHLCV/trade/taker sums; missing child/partial listing week; access denial включая bootstrap/warmup/parents |
| MI-02 / Infrastructure.Tests | Exact decimal без REAL, keyset boundary/no duplicates, query plan с range index; duplicate provenance и retained conflict, explicit new dataset resolution; commit rollback/reopen/crash, concurrent reader/second writer refusal, busy/disk-full/corrupt, actual data-root alias denial; WAL-aware backup/restore и immutable snapshot pin |
| MI-03 / Infrastructure + Integration | Spot/USD-M daily/monthly 1h/1d; fixture rows header/headerless/первый row; ms/us boundary, malformed ZIP/CSV, extra/path-traversal member, checksum, decompression/row bounds, timeout/cancel; temporary 404→TTL→recheck, corrected archive новая revision; crash temp/receipt/commit и duplicate restart; access refusal до любого HTTP |
| MI-04 / Exchange + Integration | fixed cutoff/WS-first и REST-first overlap, late closed vs forming, delayed/out-of-order/repeat, reconnect gap repair; 404/429/418/451, Retry-After/clock/jitter/budget/cancel; crash/resume, CLI JSON/version/EOF/exit/ownership и zero signal/outbox/private outputs |
| MI-05 / Desktop + Replay/Integration | indexed range/LOD bounded reads, prepend anchor, stale selection/cancel, offline/empty/gaps/conflict, native↔derived dataset label; play/pause/step/seek/rewind без future rows, delayed pivot availability; viewport changes не меняют analytics; реальный Avalonia screenshot/AX и crosshair/log/linear/future-area inspection |
| MI-06 / Core + Replay | existing compatible MarketStructure prefix/confirmation parity; monthly path не вызывает старый 1M parser; mirrored/ties/constant/overflow; bounded deterministic Theil–Sen candidates/touches/violations, linear/log separate, parallel/past/negative/out-of-horizon intersection→no target; Fibonacci anchors и scale/tolerance versions |
| MI-07 / Core + Infrastructure + Replay + Integration | exact snapshot identity/freeze/tamper, append/reopen/retry, event terminal table; future mutation invariance; UpperFirst/LowerFirst/Neither vs same-bar Ambiguous и missing-tail Censored; labels exclude pre-commit moves; train/calibration/OOS purge/embargo и cross-symbol/dependent horizons; first-view denial, baseline/report matching sample |
| MI-08 / Core + Replay | t+H≤AsOf **и** continuation available, no query/candidate overlap, no train-on-OOS normalization; zero variance/constant/ties, deterministic ranked paths/weighted quantiles; dependent-window thinning/support/abstain; same-cut baseline comparison, no correlation→probability |
| MI-09 / Core + Replay | bounded beam, alternatives, strict wave-2/3/4 rules и incomplete count; invalidation не edits snapshot; score не probability, ensemble fit только train/calibration и отдельный predeclared benefit study |
| MI-10 / Desktop + Integration + Replay | сохранённый forecast при reopen не repaint, observed/modeled/preview/future раздельны, evidence/Unknown/calibration видимы; metrics Brier/log loss/CRPS/pinball/coverage/width/timing/abstention с same-event baselines; block dependence/multiplicity и no unauthorized OOS |

Регрессии будущего общего кода: существующие `DesktopHistoryServiceTests`,
`DesktopHistoryCacheTests`, `SavedStateReaderTests`, `ClosedIndicatorHistoryTests`,
`TerminalViewModelTests`, `LiveMarketFeedTests`, `GlobalSignalJournalTests`,
`MarketStructureEvidenceTests`, `PriceContextReplayRegressionTests`,
`BinanceArchiveKlinesTests`, `HistoricalReplayRunnerTests`, `MultiSourceReplayTests`,
`ResearchFreezeTests` и непосредственно затронутые native/signal consumers.
Проверять Signal IDs/scenarios/config/closed-input/output parity на изолированных
fixed fixtures, не live journals и не настоящим Telegram.

Для каждого отдельно разрешённого этапа: pinned locked restore, targeted Release
build `--warnaserror`, scoped format и тесты его кода/callers с ненулевой выборкой
через фактический MTP runner. Не использовать полный solution test как замену
перечисленным случаям. HTTP/WS failure fixtures предшествуют разрешённому smoke.

Реальные import/REST comparison/BTC Spot+Perp coverage/restart/offline/full-range
scroll/replay smoke разрешаются отдельно после terms/access/budget gate.
Остальные четыре пары — после BTC acceptance, не автоматический bulk download.
UX targets ТЗ 200/500 ms остаются предложениями: cold/warm p95, dataset/hardware/
renderer/RAM и UI blocking измеряются MI-05 на целевом ПК, отдельно от старых
ADR-013 timings. Аналоги и Elliott не оправдываются одним красивым графиком.

## 9. Открытые блокеры и критерий следующего шага

- **Авторизация:** MI-01+ не разрешены. Ни одна будущая MI задача не READY.
- **Доступ и contamination:** отдельный immutable access manifest до read/fetch,
  review пользователем Vision/ToU и точного bounded download. «All» несовместим
  с обещанием untouched прежних периодов без решения владельца о разграничении.
- **Источники:** новая полная доступность Spot/Perp каждой пары, listing evidence,
  REST/WS limits/routes/units и календарная parity ещё не проверены реальными
  данными. Нет dataset probe/скачивания в MI-00.
- **Ресурсы:** реальные размеры revision/provenance/archive/snapshot/backup,
  FS/WAL совместимость, budget и UX baseline требуют bounded pilot; estimate
  ТЗ ~0.91 млн баров — сценарий объёма, не факт coverage/capacity.
- **Методика:** достаточный независимый calibration sample, precision/promotion,
  protected intervals и long-horizon splits не утверждены. Вероятности остаются
  Unknown/Uncalibrated; fee/PnL/execution gates не цели forecast MVP.
- **February case:** точная дата, оригинал и метод автора отсутствуют; это
  отдельный development case, не blocker history foundation и не OOS evidence.

Числа universe/TF/horizons из §1 ТЗ сохраняются как проектные кандидаты:
BTC первым; Spot/USD-M отдельно; 1h/4h/1d/1w/1M, 7/30/90/180 календарных дней.
Они не новые торговые параметры. Новый implementation diff разрешается только
после отдельного поручения и формального перехода соответствующей задачи.

## 10. Проверка MI-00

Документационный diff проверяется `pwsh -NoProfile -File tools/validate-docs.ps1`
и `pwsh -NoProfile -File tools/tests/validate-docs.Tests.ps1`; отдельно — bijection
MI-00…10/formal IDs, сохранение старых 198 task rows и protected hashes, локальные
ссылки новых документов. Фактические результаты после регистрации — в HANDOFF
и evidence P15-M08-T001. Build, runtime tests, сетевой data smoke, UI acceptance
и прогностическая эффективность в этом documentation-only этапе не заявляются.

Итог MI-00: native validator exit 0 — 19 фаз, 48 milestones, 210 задач,
READY отсутствуют с explicit blockers. Native fixtures exit 0 — 12/12 PASS.
In-memory проверки: mapping 11/11, десять будущих MI BLOCKED, MI-09 не prerequisite
MI-10, пять local path links новых документов и десять protected SHA-256 — PASS.
197 non-MI rows совпадают с baseline; отдельные обновления runtime T006/T007
сохранены без изменений MI-00. Canonical hash совпадает с enforced baseline.
MI-00 принят как документационная инженерная работа; MI-01+ не начаты.

## 11. MI-01 — Core History contracts

После MI-00 владелец отдельно разрешил **только MI-01** текущей моделью.
Реализация изолирована в `TradingBot.Core.History`; existing signal types,
timeframe parser, IDs, algorithms и project references не изменяются.
SQLite, import, jobs, network и runtime composition остаются MI-02+.

- `BarInterval` принимает case-sensitive 1m/1h/4h/1d/1w/1M. Минута нужна для
  явного различения 1m/1M, не разрешает сбор глубокой minute history. Week —
  понедельник UTC, month — реальный календарь; неподдерживаемые codes/versions
  и off-grid open отвергаются. Range half-open; даты нормализуются в UTC.
- `HistoryRawInterval` хранит исходные open/inclusive-close и unit, делает
  checked +1 в raw unit, затем переводит ms/us точно в .NET ticks. Нет heuristic
  или truncation; sub-grid граница не становится допустимым native bar.
  `BinanceArchiveUnit` выбирает unit по объявленным product/artifact date,
  не по величине timestamp. Это контракт источника, не новый archive adapter.
- `HistoryBarRevision` immutable, сохраняет nullable quote/trade/taker поля
  без нулевых fallback. Value hash нормализует decimal scale через invariant
  G29; raw receipts/clocks хранятся отдельно. `MergeSources` создаёт новый
  snapshot той же revision с union provenance; конфликт отвергается, а оба
  исходных объекта остаются неизменными. Accepted-store resolution — MI-02.
- Observed и modeled clocks выбираются явно. Retrieval не подставляется за
  observed availability; отсутствие выбранного clock исключает бар из slice.
  Raw early receipt сохраняется, effective closed availability не раньше close.
- `HistoryCoverage.Calculate` вычисляет counts/issues для конкретного range:
  Complete не задаётся флагом. Conflict/Corrupt/Unknown/Gap видимы;
  NotApplicable до первого open требует отдельного `HistoryListingEvidence`,
  не 404. Это immutable качество среза, не автомат sync-job/connection.
- `HistorySlice` принимает caller-bound dataset SHA-256, range/cut/clock/policy,
  выбирает только closed/available/sequence-eligible accepted revisions,
  упорядочивает по open, объединяет exact duplicates, отвергает revision и
  sequence conflicts. Identity связывает eligible inputs/provenance/cut/quality,
  не future rows или поздние duplicate receipts: в observed prefix входят
  только source receipts, уже доступные к выбранному cutoff.
- `HistoryAggregation` поддерживает только объявленную base native 1h →
  derived 4h/1d/1w/1M. Проверяет target и parent access, market/range/cut/coverage;
  при gap/unknown/future close не выпускает синтетический aggregate. OHLC,
  суммы volume/quote/trades/taker checked; любой missing optional field даёт
  null соответствующей суммы. Lineage содержит dataset, ordered parent hashes/
  sequences, version и clocks; доступность не раньше close/max parent availability.
  Доказанный отсутствующий pre-listing prefix допускает отдельный
  `PartialListingPeriod` с listing receipt, не полный период без флага.
- `HistoryAccessPolicy` immutable, без default grants. Exclusions market-scoped,
  действуют на все TF/native-derived series независимо от dataset ID; они
  приоритетнее grant union. Hole, другой product, warmup вне range, неподтверждённый
  bootstrap или parent read отвергаются. Guard выполняется до enumeration
  входов slice. Реальное I/O обязано применить этот guard до чтения на MI-02+;
  сама policy не является юридическим согласием или новым разрешённым calendar.

Формальная приёмка и фактические команды/результаты — TASKS и свежий HANDOFF.
Тесты только на synthetic fixtures, без чтения рыночных datasets или journals.

## 12. MI-02 — isolated SQLite, snapshots и recovery

Отдельное разрешение владельца: **только MI-02**, текущая модель. Новые файлы
`Infrastructure/History`: `HistoryStorageOptions.cs`, `HistorySchema.cs`,
`SqliteHistoryStore.cs`, `HistorySnapshotStore.cs`, `HistoryBackupStore.cs`.
Только существующий Microsoft.Data.Sqlite; Core/project graph/старые stores
не меняются. Тестовые классы `History*Tests` и `HistoryStoreFixture` используют
собственные временные synthetic roots, не market datasets/journals.

### Владение и ресурсы

Явные absolute repository/data roots не пересекаются; unowned nonempty root
не принимается. Ownership marker связывает новую schema с каталогом.
Reparse/symlink/junction ancestors и hard-linked managed files отвергаются
до открытия SQLite/экспорта/restore. Windows использует metadata-only
CreateFile/GetFileInformationByHandle, Linux — statx link-count; неподдерживаемая
платформа/неполные metadata fail closed. Это защита от ошибочных алиасов в
доверенном локальном каталоге, не sandbox против malicious same-user TOCTOU.
Один OS-backed FileShare.None writer lease на время жизни store; читатели
read-only, WAL transactions. Чужая schema, version и owner не мигрируются.
Версия 0 допустима лишь для пустой новой БД; DDL/version/owner атомарны.

Caller задаёт database/free-space/batch/page/snapshot/source/record-byte budgets.
`max_page_count` действует на каждое writable connection, synchronous FULL,
short transactions; schema/integrity проверяется на открытии store, не каждую
страницу. Reserve перед записью — три database budgets плюс minimum free bytes:
main/WAL/native backup требуют отдельного запаса. WAL сверх одного DB budget
останавливает следующие записи; `CheckpointWal` возвращает busy/progress, а не
скрыто ждёт/ретраит читателя. Один transaction может временно превысить WAL
preflight cap; это не filesystem quota. Реальный FS/WAL и объём диска под
импорт ещё не выбраны/не сертифицированы.

### Persistent state machines

- Commit: bounded/allowed → immediate transaction → revisions/provenance,
  initial accepted selection, computed coverage, CAS checkpoint и receipt →
  atomic commit. Retry exact commit ID/request возвращает receipt; другой
  request с тем же ID или stale checkpoint отвергается. Ошибка/cancel до
  commit откатывает всё; crash после commit допускает exact retry.
- Первая revision выбирается accepted; duplicate hash добавляет immutable
  source receipts. Другой value hash сохраняется отдельно, не меняет accepted.
  `Resolve` требует expected accepted hash, существующую chosen revision,
  reason и idempotent resolution ID. Старые revisions/sources не удаляются;
  retained conflicts остаются quality evidence даже после explicit resolution.
- Coverage receipt content-addressed и привязан к range/generation/listing.
  Это историческое доказательство, не утверждение актуальности после новой
  записи/resolution. Большой range нужно разбить: превышение rows/bytes — ошибка,
  не урезанная Complete. Пустая область остаётся Unknown, listing — отдельный receipt.
- Native decimal/nullable/raw ms-us payloads хранятся losslessly как JSON TEXT,
  не SQLite REAL; SHA-256 и Core validation проверяются при чтении.
- Page cursor связывает series/range/generation/last open. Keyset по PK
  `(series,open)` без OFFSET; изменение store generation требует начать заново.
  Список revisions и page/snapshot bounded. Нет implicit source access.

### Immutable research boundary

`Freeze` фиксирует текущую accepted projection в одной transaction.
Dataset-local `range-open-order-v1` sequence — порядок open внутри range,
**не** native-feed arrival sequence. Cut проверяет close/availability/sequence;
future source receipts/rows/conflict knowledge исключаются. Это не восстановление
исторического accepted selection до неизвестного resolution: для повторения
решения используется уже frozen dataset ID, не новый freeze mutable projection.
Versioned manifest связывает market/range/cut/clock/policy/listing, ordered full
revisions и quality; его SHA-256 — dataset ID. Snapshot pins и derived-parent
dataset dependencies persistent, без delete/eviction API. Derived write требует
существующий immutable parent dataset, точные hash/sequence/availability и доступ.

Текущая access policy проверяется до payload SELECT/read, в том числе весь
parent snapshot; сохранённая policy — evidence, не разрешение новому caller.
Exports только в собственный `research-snapshots/<dataset>.json`: temporary
CreateNew + flush + no-overwrite rename. Exact existing bytes idempotent,
другие bytes/hash/pins — явная corruption. Orphan `.tmp` после hard crash не
считается completed export; DB pin commit и export не выдаются за одну FS transaction.

`CreateBackup` использует SQLite online backup, включая committed WAL, проверяет
schema/integrity и content hash, сохраняет immutable single-file backup.
`RestoreBackup` проверяет receipt/размер/алиасы и восстанавливает только fresh
отдельный root, не поверх source/существующей БД. Manifest/pins/checkpoints
внутри DB сохраняются; внешние JSON exports в backup не требуются — их можно
снова экспортировать из manifests. Cancellation bracket native backup, но
не прерывает синхронный BackupDatabase посреди вызова; bounded DB/busy timeout
не являются hard wall-clock гарантией дисковой операции.

Job FSM, archive receipts/404/retries, network, worker/CLI/Desktop composition
остаются MI-03/04+. Здесь нет source-adapter/import implementation или real smoke.
Фактические результаты проверок — TASKS и свежий HANDOFF после acceptance.

### Приёмка MI-02

- Windows, pinned SDK 10.0.401: targeted locked restore, zero-warning Release
  build и scoped format PASS; **35/35** (34 History + existing architecture),
  zero skipped/not-run. Fixtures используют реальные временные SQLite/FS
  и отдельный собственный child process для lease/crash, не live runtime.
- Реальный незачекпоинченный committed WAL включён в backup и восстановлен
  вместе с manifests/pins/checkpoints. Pin validation сравнивает точные
  series/open/revision и parent dependency set, не только число строк;
  mixed observed/modeled parent dataset отвергается.
- Native docs validator PASS: 19 phases / 48 milestones / 210 tasks;
  validator fixtures **12/12 PASS**. Все 278 существующих source/config
  fingerprints, включая canonical bytes, совпали с baseline.
- Это engineering acceptance на synthetic roots: Linux implementation не
  запускалась, real import FS/данные/объём ещё не проверены. MI-03 BLOCKED.

## 13. MI-03 — official archives и bounded acquisition

Разрешена реализация полной доступной BTCUSDT Spot/USD-M native 1h/1d history
через явные разрешённые диапазоны, не автоматический просмотр «всех лет».
Новое: Infrastructure/History `HistoryArchiveContracts`, `BinanceHistoryArchiveParser`,
`BinanceHistoryArchiveImporter` + `.Transport`, `HistoryArchiveReceiptStore`.
Core и legacy `BinanceArchiveKlines`/frozen cache не меняются. Новые packages/
project references не требуются. Существующий DataTool получает только явный
одноразовый `mi03-archive-pilot --approval <local-file>`; default scaffold output
сохраняется. Нет App/History, worker, REST/WS адаптеров или Desktop интеграции MI-04.

### Contract и автоматика

- Whole UTC month/day archive key связывает product, native interval и source
  path. Spot и futures/um не склеиваются. Нет implicit earliest/listing date.
  Planner сначала использует whole monthly, затем edge days; только пропущенные
  дни/строки закрывает daily. Все fetched artifacts целиком проходят current
  source grant и store policy до HTTP/cache payload read. Partial-day grant не
  разрешает скачать whole day/month, даже если caller потом отфильтровал бы строки.
- HTTP только data.binance.vision HTTPS, redirects disabled, без auth/cookies,
  sequential с явными pacing/request/artifact/run/byte budgets. 403/418/429/451/
  other errors останавливают вызов без retries, alternate endpoint/proxy bypass.
  Полный rate/retry/worker FSM остаётся MI-04.
- SHA-256 declaration связывает exact ZIP filename. Compressed bytes, actual
  decompressed bytes, lines и rows bounded. ZIP не извлекается; ровно один
  ожидаемый CSV member. Optional exact header только первой строкой, headerless
  первый data row не теряется. Дубликат/reverse/off-grid/out-of-artifact/schema/
  invalid OHLCV/trade/taker/lossy decimal отвергается до bar commits.
- Unit берётся из MI-01 product/artifact-date contract: Spot с 2025-01-01 — us,
  раньше ms; USD-M — ms. Inclusive +1 выполняется в raw unit, не после truncation.
  Quote/trade/taker значения сохраняются точно. Source artifact ID содержит
  path+hash; retrieved/observed — реальное получение файла, modeled close явно
  отдельная retrospective assumption, не историческая measured latency.
- History-only schema v1→v2 additive transaction добавляет archive receipts,
  latest pointer и индекс content lookup. v1 schema/owner/integrity проверяются
  до migration. Old journals/cache schemas не мигрируются; v1 read-only snapshots
  читаются без автоматической записи. SQLite backup сохраняет receipts/progress.
- Acquisition: allowed/budgeted → checksum → bounded temp download/hash → full
  parse → immutable content-addressed ZIP publish → immutable verified receipt →
  batches со старым атомарным CAS checkpoint/coverage. Нет ложной FS+DB transaction.
  Published orphan без receipt не получает выдуманный старый retrieval time:
  нужен новый разрешённый download. Verified receipt с пропавшим/битым cache
  fail closed, не silent repair. Backup SQLite не включает внешние ZIP: для
  дальнейшего import resume archive-cache нужно восстанавливать отдельно.
- Unpublished per-key GUID `.part` после crash можно отбросить; accepted ZIP/
  receipts/revisions не удаляются. Checkpoint связывает immutable content и
  next row; resume сначала проверяет весь ZIP, затем продолжает с committed
  row, не дублируя receipts источников. Ошибка batch оставляет предыдущие commits.
- Missing404 receipt имеет bounded TTL и stage checksum/archive; после TTL
  источник проверяется снова. Это Unknown/Gap, не NotApplicable и не listing.
  Explicit checksum revalidation сохраняет исправленный ZIP/revision, не меняет
  accepted автоматически; unchanged content сохраняет original retrieval/source.
  Coverage — current конкретного range/generation, не «вся история complete».

### Согласованный acquisition pilot

В интерактивной форме владелец явно подтвердил [Vision Dataset Terms v1.0](https://raw.githubusercontent.com/binance/binance-public-data/master/TERMS_AND_CONDITIONS.md),
применимые [Binance ToU](https://www.binance.com/en/about-legal/terms), eligibility
и personal non-commercial non-production research. Доступ сам считается assent;
MIT license public-data repo не отменяет CC BY-NC-SA 4.0/дополнительные Dataset Terms.
ToU автоматически не извлечены; их применимость подтвердил владелец.

Разрешён только [2024-03-01, 2024-04-01) UTC, четыре BTC серии Spot/Perp × 1h/1d,
включая daily comparison 2024-03-15; все inputs становятся development, не OOS.
Ранее просмотренное Perp development-окно марта не разрешало новый Spot доступ
автоматически — именно эта форма предоставляет ограниченное новое разрешение.
2025+ и остальные даты не запрашиваются.

Root: `%LOCALAPPDATA%/TrendBot/MarketIntelligence/mi03-btc-pilot`; вне Git и
OneDrive, OneDrive roots дополнительно отвергаются StorageOptions. C: Fixed NTFS;
синтетический Python SQLite probe на target parent проверил WAL, reader isolation,
checkpoint/integrity и был удалён. Перед acquisition DataTool повторяет .NET probe.
Проверка free space выполняется снова перед записями; initial free ~9 GiB.

Пилот: четыре monthly + четыре daily + четыре повторных checksum (≤20 GET),
один запрос, ≥1 s interval, 30 s request/artifact, 5 min acquisition, ≤32 MiB
payloads, ZIP ≤2 MiB / CSV ≤8 MiB / ≤744 rows. Main DB cap 64 MiB, archive-cache
cap 32 MiB, disk envelope 512 MiB с запасом на WAL/temp/snapshots/backup и
minimum free 1 GiB; это не filesystem quota. Native DB/WAL page bounds прежние.
Approval/first-view development manifest сохраняется до HTTP; после acquisition —
coverage, sizes, hashes, snapshots и zero-HTTP restart. Source refusal прекращает
пилот без обхода. Условия/диапазоны/budget не разрешают full-history bulk download.

### Фактическая проверка MI-03

- Pinned SDK 10.0.401: targeted Infrastructure.Tests и DataTool locked restore,
  Release `--warnaserror`, **0 warnings/errors**, scoped formats PASS.
  **107/107 PASS**, zero skipped/not-run: 72 новых archive cases + 35 прежних
  History/architecture. Проверены обе units/markets/periods/headers, точные
  fields, lossless bounds, malformed/checksum/member/limits, access до HTTP,
  provider refusal без retries, TTL, gap repair, corrections, schema v1→v2,
  backup receipts, killed-download `.part` и committed-batch resume/reopen.
- DataTool default по-прежнему печатает `TradingBot.DataTool scaffold ready.`;
  missing approval отказывает с exit 2, без HTTP. Не добавлен App worker/CLI.
- Native docs validator PASS: 19 phases / 48 milestones / 210 tasks;
  validator fixtures **12/12 PASS**. Canonical, Core, legacy source/cache APIs,
  project/package files и прочие исходники не менялись. Из 289 baseline
  fingerprints изменены лишь пять ожидаемых History store/schema/guard/test
  файлов; остальные **284/284** совпали. DataTool opt-in entry — отдельный
  описанный scoped edit, его прежний default проверен реально.

Разрешённый пилот завершился 2026-12-06 15:34 UTC. Tool wall 24.86 s,
20 GET, **92 669 payload bytes**, 12 bounded artifact operations, без REST/WS.
Monthly, daily overlap и повторный checksum не создали конфликтов/дубликатов
accepted; zero-HTTP restart подтвердил immutable content/checkpoints.

| Market | Native interval | Expected | Actual | Coverage |
|---|---|---|---|---|
| Spot | 1h | 744 | 744 | Complete |
| Spot | 1d | 31 | 31 | Complete |
| USD-M Perpetual | 1h | 744 | 744 | Complete |
| USD-M Perpetual | 1d | 31 | 31 | Complete |

Только утверждённый март 2024: **1550 accepted bars**, четыре observed-mode
snapshots; zero gaps/conflicts на этом range. Это не доказательство всей
доступной глубины, listing date, untouched OOS или predictive edge.
Target .NET WAL reader/checkpoint probe PASS; main DB **10 969 088 bytes**,
archive-cache **91 595 bytes / 8 ZIPs**, exports **1 563 345 bytes / 4 files**;
весь root после report **12 646 605 bytes**, WAL после закрытия **0**,
свободно при финальном замере **9 277 542 400 bytes**. Изменение общего
free space не приписывается пилоту; размер его каталога измерен отдельно.

Локальные immutable evidence под `%LOCALAPPDATA%/TrendBot/MarketIntelligence/mi03-btc-pilot/`:
`acquisition-approved-*.json` (до HTTP), `pilot-complete-20261206T1534501974735Z-d36ded25d497443d97430c0f8dd32663.json`,
SQLite receipts/checkpoints, content-addressed ZIP и research snapshots.
Approval file — sibling `mi03-btc-pilot.approval-ce716168cc3d4c06a040c7c6dfbe8642.json`;
`approvedAt` — время регистрации подтверждённого разрешения, не историческая
доступность котировок. Source grant не является постоянным разрешением повторных
acquisition runs: новый сетевой пилот/расширение требуют нового согласования.

The formerly declined REST comparison was subsequently explicitly authorized
and passed; formal MI-03 acceptance is now DONE. See §14. Wider history, actual
listing depth, Linux/other FS and present-day live ranges are not inferred.
MI-05 remains separately unauthorized.


## 14. MI-03 REST acceptance and MI-04 isolated synchronization

The owner authorizes MI-03 completion followed by MI-04, including a task-only
Sol exception without permanent model-role changes. Only the existing
March-2024 development month is granted. The March-15 four-request REST sample
passed: Spot/Perp × 24 hourly + one daily, exact OHLCV, quote/trade/taker fields,
raw millisecond open/inclusive close and end-exclusive boundaries; 8219 bytes,
zero mismatches. `rest-comparison-20261206T165545Z.json` is append-only evidence
in the existing owned pilot root. It does not claim whole-month REST parity.

MI-04 uses `Exchange.Binance/History` and `App/History`; existing project graph,
Core contracts, old Binance clients and all runtime journals remain unchanged.
Native 1h/1d product-aware routes use the existing BinanceKline DTO and BCL WS
transport. REST timestamps default to ms for both products (Spot's archive-us
rule does not apply to REST). HTTP redirects/cookies/auth are absent; 404/451
stop, 429/418 preserve cooldown and Retry-After, transient GET failures have
bounded retries. Raw response bodies/errors are not logged. Public endpoints:
`api.binance.com/api/v3/klines`, `fapi.binance.com/fapi/v1/klines`;
Spot WS `/ws/<symbol>@kline_<interval>`, USD-M routed `/market/ws/...`.
Official [Spot REST](https://raw.githubusercontent.com/binance/binance-spot-api-docs/master/rest-api.md),
[Spot WS](https://raw.githubusercontent.com/binance/binance-spot-api-docs/master/web-socket-streams.md),
[USD-M general](https://developers.binance.com/en/docs/products/derivatives-trading-usds-futures/general-info.md)
and [USD-M WS routing](https://developers.binance.com/en/docs/products/derivatives-trading-usds-futures/websocket-market-streams/Connect.md)
were checked. Detailed migrated USD-M kline pages currently render navigation;
the real bounded four-request sample verifies the wire schema, not all limits.
The adapter conservatively caps pages at 499; CLI pacing is at least 1 s.

Job identity pins the fixed range/cutoff, backfill boundary, source approval,
policy and budgets. Existing atomic store commits persist bars, coverage,
checkpoint and resource reservations before each external request/receive.
An interrupted reservation stays consumed; pause/reopen cannot reset request,
connection, message, byte or absolute-duration budgets. The writer lease is
held for the explicit worker lifetime. No schema migration is required.

Lifecycle: Queued → Discovering → Backfilling → Verifying → CatchingUp →
Completed only after full conflict-free coverage. Pause and EOF preserve the
contiguous REST cursor; resume rechecks one overlap. Cancel is durable terminal.
Crash never means Completed. Connection state is independent; disconnect/stale
reconnects a fresh session then REST-repairs the closed gap before continuing.
Only REST advances the contiguous cursor; WS final bars add revisions/provenance
and trigger repair, never invent missing candles. Forming preview is memory-only.
First receipt per transport+value revision is retained; repeated deliveries do
not grow provenance indefinitely. Conflicts preserve accepted and fail the job.
WS exchange E is retained in each immutable source artifact's `E-ms=` component;
receive/retrieval clocks remain typed fields. No historical latency is invented.

CLI: `history sync|worker|status --configuration <explicit-local-json>`.
Configuration version `history-worker-v1` supplies owned data/repository roots,
approval/eligibility/development classification, grants/exclusions, job,
transport and limits, database cap and free-space reserve; no implicit root.
Worker emits hello/status/duplicate/error/exit JSON envelopes; stdin JSONL
commands are start/resume/pause/cancel/status with version/commandId/jobId.
Duplicate command IDs are idempotent; conflicting IDs, oversized/truncated input
and wrong versions fail closed. EOF pauses, never silently cancels/completes.
Exit codes: 0 complete/status, 2 config/protocol failure, 3 failed job,
4 cancelled, 5 paused/not started. stdout contains only structured public job
metadata, not config contents, arbitrary exceptions or source payloads.

Validation results and any real-data smoke limits are recorded in HANDOFF.
Current live WS requires a separate current-interval grant before connecting;
the historical March approval cannot authorize it. MI-05 is not started.

## 15. Full personal-history amendment and immutable viewport/replay datasets

The later owner instruction authorizes BTC/ETH/SOL/BNB/XRP Spot/USD-M separately,
full available native 1h/1d, derived 4h/1w/1M, archives/REST/current WS and MI-05
after MI-04. BTC acceptance precedes other instruments and remaining-capacity
review. Historical T009 reservations are explicitly development now; old
evidence/receipts/frozen manifests/journals stay unchanged. Independent
confirmation requires a new prospective sample and a separately frozen protocol.
This supersedes earlier March-only restrictions, not Signal/execution boundaries.

The approved BTC campaign remains bounded: <=1.5 GiB main DB / <=2 GiB root /
>=1 GiB free, <=1024 GET / 32 MiB / 60-minute absolute campaign duration,
sequential >=1 s, <=30 s/request and <=20 GET / five-minute sub-batches.
One artifact per sub-batch is permitted; checkpoints retain spent/reserved
resources across failure/resume. A missing monthly archive uses bounded REST
repair rather than multiplying one 404 into a month of daily probes; current
closed-day edges still use daily archives. No source refusal is bypassed.
REST page size must fit the store's atomic batch bound before any network call.

Actual first full-depth probe found a Spot September-2017 archive clock defect:
one inclusive close is one millisecond beyond the native hourly boundary.
Official REST for the same candle is canonical. Strict UTC/decimal invariants
are unchanged. Checksum-verified raw ZIP and an atomic immutable rejection
receipt are retained; only a typed clock/order rejection may use independently
receipted REST repair. Invalid ZIP/schema/hash/access and unresolved conflicts
still stop. Corrected raw archive clocks are never fabricated or accepted.
Catalog quality evidence exposes the rejected source alongside repaired coverage.

The deeper REST probe also found a one-millisecond raw interval and missing rows.
REST pages retain valid bars separately from typed invalid-clock/missing-open
issues. Source-quality receipts are atomically flushed before a cursor may skip
an absent identity. Strict jobs still fail incomplete coverage. An explicitly
approved job may end CompletedWithGaps, independently of Partial coverage; it
does not manufacture candles or certify Complete. Campaign verification requires
source evidence for every absent open; pinned partial months retain the gaps.
The owner accepts this exhaustive available-data criterion and extends only the
same campaign's absolute deadline by one hour to 21:30:48.429148 UTC, preserving
all spent GET/byte reservations and disk/free-space bounds. The amendment is
identity-bound and retained as immutable approval evidence.


Monthly native datasets are frozen once in the existing History snapshot store;
the catalog points to immutable chunks and has a content-addressed revision.
No new schema/package/project reference is needed. Derived viewports reuse pure
Core History aggregation over bounded hourly parents and explicit calendar UTC;
they do not store redundant full weekly/monthly UI snapshots. Native/derived
and Spot/Perp identities remain distinct. Replay queries bind a catalog revision,
availability mode and causal cut, so future accepted corrections cannot rewrite
that replay. Modeled close-time availability is labeled, never historical latency.

MI-05 uses the explicit App JSON query boundary and Infrastructure metadata.
Viewing or panning never starts a writer; cancel/selection generation rejects
stale subprocess results. The embedded History view does not create or control
Signal journal readers; the existing Signal workspace keeps its own lifecycle. Empty, excluded,
incomplete calendar prefixes and unavailable-at-cut data remain explicit Unknown,
not manufactured candles or a silent fallback to a different source/dataset.

## 16. MI-05 History workspace and causal read path

History/Bar Replay is an embedded `HistoryView` in the existing MainWindow,
alongside the Signal workspace in one top-level TabControl. Normal Desktop
startup always opens that main window; there is no separate History window or
`--history` Desktop mode. **Открыть каталог…** selects an existing local catalog/
workspace. The checkout-scoped selection is atomically remembered in a separate
small LocalAppData UI preference, not in any journal or market-data database.
No new package, project reference, source acquisition or Signal evaluator is introduced.

The History tab selects instrument, Spot/USD-M, requested native 1h/1d or derived
4h/1w/1M, availability mode and range. All uses explicitly labeled calendar-month
LOD, not all hourly rows. Other presets coarsen only as needed for a bounded read.
Dataset/source/coverage, exact cursor OHLCV and supplementary fields, causal cut,
quality receipts and unavailable UTC intervals are visible. Gaps are shaded,
never represented by invented candles. Linear/log10 presentation changes no
stored values. Panning/prepending preserves absolute UTC coordinates.

App owns `history query --catalog <immutable-catalog>`: one bounded JSONL request
with version, full series identity, range, AsOf, observed/modeled availability,
row budget, expected catalog token and optional after-open key. Reads are
read-only, access-checked and use pinned monthly datasets. At most 512 returned
bars, two parent chunks in the App read cache, four responses in Desktop and
1024 visible bars. Selection/cut changes cancel the owned subprocess and reject
stale generations. The child has a 30-second deadline and bounded output; it
cannot control the existing experiment. No writer starts from viewing a chart.

Replay Off/Paused/Playing/Ended is separate from ingestion. Step/play/pause/seek/
rewind issue new causal cuts; old future rows are cleared before a rewind read.
App filters both close and availability and derives calendar bars only from
eligible complete parents. No future rows, pivots or analytical overlays are
provided to the passive chart. Modeled close-time is not observed historical
latency. Immutable catalog/chunk IDs keep prior sessions reproducible.

Leaving the History tab pauses replay and cancels its pending owned read.
Completed chart/selection/cut state stays in the same control; a cancelled empty
viewport reloads at its exact previous causal cut on return, never at the market
tail. Switching tabs neither recreates nor starts/stops the Signal runtime.
Invalid catalog/preferences stay visible as an inline error and do not replace
the current library. Closing the main window disposes both UI readers only.

`history refresh --configuration <campaign-json>` advances an accepted library
to a newly captured closed cutoff within its grants and retained campaign budget.
REST reconciles the prior-close overlap; progress persists the new target.
Unchanged historical prefixes reuse pinned months; changed/current months gain
new immutable datasets/catalog revisions, never replacing old receipts. A
completed no-op refresh uses zero source requests. Acquisition/refresh remains
an explicit CLI action, not an implicit viewport side effect.

An additional owner approval increases the same BTC campaign's network ceiling
from 32 to 64 MiB only. Original identity/start/spent counters, 1024 GET, absolute
deadline 21:30:48.429148 UTC and disk/free-space caps remain unchanged. Successful
validated REST pages release unused worst-case byte reservations; failed/crashed
reservations remain spent. Raw closes before opens are quarantined like other
typed native-clock defects and repaired independently, never normalized.

Current targeted evidence: Infrastructure parser/import/resolution/snapshot
62/62, Integration campaign/query 22/22, Desktop History/presentation 10/10
and public History transport 25/25 PASS; relevant Release builds have zero
warnings/errors. A broader Infrastructure run hit the known unrelated
regenerated-ZIP timestamp/hash fixture flake (112/113); it remains unchanged.
Full real BTC, UI surface and cold/warm measurements remain acceptance work.

## 17. Explicit source resolution and retained late acquisition budgets

The owner separately approves `official-rest-priority-v1`: a single valid REST
revision may resolve a valid archive disagreement. Both original values remain.
No REST, multiple distinct REST values or an unreviewed new revision keep the
conflict open. The approval is explicit opt-in, not a global store default.

History schema v3 adds an evidence table, transactionally committed with the
CAS selection, generation and resolution ledger. Evidence binds owner approval,
key, accepted hash, complete sorted reviewed revision set and decision time.
Immutable filesystem mirrors are recoverable from the committed DB evidence.
Resolution is idempotent only for that same complete set; a new variant reopens
the conflict. Partial archive recovery preserves every valid original row,
quarantines only typed malformed native opens/closes and keeps raw ZIP/row receipts.

New proof-bearing snapshot format v2 embeds resolution evidence. Old v1 bytes
and dataset IDs remain unchanged; v1/v2 History schemas remain readable.
A resolved selection gets a new dataset even if its chosen value was already
accepted. Observed reads exclude it before the decision time; derived
availability includes every parent's decision/source availability. Modeled
close-time is explicitly reconstruction, not retrospective observed evidence.

Successive explicit BTC amendments permit 1088 GET / 64 MiB, retaining original
identity/StartedAt/spent counters, 1.5 GiB DB / 2 GiB root / 1 GiB free reserve,
one-second pacing and bounded sub-batches. Owner-approved late resume windows
do not reset counters. Latest approval is 2026-12-07 08:04:22.594363 UTC;
execution deadline is 09:04:22.594363 UTC, inside the approved 30-minute
amendment-recording window. The current-tail grant ends at 2026-12-08 00:00 UTC.
Other instruments still require BTC acceptance and remaining-capacity review.

Full-size UI startup exposed a whole-database SQLite quick/FK audit on every
catalog/viewport open. Interactive catalog/query/status readers now explicitly
defer that global audit, retaining exact schema/version/owner/link guards and
per-read payload hashes, pins and causal checks. Full integrity verification
remains the default reader behavior and is unchanged for writer, migration and
backup/restore boundaries. This makes bounded viewing independent of total DB
scan cost; it does not certify unread pages or silently heal corrupt evidence.

## 18. Initial full BTC acceptance and actual Desktop evidence — 2026-12-07

All 418 planned archive positions finished; immutable catalog `99bd105f8a78…`
was published at 08:59:39 UTC. This accepts the exhaustive available history
through the initial fixed cutoff, not yet the current closed tail. The hourly
cutoff is 2026-12-06 19:00 UTC; native daily cutoff is 2026-12-06 00:00 UTC.

| Native series | First available UTC | Expected | Accepted | Receipted missing opens |
|---|---|---:|---:|---:|
| BTC Spot 1h | 2017-08-17 04:00 | 81567 | 81426 | 141 |
| BTC Spot 1d | 2017-08-17 00:00 | 3398 | 3398 | 0 |
| BTC USD-M 1h | 2019-09-08 17:00 | 63506 | 63506 | 0 |
| BTC USD-M 1d | 2019-09-08 00:00 | 2646 | 2646 | 0 |

Every missing identity has durable REST source evidence; no unresolved revision
conflict, duplicate accepted identity or synthetic candle. Spot hourly coverage
remains Partial. Six 4h/1w/1M product-specific complete-parent reads pass.
The final report `btc-history-acceptance-20261207T091953Z.json` additionally
checks a non-empty 256-bar seek/rewind prefix with exact last close and zero
future/availability violations. An earlier empty Observed replay report remains
preserved but is not used for this acceptance.

| Measured path | Milliseconds |
|---|---:|
| First in-process native 256-bar read | 109.7 |
| Warm native read p50 | 102.8 |
| Warm native read p95 | 122.2 |
| Cold App subprocess query | 561.4 |
| Cached viewport request | 0.185 |

These are process/read-cache observations, not an OS-cache-cold disk benchmark
or chart-paint p95. The proposed 200/500 ms targets are not approved hard gates;
cold IPC exceeds 500 ms. Main DB is 1063469056 bytes, root before UI images
1072204099 bytes. A separately reopened native window used 177610752 working-set
bytes; this is not an all-range peak-memory claim.

Actual Avalonia/ScottPlot verification covers All with calendar LOD/gap shading,
Spot/USD-M and all five TFs, linear/log, zoom/pan/crosshair exact supplementary
fields, prepend through 1024 rows without an X-coordinate jump, causal seek/
step/play/pause/rewind, Observed Unknown and acquisition-free restart. Seven
unmodified PNGs and AX evidence live in `acceptance-ui-20261207/` under the new
BTC root. Corrected gap spans occupy UTC X intervals, not numeric price bounds;
changing series/cut clears stale cursor values.

Source reservations stayed 1066 GET / 34948587 bytes across UI viewing/reopen.
The attempted refresh exhausted its process deadline in the old whole-DB-open
path before changing checkpoint/counters. The acquisition window expired at
09:04:22 UTC. Current-tail completion needs a new bounded window; other four
assets additionally need the agreed remaining-resource review. Existing Signal
Engine, strategies, journals and immutable prior evidence remain out of scope.

## 19. Current BTC tail accepted; other assets explicitly postponed

The owner selected BTC-tail-only execution, with a retained-budget window
2026-12-07 12:02:34.217900–12:32:34.217900 UTC. No four-asset resource proposal
was accepted. The catalog was published at 12:11:52 UTC:
`7bc6c3ba68d013c6fb921ac159feee694a6033a6611f52e95571b524d45bca2c`.

| Native series | Closed through UTC | Accepted | Expected | Added tail bars |
|---|---|---:|---:|---:|
| BTC Spot 1h | 2026-12-07 12:00 | 81443 | 81584 | 17 |
| BTC Spot 1d | 2026-12-07 00:00 | 3399 | 3399 | 1 |
| BTC USD-M 1h | 2026-12-07 12:00 | 63523 | 63523 | 17 |
| BTC USD-M 1d | 2026-12-07 00:00 | 2647 | 2647 | 1 |

Actual transition verification joined every prior snapshot pin to the accepted
projection: all 150976 old keys and selected value hashes survive unchanged.
Every new tail open is contiguous and unique; no new gap. 398 unchanged monthly
chunks reuse their IDs; all 402 old chunks and the old catalog remain available.
The existing 141 Spot-hour source gaps are still Partial, not silently filled.
All six complete-parent derived reads pass; a non-empty 256-bar replay prefix
ends exactly at 07:00 UTC with zero future/availability violations.

Immutable evidence under the owned BTC root:
`btc-import-to-current-tail-20261207T120234Z.json`,
`btc-current-tail-acceptance-20261207T120234Z.json`,
`acceptance-ui-20261207/current-tail-native.png`,
`acceptance-ui-20261207/current-tail-all-log.png` and current AX.
The final formatted build was opened on the actual Windows surface; updated
native cut/coverage and full All/Log history are visible without acquisition.
The temporary helper's missing SQLite runtime dependency was rebuilt and the
offline check passed; the successful network refresh was not repeated.

Final resource reservations are 1078 GET / 34956451 bytes, original identity/
StartedAt retained, below 1088 GET / 64 MiB. Main DB is 1064169472 bytes, root
before final UI images 1074630280 bytes, free at acceptance 1773670400 bytes,
above the unchanged 1 GiB reserve; 1.5 GiB DB / 2 GiB root caps remain.

| Final measured read path | Milliseconds |
|---|---:|
| First in-process native 256-bar read | 96.2 |
| Warm native read p95 | 134.1 |
| Cold App subprocess query | 626.3 |
| Cached viewport request | 0.194 |

The §18 cache/paint/target caveats still apply. MI-05 is accepted for the latest
BTC-only scope. ETH/SOL/BNB/XRP acquisition is postponed by the owner; MI-06+
remains separately unauthorized. No perpetual updater or execution activation
is started, and Signal/strategy/journal boundaries are unchanged.

## 20. Owner correction: History inside the existing Desktop

The existing **TrendBot Desktop** shortcut now opens one MainWindow with
**Сигналы** and **История / Bar Replay** tabs. HistoryWindow and the standalone
Desktop `--history` startup mode are removed, not retained as aliases. The
internal read-only App JSON subprocess remains the ADR-014 module boundary;
it is not a second graphical application or an acquisition worker.

The selected catalog is remembered in an atomic checkout-scoped UI preference,
separate from datasets and journals. Tab deactivation pauses replay, cancels
owned pending queries and invalidates late responses. A completed viewport is
retained; an interrupted empty read is retried at its original range/cut, never
silently moved to the market tail. Invalid/cancelled file selection keeps the
old library and reactivates its controls.

Actual UI testing found that TerminalChartControl treated tab detachment as
permanent disposal, freezing the Signal chart. Resource disposal now occurs
only on final MainWindow close. Final Windows screenshots show the SOLUSDT 1h
chart and existing overlays still rendered after repeated History round trips,
with the protected runtime still PID 16896, started 2026-12-06 12:15:23 UTC.
Only the graphical Desktop was restarted; no runtime start/stop or hot-deploy.

Acceptance through the unchanged shortcut covers automatic catalog restore
after restart, All/Log with 85 complete monthly bars and explicit source gaps,
native replay seek/play/tab-pause at 2024-03-15 13:00 UTC, step/rewind and
cancelled/invalid picker selection. Unit coverage includes interrupted reads,
late-response rejection, replay pause, checkout-isolated preferences and
invalid/oversized preference files. Latest scoped tests **30/30 PASS**;
Release build/publish **zero warnings/errors**, format verification PASS.

New evidence is under the owned BTC root in
`acceptance-embedded-desktop-20261207T125800Z/`; the receipt identifies final
accepted PNG/AX snapshots separately from earlier diagnostic captures.
Catalog SHA-256, store generation and campaign checkpoint remain unchanged,
including the 1078 GET / 34956451-byte reservations. No History acquisition,
other assets, MI-06+, Signal Engine/strategy or existing-journal edits occur.
Previous evidence and rollback binaries remain available.

## 21. Ready-made KLineChart Pro: accepted base, separate parity gate

The owner selected the complete [KLineChart Pro](https://github.com/klinecharts/pro)
shell shown by the [official preview](https://preview.klinecharts.com/) and then
visually accepted it as the chart base. This does not accept functional parity
or authorize MI-06. [OpenCharts](https://github.com/dylanpersonguy/OpenCharts)
remains the compared MIT alternative, not a second application/dependency.
Pro 0.1.1 and KLineChart 9.8.12 are pinned Apache-2.0 local assets with licenses,
source hashes and modification notices under Desktop `www/vendor/`.

`FinancialChartSurface` hosts the same Pro UI for independent journal/market and
History/Replay adapters. Desktop uses centrally pinned Avalonia WebView and
installed Windows WebView2; Windows 10 is declared in the manifest. No private
SDK, Polygon feed, paid API, account or browser network access is composed.
CSP denies browser connections; assets/fonts/styles are local. Only C# opens
the approved public Binance sources. Both old renderers stay available through
comparison selectors; native pages remain attached across visibility changes.

The complete Core → old renderer → Pro audit and input constraints are in
[chart-indicator-parity.md](chart-indicator-parity.md). Catalogue entries select
existing C# outputs, not JS formulas. Saved values override reconstruction;
warmup/seed/gap/cut and provenance remain explicit. Bar-derived Bober supports
its existing compatible TFs; frozen 4h context supplies actual HTF outputs, not
scaled Bober math. Other TFs show unavailable analytical values as Unknown.
Trade/book/OI-dependent analytics require their real inputs; OHLC is not a
footprint/CVD/OI proxy. No generic indicator parameters or strategy thresholds
are invented. New macro geometry/Fibonacci analytics remain MI-06.

The latest interactive acquisition/integration scope is BTC only. Existing
non-BTC Signal views are preserved, not reclassified as full Spot/Perpetual
History Store. Native 1h/1d and strictly derived 4h/1w/1M retain their identities
and missing-parent evidence. Read windows are bounded; Pro buffers up to 100000
bars. Explicit `Обзор / авто TF` synchronizes the actual selected TF; exact
date/start/older/newer navigation does not silently change it. TF changes retain
the historical anchor; Replay retains its causal cut. Gaps are not interpolated.

Replay transitions remain C#-owned. Generation guards reject stale requests,
cursor messages and selections. Pause completes the already selected frame,
not the next one; workspace suspension cancels owned reads. Future manual
drawings are hidden at the cut, not erased from saved UI state. User drawings,
indicator visibility/appearance/panes, chart styles/timezone and up to 20 named
templates persist atomically in a separate checkout-scoped UI store. Product,
TF and market/Replay settings are isolated from canonical/strategy stores.
Unreadable state is reported without replacing the original file.

Live no longer has the prototype's ten-minute/1000-update/three-attempt limit.
Public WS reconnect uses bounded backoff/Retry-After; policy/legal refusals stop.
Bounded REST pages recover missed closed display bars before new forming data.
This does not extend an expired acquisition campaign, write canonical History,
generate signals or alter journals. The owner explicitly selected native
Binance display candles for 4h/1w/1M; these carry payload/receive clocks, not fake
derived-parent lineage. Canonical coarse history stays strictly aggregated.
The UI identifies this source distinction. Forming candles never enter Core;
only closed display inputs may receive visual Core projection.

The prior prototype's 2017–2026 All, 2048-bar/seven-page, Spot/USD-M, five-TF,
Replay and live evidence remains in
`artifacts/desktop-pro-acceptance-20261207T155727Z/`; it is historical, not proof
of the later integration. New numerical/regression coverage is Desktop 78/78
and Binance History/WS 50/50, including legacy line/level/marker parity, warmup,
gap-reset, flow-policy mapping, reconnect/recovery, cancellation and scoped
durable UI state. Actual Windows verification is retained in
`artifacts/desktop-pro-terminal-acceptance-20261208/`: five TFs, All 2017–2026,
Spot/USD-M, catalogue/drawing/template/restart, causal Replay, preserved
renderers and real native USD-M 4h live/recovery. The Desktop shortcut targets
`artifacts/trendbot-desktop-pro-app/`; previous prototype binaries remain.
The latest remote CI fails at pre-existing Verify formatting; it does not
cover uncommitted changes. No push/provider/auth/strategy/canonical-source or
protected experiment mutation is authorized by this UI work.

