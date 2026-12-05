#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Handoff,
    [Parameter(Mandatory)][ValidatePattern('^[a-z][a-z0-9-]{1,49}$')][string]$KeyId,
    [Parameter(Mandatory)][string]$ReceiptPublicKey,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ReceiptKeySha256
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Run workstation enrollment in PowerShell on Windows.' }
. (Join-Path $PSScriptRoot 'Deploy.Protocol.ps1')
Assert-DeployDirectory $Handoff
$receiptKey = Get-Item -LiteralPath $ReceiptPublicKey -Force
if ($receiptKey.PSIsContainer -or $receiptKey.Length -gt 16384 -or
    (Get-FileHash -LiteralPath $receiptKey.FullName).Hash -ne $ReceiptKeySha256) {
    throw 'The receipt key did not match the fingerprint supplied by your server operator.'
}

$local = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Afrosoftware\DesksyncDeploy'
New-Item -ItemType Directory -Path $local -Force | Out-Null
Assert-DeployDirectory $local
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
icacls.exe $local /inheritance:r /grant:r "*$($sid):(OI)(CI)(F)" '*S-1-5-18:(OI)(CI)(F)' | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not protect the local workstation key directory.' }

$receiptDestination = Join-Path $local 'receipt-public.pem'
if (Test-Path -LiteralPath $receiptDestination) {
    if ((Get-FileHash -LiteralPath $receiptDestination).Hash -ne $ReceiptKeySha256) {
        throw 'A different server is already trusted locally. Ask your operator to review key rotation.'
    }
} else { [IO.File]::Copy($receiptKey.FullName, $receiptDestination) }

$privatePath = Join-Path $local "$KeyId-private.pem"
$publicPath = Join-Path $local "$KeyId-public.pem"
$rsa = [Security.Cryptography.RSA]::Create(3072)
try {
    if (Test-Path -LiteralPath $privatePath) { $rsa.ImportFromPem([IO.File]::ReadAllText($privatePath)) }
    else {
        $stream = [IO.File]::Open($privatePath, 'CreateNew', 'Write', 'None')
        try {
            $bytes = [Text.Encoding]::ASCII.GetBytes($rsa.ExportPkcs8PrivateKeyPem())
            $stream.Write($bytes)
            $stream.Flush($true)
        } finally { $stream.Dispose() }
    }
    [IO.File]::WriteAllText($publicPath, $rsa.ExportSubjectPublicKeyInfoPem())
} finally { $rsa.Dispose() }
$enrollment = Join-Path $Handoff 'Enrollment'
New-Item -ItemType Directory -Path $enrollment -Force | Out-Null
Assert-DeployDirectory $enrollment
$publicHandoff = Join-Path $enrollment "$KeyId-public.pem"
if (Test-Path -LiteralPath $publicHandoff) {
    if ((Get-FileHash -LiteralPath $publicHandoff).Hash -ne (Get-FileHash -LiteralPath $publicPath).Hash) {
        throw 'This enrollment ID already has a different key. Choose a unique ID.'
    }
} else { [IO.File]::Copy($publicPath, $publicHandoff) }
[pscustomobject]@{
    keyId = $KeyId
    submitterKeySha256 = (Get-FileHash -LiteralPath $publicPath).Hash
    publicKeyHandoff = $publicHandoff
    privateKey = $privatePath
    receiptPublicKey = $receiptDestination
    state = 'awaiting-server-enrollment'
}
