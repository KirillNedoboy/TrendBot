# TrendBot Market Intelligence

**Целевая архитектура, техническое задание и план реализации**  
Версия: 0.1 · 06.12.2026 · Статус: проект спецификации для согласования  
Репозиторий: `KirillNedoboy/TrendBot` · проверенная ревизия: `95c737dfd332ff7d5c88e59267ad9eb7651bd26d`

## 1. Назначение и границы

Расширить существующий TrendBot Desktop до персональной локальной исследовательской платформы. Пользователь должен видеть всю доступную историю выбранного инструмента, строить и проверять автоматическую разметку, получать альтернативные сценарии цены и времени, возвращаться к любому сохранённому прогнозу и измерять его качество.

Согласовано пользователем: основные ликвидные криптовалюты, личное использование, расширение существующего Desktop. Предлагаемые настройки первой версии: BTCUSDT, ETHUSDT, SOLUSDT, BNBUSDT, XRPUSDT; Binance Spot и USD-M Perpetual, при подтверждённой доступности каждой пары; 1h, 4h, 1d, 1w, 1M; горизонты 7/30/90/180 календарных дней. Список конфигурируемый, не рейтинг ликвидности. Начать с BTC, затем расширить. Нативные внутридневные 5m/15m/30m остаются в текущем Signal Engine; глубокая история этих интервалов — отдельное расширение по запросу.

Вне объёма: автоматическое исполнение, изменение стратегий, изменение текущего эксперимента или его журналов, Telegram-публикация, новые VPS/сервисы, коммерческое распространение данных, LLM в контуре численных решений, гарантии прибыльности. Не требуется переезд на новую БД, микросервисы или переписывание Desktop. Ручное редактирование рисунков не изменяет автоматически рассчитанные результаты.

## 2. Фактическая база репозитория

| Существующий компонент | Факт на проверенной ревизии | Решение |
|---|---|---|
| `AGENTS.md`, `docs/PROJECT_SPEC.md`, `docs/EXECUTION_PLAN.md`, `docs/TASKS.md` | Формальная регистрация, выбор первой READY-задачи, неизменяемый canonical source | Оформить дополнение и ADR; не менять прежние статусы и gates |
| `global.json`, `TradingBot.slnx` | .NET SDK 10.0.401, без roll-forward, Microsoft.Testing.Platform; пять основных проектов | Сохранить pinned SDK и проектный граф |
| `BinanceArchiveKlines.cs` | Месячный USD-M, 15m/30m/1h/4h; SHA-256, ограничение ZIP/CSV, 4000 строк, постоянный Missing404 receipt | Переиспользовать проверку/парсерные примитивы, выделить новый контракт архивного импорта, не менять старый frozen cache |
| `BinanceKlineIngestion.cs` | `BinanceKlineIdentity` v2 фиксирует USD-M; REST/WS ревизии | Новый market-aware идентификатор истории, без переписывания старых ID |
| `PublicSignalTimeframes.cs` | Только 5m/15m/30m/1h/4h, фиксированные длительности | Отдельный календарный контракт для истории |
| `NativePublicKlineFeed.cs` | Ограниченный REST warmup, closed-bar evaluation, неизменяемые causal cuts | Оставить существующий signal feed; новый read-only consumer и независимый history sync |
| `SqliteNativeBarInputLedger.cs` | Отдельная append-only база входов и checkpoint | Не превращать в общую историю и не мигрировать для нового продукта |
| `MarketStructureEvidence.cs`, `MarketStructureSeries.cs` | Свинги, зоны, BOS/CHoCH, causal prefix API, ATR и Donchian | Адаптер к подтверждённым свингам; доказать parity на новых TF, не обходить ограничения |
| `ReplayCausalVisibility.cs`, `SignalStudyTemporalSplitPlan.cs`, `ResearchFreeze.cs`, `FrozenOosEvaluation.cs` | Существующие causal replay/freeze primitives | Переиспользовать подход и совместимые контракты; отдельная forecast-валидация без execution gates |
| `TradingBot.Infrastructure.csproj` | Microsoft.Data.Sqlite и Parquet.Net уже подключены | Не добавлять новые библиотеки хранения без необходимости |
| Desktop | В `main` исходники отсутствуют; на скриншоте 720 свечей и ограниченный seed | Обязательный локальный аудит, не предполагать Avalonia/конкретный renderer |

