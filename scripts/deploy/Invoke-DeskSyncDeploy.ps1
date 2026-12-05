#Requires -Version 7.2
[CmdletBinding(DefaultParameterSetName = 'Status')]
param(
    [Parameter(Mandatory)][string]$Handoff,
    [Parameter(Mandatory, ParameterSetName = 'Submit')][ValidatePattern('^[a-z][a-z0-9-]{1,49}$')][string]$Project,
    [Parameter(Mandatory, ParameterSetName = 'Submit')][ValidatePattern('^[a-f0-9]{40}$')][string]$Commit,
    [Parameter(Mandatory, ParameterSetName = 'Submit')][version]$Version,
    [Parameter(Mandatory, ParameterSetName = 'Submit')][string]$Artifact,
    [Parameter(Mandatory, ParameterSetName = 'Submit')][string]$RequestKey,
    [Parameter(Mandatory, ParameterSetName = 'Submit')][ValidatePattern('^[a-z][a-z0-9-]{1,49}$')][string]$KeyId,
    [Parameter(ParameterSetName = 'Submit')][ValidateSet('dry-run','production')][string]$Mode = 'dry-run',
    [Parameter(ParameterSetName = 'Submit')][version]$UpgradeFrom,
    [Parameter(ParameterSetName = 'Submit')][switch]$UpgradeSmokePassed,
    [Parameter(ParameterSetName = 'Submit')][guid]$RequestId,
    [Parameter(Mandatory, ParameterSetName = 'Status')][string]$ReceiptPublicKey,
    [Parameter(ParameterSetName = 'Status')][guid]$StatusId
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Deploy.Protocol.ps1')
Assert-DeployDirectory $Handoff

if ($PSCmdlet.ParameterSetName -eq 'Status') {
    $receipts = Join-Path $Handoff 'Receipts'
    Assert-DeployDirectory $receipts
    $pattern = if ($StatusId) { $StatusId.ToString('N') + '.json' } else { '*.json' }
    foreach ($file in Get-ChildItem -LiteralPath $receipts -File -Filter $pattern) {
        try {
            $receipt = (Read-DeployEnvelope (Read-DeployJson $file.FullName) $ReceiptPublicKey).Data
            if ($receipt.schema -ne 1 -or $receipt.kind -ne 'desksync-deploy-receipt' -or
                $receipt.id -cne $file.BaseName) { throw 'Invalid receipt.' }
            [pscustomobject]$receipt
        } catch { Write-Warning "Could not verify receipt $($file.Name)." }
    }
    return
}

if (-not $RequestId) { $RequestId = [guid]::NewGuid() }
$id = $RequestId.ToString('N')
$inputFile = Get-Item -LiteralPath $Artifact -Force
if ($inputFile.PSIsContainer -or $inputFile.Length -le 0 -or ($inputFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Choose an ordinary, nonempty release artifact.'
}
$extension = $inputFile.Extension.ToLowerInvariant()
if ($extension -notin @('.exe','.zip','.msi','.apk')) { throw 'Unsupported artifact extension.' }

$inbox = Join-Path $Handoff 'Inbox'
Assert-DeployDirectory $inbox
$folder = Join-Path $inbox $id
if (Test-Path -LiteralPath $folder) {
    $existing = Join-Path $folder 'request.json'
    if (Test-Path -LiteralPath $existing) { throw "Request $id already exists. Use -StatusId to check its receipt." }
    Assert-DeployDirectory $folder
} else { [IO.Directory]::CreateDirectory($folder) | Out-Null }

$payload = [ordered]@{
    schema = 1; kind = 'desksync-deploy-request'
    id = $id; project = $Project; commit = $Commit.ToLowerInvariant()
    version = $Version.ToString(); mode = $Mode
    submittedUtc = [datetime]::UtcNow.ToString('o')
    artifact = @{ name = "artifact$extension"; bytes = $inputFile.Length; sha256 = (Get-FileHash -LiteralPath $inputFile.FullName).Hash.ToLowerInvariant() }
}
if ($UpgradeFrom -or $UpgradeSmokePassed) {
    if ($extension -ne '.apk' -or -not $UpgradeSmokePassed -or -not $UpgradeFrom -or $UpgradeFrom -ge $Version) {
        throw 'An Android upgrade receipt needs a tested previous version and a passing upgrade.'
    }
    $payload.upgradeSmoke = @{
        from = $UpgradeFrom.ToString(); result = 'passed'; apkSha256 = $payload.artifact.sha256
    }
}
$target = Join-Path $folder $payload.artifact.name
$temporary = "$target.$([guid]::NewGuid().ToString('N')).tmp"
try {
    if (Test-Path -LiteralPath $target) {
        $old = Get-Item -LiteralPath $target -Force
        if (($old.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $old.PSIsContainer -or
            (Get-FileHash -LiteralPath $target).Hash -ne $payload.artifact.sha256) {
            throw 'The existing staged artifact differs. Submit under a new request ID.'
        }
    } else {
        [IO.File]::Copy($inputFile.FullName, $temporary)
        if ((Get-FileHash -LiteralPath $temporary).Hash -ne $payload.artifact.sha256) { throw 'The artifact changed during submission.' }
        [IO.File]::Move($temporary, $target)
    }
    $envelope = New-DeployEnvelope $payload $RequestKey $KeyId
    $stagedRequest = Join-Path $folder "request.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        Write-DeployJson $stagedRequest $envelope
        [IO.File]::Move($stagedRequest, (Join-Path $folder 'request.json'))
    } finally { [IO.File]::Delete($stagedRequest) }
} finally { [IO.File]::Delete($temporary) }
[pscustomobject]@{ id = $id; project = $Project; mode = $Mode; version = $Version.ToString(); state = 'submitted' }
