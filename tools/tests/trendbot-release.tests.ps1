#requires -Version 7.5
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$script = Join-Path (Split-Path -Parent $PSScriptRoot) 'trendbot-release.ps1'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('trendbot-release-test-' + [guid]::NewGuid().ToString('N'))
$desktop = Join-Path $fixture 'desktop'
$app = Join-Path $fixture 'app'
$releases = Join-Path $fixture 'releases'
$null = [IO.Directory]::CreateDirectory((Join-Path $desktop 'www'))
$null = [IO.Directory]::CreateDirectory($app)
$null = [IO.Directory]::CreateDirectory($releases)
function New-Payload([string]$dir, [string]$name) {
    $image = [byte[]]::new(512)
    $image[0] = 0x4d; $image[1] = 0x5a; $image[60] = 64
    $image[64] = 0x50; $image[65] = 0x45; $image[68] = 0x64; $image[69] = 0x86
    [IO.File]::WriteAllBytes((Join-Path $dir "$name.exe"), $image)
    [IO.File]::WriteAllText((Join-Path $dir "$name.dll"), 'fixture')
    [IO.File]::WriteAllText((Join-Path $dir "$name.deps.json"), '{"runtimeTarget":{"name":".NETCoreApp,Version=v10.0/win-x64"}}')
    [IO.File]::WriteAllText((Join-Path $dir "$name.runtimeconfig.json"), '{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}')
}
function New-DesktopNativeFixture([string]$dir, [string]$deps = '{"runtimeTarget":{"name":".NETCoreApp,Version=v10.0/win-x64"},"targets":{".NETCoreApp,Version=v10.0/win-x64":{"SkiaSharp.NativeAssets.Win32/3.1.2":{"native":{"runtimes/win-x64/native/libSkiaSharp.pdb":{}}}}}}') {
    $null = [IO.Directory]::CreateDirectory($dir)
    New-Payload $dir 'TradingBot.Desktop'
    [IO.File]::WriteAllText((Join-Path $dir 'TradingBot.Desktop.deps.json'), $deps)
    [IO.File]::WriteAllText((Join-Path $dir 'libSkiaSharp.pdb'), 'package fixture')
}
New-Payload $desktop 'TradingBot.Desktop'
New-Payload $app 'TradingBot.App'
[IO.File]::WriteAllText((Join-Path $desktop 'TradingBot.Desktop.deps.json'), '{"runtimeTarget":{"name":".NETCoreApp,Version=v10.0/win-x64"},"targets":{".NETCoreApp,Version=v10.0/win-x64":{"SkiaSharp.NativeAssets.Win32/3.1.2":{"native":{"runtimes/win-x64/native/libSkiaSharp.pdb":{}}}}}}')
[IO.File]::WriteAllText((Join-Path $desktop 'libSkiaSharp.pdb'), 'package fixture')
[IO.File]::WriteAllText((Join-Path $desktop 'www/history.html'), 'fixture')
[IO.File]::WriteAllText((Join-Path $desktop 'www/history.js'), 'fixture')

[IO.File]::WriteAllText((Join-Path $desktop 'www/history.css'), 'fixture')
$null = [IO.Directory]::CreateDirectory((Join-Path $desktop 'www/vendor'))
foreach ($entry in @('klinecharts-9.8.12.min.js', 'klinecharts-pro-0.1.1.js', 'klinecharts-pro-0.1.1.css',
    'LICENSE-klinecharts', 'LICENSE-pro', 'NOTICE-klinecharts')) {
    [IO.File]::WriteAllText((Join-Path $desktop "www/vendor/$entry"), 'fixture')
}
$chartlessDesktop = Join-Path $fixture 'desktop-chartless'
New-DesktopNativeFixture $chartlessDesktop
function Assert([bool]$condition, [string]$reason) { if (!$condition) { throw $reason } }
function Assert-Fails([scriptblock]$operation, [string]$pattern) {
    $passed = $false
    try { & $operation | Out-Null } catch { $passed = $_.Exception.Message -match $pattern }
    Assert $passed "Expected refusal: $pattern"
}
function New-ReleaseFixture([string]$name, [string]$desktopSource, [string]$schema, [string]$releaseId, [string]$profile = '') {
    $root = Join-Path $fixture $name
    $null = [IO.Directory]::CreateDirectory($root)
    $null = Copy-Item -LiteralPath $app -Destination (Join-Path $root 'app') -Recurse
    $null = Copy-Item -LiteralPath $desktopSource -Destination (Join-Path $root 'desktop') -Recurse
    $inventory = @(Get-ChildItem -LiteralPath $root -File -Recurse | ForEach-Object {
        [ordered]@{
            path = [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\', '/')
            bytes = $_.Length
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    } | Sort-Object { $_.path })
    $volume = 0L; foreach ($item in $inventory) { $volume += $item.bytes }
    $manifest = [ordered]@{
        schema = $schema; releaseId = $releaseId; rid = 'win-x64'
        launchMode = 'local-read-only-attachment'; payloadBytes = $volume; files = $inventory
    }
    if ($profile) { $manifest.desktopProfile = $profile }
    $manifestPath = Join-Path $root 'release.manifest.json'
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6 -Compress))
    return [ordered]@{
        root = $root; manifestPath = $manifestPath
        digest = (Get-FileHash -LiteralPath $manifestPath).Hash.ToLowerInvariant()
        fileCount = $inventory.Count
    }
}