Исследование статическое, выборочное. Сборка, тесты, наличие полной истории на диске и локальная ветка Desktop не проверены. Текущее состояние работающих процессов не устанавливалось. Отчёты HANDOFF — исторические свидетельства, не результаты новой проверки.

## 3. Архитектура и зависимости

Сохранить существующий ациклический граф:

```text
Core <- Exchange.Binance
Core <- Infrastructure
Core <- Backtesting
Core + Exchange.Binance + Infrastructure + Backtesting <- App
Infrastructure + Backtesting <- DataTool
Desktop -> существующая локальная граница композиции (уточнить аудитом)
```

Новые логические модули внутри существующих проектов:

```text
Archives / REST / WS -> App.HistoryCoordinator
                        |-> Infrastructure.HistoryStore
                        |-> Core.History (identity, calendar, quality)
HistoryStore -> read-only query -> Desktop chart
HistoryStore -> frozen causal slice -> Core.Forecast
Core.Forecast -> App.ForecastCoordinator -> ForecastJournal -> Desktop
Frozen slices -> Backtesting.Forecast -> reports -> Desktop
Existing Signal Feed -> NativeBarInputLedger -> Signal Engine -> Signal Journal
```

Не переключать Signal Engine на новый store в MVP. Единая семантика инструментов и свечей не означает общую последовательность событий, общую транзакцию или общую политику доступности. Сигнальный журнал сохраняет исходный seed, stable sequence, source revisions и causal cut. Будущий переход на общий источник требует отдельной авторизации и доказанной идентичности сигналов/сценариев.

Предлагаемые пути (не существующие файлы):

- `src/TradingBot.Core/History/` — `MarketSeriesKey`, `BarInterval`, `HistoryBarRevision`, `HistoryCoverage`, `HistorySlice`.
- `src/TradingBot.Core/Forecast/` — `ForecastRequest`, `ForecastSnapshot`, `ForecastScenario`, `ForecastEvidence`, `ForecastOutcome`; подкаталоги `Geometry`, `Fractals`, `Fibonacci`, `Elliott`, `Probability`.
- `src/TradingBot.Exchange.Binance/History/` — публичные REST/WS адаптеры Spot и USD-M; использовать существующие клиенты где совместимы.
- `src/TradingBot.Infrastructure/History/` — архивный импорт, SQLite, coverage, snapshot/export; сохранить старый `BinanceArchiveKlines` API.
- `src/TradingBot.Infrastructure/Forecast/` — отдельный SQLite journal.
- `src/TradingBot.App/History/`, `src/TradingBot.App/Forecast/` — orchestration, CLI, bounded workers, composition.
- `src/TradingBot.Backtesting/Forecast/` — causal evaluation, walk-forward, baselines, outcome and calibration reports.
- Тесты в существующих `TradingBot.Core.Tests`, `TradingBot.Exchange.Binance.Tests`, `TradingBot.Infrastructure.Tests`, `TradingBot.IntegrationTests`, `TradingBot.Replay.Tests`.

Core остаётся BCL-only: никаких HTTP, SQLite, UI, system clock, случайности без явного seed. Вводы/выводы immutable, сортировка и tie-break детерминированы, параметры и версии входят в идентичность результата. Для UI использовать текущий framework и renderer, если они удовлетворяют acceptance.

## 4. REQ-MI-DATA — история рынка

### 4.1. Источники и интервалы

- Начальная загрузка: официальный архив Binance (monthly, затем daily); REST закрывает свежий хвост и пропуски; WS обновляет живой хвост. Использовать только публичные endpoint, соблюдая ограничения, условия доступа и лицензии.
- Быстрый старт: нативные дневные свечи; параллельно/последовательно с bounded budget загрузить полную часовую историю. Нативный 1d не выдавать за производный 1d: это разные версии/виды серии.
- Основная исследовательская серия после завершения backfill: 1h; агрегировать 4h/1d/1w/1M из неё, проверять полноту и сверять выборочные периоды с нативными свечами. Нативные 1d остаются самостоятельным быстрым источником, переключение на агрегированную серию явно отображается и меняет dataset ID. Неполная первая неделя/месяц — отдельный quality flag.
- Для недели и месяца использовать явные UTC календарные границы, согласованные с venue и проверенные на fixtures (неделя с понедельника UTC, месяц с первого числа UTC). Не применять `open % duration` к календарным интервалам. Месяц — не 30 дней. `1M` в API/интерфейсе, `1mo` в архивном пути.
- Spot archive с 2025-01-01 использует микросекунды. Нормализовать inclusive close к end-exclusive до преобразования единиц; проверять точную представимость границ, хранить исходные значения и единицы. Не использовать timestamp heuristic вместо контракта источника.
- OHLCV агрегировать: первый Open, max High, min Low, последний Close, сумма объёмов и числа сделок; не создавать синтетические свечи для отсутствующих интервалов. Текущая незакрытая свеча — только UI preview.
- Дата первой доступной свечи устанавливается по реальному источнику. До листинга — NotApplicable; после листинга отсутствие данных — Gap/Unknown, если не доказано иное. Не склеивать Spot и Perpetual.

