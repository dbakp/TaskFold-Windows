; Taskfold for Windows: per-user installer (no admin rights), built with Inno Setup 6.
; It does what scripts\install.ps1 does, plus an uninstaller in Settings > Apps:
;   - installs to %LOCALAPPDATA%\Programs\Taskfold
;   - a Start Menu shortcut carrying the AppUserModelID, which Windows needs to show reminders as notifications
;   - the AppUserModelId display name and icon, and the taskfold:// link scheme
;   - optional desktop shortcut and "Open at sign-in"
; Tasks, backups and agent connections live in %LOCALAPPDATA%\Taskfold and are kept on uninstall.
;
; Build (from the repository root, after dotnet publish):
;   iscc /DAppVersion=0.2.1 /DArch=x64 /DSourceDir=..\publish\win-x64 installer\Taskfold.iss

; The version has ONE source: <Version> in src\Taskfold.App\Taskfold.App.csproj. CI reads it (or the v* tag) and passes /DAppVersion.
#ifndef AppVersion
  #error Pass the version: iscc /DAppVersion=<x.y.z> (see the header, and docs/DISTRIBUTION.md).
#endif
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-" + Arch
#endif
#define Aumid "com.dbakp.taskfold.windows"

[Setup]
AppId={{6F0C7B1E-4A52-4C2B-9D47-2E8B3F1A9C64}
AppName=Taskfold
AppVersion={#AppVersion}
AppVerName=Taskfold {#AppVersion}
AppPublisher=Taskfold
AppPublisherURL=https://github.com/dbakp/TaskFold-Windows
AppSupportURL=https://github.com/dbakp/TaskFold-Windows/issues
DefaultDirName={localappdata}\Programs\Taskfold
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=Taskfold-Setup-{#AppVersion}-{#Arch}
SetupIconFile=..\src\Taskfold.App\Assets\Icon\Taskfold.ico
UninstallDisplayIcon={app}\Taskfold.exe
UninstallDisplayName=Taskfold
WizardStyle=modern
VersionInfoVersion={#AppVersion}
VersionInfoProductName=Taskfold
VersionInfoProductVersion={#AppVersion}
Compression=lzma2/max
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked
Name: "startup"; Description: "Open Taskfold in the tray when I sign in"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\Taskfold"; Filename: "{app}\Taskfold.exe"; WorkingDir: "{app}"; AppUserModelID: "{#Aumid}"
Name: "{userdesktop}\Taskfold"; Filename: "{app}\Taskfold.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; Notifications: the display name and icon Windows shows for reminders.
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\{#Aumid}"; ValueType: string; ValueName: "DisplayName"; ValueData: "Taskfold"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\{#Aumid}"; ValueType: string; ValueName: "IconUri"; ValueData: "{app}\Taskfold.ico"
; taskfold:// links (sign-in callbacks, invitations).
Root: HKCU; Subkey: "Software\Classes\taskfold"; ValueType: string; ValueName: ""; ValueData: "URL:Taskfold Protocol"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\taskfold"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\taskfold\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\Taskfold.exe"",0"
Root: HKCU; Subkey: "Software\Classes\taskfold\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Taskfold.exe"" ""%1"""
; Open at sign-in (the app's own Settings > Desktop switch writes the same value).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Taskfold"; ValueData: """{app}\Taskfold.exe"" --background"; Tasks: startup; Flags: uninsdeletevalue

[Run]
Filename: "{app}\Taskfold.exe"; Description: "Open Taskfold"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: files; Name: "{userdesktop}\Taskfold.lnk"

[Code]
// Closing Taskfold's window only hides it to the tray, so ask a running copy to quit before files are replaced or removed.
procedure QuitTaskfold();
var
  Exe: String;
  Code: Integer;
begin
  Exe := ExpandConstant('{app}\Taskfold.exe');
  if FileExists(Exe) then
  begin
    Exec(Exe, '--quit', '', SW_HIDE, ewNoWait, Code);
    Sleep(2500);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  QuitTaskfold();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  QuitTaskfold();
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Taskfold');
end;
