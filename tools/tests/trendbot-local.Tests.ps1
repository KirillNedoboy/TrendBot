[CmdletBinding()]
param([string]$DotnetPath = (Join-Path $env:USERPROFILE '.dotnet/dotnet.exe'))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repository 'tools/trendbot-local.ps1')
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('TrendBot launcher fixture ' + [Guid]::NewGuid().ToString('N'))
$oldLocalAppData = $env:LOCALAPPDATA
$oldCredentialsDirectory = $env:CREDENTIALS_DIRECTORY
$context = $null
$passed = 0

function Assert-Launcher {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}
function Expect-LauncherFailure {
    param([scriptblock]$Operation)
    $failed = $false
    try { & $Operation | Out-Null } catch { $failed = $true }
    Assert-Launcher $failed 'A guarded action unexpectedly succeeded.'
}
function Wait-FixtureExit {
    param([int]$ProcessId)
    $limit = [DateTimeOffset]::UtcNow.AddSeconds(5)
    while ((Get-Process -Id $ProcessId -ErrorAction SilentlyContinue) -and [DateTimeOffset]::UtcNow -lt $limit) {
        Start-Sleep -Milliseconds 50
    }
    Assert-Launcher ($null -eq (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) 'Fixture did not stop gracefully.'
}
function Pass-Fixture {
    param([string]$Name)
    $script:passed++
    Write-Output "PASS $Name"
}

function Invoke-DesktopFixtureAction {
    param([string]$Name)
    $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in @('-NoProfile', '-NonInteractive', '-File', $bridge,
        '-Repository', $fixtureRoot, '-Mode', 'Local', '-Action', $Name)) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $reply = $process.StandardOutput.ReadLineAsync()
        Assert-Launcher ($reply.Wait(10000)) 'Desktop did not publish its response frame.'
        Assert-Launcher ($process.WaitForExit(3000)) 'Desktop controller did not exit independently of the worker.'
        Assert-Launcher ($process.ExitCode -eq 0) 'Desktop controller failed.'
        return $reply.Result | ConvertFrom-Json
    }
    finally { $process.Dispose() }
}