$argsForRelease = @{ DesktopInput = $desktop; AppInput = $app; ReleaseRoot = $releases; ReleaseId = 'trendbot-fixture' }
$plan = & $script -Action Plan @argsForRelease | ConvertFrom-Json
Assert ($plan.fileCount -eq 18) 'Plan did not inventory the isolated fixture.'
Assert (@(Get-ChildItem -LiteralPath $releases -Force).Count -eq 0) 'Plan modified output.'
$legacyMissingDesktop = Join-Path $fixture 'desktop-legacy-missing-chart'
New-DesktopNativeFixture $legacyMissingDesktop
$null = [IO.Directory]::CreateDirectory((Join-Path $legacyMissingDesktop 'www/vendor'))
foreach ($entry in @('history.html', 'history.js', 'www/history.css')) {
    $path = if ($entry.StartsWith('www/')) { Join-Path $legacyMissingDesktop $entry } else { Join-Path $legacyMissingDesktop "www/$entry" }
    [IO.File]::WriteAllText($path, 'fixture')
}
foreach ($entry in @('klinecharts-9.8.12.min.js', 'klinecharts-pro-0.1.1.js', 'klinecharts-pro-0.1.1.css',
    'LICENSE-klinecharts', 'LICENSE-pro')) {
    [IO.File]::WriteAllText((Join-Path $legacyMissingDesktop "www/vendor/$entry"), 'fixture')
}
$legacyMissingArgs = @{ DesktopInput = $legacyMissingDesktop; AppInput = $app; ReleaseRoot = $releases; ReleaseId = 'trendbot-legacy-missing-chart' }
Assert-Fails { & $script -Action Plan @legacyMissingArgs } 'Missing desktop payload.*history|Missing desktop payload.*NOTICE'
$chartlessArgs = @{ DesktopInput = $chartlessDesktop; AppInput = $app; ReleaseRoot = $releases; ReleaseId = 'trendbot-chartless-fixture'; DesktopProfile = 'Chartless' }
$chartlessPlan = & $script -Action Plan @chartlessArgs | ConvertFrom-Json
Assert ($chartlessPlan.fileCount -eq 9 -and $chartlessPlan.schema -eq 'trendbot-windows-release-v2' -and
    $chartlessPlan.desktopProfile -eq 'chartless-v1') 'Chartless Plan did not select the explicit v2 profile.'
Assert (@(Get-ChildItem -LiteralPath $releases -Force).Count -eq 0) 'Chartless Plan modified output.'
$chartlessLowerArgs = $chartlessArgs.Clone(); $chartlessLowerArgs.DesktopProfile = 'chartless'; $chartlessLowerArgs.ReleaseId = 'trendbot-chartless-lowercase'
$chartlessLowerPlan = & $script -Action Plan @chartlessLowerArgs | ConvertFrom-Json
Assert ($chartlessLowerPlan.schema -eq 'trendbot-windows-release-v2' -and
    $chartlessLowerPlan.desktopProfile -eq 'chartless-v1') 'Lowercase Chartless did not select the v2 profile.'
