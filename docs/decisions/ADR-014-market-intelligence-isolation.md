# ADR-014 — Market Intelligence без изменения Signal Engine

## Status

2026-12-06: MI-00 — технический аудит и формальная регистрация по прямому
поручению владельца, выполненные текущей моделью без изменения постоянных ролей.
Решения ниже — **предлагаемый контракт MI-01+**, не разрешение реализации,
доступа к данным, legal assent или promotion. Formal states — только в TASKS.

Subsequent owner requests accept the MI-01 Core contract boundary and then
MI-02 isolated Infrastructure storage, using the current model. Implementation
contracts and evidence are recorded in architecture §§11–12 and P15-M08-T002/T003.
MI-03+ remain proposed; no import/transport/real-data root or source-terms approval
is implied. No existing journal/cache schema or project dependency is changed.

The next owner authorization accepts MI-03 archive implementation. History schema
v2 adds immutable archive receipts/latest pointers/content lookup only; v1 readers
remain compatible, writer migration is validated and transactional. Existing
archive APIs, frozen caches and all other DB schemas remain unchanged.
A one-shot opt-in existing DataTool pilot is allowed for March-2024 BTC development
under the separately approved terms/range/root/budgets. This is not MI-04 App
orchestration/CLI, a bulk-history/OOS grant, or permission to bypass source denial.

The owner subsequently authorizes the four-request March-15 REST comparison
and MI-04 after MI-03 acceptance. The comparison passed exactly in all four
native series. A task-only Sol exception is explicitly approved. MI-04 retains
the existing project graph, Core contracts and History schema, using atomic
store commits for job progress and resource reservations. New live ranges and
MI-05 remain separately gated.

The later owner amendment authorizes full personal five-instrument history,
BTC-first acceptance, real current REST/WS and MI-05. Historical T009 reservations
become development by explicit scope amendment, not by rewriting old receipts;
future independent confirmation uses a new prospective sample. BTC campaign
resources and the MI-05 Sol exception are separately confirmed in PROJECT_SPEC.
Native revisions remain durable; derived viewport bars may be calculated by
the existing pure History aggregation over bounded, hash-identified parents
without duplicating every source revision into UI-only snapshot datasets.

On 2026-12-07 the owner explicitly approves official REST priority over valid
archive disagreements for the five approved instruments/products. Selection
requires append-only reviewed-revision-set and decision-time evidence, retaining
both source revisions and every prior frozen dataset. No-REST or multiple
distinct REST revisions still fail closed. Additive History schema v3 stores
that evidence in the selection transaction; old schema readers/snapshot bytes
remain compatible. A proof-bearing new snapshot binds the resolution even when
its selected value was already accepted. Observed availability is no earlier
than the resolution decision; modeled reconstruction is separately labeled.

The owner's UI correction requires History/Bar Replay inside the existing
Desktop main window, not a second graphical window/process. `HistoryView`
is an embedded workspace; the separate `--history` Desktop branch is removed.
The internal read-only App JSON subprocess boundary above remains unchanged:
it is not another Desktop application and never starts ingestion/execution.
Tab activation preserves Signal lifecycle and the History causal cut; leaving
History pauses playback/cancels pending reads, while library selection is stored
separately as a small checkout-scoped UI preference.

## Context

[ТЗ v0.1](../../TrendBot_Market_Intelligence_Spec.md) предлагает долговременную
Spot/USD-M историю, macro-разметку и проверяемые прогнозы поверх существующего
Desktop. [Локальный аудит](../architecture/market-intelligence.md) исправляет
предпосылки remote review: Avalonia/MVVM/ScottPlot уже существуют; 720 — initial
30-day range на 1h, а не renderer cap. Старый cache mutable/evictable; signal
ledger append-only и привязан к frozen profile. Ни один не является новым
History revision store. Полная история пересекается с защищёнными studies.

Сохраняются .NET 10, BCL-only Core, project graph, Signal Engine/strategies,
параметры, journals, результаты, canonical bytes и все прежние authorization gates.
Desktop→App/Backtesting не разрешены ADR-013; Infrastructure/Exchange/Backtesting
ссылаются только на Core. Новые packages или проекты для MI сейчас не требуются.

## Decision

1. Зарегистрировать MI-00…10 в **P15-M08 существующей Phase 15**, а не Phase 19
   или параллельном task tracker. MI-00 отдельно от незавершённого runtime resume;
   остальные этапы BLOCKED до отдельного разрешения и DONE зависимостей.
   REQ-MI требования добавляются в working PROJECT_SPEC, не canonical source.
2. Добавлять логические History/Forecast модули внутри существующих проектов.
   Новый case-sensitive market/calendar contract не меняет signal timeframes/IDs.
   Не передавать 1M в старый price-context parser, где M приводится к минутам.
   Не моделировать месяц как 30d. Native/derived series и product различимы.