### 4.2. Идентичность и качество

`MarketSeriesKey = (venue, product, instrument, interval, seriesKind, calendarVersion)`; `BarKey = (MarketSeriesKey, openUtc)`. Для каждого значения: точные OHLCV decimal, quote volume, trade count, taker volumes если доступны, raw open/close + unit, endExclusiveUtc, source kind, source artifact ID, revision hash, retrievedAt, observedAt (nullable), modeledAvailableAt (nullable), availability model, stable sequence в рамках определённого набора данных. Отсутствующее поле — null/Unknown, не ноль. Derived bar хранит идентификаторы/хеш родительского диапазона и версию агрегации; доступность не раньше последнего доступного компонента и закрытия агрегата.

Дубликат: тот же ключ и канонический хеш значений — идемпотентно, сохранить provenance. Различие хеша: конфликт, сохранить обе ревизии, не перезаписывать принятую. Явная политика разрешения конфликтов с новым dataset ID; предыдущие frozen forecasts остаются воспроизводимыми. SHA-256 архива не доказывает отсутствие пропусков и не доказывает историческую доступность.

### 4.3. Хранилище

Отдельные файлы под настраиваемым локальным root вне Git: `market-history.sqlite`, `forecast-journal.sqlite`, `archive-cache/`, `research-snapshots/`. Использовать существующие SQLite/Parquet пакеты. Не открывать на запись существующие signal/order/portfolio DB.

Логическая схема (имена проектные, DDL реализуется после согласования контрактов):

| Таблица | Ключ/содержание |
|---|---|
| series | series_id, уникальный MarketSeriesKey, metadata, listing evidence |
| bar_revisions | (series_id, open_utc, revision_hash), canonical exact-decimal payload, times, source/quality |
| accepted_bars | (series_id, open_utc) -> revision, индекс диапазонного чтения |
| bar_sources | revision -> immutable source receipt, raw fields, source clock |
| archive_receipts | source path + content hash, checksum, retrieval, parse state |
| coverage_segments | series + range, expected/actual counts, gap reason, coverage revision |
| sync_jobs | series + job ID, target cutoff, checkpoint, attempts, state, diagnostic |
| dataset_manifests | dataset ID, ordered revisions, coverage, exclusions, clock policy, hashes |
| forecast_snapshots | immutable forecast ID, as-of, dataset/config/model IDs, canonical payload |
| forecast_events | forecast/scenario ID + sequence, transition, outcome evidence |
| research_runs | manifest ID, split plan, report ID, metrics, first-view receipt |

Последние три таблицы — forecast DB. Между файлами — immutable dataset ID и проверка ссылок при чтении, без предположения о распределённой транзакции. Exact decimal хранить без SQLite REAL: канонический TEXT или проверенное lossless представление; вычислять OHLCV в Core. Индексы по series/open; keyset pagination, bounded read. Один владелец записи на DB, короткие транзакции, WAL при подтверждённой совместимости локальной FS, busy timeout, контроль свободного места, backup/restore с учётом WAL. Блокировать второй writer process; read-only UI не запускает writer неявно. Схема и миграции versioned, rollback/backup проверены; никаких destructive migrations.

Оценка объёма: 10 серий (5 пар × 2 рынка) × 8 лет × 8766 часовых свечей ≈ 701 280 записей до ревизий; с 4h/1d/1w/1M ≈ 0,91 млн. Это верхнеуровневый сценарий, не реальная глубина каждой пары. Измерить размер БД/архивов и импорт на целевом ПК. Не скачивать tick/trade/orderbook историю в MVP.

