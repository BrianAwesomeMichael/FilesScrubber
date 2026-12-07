<#
Builds the Dumpé (FilesScrubber) installer: <build folder>\installer\Dumpe-Setup-<version>.exe (per user, no admin).

  .\packaging\build-installer.ps1                  # build the desktop app, gather the files, make the installer
  .\packaging\build-installer.ps1 -RequireToken    # stop if the update token is missing (publish-update.ps1 uses it)

Builds outside Dropbox, in E:\build\Dumpe (or -BuildDir). What goes in (gathered in <build folder>\package):
  Dumpe.exe (the desktop app, one self-contained file), the scripts, lib\, config.json, README.md.
The version is <Version> in app\FilesScrubber.csproj. Needs the .NET 9 SDK and Inno Setup 6.
The last line of output is the installer's path.
#>
param(
    [switch]$RequireToken,
    [string]$BuildDir = 'E:\build\Dumpe'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if ($BuildDir -like '*Dropbox*') { throw "Build outside Dropbox (E:\build)." }

$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe", "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 isn't installed." }

$csproj = Join-Path $root 'app\FilesScrubber.csproj'
$version = [regex]::Match([IO.File]::ReadAllText($csproj), '<Version>([^<]+)</Version>').Groups[1].Value
if (-not $version) { throw "No <Version> in $csproj." }

# ---- build the desktop app (bin and obj go to the build folder, not Dropbox) -------------------------------------
if ($RequireToken) { $env:MeditechRequireToken = 'true' }
$bin = Join-Path $BuildDir 'app'
if (Test-Path $bin) { Remove-Item $bin -Recurse -Force }
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
try {
    & dotnet publish $csproj -c Release -nodeReuse:false -p:UseSharedCompilation=false --artifacts-path (Join-Path $BuildDir 'artifacts') -o $bin -nologo -v:minimal | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "The build failed (exit $LASTEXITCODE)." }
} finally {
    & dotnet build-server shutdown | Out-Host
}
$exe = Join-Path $bin 'Dumpe.exe'
if (-not (Test-Path $exe)) { throw "No $exe after the build." }

# ---- gather ---------------------------------------------------------------------------------------------------
$stage = Join-Path $BuildDir 'package'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item $exe $stage
foreach ($f in 'FilesScrubber.ps1', 'Install-NightlyTask.ps1', 'config.json', 'README.md') {
    Copy-Item (Join-Path $root $f) $stage
}
$lib = New-Item -ItemType Directory -Force (Join-Path $stage 'lib')
foreach ($f in 'Scanner.cs', 'report.html', 'Move-Item.ps1', 'app.ico') { Copy-Item (Join-Path $root "lib\$f") $lib }
Copy-Item (Join-Path $root 'lib\dumpe') $lib -Recurse   # character poses + heading font, embedded in each report

# ---- the installer --------------------------------------------------------------------------------------------
# Inno Setup reads a script as UTF-8 only with a byte-order mark (the app name has an é).
$iss = Join-Path $BuildDir 'FilesScrubber.iss'
[IO.File]::WriteAllText($iss, [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'FilesScrubber.iss')), (New-Object System.Text.UTF8Encoding $true))
Copy-Item (Join-Path $PSScriptRoot 'Migrate-LegacyInstall.ps1') $BuildDir
$out = Join-Path $BuildDir 'installer'
& $iscc /Q "/DAppVersion=$version" "/DStage=$stage" "/O$out" "/FDumpe-Setup-$version" $iss | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (exit $LASTEXITCODE)." }
$setup = Join-Path $out "Dumpe-Setup-$version.exe"
Write-Host "Built $setup ($([math]::Round((Get-Item $setup).Length / 1MB, 1)) MB)"
$setup
