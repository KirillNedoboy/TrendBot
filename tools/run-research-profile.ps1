[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('flow', 'donchian-30m', 'donchian-1h', 'experimental')]
    [string]$Profile,
    [switch]$EnableTelegram,
    [string]$DotnetPath = 'dotnet',
    [string]$AppPath,
    [string]$Until,
    [switch]$Continuous,
    [ValidateSet('binance', 'okx')][string]$MarketData = 'binance'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$settings = switch ($Profile) {
    'flow' {
        @{ Config = 'configs/signal-only.flow-25.example.json'; State = 'artifacts/flow-25-selected-v1' }
    }
    'donchian-30m' {
        @{ Config = 'configs/signal-only.donchian-flow-30m.example.json'; State = 'artifacts/donchian-flow-30m-25-sl13-tp89' }
    }
    'donchian-1h' {
        @{ Config = 'configs/signal-only.donchian-flow.example.json'; State = 'artifacts/donchian-flow-25-sl13-tp89' }
    }
    'experimental' {
        @{ Config = 'signal-only.experimental-local.example.json'; State = 'artifacts/trendbot-bober-experimental-local' }
    }
}

if ($Profile -eq 'experimental') {
    . (Join-Path $PSScriptRoot 'trendbot-local.ps1')
    $experiment = Get-TrendBotContext
    if ($experiment.Continuous) {
        if (-not [string]::IsNullOrWhiteSpace($Until)) {
            throw 'A continuous local profile does not accept an experiment deadline.'
        }
        $Continuous = $true
    }
    else {
        if ($Continuous) {
            throw 'A bounded experimental receipt cannot be promoted to continuous without a dedicated local workspace.'
        }
        if (-not [string]::IsNullOrWhiteSpace($Until) -and $Until -cne $experiment.Receipt.deadlineUtc) {
            throw 'The experimental launcher must reuse the original absolute deadline.'
        }
        $Until = $experiment.Receipt.deadlineUtc
        if ([DateTimeOffset]::UtcNow -ge $experiment.Until) { exit 0 }
    }
    $current = Get-TrendBotState $experiment
    if ($current.State -notin @('Stopped', 'StoppedByRequest')) {
        [Console]::Error.WriteLine('The experiment is running or its identity/lock is unresolved; no second instance was started.')
        exit 1
    }
    if ([bool]$EnableTelegram -ne $experiment.Receipt.telegram) {
        throw 'Telegram delivery must match the existing isolated launch receipt.'
    }
    if (-not $PSBoundParameters.ContainsKey('DotnetPath')) { $DotnetPath = $experiment.Dotnet }
    if ([string]::IsNullOrWhiteSpace($AppPath)) { $AppPath = $experiment.App }
    if ([IO.Path]::GetFullPath($AppPath) -ine $experiment.App -or
        [IO.Path]::GetFullPath($DotnetPath) -ine $experiment.Dotnet) {
        throw 'Use the existing pinned experimental runtime.'
    }
}
elseif (-not [string]::IsNullOrWhiteSpace($Until) -or $Continuous) {
    throw 'An experiment deadline or continuous override is only valid for the experimental profile.'
}

if ([string]::IsNullOrWhiteSpace($AppPath)) {
    $AppPath = Join-Path $root 'src/TradingBot.App/bin/Release/net10.0/TradingBot.App.dll'
}
if (-not (Test-Path -LiteralPath $AppPath -PathType Leaf)) {
    [Console]::Error.WriteLine('Build the Release application before starting a profile.')
    exit 2
}
if ($EnableTelegram -and ([string]::IsNullOrWhiteSpace($env:TRADINGBOT_TELEGRAM_BOT_TOKEN) -or
        [string]::IsNullOrWhiteSpace($env:TRADINGBOT_TELEGRAM_CHAT_ID))) {
    [Console]::Error.WriteLine('Telegram environment variables are required when delivery is enabled.')
    exit 2
}

$stateDirectory = Join-Path $root $settings.State
New-Item -ItemType Directory -Force -Path $stateDirectory | Out-Null
$lockPath = Join-Path $stateDirectory 'research-profile.lock'
try {
    $lock = [System.IO.File]::Open($lockPath, [System.IO.FileMode]::OpenOrCreate,
        [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
}
catch [System.IO.IOException] {
    [Console]::Error.WriteLine('This profile is already running through the research-profile launcher.')
    exit 1
}

Push-Location $root
try {
    $commandArgs = @($AppPath, 'signal-only', '--config', $settings.Config)
    if ($EnableTelegram) {
        $delivery = if ($Profile -eq 'experimental') {
            $settings.State + '/telegram-delivery.sqlite'
        } else { Join-Path $stateDirectory 'telegram-delivery.sqlite' }
        $commandArgs += @('--telegram-state', $delivery)
    }
    if ($Profile -eq 'experimental') {
        if ($Continuous) {
            $commandArgs += @('--lifecycle', 'continuous')
        }
        else {
            $commandArgs += @('--until', $Until)
        }
        if ($MarketData -ceq 'okx') {
            $commandArgs += @('--market-data', 'okx')
        }
        $commandArgs += @('--stop-file', ($settings.State + '/stop.request'))
    }
    & $DotnetPath @commandArgs
    $result = $LASTEXITCODE
}
finally {
    Pop-Location
    $lock.Dispose()
}
exit $result
