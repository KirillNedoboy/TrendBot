# TrendBot — доступ к рыночным данным и локальный BTC smoke

Проверено 2026-12-02 на локальном Windows 10 x64, база `eafc0dda402f4b9757b2e23fd04bd847e0603572`. **Binance REST/WS в текущем окружении доступны; штатный .NET 10 Signal-only smoke завершён успешно.** Точная причина прежнего 451 не установлена. T009 и весь Stage 3 не приняты.

## 1. Полная регрессия

Выполнены `dotnet restore TradingBot.slnx --locked-mode`, `dotnet build TradingBot.slnx -c Release --no-restore --warnaserror`, полный **нефильтрованный** `dotnet test TradingBot.slnx -c Release --no-build --no-restore`: **1402/1402 PASS, failed=0, skipped=0**. Python regression — **4/4 PASS**. Сборка: warnings=0, errors=0. Регрессий, требующих исправления исходников, не обнаружено.

Проверялось актуальное рабочее дерево с сохранёнными прежними пользовательскими изменениями, включая untracked LimitedLive-файлы; это не изолированный pristine checkout HEAD и не авторство этих файлов. Runtime, адаптеры, стратегии и параметры индикаторов не менялись. Stage 1–3/Bober исследования не повторялись. Прежние ошибки полного форматирования вне задачи не исправлялись; новая проверка всего дерева на форматирование не выполнялась.

Evidence: `regression-checks.json`, `locked-restore.log`, `release-build.log`, `full-regression.log`, `python-regression.log` в `artifacts/market-data-access-eafc0dd-v1/`.

## 2. HTTP 451 и фактическая доступность

Все connectivity-запросы выполнены из того же локального Windows-host, где предполагается запуск TrendBot, не через browser/web-reader и не на VPS. Системная маршрутизация оставлена штатной; отсутствие промежуточного узла или системного proxy не утверждается. Proxy/DNS/региональные hosts/адаптеры не изменялись, повторных попыток при правовом отказе не было.

| Проверка, 2026-12-02 11:47 UTC | Факт |
|---|---|
| `https://fapi.binance.com/fapi/v1/time` | HTTP 200, server time получен |
| `https://fapi.binance.com/fapi/v1/exchangeInfo` | HTTP 200; затем штатный runtime проверил полный metadata snapshot и допустимость BTCUSDT |
| `https://fapi.binance.com/fapi/v1/klines?symbol=BTCUSDT&interval=15m&limit=2` | HTTP 200, реальные native klines |
| `wss://fstream.binance.com/market/ws` | HTTP 101, subscription acknowledgment и BTC kline update; open update не считался закрытием |
| Штатный .NET 10 bounded-run, 11:49:59–12:00:00 UTC | REST warmup, настоящий WS close обоих TF, аналитика и causal replay — PASS |

Диагностический PowerShell probe работал на .NET 11; собственно TrendBot smoke — на pinned .NET 10. Успех probe не подменяет успешный запуск приложения.

