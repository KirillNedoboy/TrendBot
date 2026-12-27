#requires -Version 7.5
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$script = Join-Path (Split-Path -Parent $PSScriptRoot) 'trendbot-release.ps1'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('trendbot-test-observer-rollback-' + [guid]::NewGuid().ToString('N'))
$state = Join-Path $fixture 'artifacts/strategy-proposal-observer-v1'
$lock = Join-Path $state 'observer.lock'
$null = [IO.Directory]::CreateDirectory($state)
[IO.File]::WriteAllText((Join-Path $fixture 'TradingBot.slnx'), '<Solution />')
function Assert([bool]$condition, [string]$reason) { if (!$condition) { throw $reason } }
function Assert-Fails([scriptblock]$operation, [string]$pattern) {
    $passed = $false
    try { & $operation | Out-Null } catch { $passed = $_.Exception.Message -match $pattern }
    Assert $passed "Expected refusal: $pattern"
}
$check = { & $script -Action CheckObserverRollback -WorkspaceRoot $fixture }
Assert-Fails $check 'observer lock could not be verified'
Assert (!(Test-Path -LiteralPath $lock)) 'Preflight created a missing lock.'
[IO.File]::WriteAllText($lock, '')
$writer = [IO.File]::Open($lock, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try { Assert-Fails $check 'exclusive observer lease' }
finally { $writer.Dispose() }

$differentFiles = @(
    'prospective-4h-BTCUSDT.json.candidate-cut-v1.pending',
    'Prospective-4H-UnknownContract.JSON.CANDIDATE-CUT-V1.PENDING',
    'prospective-4h-ETHUSDT.json.pending',
    'candidates.json.pending',
    'candidates.json.intent-v1.pending',
    'candidates.json.publish-v1.pending'
)
foreach ($name in $differentFiles) {
    $path = Join-Path $state $name
    [IO.File]::WriteAllText($path, 'not trusted or interpreted by guard')
    [IO.File]::SetAttributes($path, [IO.FileAttributes]::Hidden)
    Assert-Fails $check 'pending capture/candidate publication'
    Assert (([IO.File]::ReadAllText($path)) -ceq 'not trusted or interpreted by guard') "Preflight changed $name"
    [IO.File]::Delete($path)
}
# A matching directory is not valid evidence, but it is never silently overlooked.
$directoryMarker = Join-Path $state $differentFiles[0]
$null = [IO.Directory]::CreateDirectory($directoryMarker)
Assert-Fails $check 'pending capture/candidate publication'
Assert ([IO.Directory]::Exists($directoryMarker)) 'Preflight removed a directory.'
[IO.Directory]::Delete($directoryMarker)

[IO.File]::WriteAllText((Join-Path $state 'unrelated.pending'), 'not an owned marker')
[IO.File]::WriteAllText((Join-Path $state 'candidates.json'), 'invalid content; proof of no pending is not integrity')
$before = @(Get-ChildItem -LiteralPath $state -Force -File | Get-FileHash | Sort-Object Path)
$result = & $check | ConvertFrom-Json
Assert ($result.status -ceq 'NoPendingPublicationAtInspection' -and !$result.writerStarted -and !$result.committedDataVerified) 'Clean result overclaims or does not attest the bounded inspection.'
$after = @(Get-ChildItem -LiteralPath $state -Force -File | Get-FileHash | Sort-Object Path)
Assert (($before.Count -eq $after.Count) -and !(Compare-Object $before $after -Property Path, Hash)) 'Preflight changed state.'
$writer = [IO.File]::Open($lock, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
$writer.Dispose()
# Precisely 1024 entries succeeds. One more must fail without altering the
# fixture, including the lease, even when none of the added files is pending.
for ($i = 0; $i -lt 1021; $i++) {
    [IO.File]::WriteAllText((Join-Path $state "inert-$i.fixture"), '')
}
Assert (((& $check | ConvertFrom-Json).status) -ceq 'NoPendingPublicationAtInspection') 'Inventory cap rejected exactly 1024 entries.'
$last = Join-Path $state 'inert-over-cap.fixture'
[IO.File]::WriteAllText($last, 'preserve')
Assert-Fails $check 'state inventory limit exceeded'
Assert (([IO.File]::ReadAllText($last) -ceq 'preserve') -and
    ([IO.File]::ReadAllText($lock) -ceq '') -and
    (@(Get-ChildItem -LiteralPath $state -Force).Count -eq 1025)) 'Overflow inspection altered the state.'

# The alternate checkout has a normal solution marker, but its state root
# points at an unrelated directory. Refuse it before even attempting a lease.
$redirectedWorkspace = Join-Path $fixture 'redirected-workspace'
$redirectedArtifacts = Join-Path $redirectedWorkspace 'artifacts'
$redirectedState = Join-Path $redirectedArtifacts 'strategy-proposal-observer-v1'
$null = [IO.Directory]::CreateDirectory($redirectedArtifacts)
[IO.File]::WriteAllText((Join-Path $redirectedWorkspace 'TradingBot.slnx'), '<Solution />')
$null = New-Item -Path $redirectedState -ItemType Junction -Target $state
Assert-Fails { & $script -Action CheckObserverRollback -WorkspaceRoot $redirectedWorkspace } 'reparse point'
Assert ((Get-Item -LiteralPath $redirectedState).LinkType -eq 'Junction') 'Inspection changed the state junction.'

# Create a hard-linked lease without elevated symlink privileges. Both entries
# must remain untouched; the path proof rejects any non-single-link lock.
$alternateLock = Join-Path $fixture 'same-file.lock'
$null = New-Item -Path $alternateLock -ItemType HardLink -Target $lock
Assert-Fails $check 'existing observer lock could not be verified'
Assert (([IO.File]::ReadAllText($alternateLock) -ceq '') -and ([IO.File]::ReadAllText($lock) -ceq '')) 'Inspection changed a hard-linked lease.'

# A file symlink needs Developer Mode or creation privilege on some Windows
# hosts. Only that specific condition is optional; other errors still fail.
$linkedWorkspace = Join-Path $fixture 'linked-lease-workspace'
$linkedState = Join-Path $linkedWorkspace 'artifacts/strategy-proposal-observer-v1'
$linkedLease = Join-Path $linkedState 'observer.lock'
$leaseTarget = Join-Path $fixture 'lease-target.fixture'
$null = [IO.Directory]::CreateDirectory($linkedState)
[IO.File]::WriteAllText((Join-Path $linkedWorkspace 'TradingBot.slnx'), '<Solution />')
[IO.File]::WriteAllText($leaseTarget, 'preserve target')
$linkCreated = $false
try {
    $null = [IO.File]::CreateSymbolicLink($linkedLease, $leaseTarget)
    $linkCreated = $true
} catch {
    if (($_.Exception.GetBaseException().HResult -band 0xffff) -ne 1314) { throw }
    Write-Output 'UNSUPPORTED file symlink fixture: Windows requires symlink creation privilege or Developer Mode.'
}
if ($linkCreated) {
    Assert-Fails { & $script -Action CheckObserverRollback -WorkspaceRoot $linkedWorkspace } 'existing observer lock could not be verified'
    Assert (((Get-Item -LiteralPath $linkedLease).Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        ([IO.File]::ReadAllText($leaseTarget) -ceq 'preserve target')) 'Inspection changed the linked lease or its target.'
}
$passed = if ($linkCreated) { 15 } else { 14 }
Write-Output "PASS $passed observer rollback fixtures; no application was started."
