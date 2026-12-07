; Dumpé (FilesScrubber) installer, Inno Setup 6. Build it with build-installer.ps1 (next to this file), which gathers
; the files in a staging folder and passes its path and the version.
;
; - Per user, no admin: installs to %LOCALAPPDATA%\Programs\FilesScrubber. Updates run without admin too.
; - Reports\ (scan results) and config.json (settings) live in the install folder and are kept across updates:
;   config.json is only written when there isn't one yet.
; - Updates: the desktop app downloads a newer version by itself (MeditechUpdater) and runs this installer silently once
;   no scan is running and the report window is minimized or idle. The app closes before setup replaces it.
; - The nightly scan (a scheduled task) needs admin, so the report sidebar opens its setup.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Stage
  #error Pass /DStage=<the staging folder> (build-installer.ps1 does).
#endif

[Setup]
AppId={{6A1E3C52-9B7D-4F0A-A8E2-3D5C71B9F104}
AppName=Dumpé
AppVersion={#AppVersion}
AppVerName=Dumpé {#AppVersion}
AppPublisher=Meditech
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\FilesScrubber
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
CloseApplications=no
Compression=lzma2/max
SolidCompression=yes
SetupIconFile={#Stage}\lib\app.ico
UninstallDisplayName=Dumpé
UninstallDisplayIcon={app}\FilesScrubber.exe

[InstallDelete]
; The Start Menu entry the old Install-App.ps1 made.
Type: files; Name: "{userprograms}\FilesScrubber.lnk"

[Files]
Source: "{#Stage}\*"; DestDir: "{app}"; Excludes: "config.json"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Stage}\config.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall

[Registry]
; What's installed, and where (for IT).
Root: HKCU; Subkey: "Software\Meditech\Apps\FilesScrubber"; ValueType: string; ValueName: "Version"; ValueData: "{#AppVersion}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Meditech\Apps\FilesScrubber"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}"
Root: HKCU; Subkey: "Software\Meditech\Apps\FilesScrubber"; ValueType: string; ValueName: "Exe"; ValueData: "FilesScrubber.exe"
; Remove the old startup entry.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "FilesScrubber"; Flags: deletevalue
; Clicking a report toast opens the desktop app.
Root: HKCU; Subkey: "Software\Classes\meditech-dumpe"; ValueType: string; ValueData: "URL:Dumpé"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\meditech-dumpe"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\meditech-dumpe\shell\open\command"; ValueType: string; ValueData: """{app}\FilesScrubber.exe"" /open"

[Icons]
Name: "{userprograms}\Dumpé"; Filename: "{app}\FilesScrubber.exe"; Parameters: "/open"; WorkingDir: "{app}"; Comment: "See what's eating your disk space"; AppUserModelID: "Meditech.Dumpe"

[Run]
Filename: "{app}\FilesScrubber.exe"; Description: "Start Dumpé"; Flags: nowait postinstall; Check: not WizardSilent
; An update (silent): start the new version again.
Filename: "{app}\FilesScrubber.exe"; Parameters: "/after-update"; Flags: nowait; Check: WizardSilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM FilesScrubber.exe /FI ""USERNAME eq {username}"""; Flags: runhidden waituntilterminated; RunOnceId: "StopApp"

[Code]
procedure StopApp;
var
  rc: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM FilesScrubber.exe /FI "USERNAME eq ' + GetUserNameString + '"', '', SW_HIDE, ewWaitUntilTerminated, rc);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  rc: Integer;
begin
  Result := '';
  if WizardSilent then begin
    // An update: the app asked to close itself. Give it a few seconds, then make sure.
    Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
         '-NoProfile -NonInteractive -Command "Wait-Process -Name FilesScrubber -Timeout 15 -ErrorAction SilentlyContinue"',
         '', SW_HIDE, ewWaitUntilTerminated, rc);
  end;
  // A scan keeps running if setup closes the report window.
  StopApp;
  Sleep(1000); // let Windows release the exe
end;
