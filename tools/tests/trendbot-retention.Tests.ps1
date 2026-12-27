
#Requires -Version 7.4
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$tool = Join-Path (Split-Path -Parent $PSScriptRoot) 'trendbot-retention.ps1'
$fixture = [guid]::NewGuid()
$base = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'TrendBot\RetentionFixtures\v1'
$root = Join-Path $base $fixture.ToString('D')
[void][IO.Directory]::CreateDirectory($root)
$now = [datetime]::UtcNow
$tests = 0

function Assert-Test([bool]$ok, [string]$label) {
    if (-not $ok) { throw "FAIL: $label" }
    $script:tests++
    "PASS: $label"
}

function New-Run([string]$kind, [string]$name, [int]$days, [switch]$Pinned, [switch]$WithoutReceipt, [switch]$NoOwner, [switch]$WrongOwner) {
    $id = [guid]::NewGuid().ToString('D')
    $classDir = Join-Path $root $kind
    [void][IO.Directory]::CreateDirectory($classDir)
    $path = Join-Path $classDir $id
    $ownerPath = Join-Path $classDir ($id + '.owner')
    $nonce = [guid]::NewGuid().ToString('D')
    $owner = $null
    if (-not $NoOwner) {
        $owner = [IO.File]::Open($ownerPath, 'CreateNew', 'ReadWrite', 'None')
        $encoded = [Text.Encoding]::ASCII.GetBytes($(if ($WrongOwner) { [guid]::NewGuid().ToString('D') } else { $nonce }))
        $owner.Write($encoded, 0, $encoded.Length)
    }
    try {
        $dir = [IO.Directory]::CreateDirectory($path)
    $payload = Join-Path $path $name
    [IO.File]::WriteAllText($payload, 'fixture')
    $closed = $now.AddDays(-$days)
    [IO.File]::SetLastWriteTimeUtc($payload, $closed.AddSeconds(-1))
    if (-not $WithoutReceipt) {
        $receipt = @{
            version = 1; runId = $id; kind = $kind; state = 'Closed'; disposable = $true; preserve = [bool]$Pinned;
            ownerPid = [int]::MaxValue; ownerStartUtc = $closed.AddDays(-1).ToString('o');
            ownerNonce = $nonce; closedUtc = $closed.ToString('o');
            files = @(@{ name = $name; bytes = [IO.FileInfo]::new($payload).Length })
        }
        [IO.File]::WriteAllText((Join-Path $path 'retention.json'), ($receipt | ConvertTo-Json -Depth 5))
    }
        [pscustomobject]@{ Directory = $dir; File = $payload; Run = $id; Owner = $ownerPath }
    }
    finally { if ($owner) { $owner.Dispose() } }
}

function Entry($summary, $run, [string]$action) {
    return @($summary.Entries | Where-Object { $_.Run -eq $run.Run -and $_.Action -eq $action }).Count -gt 0
}

