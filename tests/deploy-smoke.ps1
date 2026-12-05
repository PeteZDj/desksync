#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
$deploy = Join-Path $PSScriptRoot '../scripts/deploy'
. (Join-Path $deploy 'Deploy.Protocol.ps1')
$submit = Join-Path $deploy 'Invoke-DeskSyncDeploy.ps1'
$worker = Join-Path $deploy 'Run-DeskSyncDeploy.ps1'
$temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
$root = Join-Path $temp ('desksync-deploy-test-' + [guid]::NewGuid().ToString('N'))
$handoff = Join-Path $root 'Handoff'
$config = Join-Path $root 'config.json'
$commit = '0123456789abcdef0123456789abcdef01234567'
$version = '1.1.1'

function New-TestKey([string]$Name) {
    $key = [Security.Cryptography.RSA]::Create(2048)
    try {
        [IO.File]::WriteAllText((Join-Path $root "$Name-private.pem"), $key.ExportPkcs8PrivateKeyPem())
        [IO.File]::WriteAllText((Join-Path $root "$Name-public.pem"), $key.ExportSubjectPublicKeyInfoPem())
    } finally { $key.Dispose() }
}

function Get-Result([string]$Id) {
    & $submit -Handoff $handoff -StatusId $Id -ReceiptPublicKey (Join-Path $root 'server-public.pem')
}

try {
    foreach ($directory in @('Handoff\Inbox','Handoff\Receipts','Approvals','State\Journal','State\Work')) {
        New-Item -ItemType Directory -Path (Join-Path $root $directory) -Force | Out-Null
    }
    New-TestKey 'server'
    New-TestKey 'desktop'

    $publisher = Join-Path $root 'TestPublisher.ps1'
    @'
[CmdletBinding(SupportsShouldProcess)]
param([string]$Installer, [string]$Version, [string]$Invocations)
Add-Content -LiteralPath $Invocations -Value $Version -WhatIf:$false
if ($PSCmdlet.ShouldProcess($Installer, 'Publish test release')) { throw 'Production was not expected.' }
'@ | Set-Content -LiteralPath $publisher
    $marker = Join-Path $root 'invocations.txt'
    $artifact = Join-Path $root 'installer.exe'
    [IO.File]::WriteAllBytes($artifact, [byte[]](1,2,3,4))
    Write-DeployJson $config @{
        schema = 1; handoff = $handoff; enableProduction = $false; receiptPrivateKey = Join-Path $root 'server-private.pem'
        submitters = @{ 'test-desktop' = @{ publicKey = Join-Path $root 'desktop-public.pem'; projects = @('lifeman-desktop') } }
        projects = @{ 'lifeman-desktop' = @{
            commits = @($commit); publisher = 'TestPublisher.ps1'; publisherSha256 = (Get-FileHash -LiteralPath $publisher).Hash
            extension = '.exe'; maxBytes = 1024; artifactParameter = 'Installer'; versionParameter = 'Version'
            dryRunArguments = @{ Invocations = $marker }
        } }
    }
    $submission = @{
        Handoff = $handoff; Project = 'lifeman-desktop'; Commit = $commit; Version = $version
        Artifact = $artifact; KeyId = 'test-desktop'; RequestKey = Join-Path $root 'desktop-private.pem'
    }

    $dry = & $submit @submission
    $target = Join-Path $handoff "Inbox\$($dry.id)\artifact.exe"
    [IO.File]::WriteAllBytes($target, [byte[]](4,3,2,1))
    & $worker -ConfigPath $config
    if ((Get-Result $dry.id).state -ne 'waiting' -or (Test-Path -LiteralPath $marker)) { throw 'Corrupt artifact was not held.' }
    [IO.File]::WriteAllBytes($target, [byte[]](1,2,3,4))
    & $worker -ConfigPath $config
    if ((Get-Result $dry.id).state -ne 'dry-run-passed') { throw 'Verified dry run did not pass.' }

    $production = & $submit @submission -Mode production
    $tamper = & $submit @submission
    $manifest = Join-Path $handoff "Inbox\$($tamper.id)\request.json"
    $envelope = Read-DeployJson $manifest
    $envelope.signature = [Convert]::ToBase64String([byte[]]::new(256))
    Write-DeployJson $manifest $envelope
    & $worker -ConfigPath $config

    if ((Get-Result $production.id).state -ne 'blocked' -or (Get-Result $tamper.id).state -ne 'invalid-request' -or
        @(Get-Content -LiteralPath $marker).Count -ne 1) {
        throw 'Production lock, signature validation, or replay handling failed.'
    }
    'PASS signed requests and receipts, SHA-256 gating, dry run, production lock, and replay safety'
} finally {
    $resolved = [IO.Path]::GetFullPath($root)
    if ([IO.Path]::GetDirectoryName($resolved) -ne $temp -or [IO.Path]::GetFileName($resolved) -notmatch '^desksync-deploy-test-[0-9a-f]{32}$') {
        throw 'Invalid Deploy test directory.'
    }
    if ([IO.Directory]::Exists($resolved)) { [IO.Directory]::Delete($resolved, $true) }
}
