#Requires -Version 7.2
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ConfigPath,
    [Parameter(Mandatory)][string]$PowerShellPath,
    [string]$TaskName = 'DeskSync Deploy Test'
)
$ErrorActionPreference = 'Stop'
$configuration = (Get-Item -LiteralPath $ConfigPath).FullName
$hostPowerShell = (Get-Item -LiteralPath $PowerShellPath).FullName
$worker = (Get-Item -LiteralPath (Join-Path $PSScriptRoot 'Run-DeskSyncDeploy.ps1')).FullName
if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) { throw "Task already exists: $TaskName" }
$arguments = '-NoLogo -NoProfile -NonInteractive -File "{0}" -ConfigPath "{1}"' -f $worker, $configuration
$action = New-ScheduledTaskAction -Execute $hostPowerShell -Argument $arguments -WorkingDirectory (Split-Path -Parent $configuration)
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1)
$principal = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\LOCAL SERVICE' -LogonType ServiceAccount
$settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 30)
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description 'Poll the signed DeskSync Deploy queue every minute.'
