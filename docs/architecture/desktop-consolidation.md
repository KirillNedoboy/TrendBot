# TrendBot: итог архитектурной консолидации P15-M09

Дата итоговой проверки: 2026-12-25 UTC. Область — существующая рабочая копия
`KirillNedoboy/TrendBot`, HEAD `6f0f2066784d0046807fb99692ca9077f683bba8` плюс
предшествовавшие локальные изменения. Завершены согласованные консолидация и
последующая очистка папки; будущие фазы и реальное исполнение не активированы.

## Результат и границы

Desktop содержит шесть разделов: Обзор, Рынок, Сигналы, Сделки, Статистика,
Настройки и диагностика. Отдельный BTC Archive/Replay и `--btc-live` удалены.
BTC-specific bridge, chart/history-render классы и публичное chart-окно теперь
физически удалены, отсутствуют и в компилируемой сборке. В publish нет `www`,
ScottPlot, WebView или KLineCharts. Общие History/Replay/Backtesting, BTC как
инструмент, прогрев, gap recovery, сырые архивы и рабочие базы сохранены.

Независимый display-feed больше не подписывается на 20 kline-потоков и не
держит свечной cache. Остаются только прежние 5 тикеров с прежними правилами
freshness/reconnect/HTTP 451. Закрытые данные берутся из journal. CI больше не
проверяет удалённые JavaScript-рендереры; остальные проверки сохранены.

Основное упрощение — Desktop читает один канонический journal snapshot вместо
повторного чтения display-state и реконструкции истории. Для 4H используется
ссылка на сохранённую серию и причинный cut без второго массива свечей и overlays.
Ограниченная страница кандидатов читается в существующем цикле с интервалом 15 с;
отдельное окно кандидатов и его таймер удалены. Правило происхождения модельного
результата общее для таблицы сделок и статистики.

Новых проектов и зависимостей нет. Core остаётся BCL-only; зависимости модулей
сохранены. Стратегии, market ingestion, исполнения, риск, persistence и outbox не
переписывались: все **411** исходных `.cs` в Core (113), App (169), Infrastructure
(58), Exchange (18) и Backtesting (53) совпали с эталоном побайтно.
Внешне похожие расчёты с различными warmup, rounding, доступностью и моделями
исполнения не объединялись. Формулы, параметры, TF, TTL, rearm и HTF не менялись.

## Представление и состояния

- Таблица сигналов объединяет сохранённые сигналы и кандидатов. Она показывает
  тип записи, инструмент, время, семейство, исходный вариант, версию, режим,
  сторону, ориентир, известные SL/TP, статус, причину, источник и ID.
- `candidate:` — стабильная идентичность наблюдения из strategy/variant/symbol/
  TF/anchor/close/side. Она не переименовывается в Signal ID и не создаёт
  Entry Intent, Order, Fill или Position. Версия алгоритма кандидата, которой
  нет в формате исходного журнала, остаётся Unknown. Страница ограничена 512
  записями и 1 МиБ; полная исследовательская SQLite-история остаётся отдельно.
- Сделки проецируются из существующих H1 exit scenarios и 4H native book /
  проверенного companion. Есть фильтры ожидающих, открытых, завершённых,
  отменённых, неисполненных и неизвестных состояний; основная модель и
  альтернативы выбираются отдельно.
- Active без подтверждённого модельного entry — ожидание; подтверждённый entry
  с Active — открытая модель. Rejected/Expired без entry — неисполненная.
  Ambiguous/Unknown не становятся закрытой прибылью или нулём.
- H1 exit policies отображаются как альтернативы. 4H native — прежняя основная
  модель; companion — альтернативы того же Signal ID. Они не складываются в
  одновременно открытые портфельные позиции или независимые сигналы.
