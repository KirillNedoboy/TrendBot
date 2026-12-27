#requires -Version 7.5
<#
.SYNOPSIS
Plans, stages and verifies one Windows x64 release from explicit published inputs.
.DESCRIPTION
Plan/Verify are read-only. Stage never builds, installs, launches, or replaces
anything. Open is a separate, explicit action and requires the trusted manifest
hash and existing workspace. It launches only the Desktop read-only attachment.
CheckObserverRollback is a separate read-only preflight. It never launches a writer.
#>
[CmdletBinding()]
param(
    [ValidateSet('Plan', 'Stage', 'Verify', 'Open', 'CheckObserverRollback')][string]$Action = 'Plan',
    [string]$DesktopInput, [string]$AppInput, [string]$ReleaseRoot,
    [string]$ReleaseId, [string]$ReleasePath, [string]$WorkspaceRoot, [string]$RuntimeRoot,
    [ValidateSet('LegacyCharts', 'Chartless')][string]$DesktopProfile = 'LegacyCharts',
    [ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ManifestSha256
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$LegacySchema = 'trendbot-windows-release-v1'
$ChartlessSchema = 'trendbot-windows-release-v2'
$ChartlessManifestProfile = 'chartless-v1'
$ManifestName = 'release.manifest.json'
$MaximumBytes = 160MB
$MaxFiles = 768
$MinStart = 3GB
$MinReserve = 2GB
$Comparer = [StringComparer]::OrdinalIgnoreCase

if (!$IsWindows) { throw 'Release staging requires Windows.' }

function Get-LocalDirectory([string]$Path, [switch]$ForWorkspace) {
    if ([string]::IsNullOrWhiteSpace($Path) -or $Path -notmatch '^[a-zA-Z]:[\\/]') {
        throw 'Supply an explicit absolute path on a local Windows volume.'
    }
    $absolute = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $item = Get-Item -LiteralPath $absolute -Force
    if (!$item.PSIsContainer -or $item.PSProvider.Name -ne 'FileSystem') { throw 'Expected a local directory.' }
    for ($node = $item; $null -ne $node; $node = $node.Parent) {
        if ($node.Attributes -band [IO.FileAttributes]::Offline) { throw 'Offline directories are not supported.' }
        if ($node.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            # The caller explicitly selects an existing read-only workspace, which may
            # be under OneDrive. The bundle and all write/input roots never allow it.
            if (!$ForWorkspace -or $node.LinkType -or $node.LinkTarget) {
                throw 'Redirected directories are not supported.'
            }
        }
    }
    if (([IO.DriveInfo]::new([IO.Path]::GetPathRoot($absolute))).DriveType -ne [IO.DriveType]::Fixed) {
        throw 'Expected a fixed local drive.'
    }
    return $absolute
}

function Test-Overlap([string]$First, [string]$Second) {
    $a = [IO.Path]::TrimEndingDirectorySeparator($First).TrimEnd('\') + '\'
    $b = [IO.Path]::TrimEndingDirectorySeparator($Second).TrimEnd('\') + '\'
    return $a.StartsWith($b, [StringComparison]::OrdinalIgnoreCase) -or $b.StartsWith($a, [StringComparison]::OrdinalIgnoreCase)
}

function Initialize-OpenPathProof {
    if ('TrendBot.ReleaseTool.LocalPathProof' -as [type]) { return }
    $interop = @"
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace TrendBot.ReleaseTool {
    public static class LocalPathProof {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfo {
            public uint Attributes;
            public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTag { public uint Attributes, Tag; }
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
            IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError=true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
        [DllImport("kernel32.dll", SetLastError=true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out AttributeTag info, uint bytes);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
        private static Exception Error() => new Win32Exception(Marshal.GetLastWin32Error());
        public static uint Check(string path, bool directory, uint allowedTag, uint expectedVolume) {
            string expected = @"\\?\" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            using var file = CreateFileW(expected, 128, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (file.IsInvalid) throw Error();
            if (!GetFileInformationByHandle(file, out FileInfo info)
                || !GetFileInformationByHandleEx(file, 9, out AttributeTag tag, 8)) throw Error();
            var name = new StringBuilder(32768);
            uint chars = GetFinalPathNameByHandleW(file, name, (uint)name.Capacity, 0);
            if (chars == 0 || chars >= name.Capacity) throw Error();
            if (!StringComparer.OrdinalIgnoreCase.Equals(expected, Path.TrimEndingDirectorySeparator(name.ToString()))
                || (info.Attributes & 0x1000) != 0 || directory != ((info.Attributes & 16) != 0)
                || (expectedVolume != 0 && info.VolumeSerial != expectedVolume)
                || (!directory && info.Links != 1))
                throw new InvalidDataException("Open path identity, volume or file attributes are unsupported.");
            if ((info.Attributes & 0x400) != 0 &&
                (allowedTag == 0 || tag.Tag != allowedTag || (tag.Tag & 0x20000000) != 0))
                throw new InvalidDataException("Open path is a redirected or unapproved reparse point.");
            return info.VolumeSerial;
        }
    }
}
"@
    Add-Type -TypeDefinition $interop
}

function Confirm-OpenPath([string]$Path, [switch]$Directory, [switch]$WorkspaceChain) {
    $absolute = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Path))
    $drive = [IO.Path]::GetPathRoot($absolute)
    $volume = [TrendBot.ReleaseTool.LocalPathProof]::Check($drive, $true, 0, 0)
    $cloudRoot = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'OneDrive'
    $cloudDesktop = [Environment]::GetFolderPath('DesktopDirectory')
    $approvedDesktop = $cloudDesktop -and $Comparer.Equals([IO.Path]::GetDirectoryName($cloudDesktop), $cloudRoot)
    $chain = [Collections.Generic.Stack[string]]::new()
    for ($part = $absolute; $part -and !$Comparer.Equals($part, $drive); $part = [IO.Path]::GetDirectoryName($part)) {
        $chain.Push($part)
    }
    while ($chain.Count -gt 0) {
        $part = $chain.Pop()
        $tag = 0U
        if ($WorkspaceChain -and $approvedDesktop) {
            if ($Comparer.Equals($part, $cloudRoot)) { $tag = 0x9000701Au }
            elseif ($Comparer.Equals($part, $cloudDesktop)) { $tag = 0x9000601Au }
        }
        $null = [TrendBot.ReleaseTool.LocalPathProof]::Check($part, ($chain.Count -gt 0 -or $Directory), $tag, $volume)
    }
}

function Confirm-MicrosoftRuntimeFile([string]$Path) {
    Confirm-OpenPath $Path
    if (!(Test-Amd64AppHost $Path)) { throw 'The .NET runtime image is not x64.' }
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    $signer = $signature.SignerCertificate
    if ($signature.Status -eq 'Valid' -and $signer) {
        if ($signer.Subject -match '^CN=Microsoft Corporation(?:,|$)') { return }
        # Authenticode still verifies the image and its Windows-trusted certificate chain.
        # The narrower .NET publisher allowance is pinned to the two reviewed 2024 PCA leaves.
        # A certificate rotation must be reviewed; do not accept merely a matching display name.
        if ($signer.Subject -ceq 'CN=.NET, O=Microsoft Corporation, L=Redmond, S=Washington, C=US' -and
            $signer.Issuer -ceq 'CN=Microsoft Code Signing PCA 2024, O=Microsoft Corporation, C=US' -and
            $signer.Thumbprint -in @('BB793DB742624269BB5F4515BBE9A3DF418F588D', '43A50DB15AC95D0C1D187616AE187467975846D0')) {
            foreach ($extension in $signer.Extensions) {
                if ($extension -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] -and
                    @($extension.EnhancedKeyUsages | Where-Object Value -CEQ '1.3.6.1.5.5.7.3.3').Count -gt 0) {
                    return
                }
            }
        }
    }
    throw 'The .NET runtime image is not signed by trusted Microsoft publisher.'
}

function Get-EffectiveFreeBytes([string]$Path) {
    $output = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path))
    $system = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($env:WINDIR))
    return [Math]::Min($output.AvailableFreeSpace, $system.AvailableFreeSpace)
}

