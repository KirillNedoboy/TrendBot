# Финансовый график: аудит и контракт паритета

KLineChart Pro принят владельцем как основа интерфейса. Это не подтверждение функционального паритета. MI-06 не разрешён. `TerminalChartControl`, `TerminalChartDocument`, `TerminalChartDocument.Live` и восстановленный `HistoryChartControl` остаются в репозитории и доступны на вкладках сравнения до отдельного подтверждения паритета. Стратегии, их параметры, журналы и History Store не изменяются ради renderer.

## Источники и границы

- Старый renderer: `src/TradingBot.Desktop/Charts/TerminalChartDocument.cs`, `.Live.cs`; переключатели: `ViewModels/TerminalViewModel.cs`.
- Вход: `Models/DesktopFrame.cs`; сохранённые значения имеют приоритет над реконструкцией в `Services/SavedStateReader.cs`. Визуальный backfill: `Services/DesktopHistoryService.cs`. Это не новые решения Signal Engine.
- Общая поверхность: `Charts/FinancialChartSurface.cs`, локальный `www/history.js`. Адаптеры `SignalChartView` и `HistoryView` передают снимки независимых источников в один формат отображения; график не является владельцем движков.
- Формулы остаются в Core. Renderer получает готовые nullable decimal, причинные времена, идентификаторы источников и состояния качества. JavaScript отвечает только за отображение, координаты, взаимодействие и настройки вида.
- Signal Engine публикует неизменяемые снимки. History Store предоставляет версии свечей. Forecast Engine сможет публиковать отдельные именованные слои через тот же контракт, без зависимости остальных движков от графика.

## Core → старый renderer → Pro

Записи `CORE_*`, прежние зоны, уровни и маркеры реализованы в каталоге/проекциях C#. Строки с отсутствующими наблюдениями или невыбранной конфигурацией описывают границу доступности, а не работающий свечной заменитель. «Нет» в старом renderer означает выход Core, который раньше не рисовался; это не потерянная функция. Численный паритет относится к одинаковым входным снимкам, seed, cut и версиям формул, а не к независимо усечённым окнам истории.

