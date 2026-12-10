[CmdletBinding()]
param(
    [ValidateSet('Menu', 'Status', 'Start', 'Stop', 'Chart', 'Statistics', 'Journal', 'Credentials', 'InstallShortcut')]
    [string]$Action = 'Menu'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:TrendBotRoot = Split-Path -Parent $PSScriptRoot

function Get-TrendBotContext {
    param([string]$Root = $script:TrendBotRoot)
    $rootPath = [IO.Path]::GetFullPath($Root)
    $relative = 'artifacts/trendbot-bober-experimental-local'
    $directory = Join-Path $rootPath $relative
    $receipt = Get-Content -LiteralPath (Join-Path $directory 'launch.json') -Raw | ConvertFrom-Json -DateKind String
    $app = Join-Path $directory 'runtime/TradingBot.App.dll'
    $lifecycleProp = $receipt.PSObject.Properties['lifecycle']
    $continuous = ($null -ne $lifecycleProp) -and ($lifecycleProp.Value -ceq 'continuous')
    $marketDataProp = $receipt.PSObject.Properties['marketData']
    $marketData = if ($null -ne $marketDataProp -and -not [string]::IsNullOrWhiteSpace($marketDataProp.Value)) { [string]$marketDataProp.Value } else { 'binance' }
    if ($marketData -notin @('binance', 'okx')) {
        throw 'Unsupported market data venue in local launch receipt.'
    }
    $until = $null
    $arguments = @($app, 'signal-only', '--config', 'signal-only.experimental-local.example.json')
    if ($receipt.telegram -eq $true) {
        $arguments += @('--telegram-state', "$relative/telegram-delivery.sqlite")
    }
    if ($continuous) {
        if ($null -ne $receipt.deadlineUtc) {
            throw 'A continuous local signal-only receipt must not carry an experiment deadline.'
        }
        $arguments += @('--lifecycle', 'continuous')
    }
    else {
        $until = [DateTimeOffset]::Parse($receipt.deadlineUtc, [Globalization.CultureInfo]::InvariantCulture)
        if ($until.Offset -ne [TimeSpan]::Zero) {
            throw 'The launch receipt does not identify this frozen local Signal-only experiment.'
        }
        $arguments += @('--until', $receipt.deadlineUtc)
    }
    if ($marketData -ceq 'okx') {
        $arguments += @('--market-data', 'okx')
    }
    $arguments += @('--stop-file', "$relative/stop.request")
    if ($receipt.execution -ne 'none' -or $receipt.telegram -isnot [bool] -or
        [IO.Path]::GetFullPath($receipt.workingDirectory) -ine $rootPath -or
        [string]::Join([char]0, $receipt.args) -cne [string]::Join([char]0, $arguments) -or
        [IO.Path]::GetFullPath($receipt.stopFile) -ine (Join-Path $directory 'stop.request')) {
        throw 'The launch receipt does not identify this frozen local Signal-only experiment.'
    }
    foreach ($path in @($app, $receipt.executable, (Join-Path $rootPath $arguments[3]))) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw 'A required existing runtime/configuration file is missing.' }
    }
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
        [Text.Encoding]::UTF8.GetBytes($rootPath.ToLowerInvariant()))).ToLowerInvariant()
    [pscustomobject]@{
        Root = $rootPath; Directory = $directory; App = $app; Arguments = $arguments
        Dotnet = [IO.Path]::GetFullPath($receipt.executable); Until = $until; Continuous = $continuous; MarketData = $marketData; Receipt = $receipt
        StopFile = Join-Path $directory 'stop.request'
        Journal = Join-Path $directory 'signal-journal.sqlite'
        PrivateDirectory = Join-Path $env:LOCALAPPDATA "TrendBot/LocalLauncher/$hash"
    }
}