function Get-Digest([string]$Path) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }

function Read-ReleaseJson([string]$Path, [long]$Limit) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or $item.Length -gt $Limit -or
        ($item.Attributes -band ([IO.FileAttributes]::Offline -bor [IO.FileAttributes]::ReparsePoint))) {
        throw 'Unexpected release metadata file.'
    }
    return ([IO.File]::ReadAllText($Path) | ConvertFrom-Json -AsHashtable -Depth 16)
}

function Test-Amd64AppHost([string]$Path) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.BaseStream.Length -lt 70 -or $reader.ReadUInt16() -ne 0x5a4d) { return $false }
        $reader.BaseStream.Position = 60
        $pe = $reader.ReadInt32()
        if ($pe -lt 64 -or $pe -gt $reader.BaseStream.Length - 6) { return $false }
        $reader.BaseStream.Position = $pe
        return $reader.ReadUInt32() -eq 0x4550 -and $reader.ReadUInt16() -eq 0x8664
    }
    finally { $reader.Dispose() }
}

function Resolve-StageProfile([string]$RequestedProfile) {
    if ($RequestedProfile -ieq 'Chartless') {
        return [ordered]@{
            internal = 'Chartless'; schema = $ChartlessSchema; manifestProfile = $ChartlessManifestProfile
        }
    }
    return [ordered]@{ internal = 'LegacyCharts'; schema = $LegacySchema; manifestProfile = 'legacy-v1' }
}