3. Новый history writer работает только с новым явно выбранным local data root;
   старые native/signal/delivery/order/portfolio DB и Desktop cache не мигрируются.
   SQLite/Parquet пакеты и подходы переиспользуются, но mutable LRU не используется
   как accepted research evidence. Revisions сохраняются, конфликт не UPSERT
   поверх accepted, forecast inputs pin immutable dataset manifest.
4. App владеет публичными history/forecast coordinators и единым versioned JSON
   CLI path для CLI/Desktop. Desktop подключается через явный subprocess boundary
   и Infrastructure read models, без новых project references. Просмотр chart
   не запускает writer; никакого native Signal feed/evaluator/outbox в MI root.
   Worker ownership/cancel/recovery формализуются до интеграции на MI-04.
5. Переиспользовать существующий USD-M public transport/DTO, SQLite transaction
   patterns, совместимые MarketStructure evidence/evaluators и causal replay.
   Для Spot/calendar/archive revision/forecast validation нужны отдельные
   контракты. Не перенастраивать USD-M endpoint как псевдо-Spot, не смягчать
   FrozenOosEvaluation reconciliation/promotion gates для несвязанного forecast.
   Старый BinanceArchiveKlines API и immutable cache receipts сохраняются.
6. Каждое чтение/загрузка/LOD/warmup/derived-parent/analog continuation проходит
   access policy до доступа, включая native-1d bootstrap. Защищённые intervals
   не становятся development по факту нового dataset ID. До отдельного разрешения
   «All» показывает blocked coverage, не обходит ограничения profile/исследований.
7. Сохранять текущий chart component. Добавлять bounded viewport queries/LOD
   и отдельный causal Bar Replay, не подменять аналитический slice visible window.
   Mark observed/modelled/live preview/future projections; delayed pivot anchor
   в прошлом не означает прежнюю availability. Framework сменяется только
   по отдельно измеренному дефекту/выигрышу, не по устаревшей предпосылке ТЗ.
8. Forecast snapshots immutable, события idempotent, output predicates и
   Ambiguous/Censored отдельно от quality/market invalidation. Heuristic score
   не вероятность; predictive evaluation, calibration и UI имеют независимые
   acceptance. Forecast не используется для signal veto, sizing или execution.

## Alternatives considered

| Вариант | Выгода | Причина отказа / ограничение |
|---|---|---|
| Увеличить visible limit/seed текущего Desktop | Самый маленький UI diff | Не даёт revisions, полной coverage, calendar/Spot или freeze; снимает access guard и смешивает visual reconstruction с evidence |
| Превратить native ledger/cache в единую DB | Меньше файлов | Ломает causal sequence/retention/accepted revisions и защищённые журналы. Чистый cutover потребовал бы отдельного разрешения и parity всей signal цепочки |
| Новый сервис/БД/framework/SDK | Готовые внешние возможности | Нет доказанной необходимости, новые зависимости и ops cost; нарушает выбранные границы. Не выбран |
| Новые модули в прежнем графе и раздельный store | Сохраняет engine, causal inputs и evidence | Выбран как план. Цена — отдельные manifests, writer ownership, cross-file integrity и отдельная проверка macro contracts |

## Consequences

- Первая вертикаль — BTC history/SQLite/archive/sync/Desktop/replay (MI-01…05),
  остальные пары после BTC acceptance. Geometry/validation перед analog MVP;
  Elliott/ensemble optional и не prerequisite MI-10.
- Потребуются новые календарные/identity/coverage/access/freeze/state-machine
  tests, детальный план в audit §8 и formal task rows. MI-00 их не реализует
  и не заявляет старую регрессию повторно пройденной.
- Термины и условия источника — отдельный gate до dataset requests; dataset
  free-of-charge/MIT repo не дают production/commercial rights. Чтение
  [официального README](https://raw.githubusercontent.com/binance/binance-public-data/master/README.md)
  подтверждает Spot microseconds с 2025, 1mo path и возможность archive updates;
  [Vision Terms](https://raw.githubusercontent.com/binance/binance-public-data/master/TERMS_AND_CONDITIONS.md)
  §1.4 связывает attempted dataset access с assent. В MI-00 dataset endpoints
  не запрашиваются; ToU/eligibility не считаются принятыми владельцем.
- Путь под OneDrive, дисковый запас и прошлые ScottPlot timings не доказывают
  пригодность будущего хранения и p95 UX. Новые budgets/measurements остаются
  будущими acceptance, не выдуманными константами.
- Пересмотр решения требуется при измеренном renderer/SQLite bottleneck,
  необходимости library boundary для Desktop/App либо одобренном переходе
  Signal Engine на новый источник. Ни один такой переход не разрешён MI-00.