- Entry/Exit, Gross/Net, Net R, MAE/MFE, длительность и причина показываются
  только при наличии соответствующих сохранённых данных. Для старых разрешённых
  политик применяется прежнее восстановление Exit из gross с явной пометкой
  `Legacy: восстановлена из gross`; свечное закрытие не подставляется.
  R — прежний Net в процентах к исходному ценовому риску, без выдуманного sizing.
- Данные за будущим availability/cut не видны. Сохранены event/exchange time,
  receive/availability и stable sequence; никакая сортировка UI не меняет
  последовательность торговых событий. Схемы журналов/БД не менялись.
- Статистика разделяет family/variant, mode, source и origin. Пороговые исходы
  делятся только внутри той же идентичности входа, риска и варианта. Live,
  History, Recovery, Replay, Synthetic и Unknown не объявляются взаимозаменяемыми.
  Диагностика Live сама по себе не доказывает происхождение последующего fill.

## Фактическая готовность 13 вариантов

«Да» означает существующую реализацию при прохождении её прежних admission /
quality / warmup gates. Это не подтверждение работающего сейчас процесса или
экономического преимущества. Девять новых вариантов остаются кандидатами в
observer, даже если для них есть отдельные исторические исследовательские модели.

| Стратегия | Сканирование | Сигнал | Модельный вход | Сопровождение | Закрытие | Статистика | Ограничения |
|---|---|---|---|---|---|---|---|
| Donchian 1H — Original Donchian Flow | Да, прежний runtime | Канонический | Прежние сценарии | Прежние политики | Прежние политики | Сохранённые сценарии | Альтернативы не портфель; исходные cost/data gates |
| Donchian 1H — Accepted Breakout (`accepted-close-breakout`) | Да, observer | Кандидат | Нет в observer | Нет | Нет | Количество кандидатов; offline отдельно | Нет утверждённых SL/TP, sizing и полного exit-профиля |
| Donchian 1H — Failed Breakout (`failed-breakout-reversal-candidate`) | Да, observer | Кандидат | Нет в observer | Нет | Нет | Количество кандидатов; offline отдельно | Структурный ориентир не fill/SL; нужен execution/exit-профиль |
| Compression 1H — Original Compression | Да, прежний runtime | Канонический | Прежние сценарии | Прежние политики | Прежние политики | Сохранённые сценарии | Прежние admission и data gates |
| Compression 1H — Breakout (`fixed-box-breakout`) | Да, observer | Кандидат | Нет в observer | Нет | Нет | Количество кандидатов; offline отдельно | Нет утверждённого стопа, sizing и сопровождения |
| Compression 1H — First Retest (`fixed-box-first-retest`) | Да, observer | Кандидат | Нет в observer | Нет | Нет | Количество кандидатов; offline отдельно | Нет утверждённого execution/exit-профиля |
| Compression 1H — Confirmed Retest (`fixed-box-price-volume-retest`) | Да, observer | Кандидат | Нет в observer | Нет | Нет | Количество кандидатов; offline отдельно | Подтверждение price/volume не является модельным fill |
| Prizrak 4H — Original C 1+3+4 | Да, прежний native worker | Канонический | Прежняя limit-модель | Прежний адаптивный SL 4H/1D | Прежнее правило | Native + проверенный companion | Strict-v1 отдельно; отсутствующие MAE/MFE — Unknown |
| Prizrak 4H — Level Retest (`confirmed-level-retest`) | Да, observer | Кандидат | Нет в observer | Нет | Нет | Количество кандидатов; offline отдельно | Известный channel stop не задаёт весь exit/sizing-профиль |
| Prizrak 4H — EMA Pullback (`confirmed-ema34-pullback`) | Да, observer | Кандидат | Нет в observer | Нет | Нет | Количество кандидатов; offline отдельно | Startup/DecisionTicks/strict раздельны; нет утверждённого сопровождения |
| Retest 4H — Original Retest | Да, прежний native worker | Канонический | Прежняя limit-модель | Прежний адаптивный SL 4H/1D | Прежнее правило | Native + проверенный companion | Существующая TTL, geometry и последовательность сохранены |
| Retest 4H — Confirm First Limit (`Confirm First / Limit`) | Да, observer | Кандидат | Нет в observer | Нет | Нет | Количество кандидатов; offline отдельно | Reference/stop известны частично; нет полного активного профиля |
| Retest 4H — Confirm First Market (`Confirm First / Market Confirmation`) | Да, observer | Кандидат | Нет в observer | Нет | Нет | Количество кандидатов; offline отдельно | Market-reference может быть Unknown; нет активного sizing/exit-профиля |

