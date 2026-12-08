<#
  Sets up the nightly Dumpé scan in Task Scheduler.
    - starts at midnight (change with -At 23:30 etc.)
    - wakes the PC if it's asleep
    - stops at 5 AM (the script stops itself and saves what it found; the task has a hard limit too)
    - if the PC was off at midnight, it runs as soon as it's back on
  Run again with -Remove to take it out.
#>
param([string]$At = '00:00', [switch]$Remove, [string]$ForUser, [switch]$NotificationsOnly)

$TaskName = 'Dumpe Nightly Scan'
$NotificationTask = 'Dumpe Nightly Notification'
$OldTasks = 'FilesScrubber Nightly Scan', 'FilesScrubber Nightly Notification'   # the app's old name
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $ForUser) { $ForUser = "$env:USERDOMAIN\$env:USERNAME" }
if (-not $isAdmin) {
    $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-At', $At, '-ForUser', "`"$ForUser`"")
    if ($Remove) { $a += '-Remove' }
    if ($NotificationsOnly) { $a += '-NotificationsOnly' }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $a
    exit
}

foreach ($old in $OldTasks) { Unregister-ScheduledTask -TaskName $old -Confirm:$false -ErrorAction SilentlyContinue }

if ($Remove) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $NotificationTask -Confirm:$false -ErrorAction SilentlyContinue
    Write-Host 'Nightly scan removed.' -ForegroundColor Green
    Read-Host 'Press Enter to close'; exit
}

$script = Join-Path $PSScriptRoot 'Dumpe.ps1'
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$script`" -Scheduled" -WorkingDirectory $PSScriptRoot
$trigger = New-ScheduledTaskTrigger -Daily -At $At
$settings = New-ScheduledTaskSettingsSet -WakeToRun -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit (New-TimeSpan -Hours 5 -Minutes 20) -MultipleInstances IgnoreNew -Priority 7
# S4U = runs even when you're signed out, no password stored. Highest = can read system areas + program usage history.
$principal = New-ScheduledTaskPrincipal -UserId $ForUser -LogonType S4U -RunLevel Highest

# S4U has no desktop. The companion runs on demand in the signed-in user's session.
$notifyAction = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$script`" -NotifyOnly" -WorkingDirectory $PSScriptRoot
$notifyPrincipal = New-ScheduledTaskPrincipal -UserId $ForUser -LogonType Interactive
$notifySettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName $NotificationTask -Action $notifyAction -Settings $notifySettings -Principal $notifyPrincipal `
    -Description 'Shows the finished report notification when signed in.' -Force -ErrorAction Stop | Out-Null

if ($NotificationsOnly) {
    Write-Host 'Nightly notifications are on.' -ForegroundColor Green
    Read-Host 'Press Enter to close'; exit
}

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings -Principal $principal `
    -Description 'Scans drives nightly, finds what is eating disk space, and writes a report. Stops by 5 AM.' -Force | Out-Null

Write-Host ''
Write-Host "  Done. Dumpé digs every night at $At and stops by 5 AM." -ForegroundColor Green
Write-Host "  Reports go to: $(Join-Path $PSScriptRoot 'Reports')"
Write-Host "  Open Dumpé to see the report."
Write-Host ''
Read-Host 'Press Enter to close'