### 4.4. Sync и восстановление

Три независимых автомата:

- Job: `Queued -> Discovering -> Backfilling -> Verifying -> CatchingUp -> Completed`; из активных состояний `Paused/Cancelled/RetryWaiting/Failed`; resume с durable checkpoint. Повторный запуск не дублирует данные.
- Coverage: `Unknown / Partial / Complete / Conflict / Corrupt`; Complete только для конкретного диапазона и версии, не всей истории навсегда.
- Connection: `Offline / Connecting / Streaming / Recovering / Stale / Failed`; состояние Signal runtime независимо.

Фиксировать cutoff закрытых баров при старте. Во время backfill не блокировать UI; WS/REST хвост либо bounded buffer, либо сразу durable staging. На переходе к streaming сверить диапазон вокруг cutoff и последний закрытый бар, устранить гонку. При reconnect REST gap repair до последнего закрытия, дедупликация с WS. Временный 404 не означает отсутствия истории: negative cache с ограниченным TTL, переоценка после публикации, permanent NotApplicable только при доказательстве. Не менять старые immutable archive receipts. Архивы могут быть исправлены поставщиком — новая ревизия, не тихая замена.

Rate-limit policy: bounded concurrency, общий бюджет REST, backoff с jitter через инъецируемый источник, Retry-After если предоставлен, ограниченные попытки; 429/418 не обходить, 451/запрет доступа — остановка и диагностика. ZIP/CSV bounded streaming, checksum, temp + atomic publish, защита от path traversal и malformed payload. Не логировать credentials, private addresses, private/financial data. При disk full/SQLite corruption — fail closed, без потери уже подтверждённых данных.

## 5. REQ-MI-UI — Desktop

Существующий терминал остаётся без изменения стратегий. Добавить вкладки/рабочие пространства: «Глобальный анализ», «История рынка», «Исследования». До выбора UI реализации локально проверить solution/branch, renderer, VM, threading, данные и причину 720 candles. Не менять framework без измеренного дефекта.

Глобальный анализ: selector рынка/символа/TF, range 1M/3M/6M/1Y/3Y/5Y/All, zoom/pan, crosshair, log/linear, overlays (structure, geometry, Fibonacci, analogs, waves, scenarios), отдельный future area и AsOf. Слева существующий список инструментов; справа evidence, source, coverage, model/version, quality, invalidation, alternative scenarios; снизу журнал прогнозов/исследований. Отображать observed history, modeled replay, live preview и future projection разными стилями. Не выдавать условную линию за фактические свечи.

История: earliest/latest, expected/actual, gaps, source, last sync, disk usage; start/pause/resume/cancel/retry, inspect conflict, verify/export. График доступен при остановленном Signal runtime и без сети, если есть локальные данные. Исторические пробелы видны, не соединяются фиктивными свечами. Read-only chart не создаёт сигналов и не меняет experiment state.

Viewport: keyset range queries + LOD OHLC aggregation, bounded cache, prefetch соседней страницы, сохранение якоря при prepend, отмена старого запроса при смене symbol/TF, version token против stale UI result. Лимит 720 может остаться размером страницы, но не ограничением истории. Аналитика не зависит от видимого окна. Полный график не должен читать все 1h записи, если видимый масштаб требует недельных свечей.

Bar Replay: отдельный session cursor, step/play/pause/seek, скорость, rewind через новый causal cut; UI и модели не получают future rows. Видимый pivot появляется после подтверждения, а не в момент экстремума. Позднее подтверждение может рисовать anchor в прошлом только с маркировкой confirmation time. Исследовательский просмотр будущего не изменяет исходный forecast и не считается untouched OOS.

Предлагаемые измеримые UX targets (подлежат утверждению после baseline на ПК): локальный диапазон ~1000 баров p95 <= 200 ms; переключение cached chart p95 <= 500 ms; панорамирование без длительной блокировки UI thread; отмена job в пределах текущего bounded I/O/transaction. Измерить cold/warm отдельно, фиксировать железо, RAM, renderer, dataset и p95. Не объявлять performance pass без замера.

## 6. REQ-MI-ANALYTICS — математические модули