`confirmed-level-and-ema34` — одно совпавшее наблюдение с общей идентичностью,
не четырнадцатая независимая стратегия и не две позиции. Режимы
Prizrak-Startup-v1, Prizrak-DecisionTicks-v1 и строгий контроль не сливаются.
Старые пять инструментов не переводятся в двадцать: расширенный observer/universe
остаётся отдельным режимом с прежними metadata/warmup gates. В универсальном
старом журнале также возможен `FailedBreakoutReclaim`; он не переименован в новый
Donchian Failed Breakout и не удалён из представления.

Источники реализации: `DonchianFlowSignalEvaluator`, прежний signal-only runtime,
`FourHourSignalEngine`, `StrategyProposalSignalScanner.Donchian`, `.Compression`,
`.Prizrak`, `.Retest`, `.Journal`, `.CandidateArchive`. Историческая экономика
не принята как активная конфигурация; старые исследования вынесены в архив восстановления.

Отдельные продуктовые задачи, **BLOCKED** до отдельного решения и не блокирующие
согласованный выпуск консолидации:

- CONSOL-PROD-01: принять execution/SL/TP/trailing/time-exit/sizing для двух новых Donchian arms.
- CONSOL-PROD-02: принять те же недостающие правила для трёх Compression arms.
- CONSOL-PROD-03: принять полный lifecycle Level/EMA Prizrak отдельно для каждого режима.
- CONSOL-PROD-04: принять полный lifecycle Confirm First Limit/Market Retest.

Ни исторический T019, ни общий исследовательский exit-профиль не принят здесь
как активная торговая конфигурация. Реальные заявки не подключались.

## Проверки и исправления

- Исходный snapshot: 1125 строк manifest, 0 отсутствующих/изменённых файлов.
  Все 411 production `.cs` Core/App/Infrastructure/Exchange/Backtesting совпали
  с baseline; повторный receipt — `cleanup-baseline-verification.json`.
- Базовая характеризация: Core 62/62, Integration 17/17, Replay 5/5, Desktop 33/33.
  Golden outputs не менялись. Единственная адаптация Core-теста — эквивалентный
  `Assert.Single(collection, predicate)` для xUnit2031.
- После физического удаления: **все оставшиеся Desktop tests — 109/109**,
  0 failed/skip, `desktop-cleanup-final.trx`. Тест состава сборки запрещает старые
  chart/BTC-bridge типы и проверяет наличие `FourHourJournalProjection`.
- Удалены исключительно тесты снятой графической функции. Сохранены тесты shared
  History/Replay; проверки инспектора сигналов перенесены в `SignalInspectorTests`.
  Две устаревшие display-fixture проверки обновлены на канонический journal;
  state/alternative фильтры и refresh сохранённых close/sequence проверены.
- Прежний GUI-аудит нашёл ComboBox recursion/StackOverflow; стабильные choices и
  null guard исправили причину. Два локальных RED выявили смешение threshold
  evidence разных вариантов и несовпадающий Recovery origin; ключ evidence и
  общий resolver исправлены. После GREEN прежний профиль прошёл 76/76;
  текущий более полный профиль — 109/109.
- Locked restore всей solution и Release build всей solution с `--warnaserror`
  прошли, 0 warnings/errors. App/Desktop отдельно прошли win-x64 locked restore
  и чистый Release publish. SDK 10.0.401, runtime 10.0.12; FDD, без managed PDB.
  RID учитывается в singular/plural, обычные и win-x64 lock graphs разделены.
