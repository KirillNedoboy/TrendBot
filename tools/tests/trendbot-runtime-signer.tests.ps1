#requires -Version 7.5
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Exercise the real guard without invoking the release entry point or starting a process.
$source = Join-Path (Split-Path -Parent $PSScriptRoot) 'trendbot-release.ps1'
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw 'Release script has parse errors.' }
$guard = $ast.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -ceq 'Confirm-MicrosoftRuntimeFile'
}, $false)
if (!$guard) { throw 'Runtime guard not found.' }
. ([scriptblock]::Create($guard.Extent.Text))

function Confirm-OpenPath([string]$Path) {}
function Test-Amd64AppHost([string]$Path) { return $true }
function Get-AuthenticodeSignature([string]$LiteralPath) { return $signature }
function New-Eku([string]$Oid) {
    $oids = [Security.Cryptography.OidCollection]::new()
    [void]$oids.Add([Security.Cryptography.Oid]::new($Oid))
    return [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($oids, $false)
}
function Confirm-Rejected {
    try { Confirm-MicrosoftRuntimeFile 'in-memory-test.exe' } catch {
        if ($_.Exception.Message -match 'trusted Microsoft publisher') { return }
        throw
    }
    throw 'Guard accepted an invalid Windows Authenticode / certificate combination.'
}

$subject = 'CN=.NET, O=Microsoft Corporation, L=Redmond, S=Washington, C=US'
$issuer = 'CN=Microsoft Code Signing PCA 2024, O=Microsoft Corporation, C=US'
$leaf = 'BB793DB742624269BB5F4515BBE9A3DF418F588D'
$coreClrLeaf = '43A50DB15AC95D0C1D187616AE187467975846D0'
$codeSign = '1.3.6.1.5.5.7.3.3'
$certificate = [pscustomobject]@{
    Subject = $subject; Issuer = $issuer; Thumbprint = $leaf; Extensions = @((New-Eku $codeSign))
}
$signature = [pscustomobject]@{ Status = 'Valid'; SignerCertificate = $certificate }
Confirm-MicrosoftRuntimeFile 'in-memory-test.exe'
$certificate.Thumbprint = $coreClrLeaf
Confirm-MicrosoftRuntimeFile 'in-memory-test.exe'

$signature.Status = 'HashMismatch'
Confirm-Rejected
$signature.Status = 'Valid'
$certificate.Thumbprint = '1234567890123456789012345678901234567890'
Confirm-Rejected
$certificate.Thumbprint = $leaf
$certificate.Issuer = 'CN=Not Microsoft Code Signing PCA 2024, O=Microsoft Corporation, C=US'
Confirm-Rejected
$certificate.Issuer = $issuer
$certificate.Subject = 'CN=.NET, O=Not Microsoft Corporation, L=Redmond, S=Washington, C=US'
Confirm-Rejected
$certificate.Subject = $subject
$certificate.Extensions = @((New-Eku '1.3.6.1.5.5.7.3.1'))
Confirm-Rejected
$signature.SignerCertificate = $null
Confirm-Rejected

# Keep compatibility with the previous already-accepted Windows publisher identity.
$signature.SignerCertificate = [pscustomobject]@{ Subject = 'CN=Microsoft Corporation, C=US' }
Confirm-MicrosoftRuntimeFile 'in-memory-test.exe'
Write-Output 'PASS runtime signer guard fixtures; no application started.'