| Core / источник | Старый renderer | Контракт Pro / каталог | TF и ограничения |
|---|---|---|---|
| `Bar`, `DesktopCandle` OHLC | `Update`, candlestick | Свечи, точные OHLC в курсоре | Родной TF входа; UTC open/end/availability сохраняются |
| Base volume | Панель 1, столбцы | `CORE_VOLUME`, отдельная панель | Любой подтверждённый TF свечей |
| `MarketStructureEvaluator.DonchianTrace`, 13 | `AddDonchian`, upper/lower | `CORE_DONCHIAN_13`, две линии | Совместимый frozen profile, causal закрытые свечи |
| Donchian 21 | То же | `CORE_DONCHIAN_21` | То же |
| Donchian 34 | Нет | `CORE_DONCHIAN_34` | Выход существующего Core, не новая формула |
| Donchian 55 | `AddDonchian` | `CORE_DONCHIAN_55` | То же |
| Donchian 89 | `AddDonchian` | `CORE_DONCHIAN_89` | То же |
| Donchian 144 | Нет | `CORE_DONCHIAN_144` | То же |
| `BoberResearchPoint.KemadMtr` | `AddKemad`, center/lower/upper | `CORE_KEMAD_MTR` | 30m/1h существующих профилей; диагностический, не фильтр допуска |
| `EmaAtr`, `KemadAtr`, `EmaMtr`, `LagMatchedAtr`, `LagMatchedMtr` | Нет | По отдельной трёхлинейной записи каталога | Не менять Q/R/периоды/множители Core |
| `BoberResearchPoint.TrueRange`, `Atr8`, `Mtr8`, `Mtr14`, `Mtr50` | ATR8/MTR8 в панели 4; остальные нет | Отдельные записи и панели | Gap-reset и warmup Core; null не заменяется нулём |
| `AtrMtr` | Панель 4, правая шкала | Отдельная панель отношения | Нельзя смешивать размерную цену и безразмерное отношение на одной шкале |
| `CurrentTrPriorMtr`, `Mtr14Mtr50` | Нет | Отдельные панели отношений | Значения Core без повторного деления в JS |
| `BoberExitResearchPoint.Obv`, `ObvHma22` | Панель 2 | `CORE_OBV`, две линии | OHLC4; HMA окна 11/22/4; seed и разрывы те же |
| `PlusDi60`, `MinusDi60` | Панель 3 | `CORE_DI`, две линии | Закрытые свечи, альтернативные выходы |
| `OriginalPivotLower/Upper/Direction` | `AddPivot`, выбранная по направлению линия | `CORE_PIVOT`, та же выбранная ветвь | Не переносить отметку экстремума назад до подтверждения |
| `OriginalPivotCenter`, `StructuralPivotCenter/Direction`, `PivotExtremeAt/ConfirmedAt`, ambiguity | Нет | `CORE_PIVOT_CENTERS` показывает центры; направления/confirmation остаются в исходном Core evidence | Не обещать Pine parity или новые ценовые маркеры без цены |
| `SignalJournalMarketState.LocalZones` | `AddZones(false)`, active Anchor с RoleAvailableAt | Локальные уровни и границы зон, индивидуальный слой | Сохранённый setup TF, availability/sequence ≤ cut |
| `HigherZones` | `AddZones(true)`, active Anchor | HTF-зоны, отдельный слой | Родной HigherTimeframe, без синтеза из setup-баров |
| `MarketStructureEvidence.Swings` | Нет | HH/HL/LH/LL/EH/EL с confirmation metadata | Пивот виден только после подтверждения |
| `MarketStructureEvidence.Events` | Нет | Break/BOS/CHoCH/RoleReversal/Reclaim/Retest | Цена и availability из Core, не определять события в JS |
| `LocalDirection`, `HigherDirection`, `LocalRegime`, `HigherRegime` | Правая диагностика, не линии | Сохраняемая диагностика/состояние слоя | Не превращать диагностический режим в фильтр стратегии |
| `Signal.ReferencePrice.Price` | `AddSignalLevels`, Entry | Торговый уровень Entry | От decision до cut; модельный reference, не fill |
| `PriceLevels.StopLoss` / `InitialStop` | Initial protective SL | Отдельный уровень initial SL | Приоритет scenario InitialStop совпадает со старым renderer |
| `TakeProfit1`, `TakeProfit2` | TP1/TP2 | Отдельные TP1/TP2 | Не конструировать отсутствующие цены |
| `SignalExitScenarioData.Target/CurrentStop` | Уровни каждой exit policy | Политика в подписи; target/stop раздельно | CurrentStop начинает линию в UpdatedAt; сценарии не суммируются |
| Сохранённый signal DecisionAt + ReferencePrice | FilledCircle | Маркер входа с signal identity | Не раньше decision, фильтр выбранного signal сохраняется |
| `ExitScenarioCompleted` | OpenDiamond на close исходной свечи | Маркер модельного завершения | AvailabilityTime, SourceEventId; не выдумывать цену исполнения |
| Остальные `SignalScenarioEventKind` / диагностика | Таблица общих событий | Таблица сохраняется; именованные маркеры только с известным источником | Нет цены → нет выдуманного ценового маркера |
| `LiveMarketView`, публичная формирующаяся свеча | `UpdateLive`, volume, price guide, freshness | Тот же Pro, отдельная display-only ветвь | Не входит в Core, journal или canonical History |
| `SignalMarketContext.Vwap/Poc/LatestLiquidation` | Текст контекста, не линии | Отдельные уровни/событие по сохранённому cut | POC требует observed trades; OHLC не заменяет эти данные |
| `RollingIndicatorCalculator`: ATR SMA/RMA, MA SMA/EMA/WMA/RMA, RVOL | Нет | Именованные записи с явной конфигурацией | Без defaults, с HistoryStart/seed/quality Core |
| `PriceContextFeatureCalculator`: confirmed pivots, structural levels, channel, local trend, HTF fast/slow, VWAP/POC | Только сохранённые зоны/состояния через journal | `CORE_PRICE_CHANNEL`, nullable context-панели, готовые structure-зоны/события; сохранённые VWAP/POC | Setup и HTF входы раздельны; агрегированные regime-метрики относятся к последнему frame, не придумывают прошлую серию; tick VWAP/POC не считать из свечей |
| `TraceIndicators`: Flow Stochastic, Flow RSI, Flow ATR | Нет | Три отдельных осциллятора | Только frozen policy, gap-free causal input; не менять strategy policy |
| `ScreenerFeatureCalculator`: RVOL, price acceleration, ATR expansion, turnover, spread, OI anomaly | Нет | Отдельные именованные выходы с quality | Quote/OI отсутствуют в OHLC: Unknown, не ноль |
| `MarketVolumeAnalytics`: buy/sell, delta/normalized delta, cumulative/rolling CVD, trade/anchored VWAP, POC/VAL/VAH | Нет | CVD/дельта панели, ценовые уровни | Нужны causal trades/capture и разрешённые anchor/reset policies |
| Тот же Core: volume profile, footprint, HVN/LVN, divergence, stacked imbalance, exhaustion, absorption, failed auction | Нет | Раздельные аналитические слои готового результата | Не восстанавливать bid/ask footprint из свечного volume |
| `DerivativeVolumeAnalytics`: OI/delta/normalized/rolling change, realized/forecast funding, liquidation volumes/imbalance/clusters | Нет | Раздельные панели и кластерные слои | Только соответствующие Lane B наблюдения; funding semantics не смешивать |
| `LiquidityHistoryAnalytics`, `LaneCFeatureEvaluator`: best bid/ask/mid/spread, depth/concentration/OFI, уровни, replenishment/withdrawal/wall migration/absorption | Текст CVD/Lane B/C контекста | Отдельные готовые Lane C слои/панели | Нужны непрерывные book/trade receipts; без них Unknown; это не Forecast |