- Scoped format verify и `git diff --check` прошли. Docs validation: 19 фаз,
  49 milestones, 222 задачи; READY отсутствует из-за явно указанных независимых
  blockers. P15-M09 T001–T004 — DONE. Исходный canonical spec SHA-256 неизменён:
  `77e87bf93e538101fc7558f5f73195dcce58f3bff2c887e5a290f1a82c16fd54`.
- Release fixture suite ранее прошёл для legacy v1/chartless v2 и downgrade,
  path/integrity guards; release script с тех пор не менялся. Новый пакет
  прошёл отдельные Stage и Verify по доверенному manifest hash.
- Именно новый пакет запущен через штатный guarded Open. GUI проверен во всех
  шести разделах на отдельном синтетическом fixture: 2 Signal ID, 2 кандидата,
  12 сценариев, 10 альтернатив. Start/Stop/Reconnect и смена runtime scope
  заблокированы. Unknown на отсутствующем H1 срезе показан явно. Сохранённый
  origin History — поле синтетического примера, не настоящая историческая выборка.
  12/12 файлов сохранили размеры и SHA-256; проверочное окно закрыто.
- Проверки выполнялись непосредственно root, без Luna/CodeRabbit и передачи
  исходников внешним сервисам. Полный несвязанный test suite и remote CI
  не объявляются проверенными.

## Ресурсы

Сопоставимая чистая FDD-публикация одного RID/SDK:

| Метрика | Baseline | Итог после физической очистки |
|---|---:|---:|
| Desktop, байт | 145122942 | 141454961 |
| Desktop, файлов | 65 | 51 |
| App, байт | 11324812 | 11327884 |
| Весь payload, байт | 156447754 | 152782845 |
| Весь payload, файлов | 84 | 70 |
| Desktop package / project deps | 35 / 4 | 31 / 4 |

Сохраняются ранние одиночные наблюдения на одинаковом пустом canonical fixture
(22/23 декабря; это состояние до последней физической очистки):

| Метрика | Legacy baseline | Chartless 23.12 |
|---|---:|---:|
| Процессы + потомки | 7, включая 6 WebView | 1 |
| Working set, байт | 548589568 | 150671360 |
| Private bytes | 433332224 | 126369792 |
| Process start → input idle, мс | 563.118 | 467.335 |
| Guard start → input idle, мс | 4274.229 | 3997.431 |
| CPU за ~5 с, доля одного ядра | 5.04% | 10.10% |

Legacy дополнительно запускал публичный OKX chart transport; attachment chartless
его отключает. Это не контролируемый benchmark, не p95 и не production workload.
Ускорение CPU не доказано. На **новом** пакете и заполненном синтетическом fixture
25.12: 1 процесс, WS 190955520 байт, private 157515776 байт; process → idle
417.079 мс, guard → idle 3683.447 мс; CPU 0.109375 с за 5.0824025 с (2.152% ядра).
Эта выборка отличается от пустого baseline и не даёт корректного процента
ускорения/экономии RAM. Evidence: `cleanup-final-smoke/open-receipt.json` и
`resources.json`. Время обработки закрытой свечи до/после не измерено;
соответствующий runtime-код сохранён побайтно.

## Очистка папки

По прямому запросу владельца из проекта вынесены **1022 файла / 324963985 байт**:
248 отдельных файлов (167414060 байт) и 774 файла старых output/cache-каталогов
(157549925 байт). Убраны книги, старые исследования и планы исследований,
аналитические выгрузки, FX-утилиты, ChartProbe, `.cache` с source mirrors,
графические исходники/JS и тесты снятой функции. README и HANDOFF сокращены
до текущих рабочих инструкций вместо устаревшего chart-guide и дневника.