$chartlessMetadataDesktop = Join-Path $fixture 'desktop-chartless-metadata'
$null = Copy-Item -LiteralPath $chartlessDesktop -Destination $chartlessMetadataDesktop -Recurse
[IO.File]::WriteAllText((Join-Path $chartlessMetadataDesktop 'Chartless.Diagnostics.dll'), 'legitimate fixture assembly')
[IO.File]::WriteAllText((Join-Path $chartlessMetadataDesktop 'TradingBot.Desktop.deps.json'), '{"runtimeTarget":{"name":".NETCoreApp,Version=v10.0/win-x64"},"targets":{".NETCoreApp,Version=v10.0/win-x64":{"SkiaSharp.NativeAssets.Win32/3.1.2":{"native":{"runtimes/win-x64/native/libSkiaSharp.pdb":{}}}}},"metadata":{"version":"1.0.0-chartless.20261222"}}')
$chartlessMetadataArgs = $chartlessArgs.Clone(); $chartlessMetadataArgs.DesktopInput = $chartlessMetadataDesktop; $chartlessMetadataArgs.ReleaseId = 'trendbot-chartless-metadata'
$chartlessMetadataPlan = & $script -Action Plan @chartlessMetadataArgs | ConvertFrom-Json
Assert ($chartlessMetadataPlan.fileCount -eq 10) 'Chartless metadata/version or legitimate assembly was falsely rejected.'
$verifyRoot = Join-Path $fixture 'trendbot-verify-fixture'
$null = [IO.Directory]::CreateDirectory($verifyRoot)
Copy-Item -LiteralPath $app -Destination $verifyRoot -Recurse
Copy-Item -LiteralPath $desktop -Destination $verifyRoot -Recurse
$inventory = @(Get-ChildItem -LiteralPath $verifyRoot -File -Recurse | ForEach-Object {
    [ordered]@{
        path = [IO.Path]::GetRelativePath($verifyRoot, $_.FullName).Replace('\', '/')
        bytes = $_.Length
        sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
} | Sort-Object { $_.path })
$volume = 0L; foreach ($item in $inventory) { $volume += $item.bytes }
$manifestPath = Join-Path $verifyRoot 'release.manifest.json'
$manifest = [ordered]@{
    schema = 'trendbot-windows-release-v1'; releaseId = 'trendbot-verify-fixture'; rid = 'win-x64'
    launchMode = 'local-read-only-attachment'; payloadBytes = $volume; files = $inventory
}
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6 -Compress))
$digest = (Get-FileHash -LiteralPath $manifestPath).Hash.ToLowerInvariant()
$proof = & $script -Action Verify -ReleasePath $verifyRoot -ManifestSha256 $digest | ConvertFrom-Json
Assert ($proof.fileCount -eq 18 -and $proof.manifestSha256 -eq $digest) 'Sealed Verify mismatch.'
Assert ((& $script -Action Verify -ReleasePath $verifyRoot -ManifestSha256 $digest -DesktopProfile Chartless | ConvertFrom-Json).fileCount -eq 18) 'v1 Verify accepted a caller profile override.'
Assert-Fails { & $script -Action Verify -ReleasePath $verifyRoot -ManifestSha256 ('0' * 64) } 'digest'
Assert-Fails { & $script -Action Open -ReleasePath $verifyRoot -WorkspaceRoot $fixture } 'digest'
Assert-Fails { & $script -Action Open -ReleasePath $verifyRoot -WorkspaceRoot $fixture -ManifestSha256 $digest } 'existing.*workspace'
$chartlessVerify = New-ReleaseFixture 'trendbot-chartless-verify-fixture' $chartlessDesktop 'trendbot-windows-release-v2' 'trendbot-chartless-verify-fixture' 'chartless-v1'
$chartlessProof = & $script -Action Verify -ReleasePath $chartlessVerify.root -ManifestSha256 $chartlessVerify.digest -DesktopProfile LegacyCharts | ConvertFrom-Json
Assert ($chartlessProof.fileCount -eq 9 -and $chartlessProof.schema -eq 'trendbot-windows-release-v2' -and
    $chartlessProof.desktopProfile -eq 'chartless-v1') 'Chartless Verify did not derive the v2 profile from the manifest.'
