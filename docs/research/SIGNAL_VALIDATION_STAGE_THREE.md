# Stage 3 — количественная проверка Signal-only

**Результат: инженерные и описательные результаты получены; весь Stage 3 НЕ принят.** Прибыльность, независимая экономическая валидация, continuous 12–24-month coverage и длительная готовность qualified signal-only остаются неподтверждёнными. P15-M05-T009 и P15-M04-T014 не закрыты.

Основание — текущий локальный `промт.txt`; пользователь разрешил исполнение текущей моделью только для этого запроса. Постоянные model roles, authentication и providers не изменялись.

## 1. Локальная целостность и ограничения

Начальный HEAD: `8b182659e2` после `f1cee34`, `c84754e`, `9c22303`. Stage 1/2 не повторялись и checkpoint-коммиты не дублировались. Начальный `git status` показал чужие изменения HANDOFF/TASKS/operations/execution-model, untracked LimitedLive-модули, книги, Pine ZIP и пользовательские текстовые файлы. Они не сбрасывались, не присваивались и не включались в curated RC.

Полностью прочитаны исходные report.json (770 comparisons / 108625 metric cells), observations.json (31369 строк / 27600 unique / 3769 repeated) и 169 текущих JSON-артефактов Stage 2. Аудит источников: `artifacts/signal-stage-three/stage-two-artifact-audit.json`. Хеши исходных observations/report совпали с предыдущим этапом. SHA-256 трёх baseline-конфигураций и canonical specification совпали с зафиксированными значениями. Исходные frozen inputs, manifests и first-view receipts сохранены; новая confirmation-выборка не открывалась.

Активные VPS/production/Demo state, сервисы, credentials, grants, аккаунт, ордера и Telegram не читались и не изменялись. Их текущее удалённое состояние не проверялось: отсутствие удалённой проверки не выдаётся за доказательство здоровья сервиса. Git push, deployment, remote mutations и новые коммиты не выполнялись.

### Проверки

| Проверка | Фактический результат |
|---|---|
| Locked restore | Четыре относящихся к задаче test projects; PASS |
| Release build, warnings as errors | Четыре test projects и App; PASS, 0 warnings/errors |
| Core: выбранные файлы | 207/207 |
| Infrastructure: выбранные файлы | 48/48 |
| Replay: выбранные файлы | 61/61 |
| Integration: выбранные файлы | 109/109 |
| Scoped format verification | PASS |
| Полный unfiltered regression suite | **UNVERIFIED: не запускался; 425 целевых тестов не являются полным suite** |
| Реальный public WS smoke | Подключение к официальному Binance `/market/ws`, один BTC 15m update, 340 application bytes; closed bars=0 |
| Длительный native feed→qualified publication→outcome shadow | UNVERIFIED; transport update не является этим доказательством |
| Удалённый CI | Не запускался и не подтверждён |

Точные selectors, команды, exit codes и логи: `artifacts/signal-stage-three/checks-final.json`, `checks-last-application.json`, финальный `verification.json`. Проверены migration/reopen, старые manifests/Parquet/SQLite, causal entry/HTF cuts, structural/wrong-side/near targets, costs/unknown funding, monotonic trailing/reverse55, duplicate/new-anchor/restart/expiry, ambiguity, chart/evidence и output-only delivery. Старые targeted checks не объявлены новым full-suite proof.

Обнаружены и исправлены две интеграционные проблемы: directional-kline parser отвергал старые официальные CSV без header; missing cells не входили в численный entry-bar denominator нового coverage export. Проверки сохраняют первую data row в обоих CSV-форматах и включают отсутствующие клетки в общий знаменатель. Первый отрицательный input-guard regression также выявил необработанный InvalidDataException; CLI теперь возвращает явный failure без complete output. Первые failed outputs/checks сохранены, не переименованы в успешные.

Дополнительно исправлен fixture uncovered-requirement: он удалял coverage только из двух исторических task rows и перестал моделировать отсутствие coverage после регистрации новых задач. Теперь выбранный requirement удаляется из Requirements всех fixture rows; реальные требования не ослаблены. Native PowerShell прошёл все 11 positive/negative cases. В signal statistics также проверяется точный published outcome channel `telegram`: одновременный console outcome не может присвоить себе Telegram receipt.

