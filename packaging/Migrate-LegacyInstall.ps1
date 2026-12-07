param(
    [Parameter(Mandatory = $true)][string]$LegacyDir,
    [Parameter(Mandatory = $true)][string]$InstallDir,
    [switch]$RemoveLegacy
)

$ErrorActionPreference = 'Stop'

function Get-PlainItem([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $item = Get-Item -LiteralPath $Path -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Migration found a link at $Path."
        }
        $item
    }
}

function Copy-Newer([IO.FileSystemInfo]$Source, [string]$Destination) {
    if ($Source.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Migration found a link at $($Source.FullName)."
    }
    $existing = Get-PlainItem $Destination
    if ($existing -and $existing.PSIsContainer -ne $Source.PSIsContainer) {
        throw "Migration found a file and folder with the same name at $Destination."
    }
    if ($Source.PSIsContainer) {
        [IO.Directory]::CreateDirectory($Destination) | Out-Null
        foreach ($child in Get-ChildItem -LiteralPath $Source.FullName -Force) {
            Copy-Newer $child (Join-Path $Destination $child.Name)
        }
    } elseif (-not $existing -or $Source.LastWriteTimeUtc -gt $existing.LastWriteTimeUtc) {
        # A failed copy must leave the previous file and its timestamp intact for a retry.
        $temp = Join-Path ([IO.Path]::GetDirectoryName($Destination)) ([IO.Path]::GetRandomFileName())
        try {
            [IO.File]::Copy($Source.FullName, $temp)
            [IO.File]::SetLastWriteTimeUtc($temp, $Source.LastWriteTimeUtc)
            if ($existing) { [IO.File]::Replace($temp, $Destination, [NullString]::Value, $true) }
            else { [IO.File]::Move($temp, $Destination) }
        } finally {
            if ([IO.File]::Exists($temp)) { Remove-Item -LiteralPath $temp -Force }
        }
    }
}

try {
    $LegacyDir = [IO.Path]::GetFullPath($LegacyDir)
    $InstallDir = [IO.Path]::GetFullPath($InstallDir)
    if ([IO.Path]::GetFileName($LegacyDir) -ne 'FilesScrubber' -or
        [IO.Path]::GetFileName($InstallDir) -ne 'Dumpe' -or
        [IO.Path]::GetDirectoryName($LegacyDir) -ne [IO.Path]::GetDirectoryName($InstallDir)) {
        throw 'Unexpected migration folders.'
    }
    $legacy = Get-PlainItem $LegacyDir
    if (-not $legacy) { exit 0 }
    Get-PlainItem $InstallDir | Out-Null

    $reportScript = '\s-file\s+"?' + [regex]::Escape((Join-Path $LegacyDir 'Open-Report.ps1')) + '(?:"|\s|$)'
    $scanScript = '\s-file\s+"?' + [regex]::Escape((Join-Path $LegacyDir 'FilesScrubber.ps1')) + '(?:"|\s|$)'
    $processes = Get-CimInstance Win32_Process -Filter "Name = 'powershell.exe' OR Name = 'pwsh.exe'"
    foreach ($process in $processes) {
        if ($process.CommandLine -match $scanScript) {
            throw 'Wait for the old scan to finish, then run setup again.'
        }
        if ($process.CommandLine -match $reportScript) {
            Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
            Wait-Process -Id $process.ProcessId -Timeout 10 -ErrorAction SilentlyContinue
            if (Get-Process -Id $process.ProcessId -ErrorAction SilentlyContinue) {
                throw 'Close the old report server, then run setup again.'
            }
        }
    }

    [IO.Directory]::CreateDirectory($InstallDir) | Out-Null
    foreach ($name in 'Reports', 'config.json') {
        $source = Get-PlainItem (Join-Path $LegacyDir $name)
        if ($source) { Copy-Newer $source (Join-Path $InstallDir $name) }
    }
    if ($RemoveLegacy) { [IO.Directory]::Delete($LegacyDir, $true) }
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
