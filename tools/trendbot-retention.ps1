
#Requires -Version 7.4
<#
.SYNOPSIS
Report or remove expired files registered by the owner of disposable TrendBot work.
.NOTES
Only <LocalApplicationData>/TrendBot/RetentionManaged/v1 is scanned. No migration.
Each class (scratch, logs, capture) contains GUID-named run directories. Owners publish
retention.json atomically AFTER all producers finish. Schema: version (1), runId (GUID),
kind, state ("Closed"), disposable (true), preserve (false), ownerPid, ownerStartUtc,
ownerNonce (GUID), closedUtc, and files (array of {name,bytes}). UTC dates use ISO 8601.
Producer protocol: before creating its run directory, the producer creates a sibling
<runId>.owner with FileMode.CreateNew, FileAccess.ReadWrite and FileShare.None and writes
the 36-byte ASCII ownerNonce to it. It holds this stream through all writes and publishing
of retention.json, then closes it. No producer may reopen a closed run or reuse its ID;
retry with a new GUID. Keep the owner file and final receipt immutable. The cleaner must
acquire this same owner file exclusively and match its nonce before considering payloads.
An owner.active marker, unknown file, unexpected subdirectory or noncooperative lock
aborts a run. Capture deletion also requires -IncludeTestCaptures.
Never register research, a journal, an archive, Replay, a backup or a release.
The tool never creates the root, moves, truncates or deletes a directory or receipt.
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact='Medium')]
param([switch] $Apply, [switch] $IncludeTestCaptures, [guid] $FixtureId = [guid]::Empty)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'This retention tool requires Windows.' }

