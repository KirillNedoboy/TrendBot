# Bober XM v2.0 — source audit и ограниченные research features

Источник пользователя: `Bober.txt`; [страница автора](https://ru.tradingview.com/script/D2W19Otx-Bober-XM-v2-0/). Текущая online-ревизия не сверялась с редактором TradingView. Полная стратегия, webhook, sizing, leverage, account equity, order management и оригинальная MTF-инфраструктура не переносятся.

## Provenance и лицензия

| Представление | Байты | Строки | SHA-256 |
|---|---:|---:|---|
| Фактический неизменённый `Bober.txt`, CRLF, без BOM | 80485 | 1179 | `24b57c039e6c92f1dc5a35d6e525475b5c44e57003b47b48b384cb9eefb94e54` |
| Только CRLF→LF, в памяти | 79307 | 1179 | `170c026c2340e63ed75ce4f16c3cf78d8fea57217f35f9c7ed12c0544f00a7e9` |

Таким образом установлена конкретная причина расхождения с хешем задания. Это не утверждение о текущей online-версии. Оригинал не перезаписывался и не включается в новый research-коммит.

Заголовок строк 3–6: Cryptobeat / buble_lab, MPL 2.0. Строки 676–678 отдельно сохраняют attribution QuantumResearch для KEMAD. [MPL 2.0](https://www.mozilla.org/MPL/2.0/) требует учитывать source-availability и notice obligations соответствующих covered files при распространении; лицензия Pine не лицензирует биржевые данные. Новые файлы с Bober-derived формулами отделены от существующих runtime-компонентов; стратегия не копируется целиком. Права на коммерческое применение данных не выводятся из source-license.

## Подтверждённые свойства и дефекты

| Область | Проверяемый вывод | Pine |
|---|---|---|
| Kalman Order | Все N состояний и covariance одинаково инициализированы и получают одинаковый независимый update; используется только индекс 0. Order=6 не является каскадом шести фильтров | 680–707 |
| Название SMA | `kemadSmaPeriod` фактически передаётся в `ta.ema` | 150, 711 |
| Hysteresis | Строго выше upper → bullish, строго ниже lower → bearish, внутри сохраняется прошлое направление. Это не классификатор Range/Compression/Transition | 717–733 |
| Q/R | Постоянные Q/R дают детерминированный covariance/gain; нет измеряемого volatility-dependent noise model. Input не ограничивает Q/R положительными значениями | 146–147, 695–705 |
| MLMA | Kernel matrices и pseudoinverse рассчитываются только в `barstate.isfirst`; коэффициенты фиксированы в пределах запуска, не обучаются на новых ценах | 434–477 |
| Recency multiplier | Индекс 0 использует старое наблюдение, но получает множитель 1.46875; новое получает 1. Это противоречит комментарию о recency, но не означает больший итоговый kernel weight у старого наблюдения | 494–497, 524–527 |
| Forecast error | Коррекция сравнивает прошлый source и прошлый output, а не matured прогноз горизонта 3; channel MAE использует текущий source−output | 501–510, 531–540 |
| LONG/SHORT | Разные price-source и MA policies; нельзя считать их одной симметричной формулой | 68–98 |
| MTF | Derived sources читаются до обновления `var` caches; `request.security` без closed-HTF offset не гарантирует неизменность realtime HTF. Сглаживание/pivot counts выполняются на chart bars, а ATR/volume/DMI остаются chart-native | 262–370, 574–575, 604–622, 711–714 |
| Pivot | HL2-пивот подтверждается после правого окна 25. Центр обновляется `(2*old+pivot)/3`; направление использует предыдущие bands. Оригинальный bullish fallback существует до готовности пивотов | 574–593 |
| OBV | `cum(sign(change(OHLC4))*volume)`, HMA22. OHLCV proxy, не CVD и не aggressor imbalance | 244–253, 604–622 |
| ADX exit | ADX35 объявлен, но exit проверяет только crossover и строгое DI dominance. ADX-strength threshold не участвует | 251, 799–800 |

Два аналитических задания выполнялись на дешёвом tier `smol`, без записи файлов/сети. Их выводы сверялись с Pine. Не приняты неподтверждённые утверждения о смене Pine inputs без перезапуска и о 25 **HTF** барах в ошибочной MTF-схеме: там rolling-периоды относятся к chart evaluations.

## Независимая математика

`tools/analyze-stage-three-development.py` решает регуляризованную 16×16 систему без matrix/ML зависимостей. Для положительно определённой матрицы обратная совпадает с pseudoinverse с учётом численной точности. Проверяемый допуск коэффициентов задания — `1e-6`; это прямые dot-product weights, не полный impulse response с mean и рекурсивной коррекцией.

- Steady-state gain: `0.11368974403808214`.
- Эквивалентный span Kalman: `16.591736325222694`.
- Низкочастотная задержка Kalman + EMA14: `14.295868162611347` бара.
- Lag-matched span: `29.591736325222694`; контроль EMA30 объявлен заранее, не выбран по OOS.
- MTR — новая независимая гипотеза TrendBot: median **True Range**, не median High−Low. Чётное окно — среднее центральной пары. Аномальность `TR/current prior-window MTR` не включает текущую свечу в знаменатель. Inclusive MTR отдельно используется для канала.
- Контракт `bober-shadow-native-features-v2`: первый TR после начала/gap — Unknown без PreviousClose; он не попадает в MTR. MTR(N) готов после N известных TR (N+1 contiguous native bars). ATR-control сохраняет исходную first-bar High−Low seed convention, не подменяющую пропущенный TR новой MTR-гипотезы.

## Карта существующих компонентов

| Existing contract | Использование / граница |
|---|---|
| `RollingIndicatorMath` | Переиспользован точный TR kernel без смены порядка decimal operations baseline |
| `PriceContextFeatureCalculator`, `MarketStructureEvidence` | Причинные подтверждённые структурные пивоты для отдельного Pivot-control |
| `MarketRegimeProjector`, `MarketRegimeSnapshot` | Остаются прежними; A-control — ранее сохранённый causal regime на том же opportunity cut |
| `SignalResearchStrategyEvaluator`, `SignalResearchWaveEvaluator` | Не изменяются, не получают обязательный KEMAD veto |
| `SignalFrozenStudyReader` | Только исходные checksum-bound frozen native bars; offline HTTP handler запрещает сеть |
| `SignalValidationAnalysis` | Те же modeled price-equivalent расходы; Base/Elevated/Stress отдельно от actual net |
| `SignalHoldingOutcomeObserver` | Дополнен generic saved-causal reversal, сохраняя immediate-next-open, initial stop, gaps/censoring и прежние exit policies |
| `ModeledEconomicReplay` | Существующая finite-allocation модель сохранена; overlapping per-signal returns не суммируются в equity |
| SQLite journals/outbox/statistics | Не заменяются; research не публикуется и не создаёт parallel journal |

## Состояния и причинность

`BoberResearchAccumulator`: per instrument/native TF → warmup → ready/neutral/bullish/bearish; exact duplicate возвращает прежний point; late/conflicting/foreign/future input отвергается. Gap сбрасывает рекурсивные признаки и заново прогревает окна; пропуск не равен нулевому TR. Snapshot копирует bounded windows и скалярный Kalman state; восстановление не зависит от текущих часов. Батч использует тот же incremental update.

Pivot/OBV offline series восстанавливаются повторным deterministic replay исходного frozen seed; не заявлен live checkpoint/storage для этих экспериментальных признаков. Pivot extreme time и confirmation availability различаются. Structural control использует существующие confirmed pivot contracts.

Исследовательская OBV HMA имеет явные integer windows `11/22/4`. Точное округление закрытого builtin `ta.hma(22)` и plateau tie parity `ta.pivothigh/low` **не сертифицированы**. Равные HL2 extrema отмечаются; применяется strict-extrema research convention. Это независимо версионированная математическая модель, не заявленная побайтная Pine parity. Не маскировать эти различия как verified original strategy.

Каждый reversal ссылается на сохранённый source event, availability и stable sequence. Выход возможен не раньше следующего native open после availability. Initial protection остаётся активной до него. Нет возможности изменить прежний опубликованный сигнал, исполнить ордер или получить торговое разрешение.

## Предварительно ограниченный эксперимент

Пять инструментов, 15m/30m/1h, семь **уже просмотренных** окон, максимум 105 cells. B–G: EMA14 / Kalman+EMA14 / EMA30 × ATR8 / MTR8; одинаковая асимметрия 2.0/2.7. A — существующий saved MarketRegime на common opportunity cuts. Нет parameter grid, width matching по просмотренному результату или composite score.

Exit experiments: Donchian 30m/1h, те же entry cuts/initial SL/cost assumptions; OBV, OBV+DI, HL2 Pivot, structural Pivot, KEMAD reversal. Все пять прежних exits остаются контролями. Agreement, excluded/Unknown opportunities и отрицательные результаты сохраняются. Whipsaw proxy — обратное переключение за ≤3 native bars; это не доказанный false-positive benchmark. Transition delay без независимой разметки остаётся INCONCLUSIVE, а не вымышленным числом.

Budget: 180 s, 1.5 GiB process working set, 64 MiB output; bounded offline process, не live-capacity evidence. Превышение оставляет неполный output без successful `result.json`. Freeze/engine hashes и реальные результаты находятся в `artifacts/signal-stage-three-completion/`; исследование заканчивается этим объявленным набором, без автоматического расширения удачных вариантов.

## Решение

MTR, scalar Kalman/KEMAD и причинные exit features изолированы как research/shadow. MLMA production, полный Bober, новые TF-профили, новое regime engine, автоматическая торговля и promotion не входят в изменение. Математическая корректность не подтверждает statistical edge. При ограниченном историческом/PIT покрытии итоговая экономическая оценка — INCONCLUSIVE; существующие baseline не заменяются.
