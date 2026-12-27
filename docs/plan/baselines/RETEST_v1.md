# RETEST | ENG-001 baseline manifest v1

Статус: PARTIAL. Снимок рабочего дерева на HEAD 6f0f2066784d0046807fb99692ca9077f683bba8. HEAD не идентифицирует незакоммиченные байты. Перечень целевой, не полное замыкание сборки; см. [ENG001_BUILD_INPUTS](../ENG001_BUILD_INPUTS.md).

## Исходники и синтетические тесты текущего checkout

|Роль|Путь|SHA-256|
|---|---|---|
|source|[src/TradingBot.Core/ConfirmedBreakoutStrategy.cs](../../../src/TradingBot.Core/ConfirmedBreakoutStrategy.cs)|7CAF656EAC2A5179BC67A29A58DB81846A6AE43B38531B968DEE009A973CA348|
|source|[src/TradingBot.Backtesting/FourHourSignalEngine.cs](../../../src/TradingBot.Backtesting/FourHourSignalEngine.cs)|6881DA9D981E7A184FDE5EEA68F7CABEA0EE788A2A342FF913DC3C5C1D653449|
|source|[src/TradingBot.App/ConfirmedBreakoutObserver.cs](../../../src/TradingBot.App/ConfirmedBreakoutObserver.cs)|A6F8B19AADDD687508F01E965E2780E9B981CC8EAA6ACFC2ACDC5EE3B8EE29CD|
|source|[src/TradingBot.App/ConfirmedBreakoutObserver.Source.cs](../../../src/TradingBot.App/ConfirmedBreakoutObserver.Source.cs)|7A6E01B2D3435AAB07D49F150565092CB2D3E39A26D08559E0C39000F3546BF6|
|fixture|[tests/TradingBot.Core.Tests/ConfirmedBreakoutTests.cs](../../../tests/TradingBot.Core.Tests/ConfirmedBreakoutTests.cs)|3856B5EC5DA0B34A5DD72EF5E7C819F1A54C894257460BC769CB74EB3CAA318E|
|fixture|[tests/TradingBot.IntegrationTests/ConfirmedBreakoutObserverTests.cs](../../../tests/TradingBot.IntegrationTests/ConfirmedBreakoutObserverTests.cs)|E5BE0CE41363CA22DF90DF44E95E884D5E4889CAA1D284F381E6DDDA50277C0B|

## Независимый deployed-эталон 4H

Источник: [срез версий](../../audit/TRENDBOT_PHASE0_CHECKPOINT_2026-12-17.md), [версионная сверка](../ENG001_VERSIONED_GOLDEN.md). Не запускался и не пересобирался.

App / Core / Backtesting DLL, SHA-256:
- 1992DDDB6815610BBC7EC32AB9B17BFD6A1732AB743C62569BD1884D040DA319
- 4D7468965FCC046A0F6DF6D63A4D141546196071DA07BF19D1291562ACC17AA9
- A6A8C7FA3E7FF1A802D82558577D6CAD19624D4F491962DE02246EB89E8C23F4

16.12.2026 UTC, решения по 20:00 включительно: 2 History Short, 1 активен и 1 закрыт. Контроль сохранённых результатов (1H: long / short; 4H: список семейства): d5553e6e518218eaba5ea675c402397713ff5db2be355a1aa94ecc2276bd898d. Канонизация в протоколе сверки.

Attribution: Unknown. Идентифицированы DLL наблюдавшегося процесса, не lineage каждого решения/входа. Не доказано совпадение исходников с deployed DLL; не переатрибутировать legacy REST или результат восстановления как Live. Отпечаток сохранённого вывода не является replay parity.

Следующие обязательные фикстуры: Подтверждение SHORT, запрет LONG для текущей спецификации, отмена/замена/истечение, рестарт. Список не свидетельствует о запуске или PASS.
