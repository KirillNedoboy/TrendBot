#requires -Version 7.5
[CmdletBinding()]
param([ValidateSet('Status', 'Start', 'Stop')][string]$Action = 'Status')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dir = Join-Path $root 'artifacts/trendbot-desktop-local/artifacts/trendbot-four-hour-local'
$lease = Join-Path $dir 'observer.lock'
$stop = Join-Path $dir 'stop.request'
$status = Join-Path $dir 'status.json'

function Test-FourHourLease {
    if (-not (Test-Path -LiteralPath $lease -PathType Leaf)) { return $false }
    try {
        $probe = [IO.File]::Open($lease, 'Open', 'Read', 'None')
        $probe.Dispose()
        return $false
    }
    catch [IO.IOException] {
        if (($_.Exception.HResult -band 65535) -notin 32, 33) { throw }
        return $true
    }
}

function Get-FourHourStatus {
    $running = Test-FourHourLease
    if (-not (Test-Path -LiteralPath $status -PathType Leaf)) {
        return [pscustomobject]@{ state = $(if ($running) { 'starting' } else { 'stopped' }); pid = $null; execution = 'none' }
    }
    $stream = [IO.File]::Open($status, 'Open', 'Read', [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    try {
        $reader = [IO.StreamReader]::new($stream)
        try { $data = $reader.ReadToEnd() | ConvertFrom-Json -DateKind String }
        finally { $reader.Dispose() }
    }
    finally { $stream.Dispose() }
    if ($data.version -ne 1 -or $data.execution -cne 'none') { throw 'Unexpected Desktop 4h status.' }
    $age = ([DateTimeOffset]::UtcNow - [DateTimeOffset]::Parse($data.updatedUtc)).TotalSeconds
    if (-not $running) { $data.state = 'stopped' }
    elseif ($age -lt -2 -or $age -gt 75) { $data.state = 'unresponsive' }
    $data
}

if ($Action -eq 'Status') { Get-FourHourStatus; return }
if ($Action -eq 'Stop' -and -not (Test-Path -LiteralPath $dir)) { Get-FourHourStatus; return }
[IO.Directory]::CreateDirectory($dir) | Out-Null
$control = [IO.File]::Open((Join-Path $dir 'control.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if ($Action -eq 'Stop') {
        if (Test-FourHourLease) {
            [IO.File]::WriteAllText($stop, [DateTimeOffset]::UtcNow.ToString('o'))
            $deadline = [DateTimeOffset]::UtcNow.AddSeconds(10)
            while (Test-FourHourLease) {
                if ([DateTimeOffset]::UtcNow -gt $deadline) { throw 'Desktop 4h shutdown pending. No process was killed.' }
                Start-Sleep -Milliseconds 200
            }
        }
        Get-FourHourStatus
        return
    }
    if (Test-FourHourLease) {
        $current = Get-FourHourStatus
        if ($current.state -notin 'running', 'degraded') { throw 'Desktop 4h is locked without a current heartbeat.' }
        $current
        return
    }
    $app = 'artifacts/trendbot-four-hour-app/TradingBot.App.dll'
    if (-not (Test-Path -LiteralPath (Join-Path $root $app) -PathType Leaf)) {
        $app = 'src/TradingBot.App/bin/Release/net10.0/TradingBot.App.dll'
    }
    if (-not (Test-Path -LiteralPath (Join-Path $root $app) -PathType Leaf)) { throw 'Build TradingBot.App in Release first.' }
    $dotnet = Join-Path $HOME '.dotnet/dotnet.exe'
    if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) { $dotnet = (Get-Command dotnet.exe).Source }
    if (Test-Path -LiteralPath $stop -PathType Leaf) {
        Rename-Item -LiteralPath $stop -NewName ('stop.' + [guid]::NewGuid().ToString('N') + '.ack')
    }
    $id = [guid]::NewGuid().ToString('N')
    $environment = @{
        DOTNET_ROOT = Split-Path -Parent $dotnet
        TRADINGBOT_TELEGRAM_BOT_TOKEN = $null
        TRADINGBOT_TELEGRAM_CHAT_ID = $null
        CREDENTIALS_DIRECTORY = $null
    }
    $worker = Start-Process -FilePath $dotnet -WindowStyle Hidden -WorkingDirectory $root -PassThru `
        -ArgumentList @($app, 'signal-only', 'desktop-four-hour', '--observer', 'watch') -Environment $environment `
        -RedirectStandardError (Join-Path $dir "$id.err") -RedirectStandardOutput (Join-Path $dir "$id.out")
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(13)
    do {
        Start-Sleep -Milliseconds 250
        if ($worker.HasExited) { throw "Desktop 4h exited. See $id.err in the observer directory." }
        $current = Get-FourHourStatus
        if ($current.pid -eq $worker.Id -and $current.state -in 'running', 'degraded') { $current; return }
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw 'No heartbeat from Desktop 4h. Check Status before retrying.'
}
finally { $control.Dispose() }