# Pin directories without DELETE share. Reject links and cloud placeholders, and
# delete by guarded file handle, never by reopening a previously checked pathname.
if (-not ('TrendBot.Retention.SafePathV1' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrendBot.Retention
{
    public sealed class SafePathV1 : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfoNative
        {
            public uint Attributes;
            public uint CreatedLo, CreatedHi, AccessedLo, AccessedHi, WrittenLo, WrittenHi;
            public uint Volume, SizeHi, SizeLo, Links, IdHi, IdLo;
        }
        [DllImport("kernel32.dll", EntryPoint="CreateFileW", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern SafeFileHandle Open(string path, uint access, uint share,
            IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, ref byte disposition, uint size);

        private readonly List<SafeFileHandle> dirs = new List<SafeFileHandle>();
        private readonly List<SafeFileHandle> files = new List<SafeFileHandle>();
        private uint volume;
        public SafePathV1(string directory)
        {
            var chain = new Stack<string>();
            for (var dir = new DirectoryInfo(directory); dir != null; dir = dir.Parent) chain.Push(dir.FullName);
            try
            {
                while (chain.Count > 0)
                {
                    var handle = OpenChecked(chain.Pop(), 0x80, 3, true, out FileInfoNative info);
                    dirs.Add(handle);
                    if (dirs.Count == 1) volume = info.Volume;
                    if (volume != info.Volume) throw new IOException("Unexpected storage volume.");
                }
            }
            catch { Dispose(); throw; }
        }
        private static SafeFileHandle OpenChecked(string path, uint access, uint share, bool directory, out FileInfoNative info)
        {
            var handle = Open(path, access, share, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
            if (!GetFileInformationByHandle(handle, out info))
            { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
            const uint OffLimits = 0x400 | 0x1000 | 0x40000 | 0x400000;
            if ((info.Attributes & OffLimits) != 0 || ((info.Attributes & 0x10) != 0) != directory ||
                (!directory && info.Links != 1))
            { handle.Dispose(); throw new IOException("Link, cloud placeholder, or unexpected file type."); }
            return handle;
        }
        public sealed class Lease
        {
            internal SafeFileHandle Handle;
            public long Length { get; internal set; }
            public DateTime LastWriteUtc { get; internal set; }
            public string Id { get; internal set; }
        }
        public Lease HoldFile(string path, bool canDelete)
        {
            var handle = OpenChecked(path, 0x80000080U | (canDelete ? 0x10000U : 0U), 0, false, out FileInfoNative info);
            if (info.Volume != volume) { handle.Dispose(); throw new IOException("Unexpected storage volume."); }
            files.Add(handle);
            return new Lease {
                Handle = handle, Length = checked((long)(((ulong)info.SizeHi << 32) | info.SizeLo)),
                LastWriteUtc = DateTime.FromFileTimeUtc(((long)info.WrittenHi << 32) | info.WrittenLo),
                Id = $"{info.Volume:X8}-{info.IdHi:X8}{info.IdLo:X8}"
            };
        }
        public string HoldOwner(string path)
        {
            var handle = OpenChecked(path, 0x80000080U, 0, false, out FileInfoNative info);
            files.Add(handle);
            if (info.Volume != volume || info.SizeHi != 0 || info.SizeLo != 36) throw new IOException("Invalid producer lease.");
            var bytes = new byte[36];
            if (RandomAccess.Read(handle, bytes, 0) != bytes.Length) throw new IOException("Producer lease read failed.");
            return System.Text.Encoding.ASCII.GetString(bytes);
        }
        public string ReadReceipt(string path)
        {
            var handle = OpenChecked(path, 0x80000080U, 1, false, out FileInfoNative info);
            files.Add(handle);
            if (info.Volume != volume || info.SizeHi != 0 || info.SizeLo > 16384) throw new IOException("Invalid retention receipt size or volume.");
            // Read text through a second shared read handle while the first handle forbids replacement and writes.
            using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), new System.Text.UTF8Encoding(false, true)))
                return reader.ReadToEnd();
        }
        public void DeleteHeld(Lease lease)
        {
            if (!files.Contains(lease.Handle)) throw new IOException("Retention lease mismatch.");
            if (!GetFileInformationByHandle(lease.Handle, out FileInfoNative info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (info.Links != 1 || (info.Attributes & (0x1 | 0x10 | 0x400 | 0x1000 | 0x40000 | 0x400000)) != 0)
                throw new IOException("Payload is no longer safely deletable.");
            byte disposition = 1;
            if (!SetFileInformationByHandle(lease.Handle, 4, ref disposition, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        public void Dispose()
        {
            foreach (var handle in files) handle.Dispose();
            for (int i = dirs.Count - 1; i >= 0; i--) dirs[i].Dispose();
            files.Clear();
            dirs.Clear();
        }
    }
}
'@
}

function Read-Utc($value) {
    if ($value -is [datetime] -and $value.Kind -eq [DateTimeKind]::Utc) { return $value }
    [DateTimeOffset]$stamp = [DateTimeOffset]::MinValue
    if ($value -isnot [string] -or $value -cnotmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:Z|\+00:00)$' -or
        -not [DateTimeOffset]::TryParse($value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$stamp)) {
        throw 'Unexpected timestamp in receipt.'
    }
    return $stamp.UtcDateTime
}

function Read-Run([IO.DirectoryInfo]$run, [string]$kind, [TrendBot.Retention.SafePathV1]$lease, [bool]$canDelete) {
    $path = $run.FullName
    $ownerPath = Join-Path $run.Parent.FullName ($run.Name + '.owner')
    $nonce = $lease.HoldOwner($ownerPath)
    $receipt = $lease.ReadReceipt((Join-Path $path 'retention.json'))
    $m = ConvertFrom-Json -InputObject $receipt -AsHashtable -Depth 8
    $guidPattern = '^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$'
    if ($null -eq $m -or $m -isnot [System.Collections.IDictionary] -or $m.Count -ne 11 -or
        $m.version -isnot [long] -or $m.version -ne 1 -or $m.state -cne 'Closed' -or $m.kind -cne $kind -or
        $m.runId -cne $run.Name -or $m.ownerNonce -cnotmatch $guidPattern -or $m.ownerNonce -cne $nonce -or
        $m.disposable -isnot [bool] -or -not $m.disposable -or $m.preserve -isnot [bool] -or $m.preserve -or
        $m.ownerPid -isnot [long] -or $m.ownerPid -le 0 -or $m.ownerPid -gt [int]::MaxValue -or
        $m.files -isnot [array] -or $m.files.Count -notin (1..64)) {
        throw 'Not a closed, disposable run receipt.'
    }
    $closed = Read-Utc $m.closedUtc
    $ownerStart = Read-Utc $m.ownerStartUtc
    if ($ownerStart -gt $closed -or $closed -gt $now.AddMinutes(-10)) { throw 'Receipt is too recent or timestamp order is invalid.' }
    $owner = Get-Process -Id ([int]$m.ownerPid) -ErrorAction SilentlyContinue
    if ($owner) {
        try { $started = $owner.StartTime.ToUniversalTime() }
        catch { throw 'Live owner identity could not be verified.' }
        if ($started -le $closed -or [Math]::Abs(($started - $ownerStart).TotalSeconds) -le 1) {
            throw 'The producer may still be active.'
        }
    }
    $names = [Collections.Generic.Dictionary[string, long]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($f in $m.files) {
        if ($f -isnot [System.Collections.IDictionary] -or $f.Count -ne 2 -or $f.name -isnot [string] -or
            $f.bytes -isnot [long] -or $f.bytes -lt 0) { throw 'Invalid payload descriptor.' }
        $pattern = switch ($kind) {
            'scratch' { '^(?:build-[a-z0-9_-]{1,50}\.(?:dll|exe|pdb|tmp)|(?:stdout|stderr|diagnostic)(?:-\d{1,6})?\.(?:log|txt))$' }
            'logs' { '^(?:stdout|stderr|diagnostic|runtime-start)(?:-\d{1,6})?\.log$' }
            'capture' { '^capture-\d{6}\.jsonl\.gz$' }
        }
        if ($f.name -cnotmatch $pattern -or -not $names.TryAdd($f.name, $f.bytes)) {
            throw 'Payload name is outside the class allowlist or repeated.'
        }
    }
    $files = @(
        foreach ($child in Get-ChildItem -LiteralPath $path -Force) {
            if ($child.PSIsContainer) { throw 'Run contains an unexpected subdirectory.' }
            if ($child.Name -ceq 'retention.json') { continue }
            if (-not $names.ContainsKey($child.Name)) { throw 'Run contains an unregistered file or active lock.' }
            $handle = $lease.HoldFile($child.FullName, $canDelete)
            if ($handle.Length -ne $names[$child.Name] -or $handle.LastWriteUtc -gt $closed) {
                throw 'Payload changed since receipt.'
            }
            [pscustomobject]@{ Name = $child.Name; Bytes = $handle.Length; Id = $handle.Id; Written = $handle.LastWriteUtc; Handle = $handle }
        }
    )
    $size = 0L
    foreach ($f in $files) { $size += $f.Bytes }
    [pscustomobject]@{ Directory = $run; Kind = $kind; Closed = $closed; Receipt = $receipt; Bytes = $size; Files = $files }
}

function Add-Entry([string]$kind, [string]$run, [string]$action, [long]$bytes, [string]$why) {
    $entries.Add([pscustomobject]@{ Kind = $kind; Run = $run; Action = $action; Bytes = $bytes; Reason = $why })
}

function Remove-Run($proposal) {
    $label = $proposal.Kind + '/' + $proposal.Directory.Name
    if (-not $PSCmdlet.ShouldProcess($label, 'Delete registered disposable payload files')) {
        Add-Entry $proposal.Kind $proposal.Directory.Name 'NotApplied' $proposal.Bytes 'ShouldProcess'
        return
    }
    $held = [TrendBot.Retention.SafePathV1]::new($proposal.Directory.FullName)
    try {
        $checked = Read-Run $proposal.Directory $proposal.Kind $held $true
        if ($checked.Receipt -cne $proposal.Receipt -or $checked.Files.Length -ne $proposal.Files.Length) {
            throw 'Receipt or payload inventory changed after planning.'
        }
        $initial = @{}
        foreach ($f in $proposal.Files) { $initial.Add($f.Name, $f) }
        foreach ($f in $checked.Files) {
            if (-not $initial.ContainsKey($f.Name) -or $f.Id -cne $initial[$f.Name].Id -or
                $f.Written -ne $initial[$f.Name].Written -or $f.Bytes -ne $initial[$f.Name].Bytes) {
                throw 'File identity changed after planning.'
            }
        }
        foreach ($f in $checked.Files) {
            $held.DeleteHeld($f.Handle)
            Add-Entry $proposal.Kind $proposal.Directory.Name 'Deleted' $f.Bytes $f.Name
        }
    }
    finally { $held.Dispose() }
}

$now = [datetime]::UtcNow
$local = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
if ([string]::IsNullOrWhiteSpace($local) -or -not [IO.Path]::IsPathFullyQualified($local)) {
    throw 'Local application data is unavailable.'
}
$relative = if ($FixtureId -eq [guid]::Empty) { 'TrendBot\RetentionManaged\v1' }
            else { 'TrendBot\RetentionFixtures\v1\' + $FixtureId.ToString('D') }
$root = [IO.Path]::GetFullPath((Join-Path $local $relative))
if ($root -notmatch '^[a-zA-Z]:\\') { throw 'Only a local Windows drive is supported.' }
foreach ($sync in @($env:OneDrive, $env:OneDriveConsumer, $env:OneDriveCommercial)) {
    if ($sync -and [IO.Path]::IsPathFullyQualified($sync)) {
        $prefix = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($sync)) + '\'
        if ($root.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'The managed root cannot be inside OneDrive.' }
    }
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($root))
if ($drive.DriveType -ne [IO.DriveType]::Fixed) { throw 'The managed root must be on a fixed local drive.' }
$free = $drive.AvailableFreeSpace
$pressure = if ($free -lt 2GB) { 'PauseOptionalWrites' }
            elseif ($free -lt 3GB) { 'BlockNewBuildsAndCaptures' }
            elseif ($free -lt 4GB) { 'Warn' }
            else { 'Normal' }
$entries = [Collections.Generic.List[object]]::new()
$valid = [Collections.Generic.List[object]]::new()
if (Test-Path -LiteralPath $root) {
    $rootLease = [TrendBot.Retention.SafePathV1]::new($root)
    try {
        foreach ($class in 'scratch', 'logs', 'capture') {
            $classPath = Join-Path $root $class
            if (-not (Test-Path -LiteralPath $classPath)) { continue }
            $classLease = $null
            try {
                $classLease = [TrendBot.Retention.SafePathV1]::new($classPath)
                $dirs = @(Get-ChildItem -LiteralPath $classPath -Directory -Force | Select-Object -First 8193)
                if ($dirs.Length -gt 8192) { throw 'Inventory exceeds safe run count; review retained receipts.' }
                foreach ($run in $dirs) {
                    if ($run.Name -cnotmatch '^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$') { continue }
                    $lease = $null
                    try {
                        $lease = [TrendBot.Retention.SafePathV1]::new($run.FullName)
                        $candidate = Read-Run $run $class $lease $false
                        if ($candidate.Files.Length -gt 0) { $valid.Add($candidate) }
                    }
                    catch { Add-Entry $class $run.Name 'Skipped' 0 $_.Exception.Message }
                    finally { if ($lease) { $lease.Dispose() } }
                }
            }
            catch { Add-Entry $class '' 'Skipped' 0 $_.Exception.Message }
            finally { if ($classLease) { $classLease.Dispose() } }
        }

        foreach ($class in 'scratch', 'logs', 'capture') {
            $ordered = @($valid | Where-Object Kind -eq $class | Sort-Object -Property Closed, @{ Expression = { $_.Directory.Name } })
            $remaining = 0L
            foreach ($run in $ordered) { $remaining += $run.Bytes }
            $keep = if ($class -eq 'logs') { [Math]::Min($ordered.Length, 3) } else { 0 }
            for ($i = 0; $i -lt $ordered.Length; $i++) {
                $run = $ordered[$i]
                $overFile = $class -eq 'logs' -and @($run.Files | Where-Object Bytes -gt 8MB).Length -gt 0
                if ($overFile) { Add-Entry $class $run.Directory.Name 'RotateAtProducer' $run.Bytes 'At least one file exceeds 8 MiB; never truncate files.' }
                if ($i -ge $ordered.Length - $keep) {
                    Add-Entry $class $run.Directory.Name 'Keep' $run.Bytes 'One of the three most recent closed log runs.'
                    continue
                }
                $age = ($now - $run.Closed).TotalDays
                $reason = switch ($class) {
                    'scratch' { if ($age -ge 7) { 'TTL 7 days' } }
                    'logs' { if ($age -ge 14) { 'TTL 14 days' } elseif ($remaining -gt 32MB) { 'Closed log budget 32 MiB' } }
                    'capture' { if ($age -ge 3) { 'TTL 3 days' } elseif ($remaining -gt 128MB) { 'Disposable capture budget 128 MiB' } }
                }
                if (-not $reason) { continue }
                if ($class -eq 'capture' -and -not $IncludeTestCaptures) {
                    Add-Entry $class $run.Directory.Name 'OptInRequired' $run.Bytes $reason
                    continue
                }
                if ($Apply) {
                    $first = $entries.Count
                    try { Remove-Run $run }
                    catch { Add-Entry $class $run.Directory.Name 'Skipped' $run.Bytes $_.Exception.Message }
                    for ($n = $first; $n -lt $entries.Count; $n++) {
                        if ($entries[$n].Action -eq 'Deleted') { $remaining -= $entries[$n].Bytes }
                    }
                }
                else {
                    Add-Entry $class $run.Directory.Name 'WouldDelete' $run.Bytes $reason
                    $remaining -= $run.Bytes
                }
            }
        }
    }
    finally { $rootLease.Dispose() }
}
[pscustomobject]@{
    Version = 1
    Mode = if ($Apply) { 'Apply' } else { 'Report' }
    Fixture = $FixtureId -ne [guid]::Empty
    CaptureOptIn = [bool]$IncludeTestCaptures
    TimeUtc = $now
    FreeBytes = $free
    DiskState = $pressure
    Entries = $entries.ToArray()
} | ConvertTo-Json -Depth 6