Рабочие SQLite/DB, сырые рыночные ZIP-архивы, process state и конфигурационные
контракты не удалялись. Сохранены четыре research-протокола, на которые прямо
ссылаются CLI/tests, и семь frozen evidence-файлов в `docs/plan`. Канонические
спецификации, task graph, ADR, runtime/release tools, tests и source modules
нужны для сопровождения и воспроизводимости. `graft/` не затронут.

Очистка выполнена переносом во внешний архив восстановления, а не необратимым
удалением. 248 исходных путей отсутствуют; оригиналы и предварительные копии
повторно совпали по размеру/SHA-256. Полные списки и receipts находятся вне
рабочей папки. Возврат исходников выполнять только выборочно, не поверх данных.

## Пакеты, запуск и откат

Итог: **trendbot-clean-final-20261225-061025**, версия `1.0.0+p15m09t004.clean.20261225061025` плюс исходный HEAD.

- Каталог: `C:\Users\Администратор\AppData\Local\TrendBot\ConsolidationReleases\trendbot-clean-final-20261225-061025`.
- Manifest SHA-256: `cf84182b0cf08a208bb637eddc7238b0fa5cf999f2938b843c7860a1dd5859da`.
- Схема `trendbot-windows-release-v2`, профиль `chartless-v1`.
- Промежуточный: `trendbot-chartless-intermediate-20261222`, manifest
  `7039f397e6dea85f5aa439e505cc1220de53698457bebad96d3b9398d594aef0`.
- Чистый baseline: `trendbot-baseline-clean-20261222t190522001-eebec9fed048`,
  manifest `10e78fbfc4fceae505ee9b9ea77a8aa0434cd6e497fdb01ac8074fffa243ddf4`.
  Оба прошли проверки при исходной поставке. Их манифесты и измерения
  сохранены в evidence, payload вынесен при очистке 26.12.
- Прежний итог `trendbot-consolidated-20261223-073508` и остальные попытки
  также вынесены. Единственный пакет в активном каталоге — итог выше.
- Внешний архив восстановления: `C:\Users\Администратор\AppData\Local\TrendBot\cleanup-recovery-20261225-055229`.

Из корня проекта (PowerShell 7.5+, .NET 10 x64):

```powershell
$release = 'C:\Users\Администратор\AppData\Local\TrendBot\ConsolidationReleases\trendbot-clean-final-20261225-061025'
$hash = 'cf84182b0cf08a208bb637eddc7238b0fa5cf999f2938b843c7860a1dd5859da'
pwsh -NoProfile -File tools/trendbot-release.ps1 -Action Verify -ReleasePath $release -ManifestSha256 $hash
pwsh -NoProfile -File tools/trendbot-release.ps1 -Action Open -ReleasePath $release -ManifestSha256 $hash -WorkspaceRoot $PWD.Path -RuntimeRoot "$env:USERPROFILE/.dotnet"
```

Locked restore App/Desktop выполняется с `-r win-x64 -p:SelfContained=false`,
публикация — `-c Release -r win-x64 --self-contained false --no-restore
--warnaserror -m:1 -p:UseSharedCompilation=false -p:DebugType=None
-p:DebugSymbols=false -p:PublishDebugSymbols=false`, отдельными output/artifacts
и InformationalVersion. Stage только с Chartless и новым ReleaseId.

26.12 после запроса владельца на рабочем столе оставлен один TrendBot Desktop,
который открывает `trendbot-clean-final-20261225-061025` через release guard,
с фиксированным manifest hash. Проверены запуск на рабочих журналах, режим
чтения и SHA-256 всех семи файлов журнала до и после.
Два прежних ярлыка (основной от 20.12 и rollback от 18.12) перенесены в
`C:\Users\Администратор\AppData\Local\TrendBot\desktop-shortcut-recovery-20261226-074943-e5e32d8c`.
26.12 владелец также запросил удаление самих устаревших версий. Вынесены
20 прежних релизов, 6 папок дубликатов publish, 93 сборочных каталога,
37 старых payload-каталогов, 4 отдельных бинарных файла, 2 ZIP-пакета и
3 старых локальных ярлыка. Итого 165 целей, 8149 файлов / 8301480437 байт.
У старых манифестов, сборочных журналов и update receipt сохранены копии.
Файлы находятся в `C:\Users\Администратор\AppData\Local\TrendBot-retired-builds-20261226-080422-cf6c104f`.
Автоматическая проверка среды отклонила необратимое удаление
(`blocked by policy`), поэтому выполнен обратимый перенос. Для фактического
освобождения места необходимо удалить эту внешнюю папку.

