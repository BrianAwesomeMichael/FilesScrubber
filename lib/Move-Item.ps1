# Moves a file or folder to another drive (with progress), optionally leaving a junction behind
# so programs still find the folder at its old location. Started by Open-Report.ps1.
param([string]$Source, [string]$Destination, [switch]$LeaveLink, [string]$Log)

$Host.UI.RawUI.WindowTitle = "FilesScrubber - moving $(Split-Path $Source -Leaf)"
function Note($m, $c = 'Gray') { Write-Host $m -ForegroundColor $c; if ($Log) { Add-Content -LiteralPath $Log -Value ('{0:yyyy-MM-dd HH:mm:ss}  {1}' -f (Get-Date), $m) -Encoding UTF8 } }

$Source = $Source.TrimEnd('\')
$leaf = Split-Path $Source -Leaf
$target = Join-Path $Destination $leaf
if (Test-Path -LiteralPath $target) { $target = Join-Path $Destination ("{0} ({1:yyyy-MM-dd HHmm})" -f $leaf, (Get-Date)) }
New-Item -ItemType Directory -Path $Destination -Force | Out-Null

Note "Moving  $Source"
Note "    to  $target" 'Cyan'
$isDir = Test-Path -LiteralPath $Source -PathType Container
if ($isDir) {
    robocopy "$Source" "$target" /E /MOVE /COPY:DAT /DCOPY:T /R:1 /W:1 /XJ /ETA /NDL /NFL
}
else {
    New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
    robocopy (Split-Path $Source) (Split-Path $target) $leaf /MOV /COPY:DAT /R:1 /W:1 /ETA /NJH
    if ((Split-Path $target -Leaf) -ne $leaf) { Rename-Item -LiteralPath (Join-Path (Split-Path $target) $leaf) -NewName (Split-Path $target -Leaf) }
}
$code = $LASTEXITCODE
if ($code -ge 8) { Note "Some files could not be moved (robocopy code $code) - they were probably in use. Nothing was lost: what's left is still at the old place." 'Yellow' }
else { Note 'Move finished.' 'Green' }

if ($isDir -and $LeaveLink) {
    if (Test-Path -LiteralPath $Source) {
        $left = @(Get-ChildItem -LiteralPath $Source -Recurse -Force -File -ErrorAction SilentlyContinue).Count
        if ($left -eq 0) { Remove-Item -LiteralPath $Source -Recurse -Force -ErrorAction SilentlyContinue }
    }
    if (-not (Test-Path -LiteralPath $Source)) {
        cmd /c mklink /J "$Source" "$target" | Out-Null
        Note "Left a link: $Source  ->  $target (programs will still find it)." 'Green'
    }
    else { Note "Could not leave a link because some files are still at the old place. Close the program using them and move again." 'Yellow' }
}
Write-Host ''
Read-Host 'Press Enter to close'