Assert-Fails { & $script -Action Verify -ReleasePath $chartlessVerify.root -ManifestSha256 ('0' * 64) -DesktopProfile LegacyCharts } 'digest'
$chartlessMissingProfile = New-ReleaseFixture 'trendbot-chartless-missing-profile' $chartlessDesktop 'trendbot-windows-release-v2' 'trendbot-chartless-missing-profile'
Assert-Fails { & $script -Action Verify -ReleasePath $chartlessMissingProfile.root -ManifestSha256 $chartlessMissingProfile.digest } 'chartless release profile'
$chartlessUnknownProfile = New-ReleaseFixture 'trendbot-chartless-unknown-profile' $chartlessDesktop 'trendbot-windows-release-v2' 'trendbot-chartless-unknown-profile' 'unknown-v1'
Assert-Fails { & $script -Action Verify -ReleasePath $chartlessUnknownProfile.root -ManifestSha256 $chartlessUnknownProfile.digest } 'chartless release profile'
$chartlessUnknownSchema = New-ReleaseFixture 'trendbot-chartless-unknown-schema' $chartlessDesktop 'trendbot-windows-release-v3' 'trendbot-chartless-unknown-schema' 'chartless-v1'
Assert-Fails { & $script -Action Verify -ReleasePath $chartlessUnknownSchema.root -ManifestSha256 $chartlessUnknownSchema.digest } 'manifest schema'
$v1Downgrade = New-ReleaseFixture 'trendbot-v1-profile-downgrade' $chartlessDesktop 'trendbot-windows-release-v1' 'trendbot-v1-profile-downgrade' 'chartless-v1'
Assert-Fails { & $script -Action Verify -ReleasePath $v1Downgrade.root -ManifestSha256 $v1Downgrade.digest -DesktopProfile Chartless } 'Missing desktop payload.*history'
Assert-Fails { & $script -Action Open -ReleasePath $v1Downgrade.root -WorkspaceRoot $fixture -ManifestSha256 $v1Downgrade.digest -DesktopProfile Chartless } 'Missing desktop payload.*history'
$chartlessGraphAsset = Join-Path $fixture 'desktop-chartless-graph-asset'
$null = Copy-Item -LiteralPath $chartlessDesktop -Destination $chartlessGraphAsset -Recurse
$null = [IO.Directory]::CreateDirectory((Join-Path $chartlessGraphAsset 'www'))
[IO.File]::WriteAllText((Join-Path $chartlessGraphAsset 'www/history.html'), 'forbidden chart fixture')
$graphAssetArgs = $chartlessArgs.Clone(); $graphAssetArgs.DesktopInput = $chartlessGraphAsset; $graphAssetArgs.ReleaseId = 'trendbot-chartless-graph-asset'
Assert-Fails { & $script -Action Plan @graphAssetArgs } 'Unexpected payload folder|forbidden chart'
$chartlessGraphAssembly = Join-Path $fixture 'desktop-chartless-graph-assembly'
$null = Copy-Item -LiteralPath $chartlessDesktop -Destination $chartlessGraphAssembly -Recurse
[IO.File]::WriteAllText((Join-Path $chartlessGraphAssembly 'ScottPlot.dll'), 'forbidden assembly fixture')
$graphAssemblyArgs = $chartlessArgs.Clone(); $graphAssemblyArgs.DesktopInput = $chartlessGraphAssembly; $graphAssemblyArgs.ReleaseId = 'trendbot-chartless-graph-assembly'
Assert-Fails { & $script -Action Plan @graphAssemblyArgs } 'forbidden chart dependency'
$chartlessGraphDeps = Join-Path $fixture 'desktop-chartless-graph-deps'
$null = Copy-Item -LiteralPath $chartlessDesktop -Destination $chartlessGraphDeps -Recurse
[IO.File]::WriteAllText((Join-Path $chartlessGraphDeps 'TradingBot.Desktop.deps.json'), '{"runtimeTarget":{"name":".NETCoreApp,Version=v10.0/win-x64"},"targets":{".NETCoreApp,Version=v10.0/win-x64":{"ScottPlot.Avalonia/5.1.59":{"runtime":{"ScottPlot.Avalonia.dll":{}}}}}}')
$graphDepsArgs = $chartlessArgs.Clone(); $graphDepsArgs.DesktopInput = $chartlessGraphDeps; $graphDepsArgs.ReleaseId = 'trendbot-chartless-graph-deps'
Assert-Fails { & $script -Action Plan @graphDepsArgs } 'dependency inventory'
$chartlessTampered = New-ReleaseFixture 'trendbot-chartless-tampered' $chartlessDesktop 'trendbot-windows-release-v2' 'trendbot-chartless-tampered' 'chartless-v1'
[IO.File]::WriteAllText((Join-Path $chartlessTampered.root 'desktop/TradingBot.Desktop.dll'), 'altered')
Assert-Fails { & $script -Action Verify -ReleasePath $chartlessTampered.root -ManifestSha256 $chartlessTampered.digest } 'payload digest'
$workspace = Join-Path $fixture 'workspace'
$state = Join-Path $workspace 'artifacts/trendbot-desktop-local/artifacts/trendbot-bober-experimental-local'
$null = [IO.Directory]::CreateDirectory($state)
[IO.File]::WriteAllText((Join-Path $workspace 'TradingBot.slnx'), '<Solution />')
[IO.File]::WriteAllText((Join-Path $state 'launch.json'), '{"kind":"desktop-isolated-public-signal-only-launch","marketData":"okx","execution":"none","telegram":false}')
[IO.File]::WriteAllText((Join-Path $state 'native-bars.sqlite'), 'fixture')
[IO.File]::WriteAllText((Join-Path $state 'signal-journal.sqlite'), 'fixture')
Assert-Fails { & $script -Action Open -ReleasePath $verifyRoot -WorkspaceRoot $workspace -ManifestSha256 $digest -RuntimeRoot $fixture } 'RuntimeRoot is not a trusted'
[IO.File]::WriteAllText((Join-Path $verifyRoot 'desktop/TradingBot.Desktop.dll'), 'altered')
Assert-Fails { & $script -Action Verify -ReleasePath $verifyRoot -ManifestSha256 $digest } 'payload digest'
[IO.File]::WriteAllText((Join-Path $desktop 'state.sqlite'), 'fixture')
Assert-Fails { & $script -Action Plan @argsForRelease } 'unexpected|unsupported'
$desktopReady = Join-Path $fixture 'desktop-ready'
Copy-Item -LiteralPath (Join-Path $verifyRoot 'desktop') -Destination $desktopReady -Recurse
[IO.File]::WriteAllText((Join-Path $desktopReady 'TradingBot.Desktop.dll'), 'fixture')
$argsForRelease.DesktopInput = $desktopReady
if (([IO.DriveInfo]::new([IO.Path]::GetPathRoot($releases))).AvailableFreeSpace -lt 3GB) {
    Write-Output 'PASS Plan and independent Verify/refusal fixtures. Stage integration skipped: insufficient disk reserve.'
    return
}
$chartlessStage = & $script -Action Stage @chartlessArgs | ConvertFrom-Json
Assert ($chartlessStage.fileCount -eq 9 -and $chartlessStage.schema -eq 'trendbot-windows-release-v2' -and
    $chartlessStage.desktopProfile -eq 'chartless-v1') 'Chartless Stage did not seal the explicit v2 manifest.'