Перечень собственных изменённых файлов и source/output bindings: `artifacts/signal-stage-three/changed-files-final.json` и `verification.json`. В него не включаются чужие исходные изменения.

## 2. Историческое покрытие и права

Авторитетный итоговый run: **`artifacts/signal-stage-three/development-v4/`**, выполненный из immutable curated `release-candidate-v3/app/`. Предыдущие development runs и RC сохранены, не перезаписаны. Pre-calculation SHA-256 App/Core/Backtesting/Infrastructure совпали с сохранёнными curated binaries; numeric metrics и entry/exit results v2/v3/v4 побайтно совпали. Новая гипотеза или OOS view не создавались.

Это расширение экономической/feature-диагностики с одного BNB-дня до пяти инструментов во всех семи уже просмотренных development-окнах, **не новая непрерывная многолетняя история**. Baseline strategy replay заново по всей первоначальной выборке не выполнялся.

| Показатель | Значение |
|---|---:|
| Инструменты | BTC, ETH, SOL, BNB, XRP USD-M |
| Setup/context | 15m/1h, 30m/1h, 1h/4h |
| Предусмотренные / доступные клетки | 105 / 102 |
| Ожидаемые / покрытые entry bars | 11760 / 11424 |
| Явно отсутствующие entry bars | 336 |
| Наблюдения / unique / repeated | 7540 / 6519 / 1021 |
| Детальные cost/exit/dimension metric rows | 46860 |
| Single-factor ablation rows | 15642 |
| Own-cut entry/exit rows / matched detector keys | 1920 / 64 |

Три отсутствующие клетки — SOLUSDT в старом high-volatility окне на 15m/30m/1h. Это missing archive, не выведенная задним числом дата листинга. Window name не подменяет causal regime.

`coverage.json`, `signal-frequency.json`, `saved-diagnostics.json`, `dataset-availability.json`, input inventory и original checksum receipts дают покрытие, знаменатели, частоту по инструменту/семейству, режимы и gaps. Нулевые/отсутствующие исходные cohorts и diagnostic counts остаются доступны в original report и 102 сохранённых diagnostic cells; confirmed observations не выдаются за полный setup census.

| Уровень | Реальное покрытие этого этапа | Ограничение |
|---|---|---|
| 1: OHLCV / candle taker volume | Пять инструментов, 102 frozen cells; независимая directional projection из checksum-verified cached ZIP | Только объявленные development cuts; не continuous history |
| 2: executed trades | Существующие 64757 BNB aggTrades одного дня; пять прежних trade-feature сравнений сохранены | Нет расширенного trade tape на все пять инструментов |
| 3: derivatives | Существующий код и regression checks | Широкого historical PIT OI/funding/liquidation coverage нет |
| 4: book | Прежняя отдельная Bybit five-second proof сохранена | Не Binance book, не межбиржевая confirmation и не достаточное историческое покрытие |