$junction = $null
try {
    $scratch = New-Run scratch build-candidate.dll 9
    $fresh = New-Run scratch build-fresh.dll 2
    $bad = New-Run scratch market-history.sqlite 10
    $unbound = New-Run scratch build-unknown.dll 10 -WithoutReceipt
    $pinned = New-Run scratch build-pinned.dll 20 -Pinned
    $marker = New-Run scratch build-active.dll 10
    [IO.File]::WriteAllText((Join-Path $marker.Directory.FullName 'owner.active'), 'active')
    $link = New-Run scratch build-hardlinked.dll 10
    $outside = Join-Path $root 'outside.dll'
    [void](New-Item -ItemType HardLink -Path $outside -Target $link.File)
    $lock = New-Run scratch build-locked.dll 12
    $ownerLock = New-Run scratch build-owner-locked.dll 12
    $ownerMissing = New-Run scratch build-owner-missing.dll 10 -NoOwner
    $ownerWrong = New-Run scratch build-owner-wrong.dll 10 -WrongOwner
    $log1 = New-Run logs stdout.log 1
    $log2 = New-Run logs stderr.log 2
    $log3 = New-Run logs stdout.log 3
    $log4 = New-Run logs runtime-start.log 20
    $capture = New-Run capture capture-000001.jsonl.gz 4
    $capture2 = New-Run capture capture-000002.jsonl.gz 2
    $protected = New-Run archive capture-000001.jsonl.gz 9
    $outsideJunction = [IO.Directory]::CreateDirectory((Join-Path $root 'outside-store'))
    $junction = Join-Path (Join-Path $root 'scratch') ([guid]::NewGuid().ToString('D'))
    [void](New-Item -ItemType Junction -Path $junction -Target $outsideJunction.FullName)

    $held = [IO.File]::Open($lock.File, 'Open', 'ReadWrite', 'None')
    $heldOwner = [IO.File]::Open($ownerLock.Owner, 'Open', 'ReadWrite', 'None')
    try {
        $report = (& $tool -FixtureId $fixture -IncludeTestCaptures | ConvertFrom-Json)
        if ($report.Mode -ne 'Report') { throw 'Unexpected report mode.' }
        Assert-Test ((Entry $report $scratch 'WouldDelete') -and (Test-Path -LiteralPath $scratch.File)) 'report proposes old scratch without editing'
        Assert-Test (-not (Entry $report $fresh 'WouldDelete')) 'fresh scratch stays'
        Assert-Test ((Entry $report $bad 'Skipped') -and (Entry $report $unbound 'Skipped')) 'unregistered and database excluded'
        Assert-Test ((Entry $report $pinned 'Skipped') -and (Entry $report $marker 'Skipped')) 'pinned and active owner marker excluded'
        Assert-Test ((Entry $report $link 'Skipped') -and (Entry $report $lock 'Skipped')) 'hardlink and exclusive live file lock excluded'
        Assert-Test ((Entry $report $ownerLock 'Skipped') -and (Entry $report $ownerMissing 'Skipped') -and (Entry $report $ownerWrong 'Skipped')) 'owner lease must be exclusive, present and match the nonce'
        Assert-Test (@($report.Entries | Where-Object { $_.Run -eq (Split-Path -Leaf $junction) -and $_.Action -eq 'Skipped' }).Count -eq 1) 'junction not followed'
        Assert-Test ((Entry $report $log1 'Keep') -and (Entry $report $log2 'Keep') -and (Entry $report $log3 'Keep') -and (Entry $report $log4 'WouldDelete')) 'three newest logs kept, older closed logs expire'
        Assert-Test ((Entry $report $capture 'WouldDelete') -and -not (Entry $report $capture2 'WouldDelete')) 'test capture TTL 3d'
        $applied = (& $tool -FixtureId $fixture -Apply -Confirm:$false | ConvertFrom-Json)
        Assert-Test ((Entry $applied $scratch 'Deleted') -and (Entry $applied $log4 'Deleted')) 'exact owned payloads deleted by handle'
        Assert-Test ((Entry $applied $capture 'OptInRequired') -and (Test-Path -LiteralPath $capture.File)) 'Apply alone does not delete captures'
        $optIn = (& $tool -FixtureId $fixture -Apply -IncludeTestCaptures -Confirm:$false | ConvertFrom-Json)
        Assert-Test ((Entry $optIn $capture 'Deleted') -and (Test-Path -LiteralPath $capture2.File)) 'explicit opted-in apply only removes eligible capture'
        Assert-Test ((Test-Path -LiteralPath (Join-Path $scratch.Directory.FullName 'retention.json')) -and -not (Test-Path -LiteralPath $scratch.File)) 'receipt and run directory remain'
        Assert-Test ((Test-Path -LiteralPath $bad.File) -and (Test-Path -LiteralPath $lock.File) -and (Test-Path -LiteralPath $link.File) -and (Test-Path -LiteralPath $outside) -and (Test-Path -LiteralPath $protected.File)) 'unknown, open, linked and protected payloads survive'
    }
    finally { $heldOwner.Dispose(); $held.Dispose() }
    $after = (& $tool -FixtureId $fixture | ConvertFrom-Json)
    Assert-Test (-not (Entry $after $scratch 'WouldDelete')) 'repeated report is idempotent for deleted payloads'
}
catch {
    if ($null -ne (Get-Variable report -ValueOnly -ErrorAction SilentlyContinue)) { $report | ConvertTo-Json -Depth 6 }
    if ($null -ne (Get-Variable applied -ValueOnly -ErrorAction SilentlyContinue)) { $applied | ConvertTo-Json -Depth 6 }
    throw
}
finally {
    $actual = [IO.Path]::GetFullPath($root)
    $checkedBase = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($base))
    if (-not [string]::Equals((Split-Path -Parent $actual), $checkedBase, [StringComparison]::OrdinalIgnoreCase) -or
        (Split-Path -Leaf $actual) -cne $fixture.ToString('D')) { throw 'Refusing fixture cleanup outside the expected root.' }
    # Remove only the synthetic junction itself before walking the subtree.
    if ($junction -and (Test-Path -LiteralPath $junction)) { [IO.Directory]::Delete($junction, $false) }
    if (@(Get-ChildItem -LiteralPath $actual -Force -Recurse -Attributes ReparsePoint).Count -ne 0) {
        throw 'Refusing fixture cleanup with an unexpected junction or symbolic link.'
    }
    Remove-Item -LiteralPath $actual -Recurse -Force
}
"$tests retention checks passed."
