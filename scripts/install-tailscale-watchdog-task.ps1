<#
.SYNOPSIS
Registers a nightly Windows Scheduled Task that checks Tailscale's backend state and
restarts the Tailscale service if it isn't healthy.

.DESCRIPTION
Runs ensure-tailscale-running.ps1 as NT AUTHORITY\SYSTEM with highest privileges, so it
restarts the Tailscale service correctly (Restart-Service needs admin rights) and runs
whether or not a user is logged in at the scheduled time.

.PARAMETER RepoRoot
The root directory of the Strategy_Auto_Trader_Mobile_UI repository.
Defaults to the parent of the script's directory.

.PARAMETER TriggerTime
Local time to run nightly, as "HH:mm". Defaults to "03:00".

.EXAMPLE
.\install-tailscale-watchdog-task.ps1
.\install-tailscale-watchdog-task.ps1 -TriggerTime "02:30"
#>

param(
    [string]$RepoRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$TriggerTime = "03:00"
)

$ErrorActionPreference = "Stop"
$taskName = "TailscaleWatchdog"
$scriptPath = Join-Path $RepoRoot "scripts\ensure-tailscale-running.ps1"

if (-not (Test-Path $scriptPath)) {
    throw "Watchdog script not found: $scriptPath"
}

Write-Host "Installing Windows Scheduled Task: $taskName"
Write-Host "Script: $scriptPath"
Write-Host "Nightly trigger time: $TriggerTime"

$existingTask = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
if ($existingTask) {
    Write-Host "Unregistering existing task..."
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false | Out-Null
}

$principal = New-ScheduledTaskPrincipal -UserId "NT AUTHORITY\SYSTEM" -RunLevel Highest -LogonType ServiceAccount
$settings = New-ScheduledTaskSettingsSet `
    -StartWhenAvailable `
    -ExecutionTimeLimit (New-TimeSpan -Minutes 5) `
    -MultipleInstances IgnoreNew

$action = New-ScheduledTaskAction `
    -Execute "powershell.exe" `
    -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$scriptPath`"" `
    -WorkingDirectory $RepoRoot

$trigger = New-ScheduledTaskTrigger -Daily -At $TriggerTime

Register-ScheduledTask `
    -TaskName $taskName `
    -Principal $principal `
    -Settings $settings `
    -Action $action `
    -Trigger $trigger `
    -Force | Out-Null

Write-Host "Success! Task '$taskName' registered."
Write-Host ""
Write-Host "Task details:"
Write-Host "  Script: $scriptPath"
Write-Host "  Runs as: NT AUTHORITY\SYSTEM (highest privileges, no logon required)"
Write-Host "  Trigger: Daily at $TriggerTime"
Write-Host "  Log: $RepoRoot\logs\tailscale-watchdog.log"
Write-Host ""
Write-Host "To run it now instead of waiting for tonight: Start-ScheduledTask -TaskName '$taskName'"
