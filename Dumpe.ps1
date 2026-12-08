<#
  Dumpé - nightly disk space detective.
  Scans your drives, figures out what is eating space (and what changed since last time),
  then writes an HTML report. Open it with Open-Report.bat to act on what it found.

  Run by the scheduled task at midnight; stops itself at 5 AM (config.json: stopHour)
  and still writes a report with whatever it got through.
#>
[CmdletBinding()]
param(
    [string[]]$Drives,
    [switch]$Open,        # open the report when finished
    [switch]$Scheduled,
    [switch]$NotifyOnly
)

$ErrorActionPreference = 'Continue'
$Root = $PSScriptRoot
$started = Get-Date
try { [Diagnostics.Process]::GetCurrentProcess().PriorityClass = 'BelowNormal' } catch {}

function Format-ToastBytes([double]$bytes) {
    if ($bytes -ge 1TB) { return '{0:0.00} TB' -f ($bytes / 1TB) }
    if ($bytes -ge 100GB) { return '{0:0} GB' -f ($bytes / 1GB) }
    if ($bytes -ge 1GB) { return '{0:0.0} GB' -f ($bytes / 1GB) }
    return '{0:0} MB' -f ($bytes / 1MB)
}

function Test-DesktopSession {
    [Environment]::UserInteractive -and [Diagnostics.Process]::GetCurrentProcess().SessionId -gt 0
}

function Show-ReportToast([string]$statusPath) {
    try {
        if (-not (Test-DesktopSession)) { return }
        $culture = [Globalization.CultureInfo]::InvariantCulture
        $worst = ''
        $lowestFree = 2
        $lines = @(foreach ($line in (Get-Content -LiteralPath $statusPath -ErrorAction Stop)) {
            if ($line -notmatch '^drive=([A-Z]:)\|(-?\d+)\|(\d+)\|(-?\d+)$') { continue }
            $drive = $Matches[1]
            $free = [double]::Parse($Matches[2], $culture)
            $size = [double]::Parse($Matches[3], $culture)
            $change = [double]::Parse($Matches[4], $culture)
            if ($size -gt 0 -and ($free / $size) -lt $lowestFree) {
                $lowestFree = $free / $size
                $worst = $drive
            }
            # only what changed, like the report's banner
            if ([Math]::Abs($change) -ge 1GB) {
                $direction = if ($change -lt 0) { 'lost' } else { 'gained' }
                "$drive $direction $(Format-ToastBytes ([Math]::Abs($change)))"
            }
        })
        if (-not $worst) { return }
        if (-not $lines.Count) { $lines = @('No drive lost more than 1 GB since the last scan.') }
        $title = "Report's ready"
        if ($lowestFree -lt 0.05) { $title += ". $worst is almost full" }
        $safeTitle = [Security.SecurityElement]::Escape($title)
        $safeBody = [Security.SecurityElement]::Escape(($lines -join "`n"))
        $icon = Join-Path $Root 'lib\dumpe\dumpe-256.png'
        $image = if (Test-Path -LiteralPath $icon -PathType Leaf) {
            $uri = [Security.SecurityElement]::Escape(([uri]$icon).AbsoluteUri)
            "<image placement='appLogoOverride' src='$uri'/>"
        } else { '' }
        $manager = [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime]
        $xml = [Windows.Data.Xml.Dom.XmlDocument, Windows.Data.Xml.Dom.XmlDocument, ContentType = WindowsRuntime]::new()
        $xml.LoadXml("<toast activationType='protocol' launch='meditech-dumpe:'><visual><binding template='ToastGeneric'>$image<text>$safeTitle</text><text>$safeBody</text></binding></visual></toast>")
        $toast = [Windows.UI.Notifications.ToastNotification, Windows.UI.Notifications, ContentType = WindowsRuntime]::new($xml)
        $manager::CreateToastNotifier('Meditech.Dumpe').Show($toast)
    } catch {
        # A missing shortcut or desktop must never fail the scan.
    }
}


# ---------------- config ----------------
$cfg = Get-Content -LiteralPath (Join-Path $Root 'config.json') -Raw | ConvertFrom-Json
$OutDir = if ($cfg.reportFolder) { [Environment]::ExpandEnvironmentVariables($cfg.reportFolder) } else { Join-Path $Root 'Reports' }
if ($NotifyOnly) {
    Show-ReportToast (Join-Path $OutDir 'status.txt')
    return
}
$HistDir = Join-Path $OutDir 'history'
$LogDir = Join-Path $OutDir 'logs'
foreach ($d in $OutDir, $HistDir, $LogDir) { if (-not (Test-Path -LiteralPath $d)) { New-Item -ItemType Directory -Path $d -Force | Out-Null } }
$stamp = $started.ToString('yyyy-MM-dd_HHmm')
$LogFile = Join-Path $LogDir "scan_$stamp.log"
$LockFile = Join-Path $OutDir 'scan.lock'
Set-Content -LiteralPath $LockFile -Value $PID

function Log([string]$m) {
    $line = '{0:HH:mm:ss}  {1}' -f (Get-Date), $m
    Write-Host $line
    Add-Content -LiteralPath $LogFile -Value $line -Encoding UTF8
}

# Deadline: next stopHour (5 AM), but never more than maxHours from now.
$stopAt = $started.Date.AddHours([double]$cfg.stopHour)
if ($started -ge $stopAt) { $stopAt = $stopAt.AddDays(1) }
$maxEnd = $started.AddHours([double]$cfg.maxHours)
if ($maxEnd -lt $stopAt) { $stopAt = $maxEnd }
$scanDeadline = $stopAt.AddMinutes(-4)   # leave time to write the report
function TimeLeft { (Get-Date) -lt $scanDeadline }

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Log "Dumpé started. Admin=$isAdmin. Will stop by $($stopAt.ToString('ddd HH:mm'))."