Каждый модуль получает immutable `HistorySlice` с AsOf, sequence/cut, dataset ID, quality, model config. Возвращает evidence и readiness (`Ready`, `InsufficientHistory`, `Incomplete`, `Unsupported`, `Conflict`, `Error`). Ошибка одного модуля не маскируется нулём и не уничтожает независимые результаты. Core pure functions; никакого доступа к store из модели.

### 6.1. Market Structure и Geometry

Переиспользовать `MarketStructureEvaluator`, `MarketStructureSeries`, `StructuralSwing` при совместимости с macro intervals. При необходимости новый pure pivot extractor с parity на пересечении поддерживаемых интервалов. Нельзя просто считать все исторические pivots доступными до правого подтверждающего окна.

Geometry: подтверждённые high/low pivots нескольких масштабов, candidates из пар/групп однородных экстремумов; deterministic Theil–Sen fit, ATR-normalized residual, touches, violations, age, coverage. Для параллельного канала — единый slope и отдельно оценённые offsets; сохранять опорные event IDs. Линейная и log-price модели раздельны. Время — UTC elapsed days от фиксированного anchor. Почти параллельные линии, пересечение в прошлом, отрицательная цена на linear или выход за горизонт — explicit no target. Целевая зона учитывает погрешность fit, не выдаётся за точный прогноз. Ограничить candidates, deterministic tie-break, не оптимизировать под будущий минимум.

Fibonacci: retracement/extension по подтверждённым swings, явная ориентация и anchors, конфигурируемый набор ratios (например 0.382/0.5/0.618/0.786 и 1.272/1.618), price clusters с ATR-normalized tolerance; time projection отдельная экспериментальная гипотеза. Ни один ratio не является доказанной вероятностью.

### 6.2. Historical Analog Engine

MVP: окна 30/60/90/180 дней как исследовательские кандидаты; log-return path, cumulative normalized return, drawdown, realized volatility, swing structure/regime. Сходство: z-normalized Euclidean и Pearson с обработкой нулевой дисперсии. Использовать только признаки, доступные на cut. Параметры нормализации/веса фиксируются на train, не на OOS.

Для кандидата с концом t и горизонтом H требуется `t + H <= AsOf` и фактическая доступность всего продолжения к AsOf. Исключить overlap с текущим query window (консервативно — весь candidate + continuation до начала query); прореживать соседние аналоговые окна и учитывать зависимость результатов. Cross-asset аналоги — отдельная версия, не считать коррелирующие BTC/ETH/SOL независимыми. Использовать universe as-of, не только выжившие активы. Сначала BTC within-asset.

Выход: ranked matches, distances, historical ranges, evidence IDs, continuation paths в относительных доходностях, weighted quantiles, число независимых блоков/effective sample size, dispersion, exclusions. Перенос на текущую цену через относительную доходность; волатильностное масштабирование — отдельный predeclared вариант. DTW с ограниченным warping добавлять только при OOS улучшении. Никаких вероятностей из correlation score. Малое число независимых аналогов — abstain/Unknown.

### 6.3. Elliott Wave Engine

Отложить до Geometry/Analog MVP. Использовать подтверждённые swings и bounded beam search по графу состояний. Для обычного импульса: волна 2 не выходит за начало 1; волна 3 не самая короткая среди 1/3/5; волна 4 не пересекает территорию 1 (для standard impulse, диагонали — отдельный тип). Коррекции ABC, затем отдельные типы при наличии evidence. Не объявлять неполный count завершённым. Вести альтернативные count IDs, anchor IDs, hard rule violations, soft fit score, invalidation level и reason. Wave fit — ranking, не calibrated probability. Неподдерживаемая структура остаётся Unknown.

## 7. REQ-MI-FORECAST — сценарии и журнал

`ForecastRequest`: series ID, AsOf UTC, causal sequence, horizons, dataset manifest ID, model/config versions. `ForecastSnapshot`: immutable ID, origin close, observed vs modeled clock, evidence references, quantile paths (если доступны), scenarios, diagnostics, generation time. `ForecastScenario`: ID, predicate/event definition, price range, time window, invalidation, probability nullable, calibration report ID nullable, sample support, evidence references. `ForecastOutcome`: outcome type, first-hit time, observation granularity, evidence IDs, censoring/ambiguity reason.

