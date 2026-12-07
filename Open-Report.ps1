<#
  Opens the latest FilesScrubber report in your browser with working buttons
  (Open / Move / Recycle / Delete / Clean / Uninstall).
  Runs a tiny web server on this PC only (localhost). Close this window to stop it.
#>
param([string]$Report, [switch]$NoBrowser, [string]$TokenFile)

$Root = $PSScriptRoot
$cfg = Get-Content -LiteralPath (Join-Path $Root 'config.json') -Raw | ConvertFrom-Json
$OutDir = if ($cfg.reportFolder) { [Environment]::ExpandEnvironmentVariables($cfg.reportFolder) } else { Join-Path $Root 'Reports' }
if (-not $Report) { $Report = Join-Path $OutDir 'latest.html' }
if (-not (Test-Path -LiteralPath $Report)) {
    Write-Host "No report yet. Run 'Run-Scan-Now.bat' first." -ForegroundColor Yellow
    Read-Host 'Press Enter to close'; exit
}
$data = Get-Content -LiteralPath (Join-Path $OutDir 'latest.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$dataTime = (Get-Item -LiteralPath (Join-Path $OutDir 'latest.json')).LastWriteTime
$ActionLog = Join-Path $OutDir 'actions.log'
Add-Type -AssemblyName Microsoft.VisualBasic

function Log-Action([string]$m) { Add-Content -LiteralPath $ActionLog -Value ('{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $m) -Encoding UTF8; Write-Host $m }

# ---------- safety ----------
function Get-Blocked([string]$p) {
    try { $full = [IO.Path]::GetFullPath($p).TrimEnd('\') } catch { return 'Invalid path' }
    if ($full -match '^[A-Za-z]:$') { return 'Refusing to touch a whole drive.' }
    $no = @($env:windir, "$env:windir\System32", $env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:ProgramData, "$env:SystemDrive\Users",
        $env:USERPROFILE, $env:APPDATA, $env:LOCALAPPDATA, "$env:USERPROFILE\AppData", "$env:USERPROFILE\Documents", "$env:USERPROFILE\Desktop",
        "$env:USERPROFILE\Pictures", "$env:USERPROFILE\Videos", "$env:USERPROFILE\Music", "$env:USERPROFILE\Downloads", "$env:windir\WinSxS", "$env:windir\Installer") |
        Where-Object { $_ } | ForEach-Object { $_.TrimEnd('\') }
    if ($no -contains $full) { return "That's a core Windows/user folder - pick something inside it instead." }
    if ($full -like "$env:windir\*") {
        $ok = "$env:windir\Temp", "$env:windir\SoftwareDistribution\Download", "$env:windir\Minidump", "$env:windir\LiveKernelReports", "$env:windir\MEMORY.DMP", "$env:windir\Prefetch"
        if (-not ($ok | Where-Object { $full -eq $_ -or $full -like "$_\*" })) { return 'Windows system folder - use Disk Cleanup instead.' }
    }
    if ($full -match '\\(System Volume Information|\$Recycle\.Bin)(\\|$)') { return 'Protected system area.' }
    if ($full -match '^[A-Za-z]:\\(pagefile|hiberfil|swapfile)\.sys$') { return 'System file - change it in Windows settings.' }
    if ($full -like "$Root*") { return 'That is FilesScrubber itself.' }
    $null
}

function Remove-Contents([string]$p, [int]$days) {
    $cut = (Get-Date).AddDays(-$days); $freed = 0L; $failed = 0
    Get-ChildItem -LiteralPath $p -Recurse -Force -File -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -lt $cut } | ForEach-Object {
        $len = $_.Length
        try { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction Stop; $freed += $len } catch { $failed++ }
    }
    Get-ChildItem -LiteralPath $p -Recurse -Force -Directory -ErrorAction SilentlyContinue | Sort-Object { $_.FullName.Length } -Descending | ForEach-Object {
        if (-not (Get-ChildItem -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue | Select-Object -First 1)) { Remove-Item -LiteralPath $_.FullName -Force -ErrorAction SilentlyContinue }
    }
    @{ freed = $freed; failed = $failed }
}

function Test-Scanning {
    $lf = Join-Path $OutDir 'scan.lock'
    if (-not (Test-Path -LiteralPath $lf)) { return $false }
    $procId = 0; [void][int]::TryParse((Get-Content -LiteralPath $lf -Raw).Trim(), [ref]$procId)
    $proc = Get-Process -Id $procId -ErrorAction SilentlyContinue
    return [bool]($proc -and $proc.ProcessName -like 'powershell*')
}

function Measure-Quick([string]$p) {
    if (Test-Path -LiteralPath $p -PathType Leaf) { return (Get-Item -LiteralPath $p -Force).Length }
    $s = 0L; Get-ChildItem -LiteralPath $p -Recurse -Force -File -ErrorAction SilentlyContinue | ForEach-Object { $s += $_.Length }; $s
}

# ---------- Explorer in front ----------
# This server runs in the background, so Windows opens its Explorer windows behind the browser.
# Find the window Explorer opened and bring it to the front.
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class DumpeFront {
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    public static bool Front(IntPtr h) {
        if (IsIconic(h)) ShowWindow(h, 9);
        uint me = GetCurrentThreadId(), fg = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        bool attached = fg != 0 && fg != me && AttachThreadInput(me, fg, true);
        BringWindowToTop(h); SetForegroundWindow(h);
        if (attached) AttachThreadInput(me, fg, false);
        if (GetForegroundWindow() == h) return true;
        keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);   // a tap of Alt lifts the foreground lock
        return SetForegroundWindow(h);
    }
}
'@
$Shell = New-Object -ComObject Shell.Application

function Get-ExplorerWindows {
    foreach ($w in @($Shell.Windows())) {
        try { $p = $w.Document.Folder.Self.Path; if ($p) { [pscustomobject]@{ hwnd = [int64]$w.HWND; path = $p.TrimEnd('\') } } } catch {}
    }
}

function Show-InExplorer([string]$arguments, [string]$folder) {
    $folder = ([string]$folder).TrimEnd('\')
    $before = @(Get-ExplorerWindows | ForEach-Object { "$($_.hwnd)|$($_.path)" })
    Start-Process explorer.exe -ArgumentList $arguments
    $stop = (Get-Date).AddSeconds(3)
    do {
        Start-Sleep -Milliseconds 150
        $now = @(Get-ExplorerWindows)
        $hits = @($now | Where-Object { $_.path -eq $folder })
        # a window (or tab) that wasn't there before: the one Explorer just opened, even if it landed somewhere else
        $new = @($now | Where-Object { $before -notcontains "$($_.hwnd)|$($_.path)" })
        $win = @($new | Where-Object { $_.path -eq $folder }) + $new | Select-Object -First 1
    } while (-not $win -and (Get-Date) -lt $stop)
    if (-not $win) { $win = $hits | Select-Object -First 1 }   # Explorer reused a window it already had open
    if ($win) { [void][DumpeFront]::Front([IntPtr]$win.hwnd) }
}

# ---------- actions ----------
function Invoke-Action([string]$name, $b) {
    switch ($name) {
        'ping' { return @{ ok = $true } }
        'status' {
            $gen = ''; $sf = Join-Path $OutDir 'status.txt'
            if (Test-Path -LiteralPath $sf) { $gen = ((Get-Content -LiteralPath $sf | Where-Object { $_ -like 'generated=*' }) -replace '^generated=', '') }
            return @{ ok = $true; scanning = (Test-Scanning); generated = $gen }
        }
        'scan' {
            if (Test-Scanning) { return @{ ok = $false; error = 'A scan is already running - wait for it to finish.' } }
            $a = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-WindowStyle', 'Hidden', '-File', "`"$Root\FilesScrubber.ps1`"")
            $d = [string]$b.drive
            if ($d -match '^[A-Za-z]:?$') { $a += @('-Drives', $d.Substring(0, 1)) }
            Start-Process powershell.exe -ArgumentList $a -WindowStyle Hidden
            Log-Action "SCAN      $(if ($d) { $d } else { 'all drives' })"
            return @{ ok = $true }
        }
        'open' {
            $p = ([string]$b.path).Replace('/', '\')
            if (Test-Path -LiteralPath $p) { Show-InExplorer "/select,`"$p`"" ([IO.Path]::GetDirectoryName($p.TrimEnd('\'))); return @{ ok = $true } }
            return @{ ok = $false; error = 'It is not there anymore.' }
        }
        'browse' {
            # open the folder itself (its contents), not its parent with it selected
            $p = ([string]$b.path).Replace('/', '\')
            if (Test-Path -LiteralPath $p -PathType Container) { Show-InExplorer "`"$p`"" $p; return @{ ok = $true } }
            return @{ ok = $false; error = 'That folder is not there anymore.' }
        }
        { $_ -in 'recycle', 'delete', 'move' } {
            $p = [string]$b.path
            if (-not (Test-Path -LiteralPath $p)) { return @{ ok = $false; error = 'It is not there anymore.' } }
            $why = Get-Blocked $p; if ($why) { return @{ ok = $false; error = $why } }
            $isDir = Test-Path -LiteralPath $p -PathType Container
            if ($name -eq 'recycle') {
                if ($isDir) { [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($p, 'OnlyErrorDialogs', 'SendToRecycleBin') }
                else { [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($p, 'OnlyErrorDialogs', 'SendToRecycleBin') }
                Log-Action "RECYCLED  $p"; return @{ ok = $true }
            }
            if ($name -eq 'delete') {
                $before = Measure-Quick $p
                $errs = @(); Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue -ErrorVariable errs
                $left = if (Test-Path -LiteralPath $p) { Measure-Quick $p } else { 0 }
                Log-Action ("DELETED   {0}  ({1:N1} GB freed, {2} errors)" -f $p, (($before - $left) / 1GB), $errs.Count)
                return @{ ok = $true; freed = $before - $left; failed = $errs.Count }
            }
            # move: runs in its own window so big moves don't block the page
            $dest = [Environment]::ExpandEnvironmentVariables([string]$b.dest)
            if (-not $dest -or $dest -notmatch '^[A-Za-z]:\\') { return @{ ok = $false; error = 'Pick a full destination like D:\Moved' } }
            if ($dest.StartsWith($p, 'OrdinalIgnoreCase')) { return @{ ok = $false; error = 'Destination is inside the source.' } }
            $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$Root\lib\Move-Item.ps1`"", '-Source', "`"$p`"", '-Destination', "`"$dest`"", '-Log', "`"$ActionLog`"")
            if ($b.link -and $isDir) { $argList += '-LeaveLink' }
            Start-Process powershell.exe -ArgumentList $argList
            return @{ ok = $true }
        }
        'clean' {
            $p = [string]$b.path
            $allowed = @($data.temps | Where-Object { $_.action -eq 'clean' } | ForEach-Object { $_.path })
            if ($allowed -notcontains $p) { return @{ ok = $false; error = 'Clean only works on the temp/cache folders in the list.' } }
            if (-not (Test-Path -LiteralPath $p)) { return @{ ok = $true; freed = 0; failed = 0 } }
            $r = Remove-Contents $p ([int]$b.days)
            Log-Action ("CLEANED   {0}  ({1:N2} GB freed, {2} in use)" -f $p, ($r.freed / 1GB), $r.failed)
            return @{ ok = $true; freed = $r.freed; failed = $r.failed }
        }
        'emptybin' {
            $d = ([string]$b.drive).Substring(0, 1)
            Clear-RecycleBin -DriveLetter $d -Force -ErrorAction SilentlyContinue
            Log-Action "EMPTIED   Recycle Bin $d`:"
            return @{ ok = $true }
        }
        'uninstall' {
            $prog = $data.programs | Where-Object { $_.id -eq [int]$b.id } | Select-Object -First 1
            if (-not $prog -or -not $prog.uninstall) { return @{ ok = $false; error = 'No uninstaller registered.' } }
            Log-Action "UNINSTALL $($prog.name)  ->  $($prog.uninstall)"
            Start-Process cmd.exe -ArgumentList "/c `"$($prog.uninstall)`""
            return @{ ok = $true }
        }
        'tool' {
            switch ([string]$b.name) {
                'cleanmgr' { Start-Process cleanmgr.exe -ArgumentList "/d $($env:SystemDrive.TrimEnd(':'))" }
                'storagesense' { Start-Process 'ms-settings:storagesense' }
                'apps' { Start-Process 'ms-settings:appsfeatures' }
                'dism' { Start-Process powershell.exe -Verb RunAs -ArgumentList '-NoExit', '-Command', 'Write-Host Cleaning up the Windows component store. This can take 10-30 minutes...; Dism.exe /Online /Cleanup-Image /StartComponentCleanup' }
                'hibernate' { Start-Process powershell.exe -Verb RunAs -ArgumentList '-NoExit', '-Command', 'powercfg /h off; Write-Host Hibernation is off and hiberfil.sys was removed. Turn it back on any time with: powercfg /h on' }
                'restore' { Start-Process SystemPropertiesProtection.exe }
                default { return @{ ok = $false; error = 'Unknown tool' } }
            }
            return @{ ok = $true }
        }
        default { return @{ ok = $false; error = "Unknown action $name" } }
    }
}

# ---------- server ----------
$token = [guid]::NewGuid().ToString('N')
$listener = $null
foreach ($port in ([int]$cfg.port)..([int]$cfg.port + 20)) {
    $l = New-Object Net.HttpListener
    $l.Prefixes.Add("http://localhost:$port/")
    try { $l.Start(); $listener = $l; break } catch { $l.Close() }
}
if (-not $listener) { Write-Host 'Could not start the local server.' -ForegroundColor Red; Read-Host; exit }
$url = "http://localhost:$port/?t=$token"
$Host.UI.RawUI.WindowTitle = 'FilesScrubber - report server (close this window when done)'
Write-Host ''
Write-Host '  FilesScrubber report is open in your browser.' -ForegroundColor Cyan
Write-Host "  $url"
Write-Host '  Keep this window open while you use the buttons. Close it when you are done.' -ForegroundColor DarkGray
Write-Host ''
if ($TokenFile) { Set-Content -LiteralPath $TokenFile -Value $url }
if (-not $NoBrowser) { Start-Process $url }

$utf8 = New-Object Text.UTF8Encoding $false
while ($listener.IsListening) {
    $ctx = $listener.GetContext()
    $req = $ctx.Request; $res = $ctx.Response
    try {
        $path = $req.Url.AbsolutePath
        if ($path -eq '/' -or $path -eq '/index.html') {
            $bytes = [IO.File]::ReadAllBytes($Report); $res.ContentType = 'text/html; charset=utf-8'
        }
        elseif ($path -like '/api/*' -and $req.HttpMethod -eq 'POST') {
            # only this page may call the API: token + same-origin check
            $origin = $req.Headers['Origin']
            if ($req.Headers['X-Token'] -ne $token -or ($origin -and $origin -notmatch '^http://localhost:\d+$')) { $res.StatusCode = 403; $out = @{ ok = $false; error = 'Forbidden' } }
            else {
                # a newer scan may have finished while we were running: reload its data
                $jf = Join-Path $OutDir 'latest.json'
                $jt = (Get-Item -LiteralPath $jf).LastWriteTime
                if ($jt -ne $script:dataTime) { $script:data = Get-Content -LiteralPath $jf -Raw -Encoding UTF8 | ConvertFrom-Json; $script:dataTime = $jt }
                $body = (New-Object IO.StreamReader($req.InputStream, $utf8)).ReadToEnd()
                $b = if ($body) { $body | ConvertFrom-Json } else { @{} }
                try { $out = Invoke-Action $path.Substring(5) $b } catch { $out = @{ ok = $false; error = $_.Exception.Message }; Write-Host $_ -ForegroundColor Red }
            }
            $bytes = $utf8.GetBytes(($out | ConvertTo-Json -Compress)); $res.ContentType = 'application/json'
        }
        else { $res.StatusCode = 404; $bytes = $utf8.GetBytes('Not found') }
        $res.ContentLength64 = $bytes.Length
        $res.OutputStream.Write($bytes, 0, $bytes.Length)
    }
    catch { Write-Host $_ -ForegroundColor Red }
    finally { try { $res.Close() } catch {} }
}
