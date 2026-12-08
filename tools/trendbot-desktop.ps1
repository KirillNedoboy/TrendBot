[CmdletBinding()]
param([ValidateSet('Launch', 'InstallShortcut')][string]$Action = 'Launch')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$app = Join-Path $root 'artifacts/trendbot-desktop-pro-app/TradingBot.Desktop.exe'
if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw 'Publish TradingBot.Desktop to artifacts/trendbot-desktop-pro-app first.' }
$dotnet = Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet -PathType Leaf)) {
    $dotnet = (Get-Command dotnet.exe -ErrorAction Stop | Select-Object -First 1).Source
}
$launcher = (Get-Process -Id $PID).Path
$scriptPath = Join-Path $root 'tools/trendbot-desktop.ps1'
if ($Action -eq 'Launch') {
    $environment = @{
        DOTNET_ROOT = Split-Path -Parent $dotnet
        TRADINGBOT_TELEGRAM_BOT_TOKEN = $null; TRADINGBOT_TELEGRAM_CHAT_ID = $null; CREDENTIALS_DIRECTORY = $null
    }
    $logDirectory = Join-Path $root 'artifacts/trendbot-desktop-app/logs'
    [IO.Directory]::CreateDirectory($logDirectory) | Out-Null
    $stamp = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ')
    Start-Process -FilePath $app -WorkingDirectory $root -ArgumentList @('--repository', ('"' + $root + '"')) -Environment $environment `
        -RedirectStandardOutput (Join-Path $logDirectory "desktop-$stamp.stdout.log") `
        -RedirectStandardError (Join-Path $logDirectory "desktop-$stamp.stderr.log")
    return
}
if (-not $IsWindows) { throw 'The Desktop shortcut requires Windows.' }
$path = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'TrendBot Desktop.lnk'
$shell = New-Object -ComObject WScript.Shell
try {
    $shortcut = $shell.CreateShortcut($path)
    if ((Test-Path -LiteralPath $path) -and ($shortcut.TargetPath -ine $launcher -or $shortcut.Arguments -notlike "*$scriptPath*")) {
        throw 'An unrelated shortcut already uses TrendBot Desktop.lnk; it was preserved.'
    }
    $shortcut.TargetPath = $launcher
    $shortcut.Arguments = '-NoProfile -WindowStyle Hidden -File "' + $scriptPath + '"'
    $shortcut.WorkingDirectory = $root
    $shortcut.Description = 'TrendBot Desktop - read-only experiment and isolated public Signal-only controls'
    $shortcut.IconLocation = $app + ',0'
    $shortcut.Save()
}
finally { [Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) | Out-Null }
Write-Output 'TrendBot Desktop.lnk installed; no runtime was started or stopped.'
