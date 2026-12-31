# Архитектура TrendBot

## 1. Назначение и safety gates

TrendBot — модульный монолит на C#/.NET 10 для детерминированного исследования рынка бессрочных фьючерсов (Binance USD-M / OKX USDT-SWAP), signal-only мониторинга, воспроизводимого replay/backtesting и чтения журналов через Avalonia-приложение `TradingBot.Desktop`.

Ключевые ограничения безопасности:
- Реальная торговля заблокирована явными authorization gates: рабочие процессы запускаются в режиме **`execution = none`**.
- Сохранённые сигналы, кандидаты и модельные сценарии сами по себе не создают биржевые заявки.
- Риск-математика отделена от симуляции исполнения (`fill`); локальный paper, exchange test и real-money activation — отдельные gates.
- Канонический контракт [docs/sources/FINAL_TECH_SPEC.md](sources/FINAL_TECH_SPEC.md) неизменяем и проверяется по SHA-256 скриптом `tools/validate-docs.ps1`.

## 2. Граф модулей и границы зависимостей

Граф проектов строго ациклический (зафиксирован в `.csproj` и [AGENTS.md](../AGENTS.md)):

| Проект | Зависимости | Роль |
|---|---|---|
| `TradingBot.Core` | только BCL (без I/O и SDK бирж) | Контракты событий, причинные часы, детерминированные индикаторы, evaluators стратегий (`Donchian`, `Compression`, `Prizrak`, `ConfirmedBreakout`, `BoberExitResearch`). |
| `TradingBot.Exchange.Binance` | `TradingBot.Core` | Адаптеры и контракты публичных данных биржи. |
| `TradingBot.Infrastructure` | `TradingBot.Core` | Версионируемое хранение SQLite, durable outbox, журналы событий/сигналов/4H, `SqliteHistoryStore`. |
| `TradingBot.Backtesting` | `TradingBot.Core` | Детерминированный replay, модельные движки (`FourHourSignalEngine`, `UnifiedVariantModelEngine`, `FilledSignalExitModels`), исследовательские аудиты. |
| `TradingBot.App` | `Core`, `Exchange.Binance`, `Infrastructure`, `Backtesting` | Композиция runtime-процессов (`signal-only`, `desktop-four-hour`), CLI-команды исследований и replay. |
| `TradingBot.Desktop` | `Core`, `Exchange.Binance`, `Infrastructure` | Read-only Avalonia-интерфейс (`TradingViewCandleChart`, чтение журналов). Не зависит от `App`, `Backtesting`, приватных API и исполнения. |
| `tools/TradingBot.DataTool` | `Infrastructure`, `Backtesting` | Инструмент работы с историческими данными и replay. |
| `tools/TradingBot.T008Capture` | `App` | Изолированный CLI захвата данных. |

Централизованное управление версиями пакетов выполняется в `Directory.Packages.props` с проверкой lock-файлов (`dotnet restore --locked-mode`).

## 3. Потоки данных и runtime-процессы

```mermaid
flowchart LR
    OKX["OKX public market data\n(20 USDT-SWAP)"] --> Core1H["Core 1H signal-only\n(TradingBot.App)"]
    Core1H --> NativeBars["native-bars.sqlite\n(закрытые 1H свечи)"]
    Core1H --> SignalJournal["signal-journal.sqlite\n(сигналы, сценарии, outbox)"]

    NativeBars -->|"read-only"| FourHour["4H & Unified Variants Observer\n(desktop-four-hour)"]
    FourHour --> FourHourDb["four-hour-journal.sqlite\n(WAL, 4H + 11 вариантов)"]
    FourHour --> FourHourJson["journal.json\nfour-hour-filled-exits-v1.json\nstatus.json"]

    NativeBars -->|"mode=ro"| Desktop["TradingBot.Desktop\n(--local --attach-read-only)"]
    SignalJournal -->|"mode=ro"| Desktop
    FourHourDb -->|"mode=ro"| Desktop
    FourHourJson -->|"read-only"| Desktop
```

### Конфигурация и вселенная инструментов

Профиль `signal-only.experimental-local.example.json` задаёт единую вселенную из **20 бессрочных контрактов OKX USDT-SWAP**:
`BTCUSDT`, `ETHUSDT`, `SOLUSDT`, `BNBUSDT`, `XRPUSDT`, `DOGEUSDT`, `ADAUSDT`, `AVAXUSDT`, `LINKUSDT`, `LTCUSDT`, `BCHUSDT`, `DOTUSDT`, `NEARUSDT`, `SUIUSDT`, `APTUSDT`, `TRXUSDT`, `AAVEUSDT`, `UNIUSDT`, `FILUSDT`, `ETCUSDT`.

### Три независимых процесса

1. **Core 1H `signal-only`** (`TradingBot.App.dll signal-only --lifecycle continuous --market-data okx`):
   - Получает закрытые 1H-свечи OKX, записывает их в `native-bars.sqlite`.
   - Вычисляет стратегии `Original Donchian Flow` и `Original Compression`, фиксирует сигналы, сценарии выходов и outbox в `signal-journal.sqlite`.
2. **4H & Unified Variants Observer** (`TradingBot.App.dll signal-only desktop-four-hour --observer watch`):
   - Читает закрытые 1H-свечи из `native-bars.sqlite` (read-only), агрегирует полные UTC 4H-блоки (`ConfirmedBreakoutStrategy.AggregateFourHour`).
   - Запускает нативные 4H-стратегии (`FourHourSignalEngine`: `Prizrak`, `Retest`) и движок модельных вариантов (`UnifiedVariantModelEngine`: `Donchian`, `Compression`, `Prizrak`, `Retest`).
   - Инкрементально пишет состояние в `four-hour-journal.sqlite` (WAL), обновляет снимки `journal.json`, `four-hour-filled-exits-v1.json` и heartbeat `status.json`.