function Get-TrendBotProcessArguments {
    param([string]$CommandLine)
    if (-not ('TrendBotLocal.CommandLine' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace TrendBotLocal {
    public static class CommandLine {
        [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
        public static string[] Parse(string text) {
            int count;
            IntPtr memory = CommandLineToArgvW(text, out count);
            if (memory == IntPtr.Zero) throw new InvalidOperationException("Cannot inspect process arguments.");
            try {
                var result = new string[count];
                for (int i = 0; i < count; i++) result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(memory, i * IntPtr.Size));
                return result;
            } finally { LocalFree(memory); }
        }
    }
}
'@
    }
    [TrendBotLocal.CommandLine]::Parse($CommandLine)
}

function Test-TrendBotLock {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    try {
        $handle = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $handle.Dispose()
        return $false
    }
    catch [IO.IOException] {
        if (($_.Exception.HResult -band 65535) -notin @(32, 33)) { throw }
        return $true
    }
}

function Get-TrendBotState {
    param($Context)
    $matches = @()
    $recycled = $false
    $name = [IO.Path]::GetFileName($Context.Dotnet).Replace("'", "''")
    foreach ($process in @(Get-CimInstance Win32_Process -Filter "Name='$name'")) {
        if (-not $process.ExecutablePath -or -not $process.CommandLine -or
            [IO.Path]::GetFullPath($process.ExecutablePath) -ine $Context.Dotnet) { continue }
        $tokens = @(Get-TrendBotProcessArguments $process.CommandLine)
        if ($tokens.Count -ne $Context.Arguments.Count + 1 -or
            [string]::Join([char]0, $tokens[1..($tokens.Count - 1)]) -cne [string]::Join([char]0, $Context.Arguments)) { continue }
        $created = ([DateTimeOffset]$process.CreationDate).ToUniversalTime()
        if ($process.ProcessId -eq $Context.Receipt.pid -and
            [Math]::Abs(($created - [DateTimeOffset]::Parse($Context.Receipt.startUtc)).TotalSeconds) -gt 30) {
            $recycled = $true
            continue
        }
        $matches += [pscustomobject]@{ Pid = [int]$process.ProcessId; CreatedUtc = $created.ToString('o') }
    }
    $locked = (Test-TrendBotLock ($Context.Journal + '.run-lock')) -or
        (Test-TrendBotLock (Join-Path $Context.Directory 'research-profile.lock'))
    $stop = Test-Path -LiteralPath $Context.StopFile
    $expired = (-not $Context.Continuous) -and ([DateTimeOffset]::UtcNow -ge $Context.Until)
    $state = if ($matches.Count -gt 1) { 'Conflict' }
        elseif ($matches.Count -eq 1 -and ($stop -or $expired)) { 'Stopping' }
        elseif ($matches.Count -eq 1) { 'Running' }
        elseif ($locked) { 'BusyUnverified' }
        elseif ($recycled) { 'IdentityMismatch' }
        elseif ($expired) { 'Expired' }
        elseif ($stop) { 'StoppedByRequest' }
        else { 'Stopped' }
    [pscustomobject]@{
        State = $state; Pid = $(if ($matches.Count -eq 1) { $matches[0].Pid } else { $null })
        ProcessCreatedUtc = $(if ($matches.Count -eq 1) { $matches[0].CreatedUtc } else { $null })
        CheckedUtc = [DateTimeOffset]::UtcNow.ToString('o')
        DeadlineUtc = $(if ($null -ne $Context.Until) { $Context.Until.ToString('o') } else { $null })
        StopRequested = [bool]$stop; RuntimeOrProfileLockHeld = [bool]$locked
        MatchingProcessCount = $matches.Count; Execution = 'none'
    }
}

function Initialize-TrendBotPrivateDirectory {
    param($Context)
    [IO.Directory]::CreateDirectory($Context.PrivateDirectory) | Out-Null
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $rule = [Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.AddAccessRule($rule)
    Set-Acl -LiteralPath $Context.PrivateDirectory -AclObject $acl
}

function Save-TrendBotCredentials {
    param($Context, [Security.SecureString]$Token, [Security.SecureString]$ChatId)
    if ($Token.Length -eq 0 -or $ChatId.Length -eq 0) { throw 'Both Telegram values are required.' }
    $plainToken = $null
    $plainChat = $null
    try {
        $plainToken = [pscredential]::new('telegram', $Token).GetNetworkCredential().Password
        $plainChat = [pscredential]::new('telegram', $ChatId).GetNetworkCredential().Password
        if ($plainToken -cnotmatch '^[0-9]+:[A-Za-z0-9_-]+$' -or $plainChat -cnotmatch '^-?[0-9]+$') {
            throw 'Invalid Telegram values; existing encrypted credentials were preserved.'
        }
    }
    finally { $plainToken = $null; $plainChat = $null }
    Initialize-TrendBotPrivateDirectory $Context
    $packet = @{ version = 1; token = ConvertFrom-SecureString $Token; chatId = ConvertFrom-SecureString $ChatId }
    $temporary = Join-Path $Context.PrivateDirectory ([Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::WriteAllText($temporary, ($packet | ConvertTo-Json -Depth 3), [Text.UTF8Encoding]::new($false))
        [IO.File]::Move($temporary, (Join-Path $Context.PrivateDirectory 'telegram.dpapi.json'), $true)
    }
    finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force } }
}

function Read-TrendBotCredentials {
    param($Context)
    $token = $null
    $chat = $null
    try {
        $packet = Get-Content -LiteralPath (Join-Path $Context.PrivateDirectory 'telegram.dpapi.json') -Raw | ConvertFrom-Json -DateKind String
        if ($packet.version -ne 1) { throw 'Unsupported credential format.' }
        $token = ConvertTo-SecureString $packet.token
        $chat = ConvertTo-SecureString $packet.chatId
        $values = @{
            TRADINGBOT_TELEGRAM_BOT_TOKEN = [pscredential]::new('telegram', $token).GetNetworkCredential().Password
            TRADINGBOT_TELEGRAM_CHAT_ID = [pscredential]::new('telegram', $chat).GetNetworkCredential().Password
        }
        if ($values.TRADINGBOT_TELEGRAM_BOT_TOKEN -cnotmatch '^[0-9]+:[A-Za-z0-9_-]+$' -or
            $values.TRADINGBOT_TELEGRAM_CHAT_ID -cnotmatch '^-?[0-9]+$') { throw 'Invalid Telegram values.' }
        return $values
    }
    catch { throw 'Cannot load Telegram credentials for this Windows user. Use Credentials to enter them securely.' }
    finally {
        if ($null -ne $token) { $token.Dispose() }
        if ($null -ne $chat) { $chat.Dispose() }
    }
}

function Set-TrendBotCredentialsInteractively {
    param($Context)
    $token = Read-Host 'Telegram bot token (hidden; Windows user-scoped DPAPI)' -AsSecureString
    $chat = $null
    try {
        $chat = Read-Host 'Telegram chat ID (hidden)' -AsSecureString
        Save-TrendBotCredentials $Context $token $chat
        $check = Read-TrendBotCredentials $Context
        $check.Clear()
        Write-Host '[OK] Encrypted for this Windows user/machine; no plaintext credential file.'
    }
    finally {
        $token.Dispose()
        if ($null -ne $chat) { $chat.Dispose() }
    }
}

function Start-TrendBotLocal {
    param($Context, [switch]$Resume)
    $state = Get-TrendBotState $Context
    if ($state.State -in @('Running', 'Stopping')) { return $state }
    $guard = [IO.File]::Open((Join-Path $Context.Directory 'windows-launcher-control.lock'),
        [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $state = Get-TrendBotState $Context
        if ($state.State -in @('Running', 'Stopping')) { return $state }
        if ($state.State -in @('Conflict', 'BusyUnverified', 'IdentityMismatch', 'Expired')) {
            throw "Start refused: $($state.State). Original deadline and existing processes are preserved."
        }
        if ($state.StopRequested -and -not $Resume) { throw 'A stop request exists. Resume requires explicit confirmation.' }
        $credentials = if ($Context.Receipt.telegram) { Read-TrendBotCredentials $Context } else {
            @{ TRADINGBOT_TELEGRAM_BOT_TOKEN = $null; TRADINGBOT_TELEGRAM_CHAT_ID = $null }
        }
        try {
            $credentials.CREDENTIALS_DIRECTORY = $null
            $stamp = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffffffZ')
            $stdout = Join-Path $Context.Directory "launcher-$stamp.stdout.log"
            $stderr = Join-Path $Context.Directory "launcher-$stamp.stderr.log"
            $runner = Join-Path $Context.Root 'tools/run-research-profile.ps1'
            $workerArgs = @('-NoProfile', '-File', $runner, '-Profile', 'experimental',
                '-DotnetPath', $Context.Dotnet, '-AppPath', $Context.App)
            if ($Context.Continuous) {
                $workerArgs += '-Continuous'
            }
            else {
                $workerArgs += @('-Until', $Context.Receipt.deadlineUtc)
            }
            if ($Context.MarketData -ceq 'okx') {
                $workerArgs += @('-MarketData', 'okx')
            }
            if ($Context.Receipt.telegram) { $workerArgs += '-EnableTelegram' }
            if ($state.StopRequested) { Remove-Item -LiteralPath $Context.StopFile }
            $worker = Start-Process -FilePath (Get-Process -Id $PID).Path -WorkingDirectory $Context.Root `
                -ArgumentList @($workerArgs | ForEach-Object { '"' + $_ + '"' }) -Environment $credentials `
                -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
        }
        finally { $credentials.Clear() }
        $record = @{ pid = $null; processCreatedUtc = $null; stdout = $stdout; stderr = $stderr }
        [IO.File]::WriteAllText((Join-Path $Context.Directory 'windows-launcher-last-start.json'),
            ($record | ConvertTo-Json -Depth 3), [Text.UTF8Encoding]::new($false))
        $limit = [DateTimeOffset]::UtcNow.AddSeconds(15)
        do {
            $state = Get-TrendBotState $Context
            if ($state.State -eq 'Running') {
                $record = @{ pid = $state.Pid; processCreatedUtc = $state.ProcessCreatedUtc; stdout = $stdout; stderr = $stderr }
                [IO.File]::WriteAllText((Join-Path $Context.Directory 'windows-launcher-last-start.json'),
                    ($record | ConvertTo-Json -Depth 3), [Text.UTF8Encoding]::new($false))
                return $state
            }
            if ($worker.HasExited) { throw 'The profile launcher exited before the runtime started. Inspect its local log.' }
            Start-Sleep -Milliseconds 100
        } while ([DateTimeOffset]::UtcNow -lt $limit)
        throw 'Runtime startup is unverified. No second instance will be started while its profile lock is held.'
    }
    finally { $guard.Dispose() }
}

function Stop-TrendBotLocal {
    param($Context)
    $guard = [IO.File]::Open((Join-Path $Context.Directory 'windows-launcher-control.lock'),
        [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $state = Get-TrendBotState $Context
        if ($state.MatchingProcessCount -ne 1) { throw 'No uniquely verified experiment process; no stop request was written.' }
        [IO.File]::WriteAllText($Context.StopFile, 'Graceful stop requested by local launcher.', [Text.UTF8Encoding]::new($false))
        Get-TrendBotState $Context
    }
    finally { $guard.Dispose() }
}

function Get-TrendBotLogPaths {
    param($Context)
    $state = Get-TrendBotState $Context
    $recordPath = Join-Path $Context.Directory 'windows-launcher-last-start.json'
    if (Test-Path -LiteralPath $recordPath) {
        $record = Get-Content -LiteralPath $recordPath -Raw | ConvertFrom-Json -DateKind String
        foreach ($path in @($record.stdout, $record.stderr)) {
            if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($path)) -ine $Context.Directory -or
                [IO.Path]::GetFileName($path) -cnotmatch '^launcher-[0-9TZ]+\.(stdout|stderr)\.log$') {
                throw 'The launcher log record is not bound to this experiment directory.'
            }
        }
        if ($state.MatchingProcessCount -eq 0 -or
            ($record.pid -eq $state.Pid -and $record.processCreatedUtc -eq $state.ProcessCreatedUtc)) {
            return @($record.stdout, $record.stderr)
        }
    }
    @((Join-Path $Context.Directory 'runtime.stdout.log'), (Join-Path $Context.Directory 'runtime.stderr.log'))
}

function Get-TrendBotLatestChart {
    param($Context)
    $chart = Get-ChildItem -LiteralPath ($Context.Journal + '.charts') -Filter '*.svg' -File |
        Sort-Object LastWriteTimeUtc, Name -Descending | Select-Object -First 1
    if ($null -eq $chart) { throw 'No saved market chart is available yet.' }
    $chart.FullName
}

function Export-TrendBotStatistics {
    param($Context)
    $reports = [Collections.Generic.List[string]]::new()
    foreach ($symbol in @('BTCUSDT', 'ETHUSDT', 'SOLUSDT', 'BNBUSDT', 'XRPUSDT')) {
        foreach ($timeframe in @('30m', '1h')) {
            $report = & $Context.Dotnet $Context.App signal-only render --journal $Context.Journal --symbol $symbol --format console --timeframe $timeframe
            if ($LASTEXITCODE -ne 0) { throw 'The existing read-only statistics renderer failed.' }
            $reports.Add(($report -join [Environment]::NewLine))
        }
    }
    Initialize-TrendBotPrivateDirectory $Context
    $path = Join-Path $Context.PrivateDirectory 'statistics.txt'
    [IO.File]::WriteAllText($path, ($reports -join ([Environment]::NewLine + [Environment]::NewLine)), [Text.UTF8Encoding]::new($true))
    $path
}

function Install-TrendBotShortcut {
    param($Context, [string]$Desktop = [Environment]::GetFolderPath('DesktopDirectory'))
    $path = Join-Path $Desktop 'TrendBot Local.lnk'
    $shell = New-Object -ComObject WScript.Shell
    try {
        $shortcut = $shell.CreateShortcut($path)
        $scriptPath = Join-Path $Context.Root 'tools/trendbot-local.ps1'
        if ((Test-Path -LiteralPath $path) -and $shortcut.Arguments -notlike "*$scriptPath*") {
            throw 'An unrelated desktop shortcut already uses this name; it was not overwritten.'
        }
        $shortcut.TargetPath = (Get-Process -Id $PID).Path
        $shortcut.Arguments = '-NoProfile -File "' + $scriptPath + '"'
        $shortcut.WorkingDirectory = $Context.Root
        $shortcut.Description = 'TrendBot local Signal-only controls; existing experiment and original deadline'
        $shortcut.IconLocation = Join-Path $env:WINDIR 'System32/shell32.dll,13'
        $shortcut.WindowStyle = 1
        $shortcut.Save()
    }
    finally { [Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) | Out-Null }
    $path
}

function Invoke-TrendBotAction {
    param($Context, [string]$Name)
    switch ($Name) {
        'Status' { Get-TrendBotState $Context | ConvertTo-Json -Depth 4 }
        'Start' {
            $state = Get-TrendBotState $Context
            $resume = $false
            if ($state.State -in @('Stopped', 'StoppedByRequest')) {
                if ($Context.Receipt.telegram -and -not (Test-Path -LiteralPath (Join-Path $Context.PrivateDirectory 'telegram.dpapi.json'))) {
                    Set-TrendBotCredentialsInteractively $Context
                }
                if ($state.StopRequested) { $resume = (Read-Host 'Resume with the ORIGINAL deadline? [y/N]') -eq 'y' }
            }
            Start-TrendBotLocal $Context -Resume:$resume | ConvertTo-Json -Depth 4
        }
        'Stop' { Stop-TrendBotLocal $Context | ConvertTo-Json -Depth 4 }
        'Chart' { Start-Process -FilePath (Get-TrendBotLatestChart $Context) }
        'Statistics' { Start-Process notepad.exe -ArgumentList ('"' + (Export-TrendBotStatistics $Context) + '"') }
        'Journal' {
            $logs = @(Get-TrendBotLogPaths $Context)
            Start-Process notepad.exe -ArgumentList ('"' + $logs[0] + '"')
            if ((Test-Path -LiteralPath $logs[1]) -and (Get-Item -LiteralPath $logs[1]).Length -gt 0) {
                Start-Process notepad.exe -ArgumentList ('"' + $logs[1] + '"')
            }
        }
        'Credentials' { Set-TrendBotCredentialsInteractively $Context }
        'InstallShortcut' { Install-TrendBotShortcut $Context }
    }
}

if ($MyInvocation.InvocationName -eq '.') { return }
try {
    if (-not $IsWindows -or $PSVersionTable.PSVersion -lt [version]'7.5') { throw 'PowerShell 7.5+ on Windows is required.' }
    $context = Get-TrendBotContext
    if ($Action -ne 'Menu') { Invoke-TrendBotAction $context $Action; exit 0 }
    $actions = @{ '1' = 'Start'; '2' = 'Stop'; '3' = 'Status'; '4' = 'Chart'; '5' = 'Statistics'; '6' = 'Journal'; '7' = 'Credentials' }
    do {
        $state = Get-TrendBotState $context
        Write-Host "`nTrendBot | EXPERIMENTAL - EDGE NOT CONFIRMED | Signal-only"
        Write-Host "Process: $($state.State); PID: $($state.Pid); deadline UTC: $($state.DeadlineUtc)"
        Write-Host 'Process status is not a market-data health verdict.'
        Write-Host 'Closing this menu does NOT stop TrendBot.'
        Write-Host '1 Start/resume | 2 Graceful stop | 3 Status'
        Write-Host '4 Latest chart | 5 Statistics | 6 Journal'
        Write-Host '7 Telegram credentials | 0 Exit'
        $choice = Read-Host 'Select'
        if ($actions.ContainsKey($choice)) {
            try { Invoke-TrendBotAction $context $actions[$choice] }
            catch { Write-Host "[ERROR] $($_.Exception.Message)" }
        }
    } while ($choice -ne '0')
}
catch {
    [Console]::Error.WriteLine("Local launcher failed: $($_.Exception.Message)")
    exit 1
}