После переноса итоговый пакет прошёл Verify и GUI smoke через настоящий
ярлык, 20 рабочих файлов совпали по размеру и SHA-256, статусы Local/4H
читаются. Локальные App runtime, требуемые действующими launch receipts
и командами запуска, сохранены вместе с БД и frozen research evidence.
Восстановлен точный исходный `tools/run-research-profile.ps1`, необходимый
для `trendbot-local.ps1` и `trendbot-desktop-runtime.ps1`; fixture проверки
трёх профилей, credential guard и lock guard прошли.
Артефакты проверки: `C:\Users\Администратор\AppData\Local\TrendBot\version-cleanup-20261226-080422-cf6c104f`.

Прежние пакеты можно вернуть из внешней папки до её окончательного удаления.
После удаления остаётся неизменный source snapshot и манифесты старых версий.
Для возврата убранных исходников есть `files`, `moved` и `before-edits`
внешнего архива; output/cache находятся в `retired-output-directories`.
Замена работающих DLL, БД и процессов требует отдельного разрешения.
Миграция схем не нужна.

## Файлы и артефакты проверки

Это изменения относительно сохранённой **рабочей копии**, не весь dirty diff
к HEAD. Предшествовавшие пользовательские изменения не присваиваются задаче.
Полный перечень изменённых/добавленных/вынесенных путей —
[cleanup-changed-files.csv](C:/Users/Администратор/AppData/Local/TrendBot/direct-consolidation/cleanup-changed-files.csv).
248 отдельных переносов перечислены в
[cleanup-plan.json](C:/Users/Администратор/AppData/Local/TrendBot/cleanup-recovery-20261225-055229/cleanup-plan.json); старые output-каталоги —
[retired-output-receipt.json](C:/Users/Администратор/AppData/Local/TrendBot/cleanup-recovery-20261225-055229/retired-output-receipt.json).

Основные действующие компоненты:

- `DesktopSourceContracts`, `FourHourJournalProjection`: прежние контракты и
  причинная journal-проекция без renderer/cache/архивного моста.
- `ChartlessDesktopServices`, `DesktopJournalReader`, `ProposalCandidateReader`,
  `TerminalViewModel.UnifiedJournal`: единое чтение и типизированное представление.
- `ModelTradeProjection`, `ExitModelJournalProjection`, `ExitModelStatistics`:
  состояния, альтернативы и общее происхождение результатов.
- `LiveMarketFeed`: только тикеры; `MainWindow.axaml`/VM: шесть разделов.
- Desktop csproj/central packages/lock files, `Directory.Build.props`, release
  profile/fixtures и CI: чистая сборка и проверенная поставка.
- Desktop tests: chartless assembly, unified journal, состояние сделок,
  saved close refresh, inspector, ticker lifecycle; Core test warning fix.
- README, HANDOFF, PROJECT_SPEC, EXECUTION_PLAN, TASKS и этот отчёт.

Все evidence-файлы находятся вне проекта в
`%LOCALAPPDATA%/TrendBot/direct-consolidation`: `desktop-cleanup-final.trx`,
`cleanup-baseline-verification.json`, `cleanup-verification.json`,
`cleanup-release.json`, `cleanup-final-smoke/ui-smoke.json`,
`cleanup-final-smoke/fixture-before.json` и `fixture-after.json`.
