# PRIZRAK_C134 | ENG-001 baseline manifest v1

Статус: PARTIAL. Снимок рабочего дерева на HEAD 6f0f2066784d0046807fb99692ca9077f683bba8. HEAD не идентифицирует незакоммиченные байты. Перечень целевой, не полное замыкание сборки; см. [ENG001_BUILD_INPUTS](../ENG001_BUILD_INPUTS.md).

## Исходники и синтетические тесты текущего checkout

|Роль|Путь|SHA-256|
|---|---|---|
|source|[src/TradingBot.Core/PrizrakResearch.C45.cs](../../../src/TradingBot.Core/PrizrakResearch.C45.cs)|DAD3468A2B6404CE0D9407EEEDEDB02ED49FEA016320ED70CBAA50E7CE83DD4B|
|source|[src/TradingBot.Backtesting/FourHourSignalEngine.cs](../../../src/TradingBot.Backtesting/FourHourSignalEngine.cs)|6881DA9D981E7A184FDE5EEA68F7CABEA0EE788A2A342FF913DC3C5C1D653449|
|source|[src/TradingBot.App/ConfirmedBreakoutObserver.cs](../../../src/TradingBot.App/ConfirmedBreakoutObserver.cs)|A6F8B19AADDD687508F01E965E2780E9B981CC8EAA6ACFC2ACDC5EE3B8EE29CD|
|source|[src/TradingBot.App/ConfirmedBreakoutObserver.Source.cs](../../../src/TradingBot.App/ConfirmedBreakoutObserver.Source.cs)|7A6E01B2D3435AAB07D49F150565092CB2D3E39A26D08559E0C39000F3546BF6|
|fixture|[tests/TradingBot.Core.Tests/PrizrakC45Tests.cs](../../../tests/TradingBot.Core.Tests/PrizrakC45Tests.cs)|DF8E28CED1E1ADFB8A98C1C18BF85C1380019F00B4DB0AD64FF4109F128F0FB3|
|fixture|[tests/TradingBot.Replay.Tests/PrizrakC45Tests.cs](../../../tests/TradingBot.Replay.Tests/PrizrakC45Tests.cs)|F1979D89ED719DD3092AF5745E4614787DD59CF3D9082B0732F9CCAFDE511F58|

## Независимый deployed-эталон 4H

Источник: [срез версий](../../audit/TRENDBOT_PHASE0_CHECKPOINT_2026-12-17.md), [версионная сверка](../ENG001_VERSIONED_GOLDEN.md). Не запускался и не пересобирался.

App / Core / Backtesting DLL, SHA-256:
- 1992DDDB6815610BBC7EC32AB9B17BFD6A1732AB743C62569BD1884D040DA319
- 4D7468965FCC046A0F6DF6D63A4D141546196071DA07BF19D1291562ACC17AA9
- A6A8C7FA3E7FF1A802D82558577D6CAD19624D4F491962DE02246EB89E8C23F4

16.12.2026 UTC, решения по 20:00 включительно: 4 History Short, 3 истекли и 1 закрыт. Контроль сохранённых результатов (1H: long / short; 4H: список семейства): 7609e892b3696fe36e4b98a1ee08d0d20d6ecc7a4406ba3a39e610fc7f6d1c8b. Канонизация в протоколе сверки.

Attribution: Unknown. Идентифицированы DLL наблюдавшегося процесса, не lineage каждого решения/входа. Не доказано совпадение исходников с deployed DLL; не переатрибутировать legacy REST или результат восстановления как Live. Отпечаток сохранённого вывода не является replay parity.

Следующие обязательные фикстуры: Отдельные проверки направления, формирования C45, канонического закрытия, подтверждения/истечения, восстановления. Список не свидетельствует о запуске или PASS.