$chartlessStageVerified = & $script -Action Verify -ReleasePath $chartlessStage.releasePath -ManifestSha256 $chartlessStage.manifestSha256 -DesktopProfile LegacyCharts | ConvertFrom-Json
Assert ($chartlessStageVerified.fileCount -eq 9 -and $chartlessStageVerified.desktopProfile -eq 'chartless-v1') 'Chartless staged Verify changed profile from caller override.'
$stage = & $script -Action Stage @argsForRelease | ConvertFrom-Json
$verified = & $script -Action Verify -ReleasePath $stage.releasePath -ManifestSha256 $stage.manifestSha256 | ConvertFrom-Json
Assert ($verified.fileCount -eq 18 -and $verified.manifestSha256 -eq $stage.manifestSha256) 'Integrity receipt mismatch.'
Assert-Fails { & $script -Action Stage @argsForRelease } 'already exists'
$wrong = '0' * 64
Assert-Fails { & $script -Action Verify -ReleasePath $stage.releasePath -ManifestSha256 $wrong } 'digest'
Assert-Fails { & $script -Action Open -ReleasePath $stage.releasePath -WorkspaceRoot $fixture } 'digest'
[IO.File]::WriteAllText((Join-Path $stage.releasePath 'app/foreign.json'), '{}')
Assert-Fails { & $script -Action Verify -ReleasePath $stage.releasePath } 'unexpected|unsupported'
[IO.File]::WriteAllText((Join-Path $desktop 'state.sqlite'), 'fixture')
$newId = @{ DesktopInput = $desktop; AppInput = $app; ReleaseRoot = $releases; ReleaseId = 'trendbot-invalid-fixture' }
Assert-Fails { & $script -Action Plan @newId } 'unexpected|unsupported'
[IO.File]::WriteAllText((Join-Path $fixture 'fixture-location.txt'), 'Synthetic release validation only; not a real app.')
Write-Output "PASS release fixture; never executed an app. Fixture: $fixture"