## Проверка численного и функционального паритета

1. Один `DesktopFrame` подаётся обоим renderer; сохранённые diagnostic overrides остаются авторитетными. Сопоставление по EventId, а не позиции случайно усечённого окна.
2. Для каждой старой линии сравниваются все известные значения после одинакового преобразования decimal → double для canvas. Точные decimal передаются отдельным текстом для курсора. Допуск между backend-проекциями — нулевой; IEEE-754 отображение не объявляется decimal-арифметикой.
3. Проверяются warmup/null, gap-reset, границы cut и late availability, одинаковые цены и времена зон, Entry/SL/TP и событий, выбор signal и отсутствие будущих событий при Replay.
4. Старый renderer не удаляется после одних модульных тестов. Нужна визуальная приёмка всех старых слоёв, отдельных панелей, переключателей, отображения настроек и восстановленного пользовательского состояния.
5. Нет снимка/настроенного TF/сырых наблюдений — показывается явная причина недоступности. Заглушка, синтетические данные или новые JS-формулы не считаются переносом.

## Устранённые ограничения прототипа и оставшиеся границы

- Перенесены Donchian 13/21, ATR/MTR ratio, Local/HTF zones, Entry/SL/TP и маркеры входа/выхода. Pivot использует сохраняющееся подтверждённое направление, а не только свечу появления нового подтверждения. `FinancialChartParityTests` сравнивает каждый прежний scatter, линии и маркеры на одном входе, включая gap-reset и прогрев.
- `Обзор / авто TF` явно выбирает LOD и синхронизирует настоящий TF с Pro. Точная дата, начало истории и страницы не подменяют выбранный TF; смена TF сохраняет исторический якорь, Replay — причинный cut. Пробелы не интерполируются.
- Повторное интерактивное решение владельца ограничило новую History-интеграцию **BTC**. ETH/SOL/BNB/XRP не собираются. Существующий Signal workspace других инструментов сохранён, но не объявляется полным Spot/Perpetual History Store.
- Непрерывный live больше не ограничен 10 минутами/1000 обновлениями/3 попытками. Reconnect использует ограниченный backoff и Retry-After; 403/451 не обходятся. Закрытый пропущенный префикс восстанавливается публичным REST в ограниченные display-окна, не в canonical Store.
- Владелец отдельно выбрал нативные Binance display-свечи для 4h/1w/1M. Они не имеют выдуманной derived-parent lineage. Архив этих TF остаётся строгой агрегацией принятого Store; различие источников явно указано в live-диагностике и точном курсоре. Формирующаяся свеча не входит в Core; закрытая display-свеча может получить лишь визуальную Core-проекцию.
- Рисунки, вид/панели индикаторов, timezone, шкала и до 20 именованных шаблонов сохраняются атомарно в отдельный checkout-scoped UI store. Market/Replay, продукт и TF изолированы. Непрочитанный файл настроек не заменяется пустым. Рисунки будущего скрываются при Replay, но не удаляются из сохранённого состояния.
- Поверхности WebView остаются в визуальном дереве при переключении workspace/renderer; переключается видимость, не уничтожается native host. Это сохраняет страницу, рисунки и локальный мост. Диагностика сворачивается; панели и элементы Pro локализованы на русский.
- Локальная численная/транспортная регрессия: Desktop 78/78, Binance History/WS 50/50. Проверены настоящий Windows WebView, All 2017–2026, пять TF, Spot/USD-M, Core-каталог, рисунок/шаблон и восстановление после перезапуска, причинный Replay и real live/recovery на USD-M 4h. Скриншоты: `artifacts/desktop-pro-terminal-acceptance-20261208/`. Визуальная приёмка владельцем всех слоёв ещё требуется; старые renderer не удаляются.
- Последний удалённый [CI run](https://github.com/KirillNedoboy/TrendBot/actions/runs/47834528230) на `3d3120350bfde673882d324ab4fb35949402ec11` завершился ошибкой Verify formatting на Windows и Ubuntu (прежние WHITESPACE/CHARSET/IMPORTS вне этой интеграции). Удалённый run не проверяет незакоммиченные изменения; push не разрешён.

