#Requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ConfigPath)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Deploy.Protocol.ps1')
$configDirectory = Split-Path -Parent (Get-Item -LiteralPath $ConfigPath).FullName
Assert-DeployDirectory $configDirectory
$config = Read-DeployJson $ConfigPath
if ($config.schema -ne 1) { throw 'Unsupported Deploy configuration.' }
Assert-DeployDirectory $config.handoff
$inbox = Join-Path $config.handoff 'Inbox'
$receipts = Join-Path $config.handoff 'Receipts'
Assert-DeployDirectory $inbox
Assert-DeployDirectory $receipts
$state = Join-Path $configDirectory 'State'
$journal = Join-Path $state 'Journal'
$work = Join-Path $state 'Work'
$approval = Join-Path $configDirectory 'Approvals'
foreach ($directory in @($state,$journal,$work,$approval)) { Assert-DeployDirectory $directory }
$lock = [IO.File]::Open((Join-Path $state 'worker.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    function Publish-Receipt([object]$Receipt) {
        $receiptPath = Join-Path $receipts ($Receipt.id + '.json')
        $path = Join-Path $journal ($Receipt.id + '.json')
        $old = if (Test-Path -LiteralPath $path) { Read-DeployJson $path }
        if ($old -and $old.state -eq $Receipt.state -and $old.message -eq $Receipt.message -and
            $old.requestSha256 -eq $Receipt.requestSha256) {
            $Receipt = $old
        } else { Write-DeployJson $path $Receipt }
        $envelope = New-DeployEnvelope $Receipt $config.receiptPrivateKey 'server'
        if (Test-Path -LiteralPath $receiptPath) {
            try {
                $current = Read-DeployJson $receiptPath
                if ($current.payload -ceq $envelope.payload -and $current.signature -ceq $envelope.signature) { return }
            } catch { }
        }
        Write-DeployJson $receiptPath $envelope
    }

    function Set-Status([string]$Status, [string]$Message, [string]$Details = '') {
        $receipt = [ordered]@{
            schema = 1; kind = 'desksync-deploy-receipt'
            id = $id; project = $request.project; commit = $request.commit
            version = $request.version; mode = $request.mode; requestSha256 = $requestHash
            state = $Status; message = $Message; detail = $Details
            checkedUtc = [datetime]::UtcNow.ToString('o')
        }
        Publish-Receipt $receipt
    }

    function Invoke-PinnedPublisher([string]$Path, [hashtable]$Arguments, [bool]$DryRun) {
        $command = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
        $command.UseShellExecute = $false
        $command.CreateNoWindow = $true
        $command.RedirectStandardOutput = $true
        $command.RedirectStandardError = $true
        $command.Environment['NO_COLOR'] = '1'
        $command.Environment['TERM'] = 'dumb'
        foreach ($argument in @('-NoLogo','-NoProfile','-NonInteractive','-File',$Path,'-ErrorAction','Stop')) {
            $command.ArgumentList.Add($argument)
        }
        foreach ($name in $Arguments.Keys) {
            if ($name -cnotmatch '^[a-zA-Z][a-zA-Z0-9]*$' -or $name -in @('WhatIf','Confirm','ErrorAction') -or
                $Arguments[$name] -isnot [string]) { throw 'Invalid server publisher argument.' }
            $command.ArgumentList.Add("-$name")
            $command.ArgumentList.Add($Arguments[$name])
        }
        if ($DryRun) { $command.ArgumentList.Add('-WhatIf') }
        $process = [Diagnostics.Process]::Start($command)
        try {
            $stdout = $process.StandardOutput.ReadToEndAsync()
            $stderr = $process.StandardError.ReadToEndAsync()
            if (-not $process.WaitForExit(25 * 60 * 1000)) {
                $process.Kill($true)
                throw 'The publisher exceeded its execution time. Inspect the target before retrying.'
            }
            $output = $stdout.GetAwaiter().GetResult()
            $errors = $stderr.GetAwaiter().GetResult() -replace '\x1b\[[0-?]*[ -/]*[@-~]', ''
            if ($process.ExitCode -ne 0) { throw "Publisher exited $($process.ExitCode): $errors" }
            return $output.Trim()
        } finally { $process.Dispose() }
    }

    function Process-Request([IO.DirectoryInfo]$Folder) {
        $id = $Folder.Name
        if ($id -cnotmatch '^[a-f0-9]{32}$' -or ($Folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) { return }
        $request = @{}
        $requestHash = ''
        $journalPath = Join-Path $journal "$id.json"
        if (Test-Path -LiteralPath $journalPath) {
            $previous = Read-DeployJson $journalPath
            if ($previous.state -eq 'running') {
                $request = $previous
                $requestHash = $previous.requestSha256
                Set-Status 'review-required' 'The worker stopped after recording the start. Inspect the target before any retry.'
                return
            }
            if ($previous.state -in @('dry-run-passed','published','failed','preflight-failed','rolled-back','rejected','review-required')) {
                Publish-Receipt $previous
                return
            }
        }
        $manifest = Join-Path $Folder.FullName 'request.json'
        if (-not (Test-Path -LiteralPath $manifest)) { return }
        try {
            $envelope = Read-DeployJson $manifest
            if ($envelope.keyId -cnotmatch '^[a-z][a-z0-9-]{1,49}$') { throw 'Invalid submitter key ID.' }
            $key = $config.submitters[$envelope.keyId]
            if (-not $key) { throw 'Unknown submitter key.' }
            $verified = Read-DeployEnvelope $envelope $key.publicKey
            $request = $verified.Data
            $requestHash = $verified.Hash
            [datetime]$submitted = [datetime]::MinValue
            if ($request.submittedUtc -is [datetime]) {
                $submitted = $request.submittedUtc
            } else {
                [void][datetime]::TryParse($request.submittedUtc, [Globalization.CultureInfo]::InvariantCulture,
                    [Globalization.DateTimeStyles]::RoundtripKind, [ref]$submitted)
            }
            [version]$version = '0.0'
            if ($request.schema -ne 1 -or $request.kind -cne 'desksync-deploy-request' -or $request.id -cne $id -or
                $request.project -cnotmatch '^[a-z][a-z0-9-]{1,49}$' -or $request.project -cnotin $key.projects -or
                $request.commit -cnotmatch '^[a-f0-9]{40}$' -or -not [version]::TryParse($request.version, [ref]$version) -or
                $version.ToString() -cne $request.version -or $request.mode -cnotin @('dry-run','production') -or
                $submitted.ToUniversalTime() -gt [datetime]::UtcNow.AddMinutes(5) -or
                $submitted.ToUniversalTime() -lt [datetime]::UtcNow.AddDays(-2) -or
                $request.artifact.name -cnotmatch '^artifact\.(exe|zip|msi|apk)$' -or
                $request.artifact.sha256 -cnotmatch '^[a-f0-9]{64}$' -or $request.artifact.bytes -isnot [long] -or
                $request.artifact.bytes -le 0) { throw 'Invalid or expired request.' }
            $project = $config.projects[$request.project]
            if (-not $project -or
                $request.artifact.name -cne "artifact$($project.extension)" -or
                $request.artifact.bytes -gt $project.maxBytes) { throw 'Project, commit or artifact is outside server policy.' }
            if ($request.commit -cnotin $project.commits) {
                if ($project.githubMain -cnotmatch '^PeteZDj/[a-zA-Z0-9._-]+$') {
                    throw 'The release commit is outside server policy.'
                }
                $branch = Invoke-RestMethod -Uri "https://api.github.com/repos/$($project.githubMain)/compare/$($request.commit)...main" -Headers @{'User-Agent'='DeskSync-Deploy'} -TimeoutSec 20
                if ($branch.status -notin @('ahead','identical') -or $branch.merge_base_commit.sha -cne $request.commit) {
                    throw 'The release commit is outside the approved GitHub main branch.'
                }
            }
        } catch {
            Write-Warning "Request $id could not be verified."
            [IO.File]::WriteAllText((Join-Path $work "$id.validation.log"), $_.ToString())
            $request = @{}
            $requestHash = ''
            Set-Status 'invalid-request' 'The request signature or policy could not be verified. Check the local operator log.'
            return
        }
        if ($previous -and $previous.requestSha256 -and $previous.requestSha256 -ne $requestHash) {
            $request = $previous
            $requestHash = $previous.requestSha256
            Set-Status 'rejected' 'This request ID was reused with a different signed payload.'
            return
        }

        $production = $request.mode -ceq 'production'
        $upgradeFrom = ''
        $arguments = $project.dryRunArguments
        if ($production) {
            if ($config.enableProduction -ne $true -or -not $project.productionArguments) {
                Set-Status 'blocked' 'Production publishing is disabled on this server.'
                return
            }
            if ($project.productionHold) {
                Set-Status 'blocked' 'The project requires a release check before production.' ([string]$project.productionHold)
                return
            }
            if ($project.requiresUpgradeSmoke) {
                [version]$tested = '0.0'
                if ($request.upgradeSmoke.result -cne 'passed' -or $request.upgradeSmoke.apkSha256 -cne $request.artifact.sha256 -or
                    -not [version]::TryParse($request.upgradeSmoke.from,[ref]$tested) -or $tested -ge $version) {
                    Set-Status 'blocked' 'A signed upgrade smoke test is required for this APK.' 'Install this exact APK over the existing release on a test device, verify it launches, then submit with -UpgradeFrom and -UpgradeSmokePassed.'
                    return
                }
                $upgradeFrom = $tested.ToString()
            }
            $approvalPath = Join-Path $approval "$id.json"
            $automatic = $envelope.keyId -cin @($project.autoPromoteSubmitters)
            if (-not $automatic -and (-not (Test-Path -LiteralPath $approvalPath) -or
                (Read-DeployJson $approvalPath).requestSha256 -cne $requestHash)) {
                Set-Status 'blocked' 'This exact request still needs local operator approval.'
                return
            }
            $arguments = $project.productionArguments
            foreach ($file in Get-ChildItem -LiteralPath $journal -File -Filter '*.json') {
                if ($file.BaseName -eq $id) { continue }
                $release = Read-DeployJson $file.FullName
                if ($release.mode -eq 'production' -and $release.project -eq $request.project -and
                    $release.version -eq $request.version -and $release.state -in @('running','published','failed','review-required')) {
                    $reconciliationPath = Join-Path $approval ("$($file.BaseName).reconciled.json")
                    if ($release.state -in @('failed','review-required') -and (Test-Path -LiteralPath $reconciliationPath)) {
                        $reconciliation = Read-DeployJson $reconciliationPath
                        if ($reconciliation.outcome -ceq 'verified-rollback' -and $reconciliation.requestSha256 -ceq $release.requestSha256) {
                            continue
                        }
                    }
                    Set-Status 'blocked' 'Another request already started this version. Reconcile that request first.'
                    return
                }
            }
        }

        $incoming = Join-Path $Folder.FullName $request.artifact.name
        if (-not (Test-Path -LiteralPath $incoming)) {
            Set-Status 'waiting' 'Waiting for the release artifact to sync.'
            return
        }
        $source = Get-Item -LiteralPath $incoming -Force
        if ($source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Set-Status 'rejected' 'Expected an ordinary release artifact.'
            return
        }
        if ($source.Length -ne $request.artifact.bytes) {
            Set-Status 'waiting' 'The artifact has not reached its signed size yet.'
            return
        }

        $staged = Join-Path $work "$id-$($request.artifact.name)"
        try {
            $inputStream = [IO.File]::Open($source.FullName, 'Open', 'Read', 'Read')
            try {
                $outputStream = [IO.File]::Open($staged, 'Create', 'Write', 'None')
                try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
            } finally { $inputStream.Dispose() }
            if ((Get-Item -LiteralPath $staged).Length -ne $request.artifact.bytes -or
                (Get-FileHash -LiteralPath $staged).Hash -ne $request.artifact.sha256) {
                Set-Status 'waiting' 'The synced artifact does not match the signed SHA-256 yet.'
                return
            }
            $publisher = Get-Item -LiteralPath (Join-Path $configDirectory $project.publisher) -Force
            if ($publisher.PSIsContainer -or ($publisher.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                -not $publisher.FullName.StartsWith($configDirectory + '\', [StringComparison]::OrdinalIgnoreCase) -or
                (Get-FileHash -LiteralPath $publisher.FullName).Hash -ne $project.publisherSha256) {
                throw 'The pinned publisher on this server has changed.'
            }
            $invoke = @{}
            foreach ($name in $arguments.Keys) { $invoke[$name] = $arguments[$name] }
            $invoke[$project.artifactParameter] = $staged
            $invoke[$project.versionParameter] = $request.version
            if ($project.commitParameter) { $invoke[$project.commitParameter] = $request.commit }
            if ($upgradeFrom) { $invoke.UpgradeFrom = $upgradeFrom }
            if ($production) {
                Set-Status 'checking' 'Verified artifact. Running the production preflight.'
                $preflight = @{}
                $preflightArguments = $project.dryRunArguments
                foreach ($name in $preflightArguments.Keys) { $preflight[$name] = $preflightArguments[$name] }
                $preflight[$project.artifactParameter] = $staged
                $preflight[$project.versionParameter] = $request.version
                if ($project.commitParameter) { $preflight[$project.commitParameter] = $request.commit }
                try {
                    $plan = Invoke-PinnedPublisher $publisher.FullName $preflight $true
                    if (-not $plan) { throw 'The production preflight did not emit a WhatIf plan.' }
                    $livePlan = Invoke-PinnedPublisher $publisher.FullName $invoke $true
                    if (-not $livePlan) { throw 'The live-plan preflight did not emit a WhatIf plan.' }
                } catch {
                    $errorText = ($_.Exception.Message -replace '[\x00-\x1f]+',' ').Trim()
                    Set-Status 'preflight-failed' 'Production preflight failed before any live changes.' $errorText.Substring(0,[Math]::Min(1800,$errorText.Length))
                    return
                }
                [IO.File]::WriteAllText((Join-Path $work "$id.preflight.log"), $plan)
            }
            Set-Status 'running' 'Verified artifact. Starting the pinned server publisher.'
            $output = Invoke-PinnedPublisher $publisher.FullName $invoke (-not $production)
            $logPath = Join-Path $work "$id.log"
            [IO.File]::WriteAllText($logPath, $output)
            if ($production) { Set-Status 'published' 'The approved publisher completed.' }
            else {
                if (-not $output) { throw 'The publisher did not emit a WhatIf execution plan.' }
                Set-Status 'dry-run-passed' 'Verified request and artifact. The publisher completed in WhatIf mode.'
            }
        } catch {
            Write-Warning "Request $id publisher failed: $($_.Exception.Message)"
            [IO.File]::WriteAllText((Join-Path $work "$id.error.log"), $_.ToString())
            $diagnosis = ($_.Exception.Message -replace '[\x00-\x1f]+',' ').Trim()
            if ($diagnosis.Length -gt 1800) { $diagnosis = $diagnosis.Substring(0,1800) }
            if ($_.Exception.Message.Contains('ROLLBACK_VERIFIED:')) {
                Set-Status 'rolled-back' 'The release failed verification and the previous files were restored.' $diagnosis
            } else {
                Set-Status 'failed' 'The server publisher failed. Review the signed error before retrying.' $diagnosis
            }
        } finally { [IO.File]::Delete($staged) }
    }

    foreach ($folder in Get-ChildItem -LiteralPath $inbox -Directory | Sort-Object Name) {
        try { Process-Request $folder } catch { Write-Warning "Could not process $($folder.Name): $($_.Exception.Message)" }
    }
} finally { $lock.Dispose() }