[Официальный public-data repository](https://github.com/binance/binance-public-data) описывает daily/monthly archives, checksums и возможность corrections. [Vision Dataset Terms v1.0](https://raw.githubusercontent.com/binance/binance-public-data/master/TERMS_AND_CONDITIONS.md) ограничивают использование non-commercial personal non-production research и предусматривают юридическое согласие при доступе. Новое согласие/коммерческие права не выводились из просьбы написать код. Новые архивы не загружались; geographic restrictions не обходились. Инвентаризация имеющегося cache не доказывает доступность всех 12–24 месяцев. Расширение за cache и source rights остаются отдельным BLOCKED пунктом.

## 3. Flow: причина, исправление и альтернативы

Старый `ObserveGeometry` выбирает ближайшую допустимую local/HTF opposing zone и непосредственно использует её границу как TP. Поэтому близкое локальное препятствие одновременно становится единственной основной целью. Это подтверждённая семантика, а не доказательство единственной причины убытков: confirmation delay, entry displacement, selected cohorts, stop-side errors и net costs рассматриваются отдельно в `flow-diagnosis.json` и exact-entry experiment receipts.

Новый research-only `StructuralTargetMap` сохраняет **отдельно** nearest obstacle, local objective, HTF objective, prior Donchian objective, initial SL и proposed primary objective. Дальний HTF/channel objective за непробитым препятствием НЕ даёт Ready: нужен самостоятельный subsequent breakout/confirmation. Стоп не расширяется; ближайшее сопротивление не исчезает ради красивого R/R. Baseline formula/hash и активный signal/runtime profile не заменены.

В 128 own-cut target maps: 22 случая требуют независимого подтверждения пробоя промежуточного препятствия; 85 имеют wrong-side/touching target; пять — unavailable target; один — unavailable invalidation. Остальные 15 имеют допустимую reference geometry. Это не 128 независимых сделок и не экономический admission.

1 920 строк содержат baseline/structural entry × baseline/structural/hierarchy geometry × fixed/partial/trailing13/trailing21/reverse55. Все уровни рассчитываются на собственном entry cut, не заимствуются из более поздней structural confirmation. Matching допускает только one-to-one detector/family/direction keys; ambiguous/unmatched keys сохраняются. Pullback и countertrend reversal остаются отдельными trials; непарные reversal cohorts не превращены в произвольно выбранные entry pairs.

### Примеры pooled development-результатов

Пять инструментов, старые validation+viewed OOS объединены только как development; fixed-target closed reference paths. Сценарий: 4/4 bps entry/exit fee, 1 bps half-spread и 1 bps adverse slippage на каждую ногу, гипотетическое отсутствие funding payment. Все проценты — от цены входа без плеча. Различающиеся cohorts не являются причинным сравнением entry policies.

| Trial / TF | Unique / closed | Gross mean % | Modeled net mean % |
|---|---:|---:|---:|
| Flow ATR baseline 15m | 399 / 399 | -0.4819 | -0.6017 |
| Flow ATR structural 15m | 58 / 29 | -0.2882 | -0.4081 |
| Flow ATR baseline 30m | 196 / 196 | -0.2320 | -0.3523 |
| Flow ATR structural 30m | 11 / 8 | -0.1559 | -0.2758 |
| Flow Stochastic baseline 30m | 301 / 301 | 0.1175 | -0.0023 |
| Flow Stochastic structural 30m | 38 / 11 | -0.7397 | -0.8599 |
| Failed Breakout Reclaim baseline 30m | 132 / 131 | 0.9558 | 0.8358 |
| Boundary Rejection baseline 30m | 15 / 15 | 0.1118 | -0.0087 |
| Donchian baseline 30m | 156 / 78 | 0.1711 | 0.0511 |
| Donchian baseline 1h | 79 / 37 | 0.9044 | 0.7849 |

Полные rejection/Unknown/ambiguous/missing-path, payoff, PF, tails, MAE/MFE, duration, instrument/direction/regime и cost sensitivity сохранены. Missing funding делает modeled net UNKNOWN, а не нулём. MAE/MFE остаются whole-OHLC-bar bounds, не точными executed excursions.

## 4. Shortlist и неподтверждённые признаки

- **Donchian 30m/1h:** сохранить все controls и пять выходов. На одних baseline entry paths 30m fixed/trailing21/reverse55 дают modeled means 0.0511/1.1527/0.7924%; на 1h — 0.7849/1.7921/4.1090%. Это зависимая просмотренная выборка, не выбор победителя. Structural 1h имеет лишь три closed paths и не допускается к promotion на основе больших условных средних.
- **Failed Breakout Reclaim 30m:** приоритетная исследовательская гипотеза с положительным условным development mean; не подтверждённое преимущество.
- **Boundary Rejection 30m/1h:** сохранить baseline и структурные controls; закрытых baseline paths мало (15/8), 30m modeled mean отрицателен.
- **Flow Stochastic 30m:** baseline — контроль; structural cohort отрицателен. Новый обязательный volume filter не принят.
- **Flow ATR:** приоритет — geometry/timing diagnosis, не дальнейшее наслоение filters. Отрицательные результаты сохраняются; стратегии не удаляются.

Три новые независимые candle-based ablations: normalized delta sign, UTC-anchored candle CVD sign, rolling-hour candle CVD sign. Это **не trade-based footprint/profile/CVD** и не новая версия OHLC Flow. На common-covered opportunities entry/exit неизменны. В base-cost rows с доступными means: 769 условных улучшений, 573 ухудшения, 1684 совпадения. Это множество зависимых descriptive comparisons; они не дают универсальный veto, multiplicity-corrected significance или подтверждённую пользу. Unknown/gaps и нулевой volume не заменяются нулями.

Trade-based CVD/VWAP/value-area/footprint имеют прежнее однодневное покрытие; divergence, absorption, OI и liquidity без достаточного PIT evidence остаются UNKNOWN, не «бесполезными». Ни один из этих признаков не повышен до обязательного условия сигнала.

## 5. Сигнальная экономика и journal statistics

`SignalValidationAnalysis` разделяет gross reference и modeled net price-equivalent returns. Exit fee/spread/slippage нормализуются по signed exit notional; funding policy explicit. Частичные/динамические paths сохраняют свои исходные reference assumptions. Эти числа не являются фактическими fills, реальной прибыльностью пользователя или доходностью капитала.

Существующий `ModeledEconomicReplay` дополнительно выполнен на том же BNB tape со stress costs в **70 отдельных finite-allocation portfolios** (`economic-stress/`). Fixed 30m FBR +0.2140282 USDT, Donchian -0.7289472, Boundary -0.3186028 — каждый в своей модели. Open/Unknown paths не ранжируются как закрытые доходы. Альтернативные кривые не складываются. Actual historical net/PnL/DD остаются UNKNOWN.

`signal-only signal-statistics` читает существующие signal, delivery и outcome journals без миграций/claims/отправок. Считает публикацией только Telegram API acknowledgment исходного AlertCreated, не Continued/OverlapLinked, локальный outbox или отмену. Сохраняет исходные baseline levels, identity/evidence hashes, связанные lifecycle events и published-clock outcome. Decision-clock outcome нельзя присвоить опубликованному сигналу; неоднозначный путь не становится выигрышем. Multiple outcome policies требуют явного выбора вместо произвольного «последнего».

Отдельные day/week/month/strategy/instrument/direction/regime groups доступны. Необязательные `qualityDecisionPaths` присоединяют hash-validated saved Core regime и structural plan только к совпадающим signal/evidence hashes; foreign evidence и duplicate variants отвергаются. SavedStructuralPlan — сохранённый research sidecar, **не утверждение, что именно этот payload был опубликован**. Actual publication payload binding без соответствующей истории остаётся неизвестным. Baseline journal без saved regime не переклассифицируется задним числом.

Actual read-only smoke старого реального T019 journal: один сигнал, **ноль опубликованных**, published returns отсутствуют. Это не положительная статистика отправленных сигналов. LifecycleState отражает последний committed scenario event, а не текущую свежесть рынка или реальную позицию пользователя.

## 6. Telegram, charts и shadow RC

В `development-v4/telegram-previews.txt` — 26 явных **OFFLINE / НЕ КВАЛИФИЦИРОВАН / НЕ ОТПРАВЛЕН** примеров с reference entry, SL, target, gross/modeled geometry, причинным режимом и setup/confirmation clocks. Неподтверждённые срок входа/публикация не выдуманы. Qualified formatter дополнен Signal ID, gross/net R/R и сроком из matching scenario episode. Trailing/reverse55 ориентир не становится обязательным fixed TP.

Три действительных SVG проверены в managed Chromium: Flow Stochastic 30m fixed reference, Donchian 1h trailing21 и отдельный trailing21 control. Видны свечи, Entry/SL/reference TP, stop step, UTC interval, dataset hash и ограничения. Побайтная идентичность v2/v3 inspected charts записана в `visual-proof.json`; indicators не пересчитывались в браузере и ready-state не подделывался.

`signal-only.stage-three-shadow.example.json` и embedded envelope — отдельный BTC baseline public-only capture с независимыми state paths. Offline preflight PASS означает корректность декларации, не историческую прибыльность или prospective acceptance. `signal-only.stage-three-scale-25.example.json` подготовлен отдельно, **не запускался и не доказал capacity**. Qualified experimental versions не активированы.

`artifacts/signal-stage-three/release-candidate-v3/` — локальный curated framework-dependent .NET candidate: baseline tracked source + только собственные добавления; чужие untracked LimitedLive files исключены. Существующий execution-код сохранён в shared assembly, но bounded public-only entrypoint не компонует private executor и не читает credentials. Это не sandbox и не физическое удаление private кода. Launcher не принимает произвольный application mode. Нет deployment, supervisor/autostart или VPS процесса. Locked restore, zero-warning publish и фактический launcher ValidateOnly preflight прошли отдельно от торговой приёмки.

| Измерение | Факт |
|---|---|
| Offline pilot | BNB, один период; 8.586 s wall, 516.07 MiB peak; concurrent checks мешают трактовать это как чистый benchmark |
| Финальный пятиинструментный development-v4 | 21.053 s wall, 23.188 s CPU, 1085.88 MiB peak; 73582096 output bytes; HTTP отключён |
| Public WS probe | 2.418 s до одного update; 340 application RX bytes, без учёта DNS/TLS/handshake overhead |
| Trade-economic stress run | 70 finite scenario portfolios; около 10 s; один прежний BNB день |
| Полный live shadow CPU/RAM/disk/network, retention и 25-symbol capacity | UNVERIFIED; приведённые measurements этого не доказывают |

Offline analytics работает отдельным процессом и не включается в market ingestion. Его ~1.1 GiB peak не укладывается автоматически в 512 MiB shadow capture budget. Одновременный запуск/масштабирование без отдельного resource gate не разрешается этой оценкой.

## 7. Воспроизведение

Из корня репозитория в PowerShell; для каждого run нужен **новый** output path. Не удалять старый результат ради повторного запуска.

```powershell
$d = Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'
$env:DOTNET_ROOT = Split-Path $d
$env:DOTNET_HOST_PATH = $d
& $d restore tests/TradingBot.IntegrationTests/TradingBot.IntegrationTests.csproj --locked-mode
& $d build tests/TradingBot.IntegrationTests/TradingBot.IntegrationTests.csproj -c Release --no-restore --warnaserror
$app = 'src/TradingBot.App/bin/Release/net10.0/TradingBot.App.dll'
& $d $app signal-only validation-study --request signal-validation.pilot.example.json --output artifacts/new-stage-three-pilot
& $d $app signal-only validation-study --request signal-validation.development.example.json --output artifacts/new-stage-three-development
& $d $app signal-only signal-statistics --request signal-statistics.example.json --output artifacts/new-stage-three-statistics
& $d $app signal-only preflight --envelope signal-only.stage-three-envelope.example.json
& $d $app signal-only economic-study --market-study artifacts/signal-market-stage-two-checked-v3 --scenario artifacts/signal-stage-three/economic-stress-request.json --output artifacts/new-stage-three-economic-stress
# RC: offline validation only; this does not start the shadow run.
pwsh -NoProfile -File artifacts/signal-stage-three/release-candidate-v3/start-shadow.ps1 -ValidateOnly
pwsh -NoProfile -File tools/tests/validate-docs.Tests.ps1
pwsh -NoProfile -File tools/validate-docs.ps1
```

Exact per-test-file selectors находятся в check receipts; не заменять ими весь suite и не смешивать xUnit `-class` и `-method` filters как OR. Envelope start window/history/resource limits являются частью конфигурации: после истечения окна нужен новый frozen envelope, не обход validation. Production journals не использовать как output directories.

## 8. BLOCKED / UNKNOWN / UNVERIFIED

- **BLOCKED:** representative continuous history beyond разрешённого cache и новые source terms/legal assent; расширенные PIT trade/OI/funding/book inputs; independent confirmation T009/T014 и approved numeric admission/exit policies.
- **UNVERIFIED:** полный unfiltered suite; длительный isolated native shadow с actual closed bars, restart/failure drills и публикуемым qualified path; 25-symbol capacity; actual Telegram delivery этого этапа; remote CI; production health.
- **UNKNOWN:** фактические historical costs/fills/funding/account net и реальная доходность; missing auxiliary features, отсутствующие исходные regimes/entry observations и непарные comparisons. Unknown не равен zero или failed strategy.
- **Требуют отдельного утверждения:** [конкретный draft T009](SIGNAL_CONFIRMATION_PROTOCOL_DRAFT.md) с calendar/estimand/precision/clusters/multiplicity/criteria; source rights; итоговые admission/exit policies; реальная Telegram отправка; deployment/persistent VPS shadow. Существующие Demo grants не наследуются.

Таким образом, инженерные задачи не блокировались одной T009, но их успех не закрывает T009 и не означает завершение всего Stage 3.