Add-Type -TypeDefinition (Get-Content -LiteralPath (Join-Path $Root 'lib\Scanner.cs') -Raw) -Language CSharp

$MB = 1MB
$keepMin = [long]$cfg.minFolderMB * $MB
$epoch = [DateTime]'1970-01-01'
function ToUnix([datetime]$d) { if (-not $d) { return 0 }; [long]($d.ToUniversalTime() - $epoch).TotalSeconds }
$recentSince = ToUnix ($started.AddDays(-[double]$cfg.recentDays))

# ---------------- drives ----------------
$disks = @(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | Where-Object { $_.Size -gt 0 })
if ($Drives) { $want = $Drives | ForEach-Object { $_.TrimEnd(':\').ToUpper() + ':' } }
elseif ($cfg.drives -and $cfg.drives -ne 'auto') { $want = @($cfg.drives) | ForEach-Object { $_.TrimEnd(':\').ToUpper() + ':' } }
else { $want = $disks.DeviceID }
$disks = @($disks | Where-Object { $want -contains $_.DeviceID } | Sort-Object { $_.FreeSpace / $_.Size })   # fullest first
Log ("Drives (fullest first): " + (($disks | ForEach-Object { '{0} {1:N1}GB free' -f $_.DeviceID, ($_.FreeSpace / 1GB) }) -join ', '))

$exclude = @($cfg.excludePaths | Where-Object { $_ } | ForEach-Object { [Environment]::ExpandEnvironmentVariables($_).TrimEnd('\') })

# free-space history (one line per drive per run)
$driveCsv = Join-Path $HistDir 'drives.csv'
if (-not (Test-Path -LiteralPath $driveCsv)) { 'time,drive,size,free' | Set-Content -LiteralPath $driveCsv -Encoding UTF8 }
foreach ($d in (Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | Where-Object { $_.Size -gt 0 })) {
    '{0},{1},{2},{3}' -f $started.ToString('s'), $d.DeviceID, $d.Size, $d.FreeSpace | Add-Content -LiteralPath $driveCsv -Encoding UTF8
}

$driveResults = New-Object System.Collections.ArrayList
$rawJson = @{}          # placeholder -> raw JSON (trees / file lists built in C#)
$flatAll = New-Object 'System.Collections.Generic.Dictionary[string,long]' ([StringComparer]::OrdinalIgnoreCase)
$growth = New-Object System.Collections.ArrayList

function Get-Snapshot([string]$drive, [datetime]$olderThan) {
    $dir = Join-Path $HistDir ($drive.TrimEnd(':'))
    if (-not (Test-Path -LiteralPath $dir)) { return $null }
    Get-ChildItem -LiteralPath $dir -Filter '*.tsv' | Where-Object { $_.LastWriteTime -lt $olderThan } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
}

function Scan-Drive($disk) {
    $letter = $disk.DeviceID
    $s = New-Object FilesScrubber.Scanner
    $s.Deadline = $scanDeadline
    $s.KeepMin = $keepMin
    $s.TopN = [int]$cfg.bigFilesToList
    $s.RecentSince = $recentSince
    if ($cfg.mapFileMB) { $s.MapFileMin = [long]$cfg.mapFileMB * 1MB }
    foreach ($x in $exclude) { [void]$s.Skip.Add($x) }
    Log "Scanning $letter ..."
    $t0 = Get-Date
    $tree = $s.Scan("$letter\")
    $secs = [int]((Get-Date) - $t0).TotalSeconds
    $used = [long]$disk.Size - [long]$disk.FreeSpace
    Log ("  {0}: {1:N1} GB in {2:N0} files, {3}s{4}. Access denied on {5} folders." -f $letter, ($tree.Size / 1GB), $s.TotalFiles, $secs, ($(if ($s.TimedOut) { ' (STOPPED - out of time)' } else { '' })), $s.DeniedDirs)

    $key = "__TREE_$($letter.TrimEnd(':'))__"
    $rawJson[$key] = [FilesScrubber.Scanner]::TreeJson($tree)
    $rawJson["__BIG_$($letter.TrimEnd(':'))__"] = [FilesScrubber.Scanner]::FilesJson($s.Big)
    $rawJson["__RECENT_$($letter.TrimEnd(':'))__"] = [FilesScrubber.Scanner]::FilesJson($s.Recent)

    $flat = [FilesScrubber.Scanner]::Flatten($tree, 8, $keepMin)
    foreach ($kv in $flat.GetEnumerator()) { $flatAll[$kv.Key] = $kv.Value }

    # growth vs. previous scans (only compare complete scans)
    $changes = @{}
    if (-not $s.TimedOut) {
        foreach ($p in @(@{k = 'last'; t = $started }, @{k = 'week'; t = $started.AddDays(-6) }, @{k = 'month'; t = $started.AddDays(-27) })) {
            $snap = Get-Snapshot $letter $p.t
            if ($snap) {
                $prev = [FilesScrubber.Scanner]::LoadTsv($snap.FullName)
                $diff = [FilesScrubber.Scanner]::Diff($flat, $prev, 50MB, $keepMin)
                $changes[$p.k] = @{
                    since = $snap.LastWriteTime.ToString('s')
                    items = @($diff | ForEach-Object { @{ p = $_.Path; b = $_.Before; a = $_.After; c = $_.Change; leaf = $_.Leaf; isNew = $_.IsNew } })
                }
            }
        }
        $snapDir = Join-Path $HistDir ($letter.TrimEnd(':'))
        if (-not (Test-Path -LiteralPath $snapDir)) { New-Item -ItemType Directory -Path $snapDir | Out-Null }
        [FilesScrubber.Scanner]::SaveTsv($flat, (Join-Path $snapDir "$stamp.tsv"))
        Get-ChildItem -LiteralPath $snapDir -Filter '*.tsv' | Sort-Object LastWriteTime -Descending | Select-Object -Skip 120 | Remove-Item -Force
    }

    [void]$driveResults.Add([ordered]@{
            letter     = $letter
            label      = $disk.VolumeName
            size       = [long]$disk.Size
            free       = [long]$disk.FreeSpace
            used       = $used
            scanned    = $tree.Size
            files      = $s.TotalFiles
            folders    = $s.TotalDirs
            cloudOnly  = $s.CloudOnlyBytes
            cloudFiles = $s.CloudOnlyFiles
            denied     = $s.DeniedDirs
            deniedList = @($s.DeniedSamples | Select-Object -First 40)
            seconds    = $secs
            scannedAt  = (Get-Date).ToString('s')
            partial    = $s.TimedOut
            stoppedAt  = $(if ($s.TimedOut) { $s.Current } else { '' })
            types      = @($s.TopExt(40) | ForEach-Object { @{ e = $_.Ext; b = $_.Bytes; n = $_.Count } })
            changes    = $changes
            tree       = $key
            big        = "__BIG_$($letter.TrimEnd(':'))__"
            recent     = "__RECENT_$($letter.TrimEnd(':'))__"
        })
}

function Measure-Path([string]$p) {
    $m = New-Object FilesScrubber.Scanner
    $m.Collect = $false
    $m.Deadline = $scanDeadline
    if (Test-Path -LiteralPath $p -PathType Leaf) {
        $f = Get-Item -LiteralPath $p -Force
        return @{ s = [long]$f.Length; f = 1; o = (ToUnix $f.LastWriteTime); m = (ToUnix $f.LastWriteTime) }
    }
    $n = $m.Measure($p)
    @{ s = $n.Size; f = $n.Files; o = $n.Oldest; m = $n.Newest }
}

# ---------------- temp folders & caches ----------------
function Get-TempAndCaches {
    $L = $env:LOCALAPPDATA; $A = $env:APPDATA; $U = $env:USERPROFILE; $W = $env:windir; $PD = $env:ProgramData
    $defs = @(
        @('Temp', 'Your Temp folder', "$env:TEMP", 'Scratch files from installers and apps. Anything more than a day old is safe to delete.', 'clean'),
        @('Temp', 'Windows Temp', "$W\Temp", 'System scratch files. Safe to clean when older than a day.', 'clean'),
        @('Windows', 'Windows Update downloads', "$W\SoftwareDistribution\Download", 'Installers for updates that are already applied.', 'clean'),
        @('Windows', 'Delivery Optimization cache', "$W\ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache", 'Update pieces shared with other PCs. Clear with Disk Cleanup.', 'tool:cleanmgr'),
        @('Windows', 'Old Windows install (Windows.old)', "$env:SystemDrive\Windows.old", 'Your previous Windows version, kept for rollback. Remove with Disk Cleanup > Clean up system files.', 'tool:cleanmgr'),
        @('Windows', 'Upgrade leftovers ($WINDOWS.~BT)', "$env:SystemDrive\`$WINDOWS.~BT", 'Leftovers from a Windows upgrade. Remove with Disk Cleanup.', 'tool:cleanmgr'),
        @('Windows', 'Component store (WinSxS)', "$W\WinSxS", 'Windows components. Shown bigger than it is (hard links). Never delete by hand. Run the component cleanup.', 'tool:dism'),
        @('Windows', 'Installer cache', "$W\Installer", 'Needed to repair or uninstall programs. Do not delete by hand.', 'info'),
        @('Windows', 'Driver store', "$W\System32\DriverStore\FileRepository", 'Every driver version ever installed (GPU drivers pile up). Disk Cleanup can remove old ones.', 'tool:cleanmgr'),
        @('Crash', 'App crash dumps', "$L\CrashDumps", 'Memory dumps from crashed apps. Safe to delete.', 'clean'),
        @('Crash', 'Windows error reports', "$PD\Microsoft\Windows\WER", 'Error reports waiting to be sent. Safe to delete.', 'clean'),
        @('Crash', 'System crash dumps', "$W\Minidump", 'Blue-screen dumps. Safe to delete.', 'clean'),
        @('Crash', 'Kernel reports', "$W\LiveKernelReports", 'Driver hang dumps, can be gigabytes. Safe to delete.', 'clean'),
        @('Crash', 'Full memory dump', "$W\MEMORY.DMP", 'Full crash dump, often as large as your RAM. Safe to delete.', 'delete'),
        @('Windows', 'Thumbnail & icon cache', "$L\Microsoft\Windows\Explorer", 'Rebuilt automatically. Clear with Disk Cleanup.', 'tool:cleanmgr'),
        @('Review', 'Downloads', "$U\Downloads", 'Everything you ever downloaded. Installers and zips are usually not needed after use.', 'review'),
        @('Adobe', 'Adobe media cache', "$A\Adobe\Common\Media Cache Files", 'Premiere/AE/Audition conformed audio and previews. Safe to delete; rebuilt as needed.', 'clean'),
        @('Adobe', 'Adobe media cache DB', "$A\Adobe\Common\Media Cache", 'Media cache database. Safe to clean.', 'clean'),
        @('Adobe', 'Adobe peak files', "$A\Adobe\Common\Peak Files", 'Audio waveform cache. Safe to delete.', 'clean'),
        @('Adobe', 'Adobe temp', "$env:TEMP\Adobe", 'Adobe scratch files (After Effects disk cache can live here).', 'clean'),
        @('Adobe', 'Adobe Camera Raw cache', "$L\Adobe\CameraRaw\Cache", 'Camera Raw preview cache. Safe to clean.', 'clean'),
        @('Adobe', 'Creative Cloud installers', "$PD\Adobe\Setup", 'Install packages kept by Creative Cloud.', 'review'),
        @('GPU', 'NVIDIA shader cache', "$L\NVIDIA\DXCache", 'Compiled shaders. Rebuilt automatically.', 'clean'),
        @('GPU', 'NVIDIA GL cache', "$L\NVIDIA\GLCache", 'Compiled shaders. Rebuilt automatically.', 'clean'),
        @('GPU', 'NVIDIA installer downloads', "$PD\NVIDIA Corporation\Downloader", 'Old driver installers. Safe to delete.', 'clean'),
        @('GPU', 'AMD shader cache', "$L\AMD\DxCache", 'Compiled shaders. Rebuilt automatically.', 'clean'),
        @('GPU', 'AMD installer leftovers', "$env:SystemDrive\AMD", 'Extracted AMD driver installers. Safe to delete.', 'recycle'),
        @('GPU', 'DirectX shader cache', "$L\D3DSCache", 'Compiled shaders. Rebuilt automatically.', 'clean'),
        @('Dev', 'npm cache', "$L\npm-cache", 'Node package downloads. Re-downloaded when needed.', 'clean'),
        @('Dev', 'pip cache', "$L\pip\cache", 'Python package downloads. Re-downloaded when needed.', 'clean'),
        @('Dev', 'Yarn cache', "$L\Yarn\Cache", 'Yarn package downloads.', 'clean'),
        @('Dev', 'NuGet packages', "$U\.nuget\packages", '.NET packages. Re-downloaded when needed.', 'clean'),
        @('Dev', 'Gradle caches', "$U\.gradle\caches", 'Java/Android build cache.', 'clean'),
        @('Dev', 'Hugging Face models', "$U\.cache\huggingface", 'Downloaded AI models. Often huge.', 'review'),
        @('Dev', 'Ollama models', "$U\.ollama\models", 'Local AI models. Often huge.', 'review'),
        @('Dev', 'Docker data', "$L\Docker", 'Docker images/containers in a virtual disk. Use "docker system prune" then compact the disk.', 'info'),
        @('Dev', 'VS Code cached extensions', "$A\Code\CachedExtensionVSIXs", 'Old extension downloads. Safe to delete.', 'clean'),
        @('Dev', 'VS Code cache', "$A\Code\Cache", 'Editor cache. Safe to clean.', 'clean'),
        @('Games', 'Steam shader cache', "${env:ProgramFiles(x86)}\Steam\steamapps\shadercache", 'Compiled shaders. Rebuilt automatically.', 'clean'),
        @('Games', 'Unreal derived data cache', "$L\UnrealEngine\Common\DerivedDataCache", 'Unreal Engine cache. Safe to delete; rebuilt on open.', 'clean'),
        @('Apps', 'Discord cache', "$A\discord\Cache", 'Chat media cache.', 'clean'),
        @('Apps', 'Slack cache', "$A\Slack\Cache", 'Chat media cache.', 'clean'),
        @('Apps', 'Teams cache', "$L\Packages\MSTeams_8wekyb3d8bbwe\LocalCache", 'Teams cache.', 'review'),
        @('Apps', 'Spotify cache', "$L\Spotify\Storage", 'Offline/streaming music cache.', 'clean'),
        @('Apps', 'iPhone/iPad backups', "$A\Apple Computer\MobileSync\Backup", 'Full phone backups. Each can be tens of GB.', 'review'),
        @('Apps', 'iPhone backups (Store iTunes)', "$U\Apple\MobileSync\Backup", 'Full phone backups. Each can be tens of GB.', 'review')
    )
    $globs = @(
        @('Browser', 'Chrome cache', "$L\Google\Chrome\User Data\*\Cache"),
        @('Browser', 'Chrome code cache', "$L\Google\Chrome\User Data\*\Code Cache"),
        @('Browser', 'Edge cache', "$L\Microsoft\Edge\User Data\*\Cache"),
        @('Browser', 'Edge code cache', "$L\Microsoft\Edge\User Data\*\Code Cache"),
        @('Browser', 'Brave cache', "$L\BraveSoftware\Brave-Browser\User Data\*\Cache"),
        @('Browser', 'Opera cache', "$L\Opera Software\*\Cache"),
        @('Browser', 'Firefox cache', "$L\Mozilla\Firefox\Profiles\*\cache2"),
        @('Adobe', 'After Effects disk cache', "$L\Adobe\After Effects\*\Disk Cache*"),
        @('Games', 'Unreal project caches', "$L\UnrealEngine\*\DerivedDataCache"),
        @('Dev', 'WSL Linux disk', "$L\Packages\*Canonical*\LocalState"),
        @('Dev', 'WSL Linux disk', "$L\wsl\*")
    )
    foreach ($g in $globs) {
        $hits = @(Resolve-Path -Path $g[2] -ErrorAction SilentlyContinue)
        foreach ($h in $hits) {
            $why = switch -Wildcard ($g[1]) { '*cache*' { 'Browser/app cache. Safe to clean (you stay logged in).' } 'WSL*' { 'Linux (WSL) virtual disk. Grows but never shrinks on its own. Compact it with "wsl --manage <distro> --set-sparse true" or diskpart.' } default { 'Cache. Safe to clean.' } }
            $act = if ($g[1] -like 'WSL*') { 'info' } else { 'clean' }
            $defs += , @($g[0], $g[1], $h.ProviderPath, $why, $act)
        }
    }
    # Dropbox cache
    $dbInfo = Join-Path $L 'Dropbox\info.json'
    if (Test-Path -LiteralPath $dbInfo) {
        try {
            $j = Get-Content -LiteralPath $dbInfo -Raw | ConvertFrom-Json
            foreach ($acct in $j.PSObject.Properties) {
                if ($acct.Value.path) { $defs += , @('Cloud', "Dropbox cache ($($acct.Name))", (Join-Path $acct.Value.path '.dropbox.cache'), 'Dropbox keeps deleted/old versions here for a few days. Safe to clean.', 'clean') }
            }
        } catch {}
    }
    # Big system files at each drive root
    foreach ($d in $disks) {
        $r = $d.DeviceID
        $defs += , @('Recycle', "Recycle Bin $r", "$r\`$Recycle.Bin", 'Deleted files still use space until the bin is emptied.', 'emptybin')
        $defs += , @('System', "Page file $r", "$r\pagefile.sys", 'Virtual memory. You can move it to a roomier drive: System > About > Advanced system settings > Performance > Virtual memory.', 'info')
        $defs += , @('System', "Hibernation file $r", "$r\hiberfil.sys", 'Lets the PC hibernate; about 40% of your RAM. Turn off hibernation to remove it.', 'tool:hibernate')
        $defs += , @('System', "Swap file $r", "$r\swapfile.sys", 'Used by Store apps. Managed by Windows.', 'info')
    }

    $out = New-Object System.Collections.ArrayList
    foreach ($e in $defs) {
        if (-not (TimeLeft)) { break }
        $p = $e[2]
        if (-not $p -or -not (Test-Path -LiteralPath $p -ErrorAction SilentlyContinue)) { continue }
        $m = Measure-Path $p
        if ($m.s -le 0 -and $e[4] -ne 'emptybin') { continue }
        [void]$out.Add([ordered]@{ cat = $e[0]; name = $e[1]; path = $p; size = $m.s; files = $m.f; oldest = $m.o; newest = $m.m; why = $e[3]; action = $e[4] })
    }
    # shadow copies / restore points (admin only)
    if ($isAdmin) {
        try {
            $vss = vssadmin list shadowstorage 2>$null | Out-String
            $blocks = $vss -split '(?=Shadow Copy Storage association)'
            foreach ($b in $blocks) {
                if ($b -match 'For volume: \((\w:)\)' ) {
                    $vol = $matches[1]
                    if ($b -match 'Used Shadow Copy Storage space: ([\d.,]+ \w+)') {
                        $txt = $matches[1]
                        $num = [double]($txt -replace '[^\d.]', ''); $unit = ($txt -split ' ')[1]
                        $mult = @{ B = 1; KB = 1KB; MB = 1MB; GB = 1GB; TB = 1TB }[$unit]
                        [void]$out.Add([ordered]@{ cat = 'System'; name = "Restore points / shadow copies $vol"; path = "$vol\System Volume Information"; size = [long]($num * $mult); files = 0; oldest = 0; newest = 0; why = 'System Restore snapshots. Limit or delete them in System Protection settings.'; action = 'tool:restore' })
                    }
                }
            }
        } catch {}
    }
    $out
}

# ---------------- programs ----------------
function Get-Programs {
    $rot = {
        param([string]$s)
        $c = $s.ToCharArray()
        for ($i = 0; $i -lt $c.Length; $i++) {
            $x = [int]$c[$i]
            if ($x -ge 65 -and $x -le 90) { $c[$i] = [char](65 + ($x - 65 + 13) % 26) }
            elseif ($x -ge 97 -and $x -le 122) { $c[$i] = [char](97 + ($x - 97 + 13) % 26) }
        }
        -join $c
    }
    $known = @{
        '{6D809377-6AF0-444B-8957-A3773F02200E}' = $env:ProgramFiles
        '{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}' = ${env:ProgramFiles(x86)}
        '{F38BF404-1D43-42F2-9305-67DE0B28FC23}' = $env:windir
        '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}' = "$env:windir\System32"
        '{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}' = "$env:windir\SysWOW64"
        '{0139D44E-6AFE-49F2-8690-3DAFCAE6FFB8}' = "$env:ProgramData\Microsoft\Windows\Start Menu\Programs"
        '{A77F5D77-2E2B-44C3-A6A2-ABA601054A51}' = "$env:APPDATA\Microsoft\Windows\Start Menu\Programs"
        '{9E3995AB-1F9C-4F13-B827-48B24B6C7174}' = "$env:APPDATA\Microsoft\Internet Explorer\Quick Launch\User Pinned"
    }
    $byPath = @{}; $byName = @{}
    function Note([string]$path, [datetime]$t, [string]$src) {
        if (-not $path) { return }
        $k = $path.ToLower()
        if (-not $byPath.ContainsKey($k) -or $byPath[$k].t -lt $t) { $byPath[$k] = @{ t = $t; src = $src } }
        $n = [IO.Path]::GetFileName($path).ToLower()
        if (-not $byName.ContainsKey($n) -or $byName[$n].t -lt $t) { $byName[$n] = @{ t = $t; src = $src } }
    }
    # 1) UserAssist (programs you launched from Start / Explorer)
    $shell = New-Object -ComObject WScript.Shell
    $ua = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist'
    foreach ($g in (Get-ChildItem $ua -ErrorAction SilentlyContinue)) {
        $key = Get-Item -LiteralPath (Join-Path $g.PSPath 'Count') -ErrorAction SilentlyContinue
        if (-not $key) { continue }
        foreach ($vn in $key.GetValueNames()) {
            $data = $key.GetValue($vn)
            if (-not ($data -is [byte[]]) -or $data.Length -lt 68) { continue }
            $ft = [BitConverter]::ToInt64($data, 60)
            if ($ft -le 0) { continue }
            try { $t = [DateTime]::FromFileTime($ft) } catch { continue }
            $name = & $rot $vn
            foreach ($kg in $known.Keys) { if ($name.StartsWith($kg, 'OrdinalIgnoreCase')) { $name = $known[$kg] + $name.Substring($kg.Length) } }
            if ($name -like '*.lnk') {
                try { if (Test-Path -LiteralPath $name) { $tp = $shell.CreateShortcut($name).TargetPath; if ($tp) { Note $tp $t 'Start menu' } } } catch {}
            }
            elseif ($name -like '*.exe') { Note $name $t 'Start menu' }
        }
    }
    # 2) Prefetch (every program run; readable when the scan runs as admin)
    foreach ($pf in (Get-ChildItem "$env:windir\Prefetch\*.pf" -ErrorAction SilentlyContinue)) {
        $exe = ($pf.Name -replace '-[0-9A-F]{8}\.pf$', '').ToLower()
        if (-not $byName.ContainsKey($exe) -or $byName[$exe].t -lt $pf.LastWriteTime) { $byName[$exe] = @{ t = $pf.LastWriteTime; src = 'Prefetch' } }
    }
    $prefetchOk = [bool](Get-ChildItem "$env:windir\Prefetch\*.pf" -ErrorAction SilentlyContinue | Select-Object -First 1)

    # Steam games: map app id -> real install folder in whichever Steam library it lives in
    $steamDirs = @{}
    $steamPath = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if ($steamPath) {
        $libs = @($steamPath.Replace('/', '\'))
        $vdf = Join-Path $steamPath 'steamapps\libraryfolders.vdf'
        if (Test-Path -LiteralPath $vdf) { foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '"path"\s+"([^"]+)"')) { $libs += $m.Groups[1].Value.Replace('\\', '\') } }
        foreach ($lib in ($libs | Select-Object -Unique)) {
            foreach ($acf in (Get-ChildItem -LiteralPath (Join-Path $lib 'steamapps') -Filter 'appmanifest_*.acf' -ErrorAction SilentlyContinue)) {
                $txt = Get-Content -LiteralPath $acf.FullName -Raw
                if ($txt -match '"appid"\s+"(\d+)"' ) { $id = $matches[1]; if ($txt -match '"installdir"\s+"([^"]+)"') { $steamDirs[$id] = Join-Path $lib ('steamapps\common\' + $matches[1]) } }
            }
        }
    }

    $roots = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall', 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
    $seen = @{}
    $raw = New-Object System.Collections.ArrayList
    $skipExe = '^(unins|uninst|setup|install|crashpad|crashreport|errorreport|elevation|notification_helper|maintenancetool)'
    foreach ($r in $roots) {
        foreach ($k in (Get-ChildItem $r -ErrorAction SilentlyContinue)) {
            $p = Get-ItemProperty -LiteralPath $k.PSPath -ErrorAction SilentlyContinue
            if (-not $p.DisplayName -or $p.SystemComponent -eq 1 -or $p.ParentKeyName -or $p.ReleaseType -match 'Update|Hotfix') { continue }
            $dk = "$($p.DisplayName)|$($p.DisplayVersion)"
            if ($seen.ContainsKey($dk)) { continue }; $seen[$dk] = 1

            $cands = @()
            if ($k.PSChildName -match '^Steam App (\d+)$' -and $steamDirs.ContainsKey($matches[1])) { $cands += , @($steamDirs[$matches[1]], $true) }
            if ($p.InstallLocation) { $cands += , @($p.InstallLocation.Trim('"', ' '), $true) }
            if ($p.DisplayIcon) { $ic = ($p.DisplayIcon -split ',')[0].Trim('"', ' '); if ($ic -match '\.exe$') { try { $cands += , @([IO.Path]::GetDirectoryName($ic), $false) } catch {} } }
            if ($p.UninstallString -and $p.UninstallString -notmatch 'msiexec') {
                $u = $p.UninstallString
                if ($u -match '^"([^"]+)"') { $u = $matches[1] } elseif ($u -match '^(.+?\.exe)') { $u = $matches[1] }
                try { $cands += , @([IO.Path]::GetDirectoryName($u), $false) } catch {}
            }
            $dir = $null; $exact = $false
            foreach ($cc in $cands) {
                $c = $cc[0]
                if (-not $c) { continue }
                $c = $c.TrimEnd('\')
                if ($c -match '^[A-Za-z]:$' -or $c -match 'Package Cache|\\Windows(\\System32|\\SysWOW64|\\Installer)?$|\\Program Files( \(x86\))?$|\\ProgramData$|\\Common Files$') { continue }
                if ($c -match '\\(uninstall|uninst|_uninst)[^\\]*$') { $c = [IO.Path]::GetDirectoryName($c) }
                if (Test-Path -LiteralPath $c -PathType Container -ErrorAction SilentlyContinue) { $dir = $c; $exact = $cc[1]; break }
            }
            [void]$raw.Add(@{ p = $p; k = $k; dir = $dir; exact = $exact })
        }
    }
    # A folder guessed from an icon/uninstaller and shared by several programs is a launcher (Steam, Epic...), not the program itself.
    # Same goes for a vendor folder several programs claim (C:\Program Files\Adobe): look for the program's own subfolder.
    $shared = @{}
    foreach ($e in $raw) { if ($e.dir) { $shared[$e.dir.ToLower()] = 1 + [int]$shared[$e.dir.ToLower()] } }
    foreach ($e in $raw) {
        if (-not $e.dir -or $shared[$e.dir.ToLower()] -le 1) { continue }
        $name = ($e.p.DisplayName -replace '\s*\(.*?\)\s*', ' ').Trim()
        $sub = Get-ChildItem -LiteralPath $e.dir -Directory -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -eq $name -or $_.Name -eq ($name -replace '^Adobe ', '') -or $name.StartsWith($_.Name + ' ') -or $_.Name.StartsWith($name) } |
            Sort-Object { [math]::Abs($_.Name.Length - $name.Length) } | Select-Object -First 1
        $e.dir = if ($sub) { $sub.FullName } else { $null }
    }

    $list = New-Object System.Collections.ArrayList
    foreach ($e in $raw) {
        $p = $e.p; $k = $e.k; $dir = $e.dir
            $last = $null; $src = $null
            if ($dir) {
                $exes = @(Get-ChildItem -LiteralPath $dir -Filter *.exe -Recurse -Depth 2 -File -ErrorAction SilentlyContinue | Select-Object -First 300)
                foreach ($x in $exes) {
                    if ($x.Name -match $skipExe) { continue }
                    $h = $byPath[$x.FullName.ToLower()]
                    if (-not $h) { $h = $byName[$x.Name.ToLower()] }
                    if ($h -and (-not $last -or $h.t -gt $last)) { $last = $h.t; $src = $h.src }
                }
            }
            $size = 0L
            if ($dir) {
                if ($flatAll.ContainsKey($dir)) { $size = $flatAll[$dir] }
                elseif (TimeLeft) { $size = (Measure-Path $dir).s }
            }
            if ($size -le 0 -and $p.EstimatedSize) { $size = [long]$p.EstimatedSize * 1KB }

            $inst = $null
            if ($p.InstallDate -match '^(\d{4})(\d{2})(\d{2})$') { try { $inst = (Get-Date -Year $matches[1] -Month $matches[2] -Day $matches[3]).ToString('yyyy-MM-dd') } catch {} }
            if (-not $inst -and $dir) { try { $inst = (Get-Item -LiteralPath $dir -ErrorAction Stop).CreationTime.ToString('yyyy-MM-dd') } catch {} }

            [void]$list.Add([ordered]@{
                    id        = $list.Count
                    name      = $p.DisplayName
                    publisher = $p.Publisher
                    version   = $p.DisplayVersion
                    installed = $inst
                    installLocation = $p.InstallLocation
                    dir       = $dir
                    size      = $size
                    lastUsed  = $(if ($last) { $last.ToString('s') } else { $null })
                    source    = $src
                    uninstall = $p.UninstallString
                    key       = ($k.PSPath -replace '^Microsoft\.PowerShell\.Core\\Registry::', '')
                })
    }
    @{ items = $list; prefetch = $prefetchOk }
}

# ---------------- run ----------------
$progStarted = $false
$temps = @(); $programs = @{ items = @(); prefetch = $false }
for ($i = 0; $i -lt $disks.Count; $i++) {
    if (-not (TimeLeft)) { Log "Out of time - skipping $($disks[$i].DeviceID)"; continue }
    Scan-Drive $disks[$i]
    if (-not $progStarted -and (TimeLeft)) {
        # after the fullest drive, grab the quick stuff so it's never lost to the deadline
        $progStarted = $true
        Log 'Measuring temp folders and caches...'
        $temps = @(Get-TempAndCaches)
        Log "  $($temps.Count) locations found."
        Log 'Checking installed programs and when they were last used...'
        $programs = Get-Programs
        Log "  $($programs.items.Count) programs."
    }
}
# programs measured before other drives were scanned: fill sizes from the full map now
foreach ($pr in $programs.items) { if ($pr.dir -and $flatAll.ContainsKey($pr.dir)) { $pr.size = $flatAll[$pr.dir] } }

$skipped = @($disks | Where-Object { $d = $_.DeviceID; -not ($driveResults | Where-Object { $_.letter -eq $d }) } | ForEach-Object { $_.DeviceID })

# ---- save each drive's result on its own, so a C:-only scan doesn't wipe the other drives ----
$DriveDir = Join-Path $OutDir 'drives'
if (-not (Test-Path -LiteralPath $DriveDir)) { New-Item -ItemType Directory -Path $DriveDir | Out-Null }
foreach ($dr in $driveResults) {
    $f = Join-Path $DriveDir ($dr.letter.TrimEnd(':') + '.json'); $mark = "$f.partial"
    if ($dr.partial -and (Test-Path -LiteralPath $f) -and -not (Test-Path -LiteralPath $mark) -and ((Get-Date) - (Get-Item -LiteralPath $f).LastWriteTime).TotalDays -lt 7) {
        Log "  $($dr.letter) only partly scanned - keeping the last complete result instead."
        continue
    }
    $dj = $dr | ConvertTo-Json -Depth 8 -Compress
    foreach ($k in $dr.tree, $dr.big, $dr.recent) { $dj = $dj.Replace('"' + $k + '"', $rawJson[$k]) }
    [IO.File]::WriteAllText($f, $dj, (New-Object Text.UTF8Encoding $false))
    if ($dr.partial) { Set-Content -LiteralPath $mark -Value 1 } else { Remove-Item -LiteralPath $mark -ErrorAction SilentlyContinue }
}
$rawJson = $null
$disksNow = @(Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | Where-Object { $_.Size -gt 0 } | Sort-Object DeviceID |
    ForEach-Object { [ordered]@{ letter = $_.DeviceID; label = $_.VolumeName; size = [long]$_.Size; free = [long]$_.FreeSpace } })
$driveParts = @(foreach ($d in $disksNow) { $f = Join-Path $DriveDir ($d.letter.TrimEnd(':') + '.json'); if (Test-Path -LiteralPath $f) { [IO.File]::ReadAllText($f) } })
$partialDrives = @($disksNow | Where-Object { Test-Path -LiteralPath (Join-Path $DriveDir ($_.letter.TrimEnd(':') + '.json.partial')) } | ForEach-Object { $_.letter })

# free-space history for the chart
$hist = @(Import-Csv -LiteralPath $driveCsv | Where-Object { $_.time } | ForEach-Object { @{ t = $_.time; d = $_.drive; s = [long]$_.size; f = [long]$_.free } })
if ($hist.Count -gt 6000) { $hist = $hist[-6000..-1] }

$finished = Get-Date
$data = [ordered]@{
    generated     = $finished.ToString('s')
    started       = $started.ToString('s')
    stopAt        = $stopAt.ToString('s')
    computer      = $env:COMPUTERNAME
    isAdmin       = $isAdmin
    partial       = [bool]($partialDrives -or $skipped)
    partialDrives = $partialDrives
    skipped       = $skipped
    scannedNow    = @($driveResults | ForEach-Object { $_.letter })
    config        = @{ unusedProgramDays = $cfg.unusedProgramDays; oldFileYears = $cfg.oldFileYears; recentDays = $cfg.recentDays; minFolderMB = $cfg.minFolderMB; mapFileMB = $cfg.mapFileMB; moveTarget = $cfg.moveTarget }
    disks         = $disksNow
    drives        = '__DRIVES__'
    temps         = $temps
    programs      = $programs.items
    prefetchOk    = $programs.prefetch
    history       = $hist
}
$json = $data | ConvertTo-Json -Depth 8 -Compress
$json = $json.Replace('"__DRIVES__"', '[' + ($driveParts -join ',') + ']')
$driveParts = $null
$json = $json.Replace('</', '<\/')

$utf8 = New-Object Text.UTF8Encoding $false
$template = [IO.File]::ReadAllText((Join-Path $Root 'lib\report.html'), $utf8)
# The character poses and the heading font go inside the report, so it looks the same opened as a file or from the tray
$art = [ordered]@{}
foreach ($f in Get-ChildItem -LiteralPath (Join-Path $Root 'lib\dumpe') -File -ErrorAction SilentlyContinue) {
    $mime = switch ($f.Extension) { '.webp' { 'image/webp' } '.png' { 'image/png' } '.woff2' { 'font/woff2' } default { $null } }
    if ($mime) { $art[$(if ($f.Extension -eq '.woff2') { 'font' } else { $f.BaseName })] = "data:$mime;base64," + [Convert]::ToBase64String([IO.File]::ReadAllBytes($f.FullName)) }
}
$artJson = if ($art.Count) { $art | ConvertTo-Json -Compress } else { '{}' }
# lib\Api.cs BuildReport builds the same page from latest.json for the app window: change both together.
$html = $template.Replace('/*__ART__*/{}', $artJson).Replace('/*__DATA__*/null', $json)
$reportFile = Join-Path $OutDir "Dumpe_$stamp.html"
[IO.File]::WriteAllText($reportFile, $html, $utf8)
[IO.File]::WriteAllText((Join-Path $OutDir 'latest.html'), $html, $utf8)
[IO.File]::WriteAllText((Join-Path $OutDir 'latest.json'), $json, $utf8)

# tidy old reports / logs
Get-ChildItem -LiteralPath $OutDir -Filter '*_*.html' | Where-Object { $_.Name -match '^(Dumpe|FilesScrubber)_\d' } | Sort-Object LastWriteTime -Descending | Select-Object -Skip ([int]$cfg.keepReports) | Remove-Item -Force
Get-ChildItem -LiteralPath $LogDir -Filter '*.log' | Sort-Object LastWriteTime -Descending | Select-Object -Skip 60 | Remove-Item -Force

# small status file for the report window and notification
$st = @("generated=$($finished.ToString('s'))", "partial=$([int][bool]$data.partial)")
foreach ($g in ($hist | Group-Object { $_.d })) {
    $rows = @($g.Group | Sort-Object { $_.t })
    $cur = $rows[-1]
    $chg = if ($rows.Count -gt 1) { [long]$cur.f - [long]$rows[-2].f } else { 0 }
    $st += "drive=$($g.Name)|$($cur.f)|$($cur.s)|$chg"
}
$statusPath = Join-Path $OutDir 'status.txt'
$statusWritten = $false
try {
    Set-Content -LiteralPath $statusPath -Value $st -Encoding UTF8 -ErrorAction Stop
    $statusWritten = $true
} catch { Log "Couldn't write scan status: $_" }
Remove-Item -LiteralPath $LockFile -Force -ErrorAction SilentlyContinue
Log ("Done in {0:N0} min. Report: {1}" -f ($finished - $started).TotalMinutes, $reportFile)
if ($Scheduled -and $statusWritten) {
    if (Test-DesktopSession) { Show-ReportToast $statusPath }
    else {
        try { Start-ScheduledTask -TaskName 'Dumpe Nightly Notification' -ErrorAction Stop }
        catch { } # No interactive session or no companion task.
    }
}

# Open the desktop window if requested.
if ($Open) {
    $app = Join-Path $Root 'Dumpe.exe'
    if (-not (Test-Path -LiteralPath $app)) { $app = Join-Path $env:LOCALAPPDATA 'Programs\Dumpe\Dumpe.exe' }
    if (Test-Path -LiteralPath $app) { Start-Process -FilePath $app -ArgumentList '/open' }
    else { Write-Warning 'Install Dumpé to open the report.' }
}
