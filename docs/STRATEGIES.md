# Стратегии TrendBot

Справочник описывает фактическую логику всех действующих LIVE-стратегий и модельных вариантов по текущему C#-коду. Все стратегии работают в режиме **`execution = none`** (генерация сигналов и модельное сопровождение, без автоторговли). Описания алгоритмов не являются обещанием прибыли.

## 1. Сводная таблица

| Семейство | Стратегия / вариант | Контур / таблица | ТФ | Вход | Initial SL | TP / сопровождение | Исходный код |
|---|---|---|---|---|---|---|---|
| Donchian | `Original Donchian Flow` (`DonchianFlowBreakout`) | Core 1H / `signal_journal_signals` | 1H | `WickBreak` Donchian 55 + `LiquidityFlow` + `Vol > 1.5*SMA20` + `VolatilityGuard` | Donchian 13 | Donchian 89; сценарии: `fixed-target`, `reverse55`, `trailing21`, `obv-di`, `pivot-supertrend` + `FilledSignalExitModels` | `DonchianFlowSignalEvaluator.cs` |
| Compression | `Original Compression` (`VolatilityCompressionExpansion`) | Core 1H / `signal_journal_signals` | 1H | Сжатие ниже min(72) + расширение + пробой 12-барного бокса + 4H HTF `price-context-v4` | `min/max(Close ∓ 2*ATR14, Extreme ∓ 0.1*ATR14)` | `TP1 = 1R`, `TP2 = 2.5R` | `SignalResearchWaveEvaluator.cs` |
| Prizrak | `Prizrak C134` (нативный) | 4H / `four_hour_streams` | 4H | 1H пассивный лимит `Close ∓ 0.25*ATR` (жизнь 1ч) | 13-барный канал | `adaptive-4h-1d` (asymmetric trail, смена 1D-режима, 96ч) | `FourHourSignalEngine.cs`, `PrizrakComparison.FourHour.cs` |
| Retest | `ConfirmedBreakoutMode.Retest` (нативный) | 4H / `four_hour_streams` | 4H | Пробой 20-барного 4H-канала → ретест (≤6) → пробой триггера при `HighVolume` (≤3), 1H лимит | 13-барный канал | `adaptive-4h-1d` (asymmetric trail, смена 1D-режима, 96ч) | `ConfirmedBreakoutStrategy.cs`, `FourHourSignalEngine.cs` |
| Donchian | `accepted-close-breakout` | Unified / `unified_variant_trades` | 1H | Закрытие за Donchian 55 (не outside bar), Market на след. 1H `Open` | Donchian 13 | `trailing21` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchDonchian.cs` |
| Donchian | `accepted-close-breakout-v2-core-be1.5` *(LIVE)* | Unified / `unified_variant_trades` | 1H | Тот же пробой + 4H EMA9/21 (`price-context-v4`, свежесть <4ч), Market на след. `Open` | Donchian 13 | `be1.5pct-trailing21` (BE `±0.16%` при `MFE >= 1.5%`, 96ч) | `UnifiedVariantModelEngine.cs` |
| Donchian | `failed-breakout-reversal-candidate` | Unified / `unified_variant_trades` | 1H | Тень пробила Donchian 55, `Close` внутри (не outside bar); контртренд Market на след. `Open` | Экстремум пробойной свечи ± `1 tick` | `fixed-target`: середина канала `(Level + OppositeLevel) / 2` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchDonchian.cs` |
| Compression | `fixed-box-breakout` | Unified / `unified_variant_trades` | 1H | Прямой пробой 12-барного бокса (`WaitBars = 3`), Market на след. `Open` | `min/max(Close ∓ 2*ATR14, Extreme ∓ 0.1*ATR14)` | `trailing21` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchCompression.cs` |
| Compression | `fixed-box-first-retest` | Unified / `unified_variant_trades` | 1H | Первый ретест границы бокса (`RetestBars = 6`), Market на след. `Open` | `min/max(Close ∓ 2*ATR14, Extreme ∓ 0.1*ATR14)` | `trailing21` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchCompression.cs` |
| Compression | `fixed-box-price-volume-retest` | Unified / `unified_variant_trades` | 1H | Ретест с объёмом (`VolumeMultiplier = 1.0` к SMA20), Market на след. `Open` | `min/max(Close ∓ 2*ATR14, Extreme ∓ 0.1*ATR14)` | `trailing21` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchCompression.cs` |
| Prizrak | `confirmed-level-retest` | Unified / `unified_variant_trades` | 4H | Возврат к уровню пробоя, 1H пассивный лимит `Close ∓ 0.25*ATR` | 13-барный канал | `adaptive-4h-1d` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchPrizrak.cs` |
| Prizrak | `confirmed-ema34-pullback` | Unified / `unified_variant_trades` | 4H | Откат к `EMA34`, 1H пассивный лимит `Close ∓ 0.25*ATR` | 13-барный канал | `adaptive-4h-1d` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchPrizrak.cs` |
| Prizrak | `confirmed-level-and-ema34` | Unified / `unified_variant_trades` | 4H | Совпадение возврата к уровню и `EMA34` на одном баре (одна запись), 1H лимит | 13-барный канал | `adaptive-4h-1d` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchPrizrak.cs` |
| Retest | `Confirm First / Limit` | Unified / `unified_variant_trades` | 4H | `ResearchRetest` (`ConfirmFirst`), 1H пассивный лимит | 13-барный канал | `adaptive-4h-1d` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchRetest.cs` |
| Retest | `Confirm First / Market Confirmation` | Unified / `unified_variant_trades` | 4H | `ResearchRetest` (`ConfirmFirst`), Market на след. 1H `Open` после 4H подтверждения | 13-барный канал | `adaptive-4h-1d` (96ч) | `UnifiedVariantModelEngine.cs`, `ResearchRetest.cs` |

---

## 2. Контур 1 — Core 1H (`signal-journal.sqlite`)

Конфигурация: `signal-only.experimental-local.example.json`.

### 2.1. Original Donchian Flow (`DonchianFlowBreakout`, 1H)
Реализация: `src/TradingBot.Core/DonchianFlowSignalEvaluator.cs`.

- **Канал пробоя:** 55 предыдущих непрерывных закрытых баров (`ChannelBars = 55`). Триггер по умолчанию — `WickBreak` (`High > Upper55` для Long, `Low < Lower55` для Short). Одновременный пробой обеих сторон подавляется (`simultaneous-opposite-breakouts`).
- **Фильтр `LiquidityFlow`:**
  - `flow = Volume / max(|Close - Open|, BodyFloor)`, где `BodyFloor = 0.000001`.
  - Нормализация по среднему за 10 баров: `normalized = (flow / meanFlow10) * Close`.
  - Тренд: взвешенные скользящие `WMA(9) > WMA(34)` (Long) / `WMA(9) < WMA(34)` (Short).
- **Фильтр объёма:** `Volume > 1.5 * SMA20(Volume)` (включая сигнальный бар).
- **Защита волатильности (`DonchianVolatilityGuard`):**
  - Предбаровый `ATR14` (RMA, строго до сигнального бара).
  - Отсев whipsaw-свечи (`donchian-whipsaw-candle`): `TR >= 2.0 * ATR14` и `|Close - Open| / (High - Low) <= 0.25`.
  - Отсев дневного перегрева (`donchian-daily-atr-exhausted`): отклонение `Close` от `UTC day open` в направлении сигнала `> 1.25 * ATR14 * 4.898979` (для 1H; для 30m коэффициент `6.928203`).
- **Уровни:** `StopChannelBars = 13` (граница Donchian 13), `TargetChannelBars = 89` (граница Donchian 89).
- **Жизненный цикл (`scenarioPolicies`):** `expiry = 96h`, `rearm = new-anchor` (`donchian-flow-new-anchor-v1`), отмена при противоположном пробое (`cancelOnOppositeDirection = true`).
- **Сценарии выхода (`SignalOnlyExitScenarioProjector.cs`, `trendbot-bober-native-exit-set-v1`):**
  - `fixed-target` — фиксированный ориентир Donchian 89.
  - `reverse55` — выход при обратном пробое 55-барного канала.
  - `trailing21` — подтяжка стопа по противоположной границе Donchian 21.
  - `obv-di` (`BoberExitResearch.cs`) — `OBV(OHLC4)` пересекает `HMA(11/22/4)` в сторону против позиции при подтверждении `DI60` (`MinusDi60 > PlusDi60` для Long и зеркально для Short).
  - `pivot-supertrend` (`BoberExitResearch.cs`) — смена направления pivot `hl2` (окно 25 слева/справа, полосы `± 2.2 * ATR41`).
  - Альтернативы `FilledSignalExitModels`: `fixed-tp-1pct`, `fixed-tp-2pct`, `fixed-tp-3pct`, `fixed-tp-5pct`, `time-exit-48h`.

### 2.2. Original Compression (`VolatilityCompressionExpansion`, 1H)
Реализация: `src/TradingBot.Core/SignalResearchWaveEvaluator.cs`.

- **Ширина канала:** `2 * ATR14(RMA) / EMA20(Close)` (`price-context-v4`).
- **Сжатие и расширение:** ширина на предыдущем закрытом баре (`current - 1`) строго меньше минимума за `72` предшествующих бара (`compressionLookbackBars = 72`), а на текущем баре — расширение (`currentWidth > compressedWidth`).
- **Пробой бокса:** 12-барный бокс (`boxBreakoutBars = 12`); `Close > BoxHigh` (Long) или `Close < BoxLow` (Short).
- **HTF-фильтр:** обязательное совпадение с 4H-режимом (`requireHtfTrendAlignment = true`, `EMA9/21`, подтверждение `2` 4H бара, версия `price-context-v4`).
- **Уровни (`priceLevelsPolicy`):**
  - `minimumStopAtr = 2.0`, `wickBufferAtr = 0.1`.
  - Long: `SL = min(Close - 2.0 * ATR14, Low - 0.1 * ATR14)`. Short: `SL = max(Close + 2.0 * ATR14, High + 0.1 * ATR14)`.
  - `TP1 = 1R`, `TP2 = 2.5R`.

---

## 3. Контур 2 — Нативные 4H стратегии (`four_hour_streams`)

Реализация: `src/TradingBot.Backtesting/FourHourSignalEngine.cs`, агрегация полных 4H UTC-блоков — `ConfirmedBreakoutStrategy.AggregateFourHour` (пропуск дыр без интерполяции).

### 3.1. Prizrak (`Prizrak C134`, 4H)
Реализация: `src/TradingBot.Core/PrizrakResearch.C45.cs`, `src/TradingBot.Backtesting/PrizrakComparison.FourHour.cs`, `src/TradingBot.Backtesting/PrizrakCExecution.cs`.

- **Прогрев:** минимум 15 завершённых UTC-дней и более 55 закрытых 4H-баров.
- **Фильтры `C45FourHourFrames`:**
  - Дневной режим (`Daily`, правило 1).
  - Объём выше среднего за 20 предыдущих 4H-баров (`HighVolume`).
  - Асимметричный вход: `LongPass` — растущая `EMA34` и `Close > EMA34`; `ShortPass` — медвежья свеча `Close < Open`, `Close < EMA13` и закрытие в нижней трети диапазона (`3 * (Close - Low) <= High - Low`).
  - 4H trend-фильтр (правило 2) в 4H-исследовании не применяется.
- **Вход:** 1-часовой пассивный лимит `Close ∓ 0.25 * ATR` (консервативное округление к тику). Если `Open` следующего часа уже пробил лимит (`limit-marketable`) — `Rejected`; если за 1 час цена не коснулась лимита — `Expired`.
- **Стоп и сопровождение (`adaptive-4h-1d`, `AsymmetricExit = true`):**
  - Начальный стоп: 13-барный канальный стоп.
  - На каждом закрытии 4H-бара: при смене 1D-режима выход на следующем `Open` (`adaptive-regime-next-open`).
  - Подтяжка стопа (`PrizrakCExecution.Ratchet`): `bestClose ∓ (2.5 * ATR для Long / 1.5 * ATR для Short)` и дополнительно не хуже `PivotLow - 0.15 * ATR` (Long) / `PivotHigh + 0.15 * ATR` (Short), если пивот находится с правильной стороны от `Close`.
  - При пробое обновлённого стопа на закрытии 4H-бара — выход на следующем `Open` (`adaptive-trail-break-next-open`).
  - Максимальное удержание: `96` часов (`PrizrakComparison.MaximumHours`, `declared-time-exit-next-open`).

### 3.2. Retest (`ConfirmedBreakoutMode.Retest`, 4H)
Реализация: `src/TradingBot.Core/ConfirmedBreakoutStrategy.cs`.

- **Прогрев:** минимум 30 завершённых UTC-дней и 72 закрытых 4H-бара.
- **Логика сетапа:**
  1. Свежий пробой 20-барного 4H-канала в направлении дневного режима (`fresh = breakout == side && breakout != previousBreakout`).
  2. Ожидание ретеста уровня до `6` 4H-баров (`RetestBars = 6`).
  3. Касание уровня фиксирует триггер (экстремум бара ретеста) и окно подтверждения `3` 4H-бара (`ConfirmationBars = 3`).
  4. Подтверждение: `Close` за триггером при `HighVolume`.
  5. Отмена при смене режима, возврате закрытием за уровень или касании исходного 13-барного стопа.
- **Вход и сопровождение:** аналогично `Prizrak C134` — 1H пассивный лимит `Close ∓ 0.25 * ATR`, 13-барный `InitialStop`, `adaptive-4h-1d` (`96h`).

---

## 4. Контур 3 — Модельные варианты (`unified_variant_trades`)

Реализация: `src/TradingBot.Backtesting/UnifiedVariantModelEngine.cs`.

### 4.1. Donchian 1H (3 варианта, `ResearchDonchian.cs`)
Базовое событие: пробой 55-барного 1H-канала (`ResearchDonchian.Lookback = 55`). Двусторонние outside-бары (`ev.IsOutsideBar`) исключаются.

1. **`accepted-close-breakout`:**
   - Тень и `Close` вышли за границу Donchian 55 (`DonchianBreakoutKind.Accepted`).
   - Вход Market на следующем 1H `Open`; `InitialStop` — граница Donchian 13.
   - Выход: `trailing21` (подтяжка по Donchian 21 на закрытии бара, макс. `96h`).
2. **`accepted-close-breakout-v2-core-be1.5` *(промоутнута в LIVE)*:**
   - Включается по умолчанию; аварийное отключение через переменную окружения `TRADINGBOT_DISABLE_ACCEPTED_BREAKOUT_V2`.
   - Те же вход и `InitialStop`, плюс каузальный **4H HTF-фильтр** `EMA9/21` (`PriceContextFeatureCalculator.BranchRecoveryAlgorithmVersion` = `price-context-v4`, подтверждение 2 бара, свежесть `< 4h`): Long только при `Bull`, Short только при `Bear`.
   - Выход `be1.5pct-trailing21`: при достижении `MFE >= 1.5%` на закрытии бара стоп каузально переносится в безубыток с буфером расходов `entry * (1 ± 0.16%)` (действует со следующего бара), далее сопровождение `trailing21` (макс. `96h`).
3. **`failed-breakout-reversal-candidate`:**
   - Тень пробила Donchian 55, но `Close` вернулся внутрь канала (`FailedBreakoutReversalSide`).
   - Контртрендовый Market-вход на следующем 1H `Open`.
   - `InitialStop` = экстремум пробойной свечи ± `1 tick` (выше `High` для Short, ниже `Low` для Long).
   - `Target` = середина 55-барного канала `(Level + OppositeLevel) / 2`.
   - Выход: `fixed-target` (макс. `96h`).

### 4.2. Compression 1H (3 варианта, `ResearchCompression.cs`)
Минимум `94` закрытых 1H-бара, `LookbackBars = 72`, `BoxBars = 12`, `HtfFilter = AlignedOrNeutral`.
- `fixed-box-breakout` — прямой пробой 12-барного бокса (`WaitBars = 3`, `RetestBars = 6`).
- `fixed-box-first-retest` — первый ретест границы бокса (`WaitBars = 3`, `RetestBars = 6`).
- `fixed-box-price-volume-retest` — ретест границы бокса с объёмом (`VolumeMultiplier = 1.0` к SMA20).

Общее исполнение: Market на следующем 1H `Open`, `InitialStop = min/max(Close ∓ 2*ATR14, Extreme ∓ 0.1*ATR14)`, выход `trailing21` (макс. `96h`).

> **Техническое замечание по коду:** `UnifiedVariantModelEngine.CompressionContext` использует `PriceContextFeatureCalculator.CurrentAlgorithmVersion` (`price-context-v2`), тогда как Core 1H `Original Compression` и `accepted-close-breakout-v2-core-be1.5` используют `price-context-v4` (`BranchRecoveryAlgorithmVersion`). При сравнении версий Compression это различие необходимо учитывать явно.

### 4.3. Prizrak 4H (3 варианта, `ResearchPrizrak.cs`)
Те же данные 4H/1D (`daily.Count >= 15`, `four.Length > 55`). Если на одном баре совпадают оба возврата, они объединяются в одну запись:
- `confirmed-level-retest` — возврат к уровню пробоя.
- `confirmed-ema34-pullback` — откат к `EMA34`.
- `confirmed-level-and-ema34` — одновременный возврат к уровню и `EMA34`.

Вход: 1H пассивный лимит (`Close ∓ 0.25 * ATR`), `InitialStop` — 13-барный канал, сопровождение `adaptive-4h-1d` (`96h`).

### 4.4. Retest 4H (2 варианта, `ResearchRetest.cs`)
Режим `RetestReplacement.ConfirmFirst` (`daily.Count >= 30`):
- `Confirm First / Limit` — 1H пассивный лимит (`order.Price`), `adaptive-4h-1d` (`96h`).
- `Confirm First / Market Confirmation` — Market-вход на следующем 1H `Open` после 4H подтверждения, `adaptive-4h-1d` (`96h`).

---

## 5. Альтернативные выходы, учёт расходов и политика `Ambiguous`

### Альтернативы `FilledSignalExitModels` (`filled-signal-exits-v1`)
Для каждой вошедшей позиции дополнительно рассчитываются 5 альтернативных сценариев выхода (`four_hour_exit_alternatives`):
- `fixed-tp-1pct`, `fixed-tp-2pct`, `fixed-tp-3pct`, `fixed-tp-5pct` (удержание до `96h`, округление TP в сторону полного достижения заявленного процента);
- `time-exit-48h` (выход на первом доступном `Open` после `48h`, но при приоритете стопа).

Это **варианты сопровождения одной и той же сделки** — их нельзя суммировать как отдельные позиции.

### Политика `Ambiguous` и занятость инструмента (`occupiedUntil`)
- Если внутри одной 1H-свечи одновременно задеты `Initial/Current SL` и `TP`, исход фиксируется как **`Ambiguous`** (`same-bar-stop-and-target`) **без фиктивной цены выхода и без фиктивного PnL**.
- Занятость варианта по инструменту (`occupiedUntil`) при `Ambiguous` устанавливается до `CloseTime` этой терминальной свечи, исключая бесконечную блокировку инструмента (регрессионные тесты в `tests/TradingBot.Replay.Tests/AmbiguousOccupancyRegressionTests.cs`).

### Модель расходов (`four-hour-passive-v1`)
- Комиссии: Maker `2 bps`, Taker `5 bps` (`FourHourSignalEngine.GetCosts`).
- На выходе добавляются переменный полуспред и проскальзывание по каузальному ATR предыдущего закрытого часа (`VariableExecutionRatesFor`).
- Все цены стопов, тейков и лимитов округляются консервативно к тику инструмента (`FourHourSignalEngine.FiltersFor`).