Разделять структурные гипотезы (могут пересекаться) и взаимоисключающие вероятностные события. Пример события на горизонте H: UpperFirst / LowerFirst / Neither; если оба барьера достигнуты одной OHLC свечой, использовать доступные более мелкие бары, иначе Ambiguous. Пропуски/недоступный хвост — Censored. Не подставлять произвольный порядок high/low и не включать unresolved outcome в класс Neither. Альтернативный прогноз терминальной доходности — отдельные непересекающиеся интервалы. Сумма вероятностей = 1 только для полного взаимоисключающего набора событий, с явно определённой обработкой ambiguity/censoring. Вероятность Unknown, пока нет достаточной независимой калибровки.

Ensemble: сначала простые baseline distributions и analog quantiles; Geometry/Fibonacci/Elliott дают hypothesis evidence. Только после отдельного train/calibration исследования разрешить статистическое объединение. Не усреднять эвристические scores как вероятности; общие OHLC признаки коррелированы. Нельзя использовать Forecast для signal veto или position sizing в этой версии.

Forecast lifecycle: `Draft -> Committed -> Observing -> Resolved/Expired/Unresolved`; `Superseded` — связь с новым прогнозом, не удаление старого; `Invalidated` — рыночное условие сценария, не редактирование прогноза. Ошибка источника — quality event, отдельный от market invalidation. Каждая новая оценка создаёт новый snapshot. Outcome наблюдается только на последующих допустимых данных; commit и append events идемпотентны. Сохранённый прогноз никогда не перерисовывается задним числом.

## 8. REQ-MI-VAL — научная проверка

Воспроизвести февральский прогноз как development case, не как независимое доказательство: точная дата/оригинал/источник и параметры автора не подтверждены. Не подгонять линии под известный декабрьский минимум. Сначала определить алгоритм и freeze параметры; затем causal replay на выбранной февральской дате. Сохранить исходные inputs, output, отличие от скриншота и фактические outcomes.

Protocol: train -> calibration -> untouched OOS, rolling/expanding walk-forward, purge/embargo на горизонте labels, запрет overlapping outcomes между split boundaries. Не подбирать параметры на OOS. Хранить first-view receipts, версии модели/конфига, dataset hash, exclusion list, code revision, seeds, metrics. Архивные данные с modeled availability не считать реально наблюдавшимися в прошлом. Для перспективной проверки собирать actual availability и сохранять прогноз до появления outcome. Все ранее просмотренные периоды — development, не untouched.

Baselines: random walk/no-change для point forecast; unconditional historical return distribution и simple volatility-scaled distribution для вероятностей/интервалов. Для barrier events — baseline из тех же допустимых historical paths. Одинаковая выборка, горизонт, data quality и event definitions. Метрики: Brier/log loss для событий, CRPS для distribution, quantile/pinball loss, coverage и ширина интервалов, MAE log-return, hit timing error, abstention/coverage rate. Confidence intervals через time-block bootstrap или другую predeclared зависимостно-корректную оценку. Отдельно по активу/режиму/горизонту; учёт множественных экспериментов. Не выдавать 100 перекрывающихся дневных прогнозов 180-day horizon за 100 независимых наблюдений.

Engineering Ready != Research Evaluated != Predictive Edge Confirmed. Критерии статистической достаточности, calibration support, улучшения над baseline и допустимого uncertainty должны быть утверждены до открытия OOS. До этого показывать `Experimental / Uncalibrated`, probabilities Unknown. Отсутствие edge — допустимый исследовательский результат; модель не повышается в статусе. PnL/fees/slippage не являются целями forecast MVP; торговая интеграция требует отдельного протокола.

## 9. План реализации и acceptance

MI-00..MI-10 — рабочие идентификаторы предложения, не существующие formal task IDs. Codex должен сопоставить их допустимым ID текущего графа, добавить требования и ADR, проверить validator. Не вводить новый Phase произвольно. До регистрации и разрешения работ все задачи предложены, ни одна не DONE.

