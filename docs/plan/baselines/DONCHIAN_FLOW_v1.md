# DONCHIAN_FLOW | ENG-001 baseline manifest v1

Статус: PARTIAL. Снимок рабочего дерева на HEAD 6f0f2066784d0046807fb99692ca9077f683bba8. HEAD не идентифицирует незакоммиченные байты. Перечень целевой, не полное замыкание сборки; см. [ENG001_BUILD_INPUTS](../ENG001_BUILD_INPUTS.md).

## Исходники и синтетические тесты текущего checkout

|Роль|Путь|SHA-256|
|---|---|---|
|source|[src/TradingBot.Core/DonchianFlowSignalEvaluator.cs](../../../src/TradingBot.Core/DonchianFlowSignalEvaluator.cs)|8B621D78EC6A9B15137E3C712CCA35C6424ABB38E626D71228F69033020A3B49|
|source|[src/TradingBot.Core/SignalScenarioProjectionEngine.cs](../../../src/TradingBot.Core/SignalScenarioProjectionEngine.cs)|6530D1C017C656F9A489E41E350519DD8192BF9E5E054797E01512465329A781|
|source|[src/TradingBot.App/SignalOnlyCommand.cs](../../../src/TradingBot.App/SignalOnlyCommand.cs)|B30DD4BC90008F9130896542E7946D3A9CC73952B32E1D3DD9A8C1CE75EB0C49|
|source|[src/TradingBot.App/NativePublicKlineFeed.cs](../../../src/TradingBot.App/NativePublicKlineFeed.cs)|5063AFBFD13EF6321F20DA1A3B2B34391AC89FFE262318CD497BA27D8F7CE064|
|fixture|[tests/TradingBot.Core.Tests/DonchianFlowSignalEvaluatorTests.cs](../../../tests/TradingBot.Core.Tests/DonchianFlowSignalEvaluatorTests.cs)|10A21136E4D0BA3080016D68CB7B5B5EF4E033010D28B722F6120A654EF64A98|
|fixture|[tests/TradingBot.IntegrationTests/DonchianRearmTests.cs](../../../tests/TradingBot.IntegrationTests/DonchianRearmTests.cs)|77FCDF872F78CE379A2328872D8B185A4493C6450F8BE5AD3A9141C2A5B58B15|

## Независимый deployed-эталон 1H

Источник: [срез версий](../../audit/TRENDBOT_PHASE0_CHECKPOINT_2026-12-17.md), [версионная сверка](../ENG001_VERSIONED_GOLDEN.md). Не запускался и не пересобирался.

App / Core / Backtesting DLL, SHA-256:
- 4DE1EE2AA403FFA488E82DEE07595962B6581B3470B04793F53B10488F608BE5
- D7DB799F7ABA5FBC5B4D9F656753AE5C754D38AD299E8339DFE1C4F89ECF92D7
- 54FF6ECA9DDAC8CC803DAA5BAE604A6FEC4E96D67403511A4592F5C658F8B292

16.12.2026 UTC, 17:00–21:00 включительно: 25 long NoSetup; 23 short NoSetup + 2 Rejected. Контроль сохранённых результатов (1H: long / short; 4H: список семейства): 542d4ea72863f576ffd3bdfe01b111fd2f6c458930464081bc4e0d4afa38a6b8 / 7e8e914532fb8baca9701a2c440687012374ed1be9215b6671b45f4077600c09. Канонизация в протоколе сверки.

Attribution: Unknown. Идентифицированы DLL наблюдавшегося процесса, не lineage каждого решения/входа. Не доказано совпадение исходников с deployed DLL; не переатрибутировать legacy REST или результат восстановления как Live. Отпечаток сохранённого вывода не является replay parity.

Следующие обязательные фикстуры: Положительный LONG/SHORT, no fixed TP, повторная активация с inside-bar и без неё, рестарт. Список не свидетельствует о запуске или PASS.
