# TrendBot — текущее состояние

Обновлено 2026-12-30 UTC. Репозиторий `KirillNedoboy/TrendBot`.

## Актуальное состояние (2026-12-30)

- **Активный релиз Desktop**: `trendbot-unified20-v5-20261230` (предыдущий `trendbot-unified20-v4-20261227-133319` сохранён для отката)
  - Каталог: `%LOCALAPPDATA%\TrendBot\ConsolidationReleases\trendbot-unified20-v5-20261230`
  - Manifest SHA-256: `81399e84091e7e9d7fedad9db40aa652169f100f91c79c7de659eb70932aed50`
  - Схема: `trendbot-windows-release-v2`, профиль `chartless-v1` (70 файлов / `154 252 654` байт).
  - Запуск в режиме `--local --attach-read-only`; `execution = none`.
- **Исправления Desktop (v5, 10 дефектов + 6 регрессионных тестов в `DesktopAuditDefectRegressionTests.cs`)**:
  - `FourHourBookReader`: сохранение `_cachedVariants` и предупреждения `_cachedVariantWarning` между опросами при ошибке/несовпадении хеша, очистка кэша при подтверждённом отсутствии файла вариантов.
  - `TerminalPresentation` / `ModelTradeProjection`: корректное отображение биржи `OKX` / `OKX · journal` вместо `BINANCE · journal` и передача `ClosedCandleVenue` в `ReadHourlyRows`.
  - `TerminalViewModel.Chart` / `TerminalViewModel.Journal`: fallback `ExitPresentation.SelectPolicy`, `ExitedAt ?? UpdatedAt`, обновление инспектора при смене `SelectedInspectorScenario`, расчёт R:R по выбранному сценарию и `UnifiedVariantTrade`, русская локализация причины `fixed-structural-target-unavailable`, явная пометка `история SL не ведётся (фикс. Initial SL)` на `FourHourExitAlternative`, явные метки `Origin`, разделение `Realized Net` и `Mark (нереал.)`.
- **Исправление `Ambiguous` в `UnifiedVariantModelEngine` (`desktop-four-hour`)**:
  - Устранена бесконечная блокировка инструмента после `Ambiguous`-свечи при одновременном касании SL/TP внутри одной свечи (регрессионные тесты в `AmbiguousOccupancyRegressionTests.cs`).
  - Разблокирован `TRXUSDT` (`2026-11-23T18:00Z` сохранён как `Ambiguous` с NULL exit/PnL, `+46` восстановленных записей с `Origin=Recovery`, `0` дубликатов `SignalId`, `0` повторных LIVE-уведомлений, все `Origin=Live` сохранены).
- **Исследовательские инструменты (без изменения действующих LIVE-стратегий)**:
  - Добавлены команды и движки `FailedBreakoutStopAudit`, `FailedBreakoutDeepResearch`, `FailedBreakoutSelfAudit`, `PositionManagementStudy` с регрессионными тестами.
- **Исправления GitHub Actions CI**:
  - `.gitattributes`: `docs/research/CONFIRMED_BREAKOUT_PROTOCOL.md -text`, чтобы на `windows-latest` сохранялись `LF` и совпадал SHA-256 протокола.
  - `HistorySyncProcessTests`: кроссплатформенное разрешение `dotnet` вместо хардкода `~/.dotnet/dotnet.exe`.
  - `HistoryArchiveProcessTests`: ожидание освобождения `*.part` дескриптора после `child.Kill` на Windows.

---

## Предыдущее состояние (2026-12-27)

- **Предыдущий релиз Desktop**: `trendbot-unified20-v4-20261227-133319` (предыдущий `trendbot-unified20-v3-20261227-111345` сохранён для отката)
  - Каталог: `%LOCALAPPDATA%\TrendBot\ConsolidationReleases\trendbot-unified20-v4-20261227-133319`
  - Manifest SHA-256: `a8fe5a8971a255d113bdee34a075d53a8be7c5aff88f16454e2bc7c2e2a20ac0`
  - Схема: `trendbot-windows-release-v2`, профиль `chartless-v1` (70 файлов / `153 024 878` байт).
  - Ярлык `TrendBot Desktop.lnk` обновлён (резервная копия: `%LOCALAPPDATA%\TrendBot\desktop-shortcut-recovery-20261227-133319`).
  - Исправления в v4 (выкатано без остановки живых воркеров `1H` / `4H`):
    - `TradingViewCandleChart`: монотонная раскладка плашек правой ценовой оси (`LayoutPriceBadges`, 1D Pool-Adjacent-Violators, порядок от большей цены к меньшей) и объединение совпадающих `Exit` с уровнями (`SL·Exit`, `TP·Exit`).
    - Инспектор сигнала (`MainWindow.axaml`, `TerminalViewModel`, `TerminalViewModel.Journal.cs`): добавлен `SignalInspectorDetailsText`, убрано дублирование заголовка/жизненного цикла для `variant`/`4h` сигналов (свойства `SignalInspectorText` и `SignalLifecycle` сохранены).
    - Регрессионные тесты в `TradingViewChartTests.cs`; `TradingBot.Desktop.Tests`: `129 / 129 PASS`.
  - Бэкап перед миграцией 4H: `%LOCALAPPDATA%\TrendBot\four-hour-local-backup-20261227-111345`.
