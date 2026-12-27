# TrendBot

TrendBot — модульный монолит на C#/.NET 10 для исследования рынка, сохранения
сигналов, детерминированного replay и модельных сценариев. Desktop читает
существующие журналы. Сохранённые сценарии и кандидаты сами по себе не создают
биржевые заявки.

## Текущий Desktop

Шесть разделов: **Обзор, Рынок, Сигналы, Сделки, Статистика, Настройки и диагностика**.
Сигналы и кандидаты показаны вместе с отдельными ID; сделки и альтернативные
выходы читаются из сохранённых журналов. Статистика разделяет вариант, режим,
источник и происхождение результата. Недостающие значения остаются Unknown.

Отдельный BTC Archive/Replay, графические контролы и их зависимости удалены.
BTC остаётся инструментом, общие History/Replay/Backtesting и восстановление
данных сохранены. Независимый поток котировок Desktop использует только пять
тикеров; свечные данные для графиков больше не загружаются. В attachment
котировки и управление процессами отключены.

Сохранены четыре семейства и 13 вариантов. Девять новых вариантов остаются
кандидатами до отдельного утверждения полного execution/exit/sizing-профиля.
Фактическая готовность каждого варианта, инварианты и проверенные ограничения:
[итог консолидации](docs/architecture/desktop-consolidation.md).

## Готовый пакет и запуск

Итоговый выпуск: **trendbot-clean-final-20261225-061025**. Windows x64, framework-dependent;
нужны PowerShell 7.5+ и локальный .NET 10 x64.

```powershell
$release = 'C:\Users\Администратор\AppData\Local\TrendBot\ConsolidationReleases\trendbot-clean-final-20261225-061025'
$hash = 'cf84182b0cf08a208bb637eddc7238b0fa5cf999f2938b843c7860a1dd5859da'
pwsh -NoProfile -File tools/trendbot-release.ps1 -Action Verify -ReleasePath $release -ManifestSha256 $hash
pwsh -NoProfile -File tools/trendbot-release.ps1 -Action Open -ReleasePath $release -ManifestSha256 $hash -WorkspaceRoot $PWD.Path -RuntimeRoot "$env:USERPROFILE/.dotnet"
```

Выполнять из корня проекта. `Open` открывает отдельное окно в режиме чтения
существующих локальных журналов и не запускает observers. Источники без
доступного сохранённого среза показывают Unknown. С 26 декабря единственный
ярлык TrendBot Desktop на рабочем столе открывает `trendbot-clean-final-20261225-061025`
через этот же проверенный release guard. Старые ярлыки перенесены в архив
восстановления. Правила отката приведены в итоговом отчёте.

В активных каталогах релизов оставлен только `trendbot-clean-final-20261225-061025`.
Устаревшие пакеты, дубликаты публикаций и сборочные файлы вынесены
в отдельную папку. Рабочие данные и необходимые локальные App-компоненты
сохранены. Сведения об очистке и оставшихся данных приведены в отчёте.

## Сборка и проверки

Версия SDK зафиксирована в `global.json`; версии пакетов — в
`Directory.Packages.props`. Для win-x64 используются отдельные
`packages.win-x64.lock.json`, обычные lock-файлы сохраняют собственный граф.

```powershell
$env:DOTNET_ROOT = Join-Path $env:USERPROFILE '.dotnet'
$dotnetExe = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
$buildRoot = Join-Path $env:LOCALAPPDATA 'TrendBot/dev-build'
& $dotnetExe restore TradingBot.slnx --locked-mode --artifacts-path $buildRoot
& $dotnetExe build TradingBot.slnx -c Release --no-restore --warnaserror --artifacts-path $buildRoot -m:1 -p:UseSharedCompilation=false
& $dotnetExe test TradingBot.slnx -c Release --no-build --no-restore --artifacts-path $buildRoot
pwsh -NoProfile -File tools/validate-docs.ps1
```

Запускать проверки затронутых компонентов; полный набор — для релиза или
изменений с широким риском. Последний полный профиль Desktop: **109/109**.
Исходный технический контракт неизменяем; рабочие спецификации и зависимости
задач: [PROJECT_SPEC](docs/PROJECT_SPEC.md), [EXECUTION_PLAN](docs/EXECUTION_PLAN.md),
[TASKS](docs/TASKS.md), [HANDOFF](HANDOFF.md).

## Состав папки

`src`, `tests`, `tools`, `deploy`, конфигурационные примеры и контрактные документы
сохранены для работы, сборки и сопровождения. Рабочие SQLite, сырые архивы,
журналы и данные процессов сохранены. Старые исследования, книги, отчёты,
копии исходников и графический код вынесены из проекта в проверенный внешний
архив: `C:\Users\Администратор\AppData\Local\TrendBot\cleanup-recovery-20261225-055229`.
