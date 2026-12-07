<#
Publishes a new version of Dumpé (FilesScrubber). Every PC that has it installed downloads it from GitHub within
~6 hours (anywhere with internet) and installs it by itself once no scan is running and the report isn't in use.
Publish only when the CEO says so.

  .\packaging\publish-update.ps1                                  # next version (0.1.0 -> 0.1.1), to everyone
  .\packaging\publish-update.ps1 -Notes "Right-click menu on the map"
  .\packaging\publish-update.ps1 -Version 0.2.0                   # a specific version number
  .\packaging\publish-update.ps1 -Pilot "BOBOFACTION,ART-PC-04"   # only these computers, for now
  .\packaging\publish-update.ps1 -SetRollout all                  # pilot went fine: everyone (no build)
  .\packaging\publish-update.ps1 -SetRollout paused               # stop offering the newest version (no build)

This raises <Version> in app\FilesScrubber.csproj, builds with the update token built in (it stops without it),
makes the installer (build-installer.ps1), then signs and publishes it with Meditech's publish script
(Z:\_SharedResources\Programs\I.T. Department\CustomPrograms\MeditechUpdater\publish.ps1, or $env:MEDITECH_UPDATER).
New PCs install from http://192.168.1.201/Meditech/updates/apps/FilesScrubber/FilesScrubber-Setup.exe.
Commit the version change afterwards. To undo a bad version, publish a newer number built from the good code.
#>
[CmdletBinding(DefaultParameterSetName = 'Build')]
param(
    [Parameter(ParameterSetName = 'Build')][string]$Version,
    [Parameter(ParameterSetName = 'Build')][string]$Notes = "",
    [string]$Pilot,
    [Parameter(ParameterSetName = 'Rollout', Mandatory = $true)][ValidateSet('all', 'pilot', 'paused')][string]$SetRollout,
    [Parameter(ParameterSetName = 'Build')][string]$BuildDir = 'E:\build\FilesScrubber',
    [string]$KeyFile
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$publish = if ($env:MEDITECH_UPDATER) { Join-Path $env:MEDITECH_UPDATER 'publish.ps1' } else { 'Z:\_SharedResources\Programs\I.T. Department\CustomPrograms\MeditechUpdater\publish.ps1' }
if (-not (Test-Path $publish)) { throw "Can't find Meditech's publish script ($publish). Set MEDITECH_UPDATER to the MeditechUpdater folder." }
$extra = @{}
if ($KeyFile) { $extra.KeyFile = $KeyFile }

if ($PSCmdlet.ParameterSetName -eq 'Rollout') { & $publish -App FilesScrubber -SetRollout $SetRollout -Pilot $Pilot; return }

$csproj = Join-Path $root 'app\FilesScrubber.csproj'
$xml = [IO.File]::ReadAllText($csproj)
$current = [version]([regex]::Match($xml, '<Version>([^<]+)</Version>').Groups[1].Value)
$published = & $publish -App FilesScrubber -Published
if ($published) { $published = [version]$published }

if ($Version) { $new = [version]$Version }
else {
    $base = $current
    if ($published -and $published -gt $base) { $base = $published }
    $new = New-Object version $base.Major, $base.Minor, ($base.Build + 1)
}
if ($published -and $new -le $published) { throw "Version $new isn't newer than the published $published." }
Write-Host "Building Dumpé $new (csproj had $current; published: $(if ($published) { $published } else { 'none' }))"

$xml = [regex]::Replace($xml, '<Version>[^<]+</Version>', "<Version>$($new.ToString(3))</Version>")
[IO.File]::WriteAllText($csproj, $xml, (New-Object System.Text.UTF8Encoding $false))

$setup = & (Join-Path $PSScriptRoot 'build-installer.ps1') -RequireToken -BuildDir $BuildDir | Select-Object -Last 1
& $publish -App FilesScrubber -Installer $setup -Version $new.ToString(3) -Notes $Notes -Pilot $Pilot @extra
