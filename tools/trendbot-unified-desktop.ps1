#requires -Version 7.5
<#
.SYNOPSIS
Opens one explicitly pinned TrendBot Desktop release in read-only attachment mode.
.DESCRIPTION
Pass the independently recorded manifest SHA-256 from release acceptance.
Never reads an expected hash from the release directory or follows a latest
pointer. This entry point never starts, stops, or restarts background workers.
Use -ShowStartupError when the shell is hidden in a desktop shortcut.
#>
[CmdletBinding()]
param(
    [string]$ReleaseId,
    [string]$ManifestSha256,
    [switch]$ShowStartupError
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

try {
    if (!$IsWindows) { throw 'TrendBot Desktop requires Windows.' }
    if ($ReleaseId -cnotmatch '\Atrendbot-[a-z0-9][a-z0-9-]{1,79}\z') { throw 'Supply the exact accepted TrendBot release ID.' }
    if ($ManifestSha256 -notmatch '\A[0-9a-fA-F]{64}\z') { throw 'Supply the manifest SHA-256 recorded at release acceptance.' }

    $local = [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)
    if (!$local -or $local -notmatch '^[A-Za-z]:[\\/]') { throw 'A local Windows application data directory is required.' }
    $workspace = Split-Path -LiteralPath $PSScriptRoot
    $releasePath = Join-Path $local 'TrendBot' 'releases' $ReleaseId
    $guard = Join-Path $PSScriptRoot 'trendbot-release.ps1'
    if (!(Test-Path -LiteralPath $guard -PathType Leaf)) { throw 'The guarded TrendBot release launcher is missing.' }

    & $guard -Action Open -ReleasePath $releasePath -WorkspaceRoot $workspace -ManifestSha256 $ManifestSha256
}
catch {
    if ($ShowStartupError) {
        try {
            Add-Type -AssemblyName System.Windows.Forms
            [void][System.Windows.Forms.MessageBox]::Show(
                ('Could not open TrendBot Desktop. ' + $_.Exception.Message),
                'TrendBot Desktop',
                [System.Windows.Forms.MessageBoxButtons]::OK,
                [System.Windows.Forms.MessageBoxIcon]::Error)
        } catch {
            # Preserve the original error if the desktop is not interactive.
        }
    }
    throw
}