Старый `shadow/metadata-status.json` сохраняет HTTP 451, но не response body/headers. Старый CLI лог содержит только `BinanceApiException`, без HTTP status конкретного исключения. Поэтому нельзя достоверно приписать прежний отказ определённой стране, ISP, Binance edge, proxy либо кэшу. По [RFC 7725](https://www.rfc-editor.org/rfc/rfc7725) 451 означает правовой отказ, который может выдать origin или посредник; один код не определяет блокирующую сторону. **В текущем окружении отказ не воспроизводится; постоянная доступность не гарантируется.** Исправлять клиент или добавлять ключи по этим данным оснований нет.

Evidence: `public-connectivity.json`, `environment.json`, `http451-diagnosis.json`; прежние failure receipts сохранены без изменения.

## 3. Бесплатная история и условия

[Официальный Binance public-data catalogue](https://github.com/binance/binance-public-data) описывает бесплатные daily/monthly USD-M archives, native klines, aggregate trades и `.CHECKSUM`; архивы могут исправляться, поэтому исходный ZIP/hash/receipt нужно сохранять. Технически сейчас наблюдалась **недавняя REST-история** для прогрева, а не весь многолетний Vision range.

[Vision Dataset Terms v1.0, 2026-08-26](https://raw.githubusercontent.com/binance/binance-public-data/master/TERMS_AND_CONDITIONS.md):

- §2.3 — доступ free of charge; §3.1 — CC BY-NC-SA 4.0, с attribution и условиями распространения производных работ.
- §4.1 прямо включает purely personal non-production historical backtesting. Пользователь подтвердил личное некоммерческое назначение, но это не снимает остальные условия и не разрешает live proprietary execution (§4.2).
- **§1.4 считает даже attempted access согласием с Vision terms и incorporated Binance Terms of Use.** Поэтому новые ZIP, checksums, dataset listings и HEAD-запросы не выполнялись. Условия от имени пользователя не принимались.
- [Incorporated Terms of Use](https://www.binance.com/en/about-legal/terms) не удалось прочитать содержательно: reader вернул оболочку страницы. Их применимость/eligibility пользователь должен проверить самостоятельно; юридическая пригодность нового доступа не объявляется установленной.

Следовательно, доступность всего архива из этого host **NOT VERIFIED**, а не «заблокирован» или «доступен»: сетевой dataset probe несовместим с запретом принимать новые условия при известном §1.4. Бесплатность и MIT source-code licence не заменяют dataset rights.

### Bybit как резерв

Условие «если Binance недоступен» сейчас не наступило. Проверена только официальная документация: [REST klines](https://bybit-exchange.github.io/docs/v5/market/kline), [public WS](https://bybit-exchange.github.io/docs/v5/ws/connect), [historical trades/catalogue](https://bybit-exchange.github.io/docs/v5/market/recent-trade). Доступность Bybit API из host **не проверялась**, данные не загружались, адаптеры не переписывались.

Bybit linear имеет native `15/30/60/240` klines, до 1000 строк на страницу, обратный порядок start time; незакрытая свеча содержит последнюю цену, а не окончательный close. Публичный WS не требует authentication. Historical catalogue не доказывает непрерывное покрытие всех дат/инструментов. [Текущая API terms page](https://www.bybit.com/en/legal/service-specific-terms/API-Terms) вернула заголовок без текста условий — права нового использования не подтверждены. Bybit — отдельная venue и отдельный будущий study; его данные нельзя подставить в Binance T009.

## 4. Локальный Signal-only smoke

До запуска заморожены отдельный свежий envelope, 72-hour history start, профиль и пять engine assembly hashes. Использован существующий baseline 15m/1h, без новых индикаторов, стратегий, конфигурации активного сервиса или Telegram. Smoke-цель заранее объявлена как 1 закрытие setup + 1 закрытие context; это не ослабление прежней полной shadow-приёмки.

| Наблюдение | Результат |
|---|---|
| Процесс / закрытие | 2026-12-02 11:49:59–12:00:00 UTC; exit 0 |
| REST warmup | 291 native 15m + 72 native 1h, по одной странице |
| Prospective WS closes | 1/1 setup и 1/1 context; общее закрытие 12:00 UTC |
| Итоговый ledger | 365 receipts; 292 setup + 73 context bars |
| Аналитика | Channel/ATR, LocalTrend, HTF и четыре directional setup evaluations рассчитаны; readiness reasons пусты |
| Сетапы | Boundary Rejection LONG/SHORT и Center Retest LONG/SHORT: `NoSetup` |
| Журнал | 0 signals, 1 `no-confirmed-setup` diagnostic, 0 outcomes, 0 output receipts |
| Восстановление | Штатный independent journal replay совпал; дополнительный read-only экспорт одного causal feature snapshot прошёл без сети и без изменения ledger |
| Ресурсы capture | Максимальный sampled working set 97.65625 MiB, sampling 5 s; итоговые файлы run 2,838,438 bytes. Это не непрерывный peak/RX benchmark |

Полный аналитический snapshot сохранён в `saved-feature-evidence/feature-cut-365.json`, компактный — в `saved-feature-evidence/compact.json`. Optional VWAP/POC остаются `UnknownConfiguration`, без добавления настроек и без фиктивных нулей; их диагностические причины сохранены. Отсутствие setup не является отказом feed и не доказывает качество стратегии.

Live restart/reconnect/failure drills в этом коротком run не проводились; replay не выдаётся за эти drills. Нет 5/25-symbol capacity, 30-day reliability, qualified publication или статистического подтверждения. Новая current-market выборка — только smoke/development, не untouched OOS.

## 5. Конкретный путь истории для T009

Предпочтение: **та же Binance USD-M venue**, без переписывания адаптера. После самостоятельной проверки/принятия условий пользователем и отдельного разрешения bounded acquisition:

1. Один уже development-contaminated archive: BTCUSDT, 1h, март 2024. Использовать существующий `BinanceArchiveKlines`: официальный monthly ZIP + checksum, пределы 16 MiB compressed / 32 MiB decompressed, finite deadline 30 s. Сначала измерить реальные bytes/rows/coverage; при отказе не менять host или маршрут. Если уже имеется verified receipt, использовать cache, не перезаписывать его.
2. Далее — пять символов BTC/ETH/SOL/BNB/XRP, native 15m/30m/1h/4h, сначала один development-месяц, затем отдельно утверждённые непрерывные 12–24 месяца. Не выбирать месяцы по доходности. До расширения объявить общий download/storage/time budget.
3. Конкретный **кандидатный**, не утверждённый calendar: 2024 development; 2025 H1 validation, 2025 H2 walk-forward; 2026-01-01–2026-11-01 confirmation. Полный inventory: 34 месяца × 5 symbols × 4 TF = **680 ZIP + 680 checksums**, номинально **900450 rows**, плюс отдельный frozen warmup. Это расчёт, не установленная доступность/размер файлов.
4. **До любого нового held-out input** — prior-access/exclusion audit и утверждённый immutable protocol: primary registry, costs/estimands, seeds, guards/purge/embargo, multiplicity, precision и максимальный срок. 2025/2026 не сертифицированы untouched; ранее просмотренные данные навсегда development. В этой задаче эти периоды не открывались.
5. Проверить gaps, revised archives, listing/tick metadata и режимное покрытие. Для требующих их версий отдельно установить same-venue trades/funding/OI/book coverage. OHLCV не восстанавливает исторические spread/queue/receipt latency/actual fills/account PnL. Недоступные параметры остаются Unknown.

Этот путь даёт проверяемый способ собрать кандидатную выборку, но **не гарантирует её достаточную точность или положительный edge**. Уже предложенные floors 200 opportunities / 30 blocks не заменяют CI precision ≤0.10 п.п.; 12–24 месяца могут оказаться недостаточными. Правила INCONCLUSIVE и любого расширения фиксируются до просмотра, не «до прибыли». Account/fill/venue requirements полного T009 не закрываются одной загрузкой свечей.

## 6. Оставшиеся решения и границы

- Пользователь самостоятельно рассматривает точные source terms/eligibility и сообщает, какие условия уже приняты; агент новых соглашений не принимает.
- Разрешить конкретный bounded development download и общий budget после pilot. Личное некоммерческое назначение уже уточнено, повторно выбирать его не требуется.
- Утвердить отдельный confirmation protocol и разрешённые intervals только после contamination audit, до первого просмотра. До этого T009/T014 и P15-M06-T008 остаются BLOCKED.
- P15-M06-T009: текущая полная регрессия и короткий native pipeline подтверждены; long-shadow, actual drills, scale, qualified policies и прежние unrelated format failures остаются открытыми.

Desktop UI, Bybit Demo, execution, активные сервисы/VPS/Telegram, remote Git и существующие пользовательские файлы не изменялись. Постоянный процесс не установлен. Персональный локальный аналитический терминал учтён как будущее направление, не начат.

Все новые machine-readable receipts — `artifacts/market-data-access-eafc0dd-v1/`: `smoke-predeclaration.json`, `btc-envelope.json`, `btc-run/run.jsonl`, `smoke-summary.json`, `saved-feature-evidence/`, `local-journal-render.json`, `history-acquisition-proposal.json`, `verification.json`. В Git включаются только этот отчёт и собственные строки HANDOFF/TASKS; market data и binaries не коммитятся.
