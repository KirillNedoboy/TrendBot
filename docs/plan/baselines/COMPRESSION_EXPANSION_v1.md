# COMPRESSION_EXPANSION | ENG-001 baseline manifest v1

Статус: PARTIAL. Снимок рабочего дерева на HEAD 6f0f2066784d0046807fb99692ca9077f683bba8. HEAD не идентифицирует незакоммиченные байты. Перечень целевой, не полное замыкание сборки; см. [ENG001_BUILD_INPUTS](../ENG001_BUILD_INPUTS.md).

## Исходники и синтетические тесты текущего checkout

|Роль|Путь|SHA-256|
|---|---|---|
|source|[src/TradingBot.Core/SignalResearchWaveEvaluator.cs](../../../src/TradingBot.Core/SignalResearchWaveEvaluator.cs)|08340A22A9AE3012664F8283BC4CD898E6581179F853CAC510BB2545E7B992F8|
|source|[src/TradingBot.App/SignalMultiLaneMarketData.cs](../../../src/TradingBot.App/SignalMultiLaneMarketData.cs)|7F9476AA756DE40A6CA8E5774E18727EFC20B68BFB8646B2BCC60F22AE2776AF|
|source|[src/TradingBot.App/SignalOnlyCommand.cs](../../../src/TradingBot.App/SignalOnlyCommand.cs)|B30DD4BC90008F9130896542E7946D3A9CC73952B32E1D3DD9A8C1CE75EB0C49|
|source|[src/TradingBot.App/NativePublicKlineFeed.cs](../../../src/TradingBot.App/NativePublicKlineFeed.cs)|5063AFBFD13EF6321F20DA1A3B2B34391AC89FFE262318CD497BA27D8F7CE064|
|fixture|[tests/TradingBot.Core.Tests/SignalResearchStrategyTests.cs](../../../tests/TradingBot.Core.Tests/SignalResearchStrategyTests.cs)|41A95D6EEC94BEBF0B305E4DBD858A648878B2DD460008E7D8EC490948BD06E5|

## Независимый deployed-эталон 1H

Источник: [срез версий](../../audit/TRENDBOT_PHASE0_CHECKPOINT_2026-12-17.md), [версионная сверка](../ENG001_VERSIONED_GOLDEN.md). Не запускался и не пересобирался.

App / Core / Backtesting DLL, SHA-256:
- 4DE1EE2AA403FFA488E82DEE07595962B6581B3470B04793F53B10488F608BE5
- D7DB799F7ABA5FBC5B4D9F656753AE5C754D38AD299E8339DFE1C4F89ECF92D7
- 54FF6ECA9DDAC8CC803DAA5BAE604A6FEC4E96D67403511A4592F5C658F8B292

16.12.2026 UTC, 17:00–21:00 включительно: 25 long NoSetup; 25 short NoSetup. Контроль сохранённых результатов (1H: long / short; 4H: список семейства): 80350bbf33a63aa9bbd0a27046040ad99fc45922b0336982c77b7f34da9764b7 / ea4c41b60870a45c620e42f2fe9fcc276c39bd2f69cfb1a052104aaf02f77a22. Канонизация в протоколе сверки.

Attribution: Unknown. Идентифицированы DLL наблюдавшегося процесса, не lineage каждого решения/входа. Не доказано совпадение исходников с deployed DLL; не переатрибутировать legacy REST или результат восстановления как Live. Отпечаток сохранённого вывода не является replay parity.

Следующие обязательные фикстуры: Положительный LONG/SHORT, граница box, поздний HTF и Unknown при отсутствии microstructure. Список не свидетельствует о запуске или PASS.
