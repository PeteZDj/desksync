#Requires -Version 7.2
[CmdletBinding(DefaultParameterSetName = 'Release')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Release')]
    [ValidatePattern('^[a-z][a-z0-9-]{1,49}$')][string]$Project,
    [Parameter(Mandatory, ParameterSetName = 'Release')][string]$Artifact,
    [Parameter(Mandatory, ParameterSetName = 'Release')][string]$ReleaseManifest,
    [Parameter(ParameterSetName = 'Release')][switch]$Production,
    [Parameter(ParameterSetName = 'Release')][version]$UpgradeFrom,
    [Parameter(ParameterSetName = 'Release')][switch]$UpgradeSmokePassed,
    [Parameter(Mandatory, ParameterSetName = 'Status')][guid]$StatusId
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Use the enrolled Windows DeskSync installation for this command.' }
. (Join-Path $PSScriptRoot 'Deploy.Protocol.ps1')
$invokeDeploy = Join-Path $PSScriptRoot 'Invoke-DeskSyncDeploy.ps1'
$local = [Environment]::GetFolderPath('LocalApplicationData')
$programFiles = [Environment]::GetFolderPath('ProgramFiles')
$installed = @((Join-Path $PSScriptRoot 'Desksync.exe'), (Join-Path $local 'Programs\Afrosoftware\Desksync\Desksync.exe'),
    (Join-Path $programFiles 'Afrosoftware\Desksync\Desksync.exe'))
if (-not ($installed | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })) {
    throw 'Install DeskSync for Windows and connect your workstation first.'
}

$settingsPath = Join-Path $local 'Afrosoftware\Desksync\settings.json'
if (-not (Test-Path -LiteralPath $settingsPath -PathType Leaf)) { throw 'Open DeskSync and finish setting up its sync folder.' }
$settings = Read-DeployJson $settingsPath
if (-not $settings.SetupCompleted -or -not [IO.Path]::IsPathFullyQualified([string]$settings.Folder)) {
    throw 'DeskSync does not have a configured sync folder on this workstation.'
}
$handoff = Join-Path $settings.Folder 'IIS Handoff\DeskSync Deploy\Test'
$keyDirectory = Join-Path $local 'Afrosoftware\DesksyncDeploy'
Assert-DeployDirectory $handoff
Assert-DeployDirectory $keyDirectory

if ($PSCmdlet.ParameterSetName -eq 'Status') {
    & $invokeDeploy -Handoff $handoff -StatusId $StatusId -ReceiptPublicKey (Join-Path $keyDirectory 'receipt-public.pem')
    return
}

$accountPath = Join-Path $local 'Afrosoftware\DesksyncDesktop\account.dat'
if (-not (Test-Path -LiteralPath $accountPath -PathType Leaf)) { throw 'Sign in to AfroSoftware in DeskSync first.' }
$clear = $null
try {
    $clear = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($accountPath), $null,
        [Security.Cryptography.DataProtectionScope]::CurrentUser)
    $session = [Text.Encoding]::UTF8.GetString($clear) | ConvertFrom-Json -AsHashtable
    if (-not $session.AccessToken -or [datetimeoffset]$session.Expires -le [datetimeoffset]::UtcNow) { throw 'Expired session.' }
    $identity = Invoke-RestMethod -Uri 'https://afrosoftware.com/api/desksync/device/me' -Authentication Bearer `
        -Token (ConvertTo-SecureString $session.AccessToken -AsPlainText) -MaximumRedirection 0 -TimeoutSec 15
    if (-not $identity.profile.email -or $identity.profile.email -ine $session.Profile.email) { throw 'Account mismatch.' }
} catch {
    throw 'DeskSync could not verify your AfroSoftware session. Open DeskSync and reconnect your account.'
} finally {
    if ($clear) { [Array]::Clear($clear) }
    Remove-Variable session -ErrorAction SilentlyContinue
}

$keys = @(Get-ChildItem -LiteralPath $keyDirectory -Filter '*-private.pem' -File | Where-Object {
    $_.BaseName -cmatch '^[a-z][a-z0-9-]{1,49}-private$' -and -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
})
if ($keys.Count -ne 1) { throw 'DeskSync Deploy needs a single enrolled workstation key. Ask the server operator to verify this workstation.' }
$keyId = $keys[0].BaseName -replace '-private$',''
$manifest = Read-DeployJson $ReleaseManifest
$file = Get-Item -LiteralPath $Artifact -Force
if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Choose an ordinary release file.'
}
if ($manifest.artifacts -isnot [System.Collections.IDictionary]) { throw 'The release manifest is missing its artifact inventory.' }
$expected = $manifest.artifacts[$file.Name]
if (-not $expected -or $file.Length -ne $expected.bytes -or (Get-FileHash -LiteralPath $file.FullName).Hash -ine $expected.sha256) {
    throw 'The release file does not match its manifest.'
}
$mode = if ($Production) { 'production' } else { 'dry-run' }
$arguments = @{
    Handoff = $handoff; Project = $Project; Commit = [string]$manifest.source.commit; Version = [version]$manifest.version
    Artifact = $file.FullName; RequestKey = $keys[0].FullName; KeyId = $keyId; Mode = $mode
}
if ($UpgradeFrom -or $UpgradeSmokePassed) {
    $arguments.UpgradeFrom = $UpgradeFrom
    $arguments.UpgradeSmokePassed = $UpgradeSmokePassed
}
& $invokeDeploy @arguments
