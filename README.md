# TrendBot

TrendBot — модульный монолит на C#/.NET 10 для детерминированного исследования рынка бессрочных фьючерсов (Binance USD-M / OKX USDT-SWAP), signal-only мониторинга (`execution = none`), воспроизводимого replay/backtesting и чтения журналов через Avalonia-приложение `TradingBot.Desktop`.

> Реальная автоторговля заблокирована явными gates: `execution` остаётся `none`, сохранённые сигналы и модельные сценарии сами по себе не создают биржевые заявки.

## Основные возможности

- **Модульная архитектура:** `TradingBot.Core` (только BCL, без I/O), `TradingBot.Exchange.Binance`, `TradingBot.Infrastructure`, `TradingBot.Backtesting`, `TradingBot.App`, `TradingBot.Desktop`.
- **Единая вселенная 20 инструментов OKX USDT-SWAP / 13 стратегий:**
  - `1H` Core signal-only контур и `4H` наблюдатель с инкрементальным хранилищем `four-hour-journal.sqlite` (WAL).
  - Альтернативные сценарии выходов одного сигнала хранятся отдельно и не суммируются как независимые позиции.
  - Безопасное освобождение инструментов после `Ambiguous`-свечей (одновременное касание SL/TP) без фиктивного PnL и дубликатов `SignalId`.
- **`TradingBot.Desktop` (read-only reader):**
  - Разделы: **Обзор, Рынок, Сигналы, Сделки, Статистика, Настройки и диагностика**.
  - Нативный свечной график `TradingViewCandleChart` (Avalonia Skia, без WebView2/ScottPlot и лишних NuGet-пакетов).
  - Явное разделение `Origin` (`Live`, `Recovery`, `History`), реализованного и нереализованного PnL, R:R по выбранному сценарию и кэширование SQLite-чтения.
- **Исследовательские команды replay/аудита:** `FailedBreakoutStopAudit`, `FailedBreakoutDeepResearch`, `PositionManagementStudy` — детерминированные инструменты для анализа сохранённых сигналов и исторических котировок.

## Структура репозитория

- `src/` — проекты модульного монолита (`Core`, `Exchange.Binance`, `Infrastructure`, `Backtesting`, `App`, `Desktop`).
- `tests/` — модульные, replay, Desktop и интеграционные тесты (`TradingBot.*.Tests`).
- `tools/` — PowerShell-скрипты релиза/запуска (`trendbot-release.ps1`, `trendbot-four-hour.ps1`, `validate-docs.ps1`), утилиты `TradingBot.DataTool`, `TradingBot.T008Capture` и Python-проверки `okx_capture_safety`.
- `configs/` — безопасные примеры конфигураций (без секретов).
- `deploy/` — шаблоны развёртывания.
- `docs/` — спецификации, планы, ADR и замороженный канонический контракт `docs/sources/FINAL_TECH_SPEC.md` (проверяется по SHA-256).

## Актуальный релиз Desktop

- Выпуск: **`trendbot-unified20-v5-20261230`** (Windows x64, framework-dependent, `chartless-v1`).
- Manifest SHA-256: `81399e84091e7e9d7fedad9db40aa652169f100f91c79c7de659eb70932aed50`.
- Путь по умолчанию: `%LOCALAPPDATA%\TrendBot\ConsolidationReleases\trendbot-unified20-v5-20261230`.

```powershell
$release = Join-Path $env:LOCALAPPDATA 'TrendBot\ConsolidationReleases\trendbot-unified20-v5-20261230'
$hash = '81399e84091e7e9d7fedad9db40aa652169f100f91c79c7de659eb70932aed50'
pwsh -NoProfile -File tools/trendbot-release.ps1 -Action Verify -ReleasePath $release -ManifestSha256 $hash
pwsh -NoProfile -File tools/trendbot-release.ps1 -Action Open -ReleasePath $release -ManifestSha256 $hash -WorkspaceRoot $PWD.Path -RuntimeRoot "$env:USERPROFILE\.dotnet"
```

## Сборка и проверки

Версия SDK зафиксирована в `global.json`; централизованные версии пакетов — в `Directory.Packages.props` с lock-файлами.

```powershell
dotnet restore TradingBot.slnx --locked-mode
dotnet format TradingBot.slnx --no-restore --verify-no-changes
dotnet build TradingBot.slnx -c Release --no-restore --warnaserror
dotnet test TradingBot.slnx -c Release --no-build --no-restore
pwsh -NoProfile -File tools/tests/validate-docs.Tests.ps1
pwsh -NoProfile -File tools/validate-docs.ps1
```

## Документация и контракты

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — актуальная архитектура модулей, процессов, SQLite-хранилищ и Desktop.
- [docs/STRATEGIES.md](docs/STRATEGIES.md) — полное описание действующих LIVE-стратегий, модельных вариантов, SL/TP/BE/trailing и сценариев выхода.
- [AGENTS.md](AGENTS.md) — правила работы агентов, границы модулей и gates.
- [HANDOFF.md](HANDOFF.md) — актуальное состояние релизов, проверок и ограничений.
- [docs/PROJECT_SPEC.md](docs/PROJECT_SPEC.md) — спецификация проекта.
- [docs/EXECUTION_PLAN.md](docs/EXECUTION_PLAN.md) — план выполнения фаз.
- [docs/TASKS.md](docs/TASKS.md) — граф задач и статусы.