try {
    $env:LOCALAPPDATA = Join-Path $fixtureRoot 'private'
    $env:CREDENTIALS_DIRECTORY = 'synthetic-parent-value-must-not-reach-child'
    $directory = Join-Path $fixtureRoot 'artifacts/trendbot-bober-experimental-local'
    $runtime = Join-Path $directory 'runtime'
    $tools = Join-Path $fixtureRoot 'tools'
    $source = Join-Path $fixtureRoot 'fixture-source'
    foreach ($path in @($runtime, $tools, $source)) { [IO.Directory]::CreateDirectory($path) | Out-Null }
    foreach ($name in @('trendbot-local.ps1', 'run-research-profile.ps1')) {
        Copy-Item -LiteralPath (Join-Path $repository "tools/$name") -Destination $tools
    }
    Copy-Item -LiteralPath (Join-Path $repository 'signal-only.experimental-local.example.json') -Destination $fixtureRoot
    [IO.File]::WriteAllText((Join-Path $source 'NuGet.Config'), '<configuration><packageSources><clear /></packageSources></configuration>')
    [IO.File]::WriteAllText((Join-Path $source 'fixture.csproj'), '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><AssemblyName>TradingBot.App</AssemblyName></PropertyGroup></Project>')
    [IO.File]::WriteAllText((Join-Path $source 'Program.cs'), @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
var options = new Dictionary<string, string>();
for (int i = 1; i < args.Length; i += 2) options.Add(args[i], args[i + 1]);
bool telegram = options.ContainsKey("--telegram-state");
if (telegram
    ? Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_BOT_TOKEN") != "123456:synthetic_launcher_fixture" ||
      Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_CHAT_ID") != "-1000000000"
    : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_BOT_TOKEN")) ||
      !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TRADINGBOT_TELEGRAM_CHAT_ID"))) return 3;
if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY"))) return 3;
string state = Path.GetDirectoryName(options["--stop-file"]);
using var guard = new FileStream(Path.Combine(state, "signal-journal.sqlite.run-lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
File.AppendAllText(Path.Combine(state, "fixture-starts.txt"), "isolated-fixture-no-market-data\n");
Console.WriteLine("ISOLATED LAUNCHER FIXTURE - no signals, network or market data");
DateTimeOffset end = DateTimeOffset.UtcNow.AddSeconds(30);
while (!File.Exists(options["--stop-file"]) && DateTimeOffset.UtcNow < end) Thread.Sleep(20);
Console.WriteLine("graceful-stop; synthetic unfinished journal unchanged");
return File.Exists(options["--stop-file"]) ? 0 : 4;
'@)
    & $DotnetPath build (Join-Path $source 'fixture.csproj') -c Release -o $runtime --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw 'Isolated process fixture build failed.' }
    $until = [DateTimeOffset]::UtcNow.AddMinutes(20).ToString('o')
    $receipt = @{
        pid = 1; startUtc = [DateTimeOffset]::UtcNow.ToString('o'); deadlineUtc = $until
        executable = $DotnetPath; workingDirectory = $fixtureRoot; execution = 'none'; telegram = $true
        stopFile = Join-Path $directory 'stop.request'
        args = @((Join-Path $runtime 'TradingBot.App.dll'), 'signal-only', '--config', 'signal-only.experimental-local.example.json',
            '--telegram-state', 'artifacts/trendbot-bober-experimental-local/telegram-delivery.sqlite', '--until', $until,
            '--stop-file', 'artifacts/trendbot-bober-experimental-local/stop.request')
    }
    $receiptPath = Join-Path $directory 'launch.json'
    [IO.File]::WriteAllText($receiptPath, ($receipt | ConvertTo-Json -Depth 4))
    $context = Get-TrendBotContext -Root $fixtureRoot
    $initialReceiptHash = (Get-FileHash -LiteralPath $receiptPath).Hash
    [IO.File]::WriteAllText($context.Journal, 'synthetic unfinished scenarios - not a real journal')
    $journalHash = (Get-FileHash -LiteralPath $context.Journal).Hash

    $token = ConvertTo-SecureString '123456:synthetic_launcher_fixture' -AsPlainText -Force
    $chat = ConvertTo-SecureString '-1000000000' -AsPlainText -Force
    try { Save-TrendBotCredentials $context $token $chat } finally { $token.Dispose(); $chat.Dispose() }
    $credentialPath = Join-Path $context.PrivateDirectory 'telegram.dpapi.json'
    $cipher = [IO.File]::ReadAllText($credentialPath)
    Assert-Launcher (-not $cipher.Contains('synthetic_launcher_fixture') -and -not $cipher.Contains('-1000000000')) 'Credentials were saved in plaintext.'
    $values = Read-TrendBotCredentials $context
    Assert-Launcher ($values.TRADINGBOT_TELEGRAM_CHAT_ID -ceq '-1000000000') 'Encrypted credential round-trip failed.'
    $values.Clear()
    Assert-Launcher (Get-Acl -LiteralPath $context.PrivateDirectory).AreAccessRulesProtected 'Credential directory inherited unrelated access.'
    Pass-Fixture 'DPAPI round-trip, no plaintext and user-only ACL'

    $invalidToken = ConvertTo-SecureString 'not-a-token' -AsPlainText -Force
    $validChat = ConvertTo-SecureString '-1000000000' -AsPlainText -Force
    try { Expect-LauncherFailure { Save-TrendBotCredentials $context $invalidToken $validChat } }
    finally { $invalidToken.Dispose(); $validChat.Dispose() }
    Assert-Launcher ([IO.File]::ReadAllText($credentialPath) -ceq $cipher) 'Invalid replacement destroyed valid encrypted credentials.'
    Pass-Fixture 'invalid replacement preserves existing encrypted credentials'

    [IO.File]::WriteAllText($credentialPath, '{"version":1,"token":"corrupt","chatId":"corrupt"}')
    Expect-LauncherFailure { Read-TrendBotCredentials $context }
    [IO.File]::WriteAllText($credentialPath, $cipher)
    Pass-Fixture 'corrupt credentials fail closed'

    $charts = $context.Journal + '.charts'
    [IO.Directory]::CreateDirectory($charts) | Out-Null
    $older = Join-Path $charts 'older.svg'
    $newer = Join-Path $charts 'newer.svg'
    [IO.File]::WriteAllText($older, '<svg xmlns="http://www.w3.org/2000/svg"/>')
    [IO.File]::WriteAllText($newer, '<svg xmlns="http://www.w3.org/2000/svg"/>')
    [IO.File]::SetLastWriteTimeUtc($older, [DateTime]::UtcNow.AddMinutes(-1))
    Assert-Launcher ((Get-TrendBotLatestChart $context) -eq $newer) 'Latest saved chart selection was stale.'
    Pass-Fixture 'latest saved chart selection'

    $started = Start-TrendBotLocal $context
    Assert-Launcher ($started.State -eq 'Running' -and $started.Pid -gt 0) 'Actual isolated process was not recognized.'
    $nativePid = $started.Pid
    $limit = [DateTimeOffset]::UtcNow.AddSeconds(3)
    $startCountPath = Join-Path $directory 'fixture-starts.txt'
    while (-not (Test-Path -LiteralPath $startCountPath) -and [DateTimeOffset]::UtcNow -lt $limit) { Start-Sleep -Milliseconds 50 }
    Assert-Launcher (Test-Path -LiteralPath $startCountPath) 'Native fixture did not receive its process-only credential environment.'
    Pass-Fixture 'real isolated start with child-only credential environment'

    $again = Start-TrendBotLocal $context
    Assert-Launcher ($again.Pid -eq $nativePid -and @(Get-Content -LiteralPath $startCountPath).Count -eq 1) 'A second native instance started.'
    Assert-Launcher ((Get-FileHash -LiteralPath $receiptPath).Hash -eq $initialReceiptHash) 'Original experiment deadline/receipt was rewritten.'
    Pass-Fixture 'already-running start is idempotent and receipt stays immutable'

    $realProcess = Get-CimInstance Win32_Process -Filter "ProcessId=$nativePid"
    $context.Receipt.pid = $nativePid
    $context.Receipt.startUtc = [DateTimeOffset]::UtcNow.AddHours(-1).ToString('o')
    $unbound = Get-TrendBotState $context
    Assert-Launcher ($null -eq $unbound.Pid -and $unbound.State -eq 'BusyUnverified') 'Recycled PID was accepted as the original process.'
    Expect-LauncherFailure { Stop-TrendBotLocal $context }
    Assert-Launcher (-not (Test-Path -LiteralPath $context.StopFile)) 'Unverified PID received a stop request.'
    $context.Receipt.pid = 1
    $context.Receipt.startUtc = $receipt.startUtc
    Pass-Fixture 'PID reuse guard refuses an unverified stop'

    function Get-CimInstance { param($ClassName, $Filter); [pscustomobject]@{
        ExecutablePath = $realProcess.ExecutablePath; CommandLine = $realProcess.CommandLine + ' --foreign-profile true'
        ProcessId = $nativePid; CreationDate = $realProcess.CreationDate
    } }
    try {
        Assert-Launcher ((Get-TrendBotState $context).State -eq 'BusyUnverified') 'Foreign command line was accepted.'
        Expect-LauncherFailure { Start-TrendBotLocal $context }
        Expect-LauncherFailure { Stop-TrendBotLocal $context }
    }
    finally { Remove-Item Function:Get-CimInstance }
    Pass-Fixture 'foreign command line and held runtime lock fail closed'

    $stopping = Stop-TrendBotLocal $context
    Assert-Launcher ($stopping.State -in @('Stopping', 'StoppedByRequest')) 'Graceful stop did not request the existing marker contract.'
    Wait-FixtureExit $nativePid
    Assert-Launcher ((Get-FileHash -LiteralPath $context.Journal).Hash -eq $journalHash) 'Stop changed unfinished journal state.'
    Pass-Fixture 'graceful stop preserves unfinished state'

    $stopStamp = (Get-Item -LiteralPath $context.StopFile).LastWriteTimeUtc
    Expect-LauncherFailure { Stop-TrendBotLocal $context }
    Assert-Launcher ((Get-Item -LiteralPath $context.StopFile).LastWriteTimeUtc -eq $stopStamp) 'A stopped process caused a new stop mutation.'
    Expect-LauncherFailure { Start-TrendBotLocal $context }
    Pass-Fixture 'stopped process and unconfirmed resume do not mutate stop state'

    $limit = [DateTimeOffset]::UtcNow.AddSeconds(3)
    while ((Test-TrendBotLock (Join-Path $directory 'research-profile.lock')) -and [DateTimeOffset]::UtcNow -lt $limit) { Start-Sleep -Milliseconds 50 }
    $resumed = Start-TrendBotLocal $context -Resume
    Assert-Launcher ($resumed.State -eq 'Running' -and $resumed.DeadlineUtc -eq $started.DeadlineUtc) 'Resume reset the experiment deadline.'
    Stop-TrendBotLocal $context | Out-Null
    Wait-FixtureExit $resumed.Pid
    Pass-Fixture 'explicit resume retains original deadline and independent process ownership'

    $context.Until = [DateTimeOffset]::UtcNow.AddSeconds(-1)
    Expect-LauncherFailure { Start-TrendBotLocal $context -Resume }
    Assert-Launcher (@(Get-Content -LiteralPath $startCountPath).Count -eq 2) 'Expired experiment started a new runtime.'
    Pass-Fixture 'expired experiment cannot start a fresh 48-hour run'

    $receipt.telegram = $false
    $receipt.args = @((Join-Path $runtime 'TradingBot.App.dll'), 'signal-only', '--config', 'signal-only.experimental-local.example.json',
        '--until', $until, '--stop-file', 'artifacts/trendbot-bober-experimental-local/stop.request')
    [IO.File]::WriteAllText($receiptPath, ($receipt | ConvertTo-Json -Depth 4))
    Remove-Item -LiteralPath $credentialPath
    $context = Get-TrendBotContext -Root $fixtureRoot
    $public = Start-TrendBotLocal $context -Resume
    Assert-Launcher ($public.State -eq 'Running') 'Public-only runtime required Telegram credentials.'
    $publicAgain = Start-TrendBotLocal $context
    Assert-Launcher ($publicAgain.Pid -eq $public.Pid) 'Public-only start duplicated the runtime.'
    Stop-TrendBotLocal $context | Out-Null
    Wait-FixtureExit $public.Pid
    Assert-Launcher ((Get-FileHash -LiteralPath $context.Journal).Hash -eq $journalHash) 'Public-only lifecycle mutated unfinished journal evidence.'
    Pass-Fixture 'public-only receipt starts without credentials, rejects duplicates and stops gracefully'

    $bridge = Join-Path $repository 'tools/trendbot-desktop-runtime.ps1'
    $denied = @(& pwsh -NoProfile -File $bridge -Repository $fixtureRoot -Mode Experiment -Action Stop 2>&1)
    Assert-Launcher ($LASTEXITCODE -eq 1) 'Desktop allowed a mutation of its experiment attachment.'
    Pass-Fixture 'Desktop experiment attachment rejects mutation before runtime control'
    $notPrepared = Invoke-DesktopFixtureAction 'Status'
    Assert-Launcher ($notPrepared.State -eq 'NotPrepared') 'Missing local workspace did not report NotPrepared.'
    Assert-Launcher (-not (Test-Path -LiteralPath (Join-Path $fixtureRoot 'artifacts/trendbot-desktop-local'))) 'A read-only status check created a workspace.'
    $desktopStarted = Invoke-DesktopFixtureAction 'Start'
    Assert-Launcher ($desktopStarted.State -eq 'Running') 'Isolated Desktop bridge failed to start.'
    Assert-Launcher ($null -eq $desktopStarted.DeadlineUtc) 'Continuous local Desktop session unexpectedly carried an experiment deadline.'
    $desktopAgain = Invoke-DesktopFixtureAction 'Start'
    Assert-Launcher ($desktopAgain.Pid -eq $desktopStarted.Pid) 'Desktop bridge started a second local instance.'
    $desktopStopped = Invoke-DesktopFixtureAction 'Stop'
    Assert-Launcher ($desktopStopped.State -in @('Stopping', 'StoppedByRequest')) 'Desktop bridge did not request a graceful stop.'
    Wait-FixtureExit $desktopStarted.Pid
    $desktopResumed = Invoke-DesktopFixtureAction 'Start'
    Assert-Launcher ($desktopResumed.State -eq 'Running' -and $null -eq $desktopResumed.DeadlineUtc) 'Continuous local Desktop session failed to resume.'
    $desktopStoppedAgain = Invoke-DesktopFixtureAction 'Stop'
    Assert-Launcher ($desktopStoppedAgain.State -in @('Stopping', 'StoppedByRequest')) 'Resumed continuous Desktop bridge did not stop gracefully.'
    Wait-FixtureExit $desktopResumed.Pid
    Assert-Launcher (-not (Test-Path -LiteralPath $credentialPath)) 'Public Desktop workspace required or copied Telegram credentials.'
    Pass-Fixture 'isolated continuous Desktop bridge handles absent state, start, duplicate prevention, resume and graceful stop without Telegram'

    $desktop = Join-Path $fixtureRoot 'desktop'
    [IO.Directory]::CreateDirectory($desktop) | Out-Null
    $shortcutPath = Install-TrendBotShortcut $context -Desktop $desktop
    $shell = New-Object -ComObject WScript.Shell
    try {
        $shortcut = $shell.CreateShortcut($shortcutPath)
        Assert-Launcher ($shortcut.WorkingDirectory -eq $fixtureRoot -and $shortcut.Arguments.Contains('tools\trendbot-local.ps1')) 'Shortcut lost the repository/launcher binding.'
        $shortcut.Arguments = '-NoProfile -File "unrelated.ps1"'
        $shortcut.Save()
        Expect-LauncherFailure { Install-TrendBotShortcut $context -Desktop $desktop }
        Assert-Launcher ($shell.CreateShortcut($shortcutPath).Arguments.Contains('unrelated.ps1')) 'Unrelated shortcut was overwritten.'
    }
    finally { [Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) | Out-Null }
    Pass-Fixture 'desktop shortcut binding and unrelated-shortcut protection'
    Write-Output "All $passed local launcher fixtures passed; no production runtime, network or credentials used."
}
finally {
    $env:LOCALAPPDATA = $oldLocalAppData
    $env:CREDENTIALS_DIRECTORY = $oldCredentialsDirectory
    foreach ($process in @(Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='pwsh.exe'" | Where-Object {
        $_.CommandLine -and $_.CommandLine.Contains($fixtureRoot)
    })) {
        Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $fixtureRoot) { Remove-Item -LiteralPath $fixtureRoot -Recurse -Force }
}
