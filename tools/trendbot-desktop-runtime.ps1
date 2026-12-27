[CmdletBinding()]
param(
    [ValidateSet('Status', 'Start', 'Stop')][string]$Action = 'Status',
    [ValidateSet('Experiment', 'Local')][string]$Mode = 'Experiment',
    [string]$Repository = (Split-Path -Parent $PSScriptRoot)
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Repository = [IO.Path]::GetFullPath($Repository)
. (Join-Path $Repository 'tools/trendbot-local.ps1') -Action $Action

function New-DesktopRuntimeWorkspace {
    param([string]$Workspace, [switch]$RotateState)
    $source = Get-TrendBotContext -Root $Repository
    $config = Get-Content -LiteralPath (Join-Path $Repository 'signal-only.experimental-local.example.json') -Raw | ConvertFrom-Json
    $relative = 'artifacts/trendbot-bober-experimental-local'
    if ($config.inputLedgerPath -cne "$relative/native-bars.sqlite" -or
        $config.signalJournalPath -cne "$relative/signal-journal.sqlite") {
        throw 'Desktop requires the unchanged relative public-only state paths.'
    }
    $marker = Join-Path $Workspace 'desktop-workspace.json'
    if ((Test-Path -LiteralPath $Workspace) -and -not (Test-Path -LiteralPath $marker) -and
        @(Get-ChildItem -LiteralPath $Workspace -Force).Count -gt 0) {
        throw 'The Desktop workspace contains unowned files; nothing was overwritten.'
    }
    [IO.Directory]::CreateDirectory($Workspace) | Out-Null
    if ((Get-Item -LiteralPath $Workspace).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Desktop workspace must not redirect to another directory.'
    }
    $directory = Join-Path $Workspace $relative
    $runtime = Join-Path $directory 'runtime'
    $tools = Join-Path $Workspace 'tools'
    foreach ($path in @($directory, $runtime, $tools)) { [IO.Directory]::CreateDirectory($path) | Out-Null }
    [IO.File]::WriteAllText($marker, '{"kind":"trendbot-desktop-isolated-public-workspace","execution":"none","telegram":false}')
    Copy-Item -LiteralPath (Join-Path $Repository 'signal-only.experimental-local.example.json') -Destination $Workspace -Force
    foreach ($name in @('trendbot-local.ps1', 'run-research-profile.ps1')) {
        Copy-Item -LiteralPath (Join-Path $Repository "tools/$name") -Destination $tools -Force
    }
    $releaseApp = Join-Path $Repository 'src/TradingBot.App/bin/Release/net10.0/TradingBot.App.dll'
    $sourceRuntimeDir = if (Test-Path -LiteralPath $releaseApp -PathType Leaf) {
        Split-Path -Parent $releaseApp
    } else {
        Split-Path -Parent $source.App
    }
    foreach ($file in @(Get-ChildItem -LiteralPath $sourceRuntimeDir -Force)) {
        Copy-Item -LiteralPath $file.FullName -Destination $runtime -Recurse -Force
    }
    $receiptPath = Join-Path $directory 'launch.json'
    if (Test-Path -LiteralPath $receiptPath) {
        Copy-Item -LiteralPath $receiptPath -Destination (Join-Path $directory ('previous-launch-' + [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ') + '.json'))
    }
    if ($RotateState) {
        $archive = Join-Path $directory ('previous-state-' + [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ'))
        foreach ($name in @('signal-journal.sqlite', 'signal-journal.sqlite-wal', 'signal-journal.sqlite-shm',
            'native-bars.sqlite', 'native-bars.sqlite-wal', 'native-bars.sqlite-shm', 'signal-journal.sqlite.charts')) {
            $itemPath = Join-Path $directory $name
            if (Test-Path -LiteralPath $itemPath) {
                [IO.Directory]::CreateDirectory($archive) | Out-Null
                Move-Item -LiteralPath $itemPath -Destination $archive -Force
            }
        }
    }
    $now = [DateTimeOffset]::UtcNow
    $app = Join-Path $runtime 'TradingBot.App.dll'
    $receipt = @{
        kind = 'desktop-isolated-public-signal-only-launch'; lifecycle = 'continuous'; marketData = 'okx'
        execution = 'none'; telegram = $false
        pid = 0; startUtc = $now.ToString('o'); deadlineUtc = $null
        executable = $source.Dotnet; workingDirectory = $Workspace; stopFile = Join-Path $directory 'stop.request'
        args = @($app, 'signal-only', '--config', 'signal-only.experimental-local.example.json',
            '--lifecycle', 'continuous', '--market-data', 'okx', '--stop-file', "$relative/stop.request")
    }
    [IO.File]::WriteAllText($receiptPath, ($receipt | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
}

function Test-CompatibleSymbolExpansion {
    param([string]$ExistingConfigPath, [string]$NewConfigPath)
    if (-not (Test-Path -LiteralPath $ExistingConfigPath -PathType Leaf) -or
        -not (Test-Path -LiteralPath $NewConfigPath -PathType Leaf)) {
        return $false
    }
    try {
        $old = Get-Content -LiteralPath $ExistingConfigPath -Raw | ConvertFrom-Json -Depth 32
        $new = Get-Content -LiteralPath $NewConfigPath -Raw | ConvertFrom-Json -Depth 32
        if ($old.formatVersion -ne $new.formatVersion -or
            $old.mode -cne $new.mode -or
            $old.inputLedgerPath -cne $new.inputLedgerPath -or
            $old.signalJournalPath -cne $new.signalJournalPath -or
            $old.profile.profileVersion -cne $new.profile.profileVersion -or
            $old.experimentalExitSetVersion -cne $new.experimentalExitSetVersion) {
            return $false
        }
        foreach ($prop in @('researchStrategies', 'priceLevelsPolicy', 'donchianFlowPolicy', 'scenarioPolicies')) {
            $oldJson = $old.$prop | ConvertTo-Json -Depth 32 -Compress
            $newJson = $new.$prop | ConvertTo-Json -Depth 32 -Compress
            if ($oldJson -cne $newJson) { return $false }
        }
        $newSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($s in @($new.symbols)) { [void]$newSet.Add([string]$s) }
        foreach ($s in @($old.symbols)) {
            if (-not $newSet.Contains([string]$s)) { return $false }
        }
        return $true
    }
    catch {
        return $false
    }
}

try {
    if (-not $IsWindows -or $PSVersionTable.PSVersion -lt [version]'7.5') { throw 'PowerShell 7.5+ on Windows is required.' }
    if ($Mode -eq 'Experiment') {
        if ($Action -ne 'Status') { throw 'The existing experiment is strictly read-only in Desktop.' }
        Get-TrendBotState (Get-TrendBotContext -Root $Repository) | ConvertTo-Json -Depth 4 -Compress
        exit 0
    }
    $workspace = Join-Path $Repository 'artifacts/trendbot-desktop-local'
    $receipt = Join-Path $workspace 'artifacts/trendbot-bober-experimental-local/launch.json'
    if ($Action -eq 'Status' -and -not (Test-Path -LiteralPath $receipt)) {
        @{ State = 'NotPrepared'; Pid = $null; MatchingProcessCount = 0; Execution = 'none' } | ConvertTo-Json -Compress
        exit 0
    }
    if ($Action -eq 'Status') {
        Get-TrendBotState (Get-TrendBotContext -Root $workspace) | ConvertTo-Json -Depth 4 -Compress
        exit 0
    }
    $guardPath = Join-Path $Repository 'artifacts/desktop-workspace-control.lock'
    $guard = [IO.File]::Open($guardPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $fourHour = Join-Path $Repository 'tools/trendbot-four-hour.ps1'
        if ($Action -eq 'Stop') {
            $state = Stop-TrendBotLocal (Get-TrendBotContext -Root $workspace)
            if (Test-Path -LiteralPath $fourHour -PathType Leaf) { $null = & $fourHour -Action Stop }
            $state | ConvertTo-Json -Depth 4 -Compress
            exit 0
        }
        $existingContext = if (Test-Path -LiteralPath $receipt) { Get-TrendBotContext -Root $workspace } else { $null }
        $existing = if ($null -ne $existingContext) { Get-TrendBotState $existingContext } else { $null }
        $needsRefresh = $null -eq $existing -or $existing.State -eq 'Expired' -or
            ($existing.State -in @('Stopped', 'StoppedByRequest') -and ($null -ne $existing.DeadlineUtc -or $existingContext.MarketData -cne 'okx'))
        $configChanged = ($null -ne $existingContext -and $existingContext.MarketData -cne 'okx')
        if ($existing -and $existing.State -in @('Stopped', 'StoppedByRequest', 'Expired')) {
            $repoConfig = Join-Path $Repository 'signal-only.experimental-local.example.json'
            $localConfig = Join-Path $workspace 'signal-only.experimental-local.example.json'
            if (-not (Test-Path -LiteralPath $localConfig -PathType Leaf) -or
                (Get-FileHash -LiteralPath $repoConfig).Hash -ne (Get-FileHash -LiteralPath $localConfig).Hash) {
                $needsRefresh = $true
                if (-not (Test-CompatibleSymbolExpansion $localConfig $repoConfig)) {
                    $configChanged = $true
                }
            }
            $releaseApp = Join-Path $Repository 'src/TradingBot.App/bin/Release/net10.0/TradingBot.App.dll'
            $localApp = Join-Path $workspace 'artifacts/trendbot-bober-experimental-local/runtime/TradingBot.App.dll'
            if (-not $needsRefresh -and (Test-Path -LiteralPath $releaseApp -PathType Leaf) -and
                ((Test-Path -LiteralPath $localApp -PathType Leaf) -eq $false -or
                 (Get-FileHash -LiteralPath $releaseApp).Hash -ne (Get-FileHash -LiteralPath $localApp).Hash)) {
                $needsRefresh = $true
            }
        }
        if ($needsRefresh) {
            New-DesktopRuntimeWorkspace $workspace -RotateState:$configChanged
        }
        $releaseApp = Join-Path $Repository 'src/TradingBot.App/bin/Release/net10.0/TradingBot.App.dll'
        $fourHourAppDir = Join-Path $Repository 'artifacts/trendbot-four-hour-app'
        $fourHourAppDll = Join-Path $fourHourAppDir 'TradingBot.App.dll'
        $fourHourLease = Join-Path $workspace 'artifacts/trendbot-four-hour-local/observer.lock'
        $fourHourLocked = $false
        if (Test-Path -LiteralPath $fourHourLease -PathType Leaf) {
            try {
                $probe = [IO.File]::Open($fourHourLease, 'Open', 'Read', 'None')
                $probe.Dispose()
            }
            catch [IO.IOException] {
                if (($_.Exception.HResult -band 65535) -in 32, 33) { $fourHourLocked = $true }
            }
        }
        if (-not $fourHourLocked -and (Test-Path -LiteralPath $releaseApp -PathType Leaf) -and
            (Test-Path -LiteralPath $fourHourAppDir -PathType Container) -and
            ((Test-Path -LiteralPath $fourHourAppDll -PathType Leaf) -eq $false -or
             (Get-FileHash -LiteralPath $releaseApp).Hash -ne (Get-FileHash -LiteralPath $fourHourAppDll).Hash)) {
            $releaseAppDir = Split-Path -Parent $releaseApp
            foreach ($file in @(Get-ChildItem -LiteralPath $releaseAppDir -Force)) {
                Copy-Item -LiteralPath $file.FullName -Destination $fourHourAppDir -Recurse -Force
            }
        }
        $state = Start-TrendBotLocal (Get-TrendBotContext -Root $workspace) -Resume
        if ($state.State -eq 'Running' -and (Test-Path -LiteralPath $fourHour -PathType Leaf)) {
            $null = & $fourHour -Action Start
        }
        $state | ConvertTo-Json -Depth 4 -Compress
    }
    finally { $guard.Dispose() }
}
catch {
    [Console]::Error.WriteLine("Desktop runtime action failed: $($_.Exception.Message)")
    exit 1
}