- **Единая 20-монетная вселенная OKX USDT-SWAP / 13 стратегий** (`execution = none`, `telegram = false`):
  - Общий `TradingBot.App.dll` (`SHA-256: DD1C633B908E1B30CBCB4758ADCA9A183D9F5C6823DB318BC69EC7AA62402E0F`) синхронизируется автоматически в `tools/trendbot-desktop-runtime.ps1`.
  - История 5 базовых монет в `signal-journal.sqlite` и `native-bars.sqlite` сохранена без ротации (`ComputeLegacyFiveToTwentyProfileHash` в `SignalOnlyInstrumentConsumer.cs`).
  - `SqliteFourHourJournalStore` (`four-hour-journal.sqlite`, WAL, `Pooling = false`) хранит 4H-потоки, exit alternatives и все 9 модельных вариантов (`1 507` сделок по 20 монетам) инкрементально с совместимостью по `journal.json` / `four-hour-filled-exits-v1.json`.
  - `TradingBot.Desktop` включает нативный свечной график `TradingViewCandleChart` (`Avalonia` Skia, без WebView2/ScottPlot и новых NuGet-пакетов), вкладки «Сигналы» и «Рынок», кэширование `DesktopJournalReader` по штампам `.sqlite`/`-wal` и чекбокс «Архив кандидатов» (по умолчанию скрывает 176 архивных записей).
- **Проверки**:
  - `dotnet restore TradingBot.slnx --locked-mode` — `EXIT 0`.
  - `dotnet format TradingBot.slnx --verify-no-changes --no-restore` — `EXIT 0`.
  - `dotnet build TradingBot.slnx -c Release --no-restore --warnaserror -m:1 -p:UseSharedCompilation=false` — `0` предупреждений, `0` ошибок.
  - Два подряд полных параллельных прогона `dotnet test TradingBot.slnx -c Release --no-build` — **`2 864 / 2 864 PASS`** (оба раза).
  - PowerShell: `validate-docs.ps1`, `validate-docs.Tests.ps1` (`12/12`), `trendbot-release.tests.ps1`, `trendbot-local.Tests.ps1` (`16/16`) — PASS.
  - `docs/sources/FINAL_TECH_SPEC.md` SHA-256 неизменен (`77E87BF93E538101FC7558F5F73195DCCE58F3BFF2C887E5A290F1A82C16FD54`).

---

## Историческая поставка P15-M09 (2026-12-26)

Исходный HEAD `6f0f2066784d0046807fb99692ca9077f683bba8` плюс существовавшая рабочая копия.
Консолидация P15-M09 выполнена самим root по прямому указанию владельца, без Luna.
Полная историческая версия этого файла сохранена во внешнем архиве восстановления.

## Поставка

- Итоговый пакет: `trendbot-clean-final-20261225-061025`.
- Каталог: `%LOCALAPPDATA%\TrendBot\ConsolidationReleases\trendbot-clean-final-20261225-061025`.
- Manifest SHA-256: `cf84182b0cf08a208bb637eddc7238b0fa5cf999f2938b843c7860a1dd5859da`.
- Схема `trendbot-windows-release-v2`, профиль `chartless-v1`,
  70 файлов / 152782845 байт payload. Stage и Verify прошли.
- Единственный активный выпуск — итоговый ID выше. Промежуточный и прежние
  финальные пакеты проверены при исходной поставке и вынесены 26.12 по
  запросу владельца. Их manifest, хеши и результаты проверок сохранены.
- С 26.12 единственный ярлык TrendBot Desktop открывает итоговый пакет выше.
  Два старых ярлыка перенесены в архив. Запуск проверен на рабочих журналах
  в attachment: семь файлов совпали по размеру и SHA-256.
  Архив ярлыков: `%LOCALAPPDATA%\TrendBot\desktop-shortcut-recovery-20261226-074943-e5e32d8c`.
