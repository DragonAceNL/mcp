# Registers a scheduled task that runs the HardwareMonitor in --monitor mode as
# SYSTEM (so the LibreHardwareMonitor Ring0 driver can read CPU/Super-I/O sensors),
# starting at boot. It writes %ProgramData%\DragonHW\sensors.json every few seconds,
# which the non-elevated hardwaremonitor MCP server reads.
#
# Run this once from an ELEVATED PowerShell:
#   .\install-task.ps1
#
# Remove with:  Unregister-ScheduledTask -TaskName HardwareMonitor -Confirm:$false

[CmdletBinding()]
param(
    [int]$IntervalSeconds = 3,
    [string]$TaskName = 'HardwareMonitor'
)

$ErrorActionPreference = 'Stop'

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
        ).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'This script must be run from an elevated (Administrator) PowerShell.'
}

$dll = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows\HardwareMonitor.Mcp.dll'
if (-not (Test-Path $dll)) {
    throw "Build output not found: $dll`nBuild first: dotnet build -c Release $PSScriptRoot"
}

$dotnet = (Get-Command dotnet).Source
$arguments = "`"$dll`" --monitor --interval $IntervalSeconds"

$action    = New-ScheduledTaskAction -Execute $dotnet -Argument $arguments
$trigger   = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -StartWhenAvailable -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) `
    -ExecutionTimeLimit ([TimeSpan]::Zero)

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings -Force | Out-Null

Start-ScheduledTask -TaskName $TaskName
Write-Host "Registered and started scheduled task '$TaskName' (interval ${IntervalSeconds}s)." -ForegroundColor Green
Write-Host "Snapshot: $env:ProgramData\DragonHW\sensors.json"