| ID | Зависимости | Scope | Acceptance |
|---|---|---|---|
| MI-00 | — | Локальный аудит и formal planning | Установлены Desktop path/branch/renderer, причины 720, текущий graph и runtime isolation; согласованы ADR/IDs; canonical source неизменен |
| MI-01 | 00 | History contracts/calendar | Market identity Spot/Perp раздельна; ms/us, UTC weekly/monthly, leap/year rollover, immutable revision tests |
| MI-02 | 01 | History SQLite | Exact decimal roundtrip; indexed pagination; duplicate/conflict; rollback/restart; coverage и migration/backup tests |
| MI-03 | 02 | Archive import BTC | Spot/Perp 1d и 1h; checksum, malformed ZIP/CSV, 404 TTL, restart; реальный coverage manifest с gaps; no silent replacements |
| MI-04 | 03 | REST/WS sync | Fixed cutoff, overlap, reconnect, gaps, open bar preview, rate-limit, cancel, crash recovery; отдельный runtime, ноль signal outputs |
| MI-05 | 04 | Desktop history + Bar Replay | BTC full available range, offline, pan/zoom/log, no future leak, 720 только page; real smoke; остальные 4 пары после BTC acceptance |
| MI-06 | 05 | Geometry + structure + Fibonacci | Causal pivot parity, deterministic channels/anchors, scale rules, no repaint, evidence overlays |
| MI-07 | 05 | Forecast journal + validation harness | Frozen inputs, baseline, outcome predicates, same-bar ambiguity, future mutation invariance, journal reopen, split leakage tests |
| MI-08 | 06,07 | Analog MVP | Search on causal eligible windows, independent block support, deterministic ranking, development comparison vs baseline |
| MI-09 | 08 | Elliott + ensemble (optional) | Multiple valid counts, invalidation, no score-to-probability conversion; additional models only if useful |
| MI-10 | 08 (09 optional) | Forecast UI + research evaluation | AsOf/evidence/uncertainty visible; immutable forecasts; OOS only after separate approval; unknown probabilities if not validated |

First release: MI-00..05 (история и Desktop). Second: MI-06..08 (объективная разметка и проверяемые аналоги). Third: MI-10 (forecast research); MI-09 optional. Research harness нужен до оценки моделей, а не после подбора красивых параметров. Приоритет — доказуемый вертикальный срез BTC, затем расширение universe.

Ориентир трудозатрат, не обещание: аудит 1–3 рабочих дня; history foundation и sync 1–3 недели; Desktop/Replay 1–2 недели после доступа к исходникам; Geometry/Analog/validation 2–4 недели; Elliott/ensemble дополнительно 2–4 недели. Реальная длительность зависит от Desktop, состояния local branch, объёма регрессии и данных. Статистическое подтверждение долгосрочных прогнозов может потребовать месяцев/лет и не входит в срок разработки.

## 10. Проверки и эксплуатация

Unit: calendar boundaries, timestamp unit conversion, decimal exactness, OHLCV aggregation, gaps, duplicate/conflict, pivot confirmation, line intersections, constant series, tie-break, Elliott rules, probability event definitions. Property/metamorphic: повторный импорт не меняет snapshot, порядок входов не меняет canonical result при одинаковом causal ordering, изменение future bars не меняет forecast at AsOf, viewport не меняет аналитический результат. Integration: fake HTTP/WS 404/429/451, disconnect, bad checksum, malformed ZIP, crash between receipt/commit, restart, concurrent readers, disk full, backup restore. Replay: split boundaries, purging, modeled vs observed, no future leakage, ambiguous hits, frozen manifest tamper. Regression: текущие Signal IDs, сценарии, config, ledger and output parity на фиксированных fixtures; ноль исторических Telegram публикаций/ордеров.

Реальный smoke после fixture tests: BTC Spot/Perp import, выборочные сравнения OHLCV с официальным REST, manifest coverage, restart, network loss/recovery, offline Desktop, scrolling full history, Replay на старой дате, проверка no output. Никакого smoke с реальными ордерами. Не трогать активный эксперимент. Указать точные команды, commit, environment, dataset hashes, test counts и результаты; unverified остаётся unverified.

Команды из корня (PowerShell, pinned SDK должен быть доступен; проверить actual runner/solution на локальной ветке):

```powershell
git status --short
dotnet --version
dotnet restore TradingBot.slnx --locked-mode
dotnet build TradingBot.slnx -c Release --no-restore --warnaserror
dotnet format TradingBot.slnx --verify-no-changes --no-restore
dotnet test --solution TradingBot.slnx -c Release --no-build
pwsh -NoProfile -File tools/tests/validate-docs.Tests.ps1
pwsh -NoProfile -File tools/validate-docs.ps1
git diff --check
```

