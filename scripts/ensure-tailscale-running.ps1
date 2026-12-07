<#
.SYNOPSIS
Checks Tailscale's backend state and restarts the Tailscale service if it isn't healthy.

.DESCRIPTION
Tailscale's Windows service can report "Running" (service status) while the tailscaled
backend itself is stuck in a bad state (seen in production as "NoState" / "Tailscale is
starting. Please wait." - MobileUI.Api then falls back to 0.0.0.0 and the Android app loses
its Tailscale route). Checks `tailscale status --json` BackendState rather than the Windows
service status, and restarts the service only when the backend itself isn't Running.

Intended to run unattended (e.g. as a nightly Scheduled Task) - see
install-tailscale-watchdog-task.ps1. Logs every run, success or no-op, to LogPath.

.PARAMETER LogPath
Where to append the check/restart log. Defaults to logs\tailscale-watchdog.log under the repo root.
#>

param(
    [string]$LogPath = (Join-Path (Split-Path -Parent $PSScriptRoot) "logs\tailscale-watchdog.log")
)

$ErrorActionPreference = "Stop"

function Write-Log([string]$Message) {
    $line = "$([DateTimeOffset]::UtcNow.ToString('o')) $Message"
    Write-Host $line
    $logDir = Split-Path -Parent $LogPath
    if (-not (Test-Path $logDir)) {
        New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    }
    Add-Content -Path $LogPath -Value $line
}

function Get-TailscaleBackendState {
    try {
        $statusJson = & tailscale status --json 2>$null
        if ($LASTEXITCODE -ne 0 -or -not $statusJson) {
            return "Unreachable"
        }
        $status = $statusJson | ConvertFrom-Json
        return $status.BackendState
    }
    catch {
        return "Unreachable"
    }
}

$backendState = Get-TailscaleBackendState
Write-Log "Checked Tailscale backend state: $backendState"

if ($backendState -eq "Running") {
    Write-Log "Tailscale is healthy. No action taken."
    exit 0
}

Write-Log "Tailscale backend not Running (state: $backendState). Restarting Tailscale service..."

try {
    Restart-Service -Name "Tailscale" -Force -ErrorAction Stop
}
catch {
    Write-Log "FATAL: failed to restart Tailscale service: $($_.Exception.Message)"
    exit 1
}

# Give tailscaled a moment to come back up and re-establish its backend state.
Start-Sleep -Seconds 10
$backendStateAfterRestart = Get-TailscaleBackendState
Write-Log "Tailscale service restarted. Backend state now: $backendStateAfterRestart"

if ($backendStateAfterRestart -ne "Running") {
    Write-Log "WARNING: Tailscale still not Running after restart. May need a longer settle time or manual intervention."
    exit 1
}

exit 0