- Очистка версий 26.12: из рабочих путей вынесены 20 прежних релизов,
  дубликаты publish, промежуточные сборки, старые исполняемые файлы и два
  ZIP-пакета, всего 165 целей, 8149 файлов / 8301480437 байт.
  Папка для удаления: `%LOCALAPPDATA%\TrendBot-retired-builds-20261226-080422-cf6c104f`.
  Необратимое удаление отклонено средой (`blocked by policy`), поэтому
  файлы перенесены обратимо. Место освободится после удаления этой папки.
  Инвентаризация и квитанции: `%LOCALAPPDATA%\TrendBot\version-cleanup-20261226-080422-cf6c104f`.
  Текущий пакет повторно прошёл Verify и запуск через рабочий ярлык.
  Хеши 20 защищённых файлов совпали. Локальные runtime и 4H worker нужны
  штатным контроллерам, frozen engine files сохраняют доказательства исследований.
  Из проверенной копии восстановлен необходимый tools/run-research-profile.ps1;
  проверки трёх профилей и guards прошли.

Инструкции сборки/запуска: [README](README.md). Полная матрица вариантов,
архитектура, проверки, ресурсы, список изменений и откат:
[Desktop consolidation](docs/architecture/desktop-consolidation.md).

## Поведение и инварианты

Desktop содержит шесть разделов без графиков. Сигналы и ограниченная страница
кандидатов имеют отдельные идентичности. Модельные сделки используют прежние
сохранённые H1 exit scenarios и 4H native/companion; альтернативы не являются
независимыми позициями. Происхождение результата едино для сделок и статистики.

Все 411 исходных production `.cs` Core/App/Infrastructure/Exchange/Backtesting
побайтно совпадают с рабочим baseline. Формулы, admission, TTL/rearm, HTF,
закрытые свечи, causal availability, stable sequence, risk/fill-разделение,
версии persistence и durable outbox сохранены. Core остаётся BCL-only.
Пять старых инструментов и расширенный observer на двадцать не объединялись.
Prizrak Startup-v1, DecisionTicks-v1 и strict остаются отдельными режимами.
Вложенное совпадение Level+EMA — один кандидат.

Девять новых вариантов остаются кандидатами до утверждения недостающих
SL/TP/trailing/time-exit/sizing и lifecycle. Исторические exit-профили не
активированы. Реальные заявки не подключались. Unknown не заменяется нулём,
новым fill, синтетической ценой или доказанным происхождением.

При локальной OKX continuity восстановление допускает только подтверждённый
непрерывный закрытый префикс того же источника с recovery provenance. Оно не
переписывает IDs/исходы и не создаёт свежие уведомления о старых входах.
Desktop не является вторым рыночным ingestion: его отдельный публичный поток
теперь содержит только пять тикеров. Attachment отключает этот поток и мутации.

## Проверенная область

- Desktop: 109/109, без ошибок и пропусков, `desktop-cleanup-final.trx`.
- Locked restore solution и Release solution build с warnings-as-errors прошли.
  Отдельные win-x64 locked restore/publish App и Desktop также прошли.
- Scoped format прошёл. Проверка контрактных документов и исходного SHA
  выполняется `tools/validate-docs.ps1`; статусы P15-M09 находятся в TASKS.
- Итоговый GUI: все шесть разделов; 2 Signal ID + 2 кандидата, 12 сценариев,
  10 альтернатив, Start/Stop/Reconnect заблокированы. Проверочный процесс закрыт.
  12/12 файлов синтетического fixture сохранили размер и SHA-256.
- Базовая характеризация: Core 62/62, Integration 17/17, Replay 5/5, Desktop 33/33.
  Golden outputs не переписаны. Нового полного несвязанного прогона и remote CI нет.

Артефакты проверки находятся в `%LOCALAPPDATA%/TrendBot/direct-consolidation`.
CPU и время запуска — одиночные наблюдения; production latency обработки
закрытой свечи не измерена. Ускорение CPU и экономическое преимущество не доказаны.

## Очистка и восстановление

Из проекта вынесены 1022 файла / 324963985 байт: старые исследования, книги,
отчёты, source mirrors и полностью удалённая графическая часть Desktop.
Рабочие базы, сырые архивы, process state, shared History/Replay и активные
стратегии сохранены. `graft/`, секреты и Git history не затрагивались.

Архив: `%LOCALAPPDATA%\TrendBot\cleanup-recovery-20261225-055229`.
`cleanup-plan.json` и receipts содержат исходные пути; `files/` — проверенная
копия, `moved/` — перенесённые оригиналы, `before-edits/` — документы/исходники
до текущей очистки, `retired-output-directories/` — старые результаты и `.cache`.
248 отдельных оригиналов и их копий повторно проверены по размеру/SHA-256,
расхождений нет. Не восстанавливать старые файлы поверх работающих БД или процесса.

Перед следующей задачей читать AGENTS, PROJECT_SPEC, EXECUTION_PLAN и TASKS,
проверить git status и выбрать первый READY с DONE-зависимостями. Эта поставка
не снимает blockers будущих фаз и не разрешает real trading, deployment или push.