Это планируемые команды, не выполненные проверки. При несовместимости с локальным Microsoft.Testing.Platform/SDK сверить штатные команды репозитория; не обходить failures. Проверить SHA-256 canonical source по действующему validator. Обновить HANDOFF, formal task evidence, architecture docs. Не push/deploy без запроса.

Предлагаемый CLI (новые команды, ещё не реализованы): `history status`, `history sync`, `history verify`, `history export`, `forecast run`, `forecast replay`, `forecast report`. Явные `--market`, `--symbol`, `--interval`, `--as-of`, `--config`, `--data-root` по применимости; ISO UTC, валидируемые параметры, machine-readable JSON и человекочитаемый вывод, ненулевой exit code при ошибке. Никаких скрытых default paths к production DB. UI и CLI используют один App orchestration path.

## 11. Инструкция для первого запуска Codex

Передать этот документ как проект дополнения к текущей спецификации. Выполнить только MI-00. Прочитать AGENTS.md, PROJECT_SPEC, EXECUTION_PLAN, TASKS, HANDOFF и актуальный git status. Найти Desktop в локальном checkout, не угадывать его архитектуру. Проверить, где возникает ограничение 720: источник, store, query, VM или renderer; зафиксировать доступную глубину истории на диске. Сверить существующие market-data contracts и tests, текущие docs gates, source hash. Подготовить ADR и formal mapping MI-задач в допустимый граф, не менять canonical source и прежние task states. Предложить точные файлы для MI-01 и acceptance; зарегистрировать только разрешённый scope. Не реализовывать следующие этапы, не менять стратегии, не запускать/останавливать experiment, не отправлять Telegram, не обращаться к private API, не push/deploy. Отчёт: факты, blockers, решения, проверенные команды, что осталось неизвестным.

## 12. Источники и открытые вопросы

Репозиторий (pinned revision): https://github.com/KirillNedoboy/TrendBot/tree/95c737dfd332ff7d5c88e59267ad9eb7651bd26d

- [AGENTS.md](https://github.com/KirillNedoboy/TrendBot/blob/95c737dfd332ff7d5c88e59267ad9eb7651bd26d/AGENTS.md)
- [Market data](https://github.com/KirillNedoboy/TrendBot/blob/95c737dfd332ff7d5c88e59267ad9eb7651bd26d/docs/architecture/market-data.md), [Persistence](https://github.com/KirillNedoboy/TrendBot/blob/95c737dfd332ff7d5c88e59267ad9eb7651bd26d/docs/architecture/persistence.md), [Research freeze](https://github.com/KirillNedoboy/TrendBot/blob/95c737dfd332ff7d5c88e59267ad9eb7651bd26d/docs/architecture/research-freeze.md)
- [Binance Public Data — official README](https://github.com/binance/binance-public-data/blob/master/README.md): archive formats, checksums, timestamp units, updates.
- [Binance archive](https://data.binance.vision/), [dataset terms](https://github.com/binance/binance-public-data/blob/master/TERMS_AND_CONDITIONS.md). Условия датасета отдельно от лицензии кода; подтвердить перед загрузкой и использованием.
- [Binance USD-M kline contract](https://developers.binance.com/docs/derivatives/usds-margined-futures/market-data/rest-api/Kline-Candlestick-Data), [Spot REST documentation](https://developers.binance.com/docs/binance-spot-api-docs/rest-api/market-data-endpoints). Повторно проверить актуальные endpoint limits, доступность и timestamp semantics при реализации.
- [Forecasting: Principles and Practice — time series cross-validation](https://otexts.com/fpp3/tscv.html), [Probability of Backtest Overfitting](https://escholarship.org/uc/item/4w1110bb) — рекомендуемые методические материалы, не доказательство эффективности TrendBot.

Открытые вопросы: Desktop checkout и framework; реальная глубина/права доступа Binance для каждого инструмента; календарные parity fixtures; диск/CPU/RAM и UX baseline; exact author method/date февральского прогноза; independent sample size и predeclared promotion criteria. Принятые без отдельного согласования проектные решения: пять стартовых пар, интервалы/горизонты, 1h base + native 1d bootstrap, отдельные DB, предложенные имена, UX targets, порядок этапов. Все они пересматриваются по итогам MI-00 без изменения согласованной продуктовой цели.

**Статус:** подготовлено ТЗ; код и репозиторий не изменены. Сборка, тесты, фактический импорт данных, Desktop integration и прогностическая эффективность не проверены.