3. **`TradingBot.Desktop`** (`--local --attach-read-only`):
   - Работает строго в режиме чтения: не запускает observers, не модифицирует БД и не открывает заявки.
   - Показывает 6 разделов (**Обзор, Рынок, Сигналы, Сделки, Статистика, Настройки и диагностика**) и нативный свечной график `TradingViewCandleChart`.

## 4. Хранилища SQLite

| Хранилище / класс | Файл | Основные таблицы / содержимое |
|---|---|---|
| `SqliteNativeBarInputLedger` | `native-bars.sqlite` | `native_bar_input_receipts`, `native_bar_input_checkpoints` — квитанции и чекпоинты закрытых 1H-свечей. |
| `SqliteSignalJournalStore` / `SqliteSignalOutboxDeliveryStore` | `signal-journal.sqlite` | `signal_journal_signals`, `signal_journal_scenario_events`, `signal_journal_checkpoints`, `signal_journal_diagnostics`, transactional outbox. |
| `SqliteFourHourJournalStore` (WAL, `Pooling = false`) | `four-hour-journal.sqlite` | `four_hour_meta`, `four_hour_streams`, `four_hour_exit_alternatives`, `unified_variant_trades`. |
| `SqliteHistoryStore` | внешний корень (вне OneDrive) | Архив исторических котировок для replay/backtesting; путь проверяется через `HistoryStorageOptions.RequireOutsideOneDrive`. |

Сопутствующие файлы 4H-наблюдателя: `journal.json`, `four-hour-filled-exits-v1.json`, `status.json`.
Для безопасного чтения живых баз параллельно с работающими воркерами все читатели (включая Desktop и аудиторские скрипты) используют режим `read-only`.

## 5. Инварианты причинности и качества данных

- **Только закрытые свечи:** решения принимаются исключительно по закрытым барам; будущие бары и незакрытые HTF-свечи недоступны (`CausalEventCursor`).
- **Причинные часы:** сохраняются `EventTime`, `ExchangeTime` (при наличии), `ReceiveTime` / `AvailabilityTime` и монотонный `StableSequence`.
- **Разделение происхождения (`Origin`):** `Live`, `Recovery` и `History` хранятся явно; восстановление пропущенных записей получает `Origin = Recovery` без перезаписи старых `Live`-сигналов и без повторной отправки исторических уведомлений.
- **Явный `Unknown`:** недостающие данные, прогрев индикаторов, гэпы или неразрешимый порядок касаний внутри свечи (`Ambiguous`) не подменяются нулём, синтетической ценой или фиктивным PnL.
- **Один сигнал — множество выходов:** альтернативные сценарии выхода одного `signal_id` не суммируются как независимые позиции.

## 6. Desktop UI и исследовательский CLI

### `TradingBot.Desktop`
- Чтение журналов кэшируется в `DesktopJournalReader` и `FourHourBookReader` по штампам `.sqlite` / `-wal`.
- При временной ошибке чтения или несовпадении хеша `FourHourBookReader` сохраняет предыдущий кэш `_cachedVariants` и постоянное предупреждение `_cachedVariantWarning`; кэш очищается только при подтверждённом отсутствии файла вариантов в свежем `journal.json`.
- Нативный свечной график `TradingViewCandleChart` построен на Avalonia Skia без WebView2/ScottPlot.
- Явно разделены реализованный (`Realized Net`) и нереализованный (`Mark`) результат, биржа отображается как `OKX` / `OKX · journal`, R:R считается по выбранному сценарию.

### Исследовательские команды в `TradingBot.App`
Offline replay/аудит без влияния на действующие LIVE-стратегии:
- `FailedBreakoutStopAuditCommand` (`FailedBreakoutStopAudit.cs`) — аудит стопов и поведения цены после стопа.
- `FailedBreakoutDeepResearchCommand` (`FailedBreakoutDeepResearch.cs`, `FailedBreakoutSelfAudit.cs`) — углублённое исследование и самопроверка выборки/расходов.
- `PositionManagementStudyCommand` (`PositionManagementStudy.cs`) — исследование управления позицией, BE, частичной фиксации и пирамидинга на существующих сигналах.

## 7. Связанные документы

- [docs/STRATEGIES.md](STRATEGIES.md) — полное описание всех действующих стратегий, фильтров, SL/TP/BE/trailing и выходов.
- [docs/PROJECT_SPEC.md](PROJECT_SPEC.md) — спецификация проекта.
- [docs/EXECUTION_PLAN.md](EXECUTION_PLAN.md) — план выполнения фаз и milestones.
- [docs/TASKS.md](TASKS.md) — граф задач и статусы.
- [docs/FILLED_EXIT_RUNTIME.md](FILLED_EXIT_RUNTIME.md) — контракт альтернативных выходов `filled-signal-exits-v1`.
- [docs/architecture/](architecture/) — узкие технические спецификации подсистем (`event-model.md`, `persistence.md`, `market-data.md`, `multi-source-replay.md`, `risk-model.md`, `signal-contracts.md`, `desktop-consolidation.md` и др.).
- [docs/decisions/README.md](decisions/README.md) — реестр архитектурных решений `ADR-001..ADR-014`.
- [HANDOFF.md](../HANDOFF.md) — актуальный статус релизов, проверок и ограничений.
