<#
  Sets up the nightly FilesScrubber scan in Task Scheduler.
    - starts at midnight (change with -At 23:30 etc.)
    - wakes the PC if it's asleep
    - stops at 5 AM (the script stops itself and saves what it found; the task has a hard limit too)
    - if the PC was off at midnight, it runs as soon as it's back on
  Run again with -Remove to take it out.
#>
param([string]$At = '00:00', [switch]$Remove, [string]$ForUser)

$TaskName = 'FilesScrubber Nightly Scan'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $ForUser) { $ForUser = "$env:USERDOMAIN\$env:USERNAME" }
if (-not $isAdmin) {
    $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-At', $At, '-ForUser', "`"$ForUser`"")
    if ($Remove) { $a += '-Remove' }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $a
    exit
}

if ($Remove) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    Write-Host 'Nightly scan removed.' -ForegroundColor Green
    Read-Host 'Press Enter to close'; exit
}

$script = Join-Path $PSScriptRoot 'FilesScrubber.ps1'
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$script`" -Scheduled" -WorkingDirectory $PSScriptRoot
$trigger = New-ScheduledTaskTrigger -Daily -At $At
$settings = New-ScheduledTaskSettingsSet -WakeToRun -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Hours 5 -Minutes 20) -MultipleInstances IgnoreNew -Priority 7
# S4U = runs even when you're signed out, no password stored. Highest = can read system areas + program usage history.
$principal = New-ScheduledTaskPrincipal -UserId $ForUser -LogonType S4U -RunLevel Highest

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -Principal $principal `
    -Description 'Scans drives nightly, finds what is eating disk space, and writes a report. Stops by 5 AM.' -Force | Out-Null

Write-Host ''
Write-Host "  Done! FilesScrubber will scan every night at $At and stop by 5 AM." -ForegroundColor Green
Write-Host "  Reports go to: $(Join-Path $PSScriptRoot 'Reports')"
Write-Host "  See the latest one any time with Open-Report.bat."
Write-Host ''
Read-Host 'Press Enter to close'