function Resolve-ManifestProfile([object]$Manifest) {
    if (!$Manifest.Contains('schema')) { throw 'Unsupported release manifest schema.' }
    $schema = [string]$Manifest['schema']
    if ($schema -ceq $LegacySchema) {
        # A v1 manifest is always verified with the legacy inventory. An optional
        # field must never be able to downgrade the v1 chart-asset requirements.
        return [ordered]@{ internal = 'LegacyCharts'; schema = $LegacySchema; manifestProfile = 'legacy-v1' }
    }
    if ($schema -cne $ChartlessSchema) { throw 'Unsupported release manifest schema.' }
    if (!$Manifest.Contains('desktopProfile') -or $Manifest['desktopProfile'] -isnot [string] -or
        $Manifest['desktopProfile'] -cne $ChartlessManifestProfile) {
        throw 'Unsupported chartless release profile.'
    }
    return [ordered]@{
        internal = 'Chartless'; schema = $ChartlessSchema; manifestProfile = $ChartlessManifestProfile
    }
}

function Test-ChartlessForbiddenLeafName([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return $false }
    $normalized = $Value.Replace('\', '/')
    $leaf = $normalized.Substring($normalized.LastIndexOf('/') + 1)
    return $leaf -imatch '^(?:ScottPlot(?:\.Avalonia)?|Avalonia\.Controls\.WebView|Microsoft\.Web\.WebView2(?:\.Core)?|WebView2Loader)(?:\.[A-Za-z0-9_-]+)*\.(?:dll|pdb|xml)$' -or
        $leaf -imatch '^(?:klinecharts(?:-pro)?(?:[-.][A-Za-z0-9_-]+)*|history)\.(?:js|css|html|map)$'
}

function Test-ChartlessForbiddenPackageId([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return $false }
    $package = ($Value -split '/', 2)[0]
    return $package -imatch '^(?:ScottPlot(?:\.Avalonia)?|Avalonia\.Controls\.WebView|Microsoft\.Web\.WebView2(?:\.Core)?|WebView2Loader|klinecharts(?:-pro)?)$'
}

function Test-ChartlessDependencyInventory([object]$Dependencies) {
    if ($Dependencies -isnot [Collections.IDictionary]) { return $false }
    if ($Dependencies.Contains('libraries') -and $Dependencies['libraries'] -is [Collections.IDictionary]) {
        foreach ($packageId in $Dependencies['libraries'].Keys) {
            if (Test-ChartlessForbiddenPackageId ([string]$packageId)) { return $true }
        }
    }
    if (!$Dependencies.Contains('targets') -or $Dependencies['targets'] -isnot [Collections.IDictionary]) {
        return $false
    }
    foreach ($rid in $Dependencies['targets'].Keys) {
        $target = $Dependencies['targets'][$rid]
        if ($target -isnot [Collections.IDictionary]) { continue }
        foreach ($packageId in $target.Keys) {
            if (Test-ChartlessForbiddenPackageId ([string]$packageId)) { return $true }
            $package = $target[$packageId]
            if ($package -isnot [Collections.IDictionary]) { continue }
            foreach ($assetKind in @('compile', 'runtime', 'native', 'runtimeTargets')) {
                if (!$package.Contains($assetKind) -or $package[$assetKind] -isnot [Collections.IDictionary]) { continue }
                foreach ($assetPath in $package[$assetKind].Keys) {
                    if (Test-ChartlessForbiddenLeafName ([string]$assetPath)) { return $true }
                }
            }
        }
    }
    return $false
}

function Get-Payload([string]$Root, [string]$Role, [string]$AppName, [string]$DesktopProfile = 'LegacyCharts') {
    $directory = Get-LocalDirectory $Root
    $files = [Collections.Generic.Dictionary[string,object]]::new($Comparer)
    $pending = [Collections.Generic.Queue[string]]::new()
    $pending.Enqueue($directory)
    $scanned = 0
    $total = 0L
    while ($pending.Count -gt 0) {
        foreach ($item in Get-ChildItem -LiteralPath ($pending.Dequeue()) -Force) {
            if (++$scanned -gt $MaxFiles + 64) { throw 'Package member limit exceeded.' }
            $path = [IO.Path]::GetRelativePath($directory, $item.FullName).Replace('\', '/')
            if ($path.Length -gt 180 -or $path -notmatch '^[a-zA-Z0-9_./-]+$' -or $item.LinkType -or
                ($item.Attributes -band ([IO.FileAttributes]::ReparsePoint -bor [IO.FileAttributes]::Offline))) {
                throw "Unexpected path or redirected payload: $path"
            }
            if ($item.PSIsContainer) {
                if ($path -notmatch '^runtimes(?:/win-x64(?:/native)?)?$' -and
                    ($Role -ne 'desktop' -or $DesktopProfile -ne 'LegacyCharts' -or $path -notmatch '^www(?:/vendor)?$')) {
                    throw "Unexpected payload folder: $path"
                }
                $pending.Enqueue($item.FullName)
                continue
            }
            $literalExecutable = "$AppName.exe"
            $namePattern = [regex]::Escape($AppName)
            # The packages may declare these two PDBs as win-x64 native assets;
            # preserve their exact publish inventory rather than pruning SDK outputs.
            $nativeSymbols = $Role -eq 'desktop' -and
                $path -match '^(?:runtimes/win-x64/native/)?lib(?:SkiaSharp|HarfBuzzSharp)\.pdb$'
            if ($Role -eq 'desktop' -and $DesktopProfile -eq 'Chartless' -and
                (Test-ChartlessForbiddenLeafName $path)) {
                throw "Chartless desktop contains forbidden chart dependency: $path"
            }
            $allowed = $nativeSymbols -or $path -match '^(?:runtimes/win-x64/native/)?[a-zA-Z0-9_.-]+\.dll$' -or
                $path -eq $literalExecutable -or $path -eq 'THIRD-PARTY-NOTICES.txt' -or
                $path -match "^$namePattern\.(deps|runtimeconfig)\.json$" -or
                ($Role -eq 'desktop' -and $DesktopProfile -eq 'LegacyCharts' -and
                    $path -match '^www/(?:vendor/)?(?:[a-zA-Z0-9_.-]+\.(js|css|html|txt)|(?:LICENSE|NOTICE)-[a-zA-Z0-9_.-]+)$')
            if (!$allowed -or $item.Length -le 0 -or $files.Count -ge $MaxFiles -or $files.ContainsKey($path)) {
                throw "Unexpected payload file: $path"
            }
            $total += $item.Length
            if ($total -gt $MaximumBytes) { throw 'Package byte cap exceeded.' }
            $files.Add($path, [ordered]@{ path = "$Role/$path"; bytes = $item.Length; sha256 = (Get-Digest $item.FullName) })
        }
    }
    $required = @("$AppName.exe", "$AppName.dll", "$AppName.deps.json", "$AppName.runtimeconfig.json")
    if ($Role -eq 'desktop' -and $DesktopProfile -eq 'LegacyCharts') {
        $required += 'www/history.html', 'www/history.js', 'www/history.css',
            'www/vendor/klinecharts-9.8.12.min.js', 'www/vendor/klinecharts-pro-0.1.1.js',
            'www/vendor/klinecharts-pro-0.1.1.css', 'www/vendor/LICENSE-klinecharts',
            'www/vendor/LICENSE-pro', 'www/vendor/NOTICE-klinecharts'
    }
    foreach ($entry in $required) {
        if (!$files.ContainsKey($entry)) { throw "Missing $Role payload: $entry" }
    }
    if (!(Test-Amd64AppHost (Join-Path $directory "$AppName.exe"))) { throw "Unsupported $Role apphost architecture." }
    $deps = Read-ReleaseJson (Join-Path $directory "$AppName.deps.json") 4MB
    $runtime = Read-ReleaseJson (Join-Path $directory "$AppName.runtimeconfig.json") 64KB
    if ($Role -eq 'desktop' -and $DesktopProfile -eq 'Chartless' -and
        (Test-ChartlessDependencyInventory $deps)) {
        throw 'Chartless desktop dependency inventory contains a forbidden chart/WebView/ScottPlot entry.'
    }
    if ($deps.runtimeTarget.name -cne '.NETCoreApp,Version=v10.0/win-x64' -or
        $runtime.runtimeOptions.tfm -cne 'net10.0' -or
        $runtime.runtimeOptions.framework.name -cne 'Microsoft.NETCore.App' -or
        $runtime.runtimeOptions.Contains('includedFrameworks')) {
        throw "Unsupported $Role runtime. Publish framework-dependent net10.0 win-x64."
    }
    foreach ($relative in $files.Keys | Where-Object { $_ -match '\.pdb$' }) {
        $leaf = [IO.Path]::GetFileName($relative)
        $packagePrefix = if ($leaf -ceq 'libSkiaSharp.pdb') { 'SkiaSharp.NativeAssets.Win32/' } else { 'HarfBuzzSharp.NativeAssets.Win32/' }
        $entry = "runtimes/win-x64/native/$leaf"
        $declared = $false
        $target = $deps.targets[$deps.runtimeTarget.name]
        foreach ($pkg in $target.Keys | Where-Object { $_.StartsWith($packagePrefix, [StringComparison]::Ordinal) }) {
            $native = $target[$pkg]['native']
            $runtimeTargets = $target[$pkg]['runtimeTargets']
            if (($null -ne $native -and $native.Contains($entry)) -or
                ($null -ne $runtimeTargets -and $runtimeTargets.Contains($entry) -and
                 $runtimeTargets[$entry].rid -ceq 'win-x64' -and $runtimeTargets[$entry].assetType -ceq 'native')) {
                $declared = $true
            }
        }
        if (!$declared) { throw "Unexpected symbol payload absent from x64 native dependency inventory: $relative" }
    }
    return $files.Values | Sort-Object { $_.path }
}

function Get-VerifiedRelease([string]$Path, [string]$ExpectedDigest, [string]$StagedId) {
    $directory = Get-LocalDirectory $Path
    $children = @(Get-ChildItem -LiteralPath $directory -Force | ForEach-Object Name | Sort-Object)
    if (($children -join '|') -cne "app|desktop|$ManifestName") { throw 'Unexpected release contents.' }
    $manifestPath = Join-Path $directory $ManifestName
    $item = Get-Item -LiteralPath $manifestPath -Force
    if ($item.PSIsContainer -or $item.LinkType -or
        ($item.Attributes -band ([IO.FileAttributes]::Offline -bor [IO.FileAttributes]::ReparsePoint))) {
        throw 'Unexpected release manifest file.'
    }
    $reader = [IO.File]::Open($manifestPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($reader.Length -le 0 -or $reader.Length -gt 512KB) {
            throw 'Release manifest byte cap exceeded.'
        }
        $bytes = [byte[]]::new([int]$reader.Length)
        $reader.ReadExactly($bytes, 0, $bytes.Length)
    }
    finally { $reader.Dispose() }
    $digest = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($bytes))
    if ($ExpectedDigest -and $digest -ne $ExpectedDigest) { throw 'Release manifest digest does not match the trusted value.' }
    $manifest = [Text.UTF8Encoding]::new($false, $true).GetString($bytes) | ConvertFrom-Json -AsHashtable -Depth 16
    $releaseProfile = Resolve-ManifestProfile $manifest
    if ($manifest.rid -cne 'win-x64' -or
        $manifest.launchMode -cne 'local-read-only-attachment' -or
        $manifest.releaseId -cne $(if ($StagedId) { $StagedId } else { [IO.Path]::GetFileName($directory) })) {
        throw 'Unsupported release manifest.'
    }
    $actual = @(Get-Payload (Join-Path $directory 'app') 'app' 'TradingBot.App' 'LegacyCharts') +
        @(Get-Payload (Join-Path $directory 'desktop') 'desktop' 'TradingBot.Desktop' $releaseProfile.internal)
    $actualBytes = 0L; foreach ($member in $actual) { $actualBytes += [long]$member.bytes }
    if ($actual.Count -ne @($manifest.files).Count -or $actual.Count -gt $MaxFiles -or
        $actualBytes -gt $MaximumBytes -or $actualBytes -ne $manifest.payloadBytes) { throw 'Release inventory mismatch.' }
    for ($i = 0; $i -lt $actual.Count; $i++) {
        $left = $actual[$i]; $right = $manifest.files[$i]
        if ($left.path -cne $right.path -or $left.bytes -ne $right.bytes -or $left.sha256 -cne $right.sha256) {
            throw "Release payload digest mismatch: $($left.path)"
        }
    }
    if ((Get-Digest $manifestPath) -cne $digest) { throw 'Release manifest changed during verification.' }
    $receipt = [ordered]@{
        releasePath = $directory; manifestSha256 = $digest; fileCount = $actual.Count; payloadBytes = $actualBytes
    }
    if ($releaseProfile.internal -eq 'Chartless') {
        $receipt.schema = $releaseProfile.schema; $receipt.desktopProfile = $releaseProfile.manifestProfile
    }
    return $receipt
}

if ($Action -eq 'CheckObserverRollback') {
    $workspace = Get-LocalDirectory $WorkspaceRoot -ForWorkspace
    Initialize-OpenPathProof
    Confirm-OpenPath (Join-Path $workspace 'TradingBot.slnx') -WorkspaceChain
    $state = Join-Path $workspace 'artifacts/strategy-proposal-observer-v1'
    Confirm-OpenPath $state -Directory -WorkspaceChain
    $lockPath = Join-Path $state 'observer.lock'
    try { Confirm-OpenPath $lockPath -WorkspaceChain }
    catch { throw 'Observer rollback check refused: the existing observer lock could not be verified.' }
    # FileMode.Open is intentional: missing lock is not evidence that this state is safe.
    # Use the same exclusive sharing contract as the actual observer without writing to it.
    try {
        $lease = [IO.File]::Open($lockPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    }
    catch {
        throw 'Observer rollback check refused: cannot acquire the exclusive observer lease. Stop its writer before inspection; nothing was changed.'
    }

    try {
        $count = 0
        # Include directories and reparse points by name too. A dubious marker must not
        # be opened, skipped, or cleaned up by this tool.
        foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($state)) {
            if (++$count -gt 1024) { throw 'Observer rollback check refused: state inventory limit exceeded.' }
            $name = [IO.Path]::GetFileName($entry)
            if ($name -match '\A(?:prospective-4h-.*\.json(?:\.candidate-cut-v1)?\.pending|candidates\.json(?:\.(?:intent-v1|publish-v1))?\.pending)\z') {
                throw 'Observer rollback check refused: pending capture/candidate publication. Recover with the newer observer and verify committed data; do not remove pending evidence.'
            }
        }

        [ordered]@{
            status = 'NoPendingPublicationAtInspection'
            inspectionUtc = [DateTimeOffset]::UtcNow.ToString('o')
            workspacePath = $workspace
            writerStarted = $false
            committedDataVerified = $false
        } | ConvertTo-Json -Compress
    }
    finally { $lease.Dispose() }
    return
}

if ($Action -in 'Plan', 'Stage') {
    if ($ReleaseId -cnotmatch '^trendbot-[a-z0-9][a-z0-9-]{1,79}$') { throw 'Use a unique lowercase trendbot-* release ID.' }
    $stageProfile = Resolve-StageProfile $DesktopProfile
    $desktop = Get-LocalDirectory $DesktopInput
    $app = Get-LocalDirectory $AppInput
    $releases = Get-LocalDirectory $ReleaseRoot
    if ((Test-Overlap $desktop $app) -or (Test-Overlap $desktop $releases) -or (Test-Overlap $app $releases)) {
        throw 'Release output and input roots must not overlap.'
    }
    $destination = Join-Path $releases $ReleaseId
    if (Test-Path -LiteralPath $destination) { throw 'The release already exists; nothing was overwritten.' }
    $files = @(Get-Payload $app 'app' 'TradingBot.App' 'LegacyCharts') +
        @(Get-Payload $desktop 'desktop' 'TradingBot.Desktop' $stageProfile.internal)
    $size = 0L; foreach ($member in $files) { $size += [long]$member.bytes }
    if ($files.Count -gt $MaxFiles -or $size -gt $MaximumBytes) { throw 'Combined package limit exceeded.' }
    $free = Get-EffectiveFreeBytes $releases
    $fits = $free -ge [Math]::Max($MinStart, $MinReserve + $size + 16MB)
    if ($Action -eq 'Plan') {
        $plan = [ordered]@{
            releasePath = $destination; fileCount = $files.Count; payloadBytes = $size
            freeBytes = $free; meetsDiskReserve = $fits; writes = $false
        }
        if ($stageProfile.internal -eq 'Chartless') {
            $plan.schema = $stageProfile.schema
            $plan.desktopProfile = $stageProfile.manifestProfile
        }
        $plan | ConvertTo-Json -Compress
        return
    }
    if (!$fits) { throw 'Insufficient disk reserve to stage a release.' }
    $incoming = Join-Path $releases ('.incoming-' + [guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($incoming)
    foreach ($file in $files) {
        if ((Get-EffectiveFreeBytes $releases) -lt $MinReserve + $file.bytes + 4MB) {
            throw 'Disk reserve reached; incomplete staging directory was not activated.'
        }
        $role, $relative = $file.path.Split('/', 2)
        $source = Join-Path $(if ($role -eq 'app') { $app } else { $desktop }) $relative
        $target = Join-Path $incoming $file.path
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.File]::Copy($source, $target, $false)
        if ((Get-Digest $target) -cne $file.sha256 -or (Get-Item -LiteralPath $target).Length -ne $file.bytes) {
            throw 'Publish input changed during staging; no release was activated.'
        }
    }
    $manifest = [ordered]@{
        schema = $stageProfile.schema; releaseId = $ReleaseId; rid = 'win-x64'
        launchMode = 'local-read-only-attachment'; createdUtc = [DateTimeOffset]::UtcNow.ToString('o')
        payloadBytes = $size; files = $files
    }
    if ($stageProfile.internal -eq 'Chartless') { $manifest.desktopProfile = $stageProfile.manifestProfile }
    $manifestPath = Join-Path $incoming $ManifestName
    $json = [Text.UTF8Encoding]::new($false).GetBytes(($manifest | ConvertTo-Json -Depth 6 -Compress) + "`n")
    $stream = [IO.File]::Open($manifestPath, [IO.FileMode]::CreateNew)
    try { $stream.Write($json); $stream.Flush($true) } finally { $stream.Dispose() }
    $digest = Get-Digest $manifestPath
    # Same volume and no replacement. A failed build/stage never updates a launcher or active pointer.
    $null = Get-VerifiedRelease $incoming $digest $ReleaseId
    [IO.Directory]::Move($incoming, $destination)
    Get-VerifiedRelease $destination $digest | ConvertTo-Json -Compress
    return
}

if ($Action -eq 'Open' -and !$ManifestSha256) { throw 'Open requires a trusted manifest digest from staging.' }
$verified = Get-VerifiedRelease $ReleasePath $ManifestSha256
if ($Action -eq 'Verify') { $verified | ConvertTo-Json -Compress; return }

if ((Get-EffectiveFreeBytes $verified.releasePath) -lt $MinReserve + 128MB) {
    throw 'Insufficient disk reserve for the isolated Desktop session.'
}
$workspace = Get-LocalDirectory $WorkspaceRoot -ForWorkspace
if ((Test-Overlap $workspace $verified.releasePath) -or !(Test-Path -LiteralPath (Join-Path $workspace 'TradingBot.slnx') -PathType Leaf)) {
    throw 'Open requires the existing, separate TrendBot workspace.'
}
Initialize-OpenPathProof
Confirm-OpenPath $workspace -Directory -WorkspaceChain
Confirm-OpenPath (Join-Path $workspace 'TradingBot.slnx') -WorkspaceChain
$local = Join-Path $workspace 'artifacts/trendbot-desktop-local/artifacts/trendbot-bober-experimental-local'
Confirm-OpenPath $local -Directory -WorkspaceChain
$receiptPath = Join-Path $local 'launch.json'
Confirm-OpenPath $receiptPath -WorkspaceChain
$receipt = Read-ReleaseJson $receiptPath 64KB
if ($receipt.kind -cne 'desktop-isolated-public-signal-only-launch' -or $receipt.marketData -cne 'okx' -or
    $receipt.execution -cne 'none' -or $receipt.telegram -isnot [bool] -or $receipt.telegram) {
    throw 'Existing OKX signal-only workspace is not valid for read-only attachment.'
}
Confirm-OpenPath (Join-Path $local 'native-bars.sqlite') -WorkspaceChain
Confirm-OpenPath (Join-Path $local 'signal-journal.sqlite') -WorkspaceChain
foreach ($database in @('native-bars.sqlite', 'signal-journal.sqlite')) {
    foreach ($extension in @('-wal', '-shm')) {
        $sidecar = Join-Path $local ($database + $extension)
        if (Test-Path -LiteralPath $sidecar) { Confirm-OpenPath $sidecar -WorkspaceChain }
    }
}
$observer = Join-Path ([IO.Path]::GetDirectoryName($local)) 'trendbot-four-hour-local'
if (Test-Path -LiteralPath $observer) {
    Confirm-OpenPath $observer -Directory -WorkspaceChain
    foreach ($name in @('journal.json', 'status.json')) {
        $view = Join-Path $observer $name
        if (Test-Path -LiteralPath $view) { Confirm-OpenPath $view -WorkspaceChain }
    }
}
$trustedRoots = @(
    (Join-Path ([Environment]::GetFolderPath('UserProfile')) '.dotnet'),
    (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet')
)
if (!$RuntimeRoot) {
    $RuntimeRoot = $trustedRoots | Where-Object {
        Test-Path -LiteralPath (Join-Path $_ 'shared/Microsoft.NETCore.App') -PathType Container
    } | Select-Object -First 1
}
if (!$RuntimeRoot) { throw 'No supported local .NET 10 x64 runtime was found.' }
$runtimeDirectory = Get-LocalDirectory $RuntimeRoot
if (!($trustedRoots | Where-Object { $Comparer.Equals($_, $runtimeDirectory) }) -or
    (Test-Overlap $runtimeDirectory $workspace) -or (Test-Overlap $runtimeDirectory $verified.releasePath)) {
    throw 'RuntimeRoot is not a trusted local Windows installation directory.'
}
Confirm-OpenPath $runtimeDirectory -Directory
Confirm-MicrosoftRuntimeFile (Join-Path $runtimeDirectory 'dotnet.exe')
$fxr = Join-Path $runtimeDirectory 'host/fxr'
$framework = Join-Path $runtimeDirectory 'shared/Microsoft.NETCore.App'
Confirm-OpenPath $fxr -Directory
Confirm-OpenPath $framework -Directory
$hostVersions = @(Get-ChildItem -LiteralPath $fxr -Directory)
$runtimeVersions = @(Get-ChildItem -LiteralPath $framework -Directory | Where-Object Name -Match '^10\.0\.\d+$')
if (!$hostVersions.Count -or !$runtimeVersions.Count -or $hostVersions.Count -gt 8 -or $runtimeVersions.Count -gt 8) {
    throw 'Supported .NET 10 runtime and host version inventory was not found.'
}
foreach ($version in $hostVersions) {
    if ($version.Name -notmatch '^\d+\.\d+\.\d+$') { throw 'Unsupported .NET host version directory.' }
    Confirm-MicrosoftRuntimeFile (Join-Path $version.FullName 'hostfxr.dll')
}
foreach ($version in $runtimeVersions) {
    Confirm-MicrosoftRuntimeFile (Join-Path $version.FullName 'hostpolicy.dll')
    Confirm-MicrosoftRuntimeFile (Join-Path $version.FullName 'coreclr.dll')
}
$desktopDir = Join-Path $verified.releasePath 'desktop'
$exe = Join-Path $desktopDir 'TradingBot.Desktop.exe'
Confirm-OpenPath $exe
$null = Get-VerifiedRelease $verified.releasePath $ManifestSha256
$start = [Diagnostics.ProcessStartInfo]::new($exe)
$start.WorkingDirectory = $desktopDir
$start.UseShellExecute = $false
foreach ($key in @($start.Environment.Keys)) {
    if ($key -match '^(DOTNET_|CORECLR_|COR_|COMPlus_|WEBVIEW2_|TRADINGBOT_)|TOKEN|SECRET|CREDENTIAL|API_KEY') {
        [void]$start.Environment.Remove($key)
    }
}
$start.Environment['DOTNET_ROOT'] = $runtimeDirectory
$start.Environment['DOTNET_ROOT_X64'] = $runtimeDirectory
$start.Environment['PATH'] = $runtimeDirectory + ';' + [Environment]::SystemDirectory + ';' + $env:WINDIR
foreach ($value in @('--repository', $workspace, '--local', '--attach-read-only')) { $start.ArgumentList.Add($value) }

$process = [Diagnostics.Process]::Start($start)
if (!$process) { throw 'Desktop could not be started.' }
try { [ordered]@{ pid = $process.Id; releasePath = $verified.releasePath; mode = 'attach-read-only' } | ConvertTo-Json -Compress }
finally { $process.Dispose() }
