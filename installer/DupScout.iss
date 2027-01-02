; Inno Setup script. Per-user install, no administrator rights required.
#ifndef AppVersion
  #define AppVersion "2.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\publish-win-x64"
#endif

[Setup]
AppId={{6B0E9F2C-5B7D-4E54-9C0B-1D2E3F405161}
AppName=DupScout
AppVersion={#AppVersion}
AppPublisher=DupScout
AppPublisherURL=https://github.com/Vishnu0042/DupScout
AppSupportURL=https://github.com/Vishnu0042/DupScout/issues
AppUpdatesURL=https://github.com/Vishnu0042/DupScout/releases
VersionInfoVersion={#AppVersion}
LicenseFile=..\licenses\END-USER-TERMS.txt
DefaultDirName={autopf}\DupScout
DefaultGroupName=DupScout
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputBaseFilename=DupScout-{#AppVersion}-setup
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
UninstallDisplayIcon={app}\DupScout.exe
SetupIconFile=..\src\DupScout.App\Assets\DupScout.ico
DisableProgramGroupPage=yes
; Upgrade over a running copy: Restart Manager closes DupScout (this is Inno's default, stated here so it cannot change silently).
; RestartApplications=no: never relaunch it automatically (a relaunched copy would not carry the user's own command line or environment).
CloseApplications=yes
RestartApplications=no

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\DupScout"; Filename: "{app}\DupScout.exe"
Name: "{autodesktop}\DupScout"; Filename: "{app}\DupScout.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; Flags: unchecked

[Run]
Filename: "{app}\DupScout.exe"; Description: "Launch DupScout"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; 5.0.0 wrote empty onnxruntime_profile_*.json files into the program folder (fixed in 5.1.0); they are not part of the install log, so remove them or the folder is left behind.
; Only this file pattern directly inside {app}: never the data folder, the models or anything else.
Type: files; Name: "{app}\onnxruntime_profile_*.json"

[UninstallRun]
; Remove the scheduled tasks the user created in Settings (they all live in the task folder \DupScout\ and would otherwise keep launching a program that is gone).
; PSModulePath is reset first: after an all-users install this runs elevated, and module auto-loading also searches the user's own Documents folder, where anyone running as that user can put a module.
; schtasks.exe cannot do this: "/Delete /TN DupScout\*" does not accept wildcards and failed with exit code 1 (nothing was ever deleted). TaskPath is the exact folder, no wildcard.
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command ""$env:PSModulePath = $PSHOME + '\Modules'; Get-ScheduledTask -TaskPath '\DupScout\' -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false"""; Flags: runhidden; RunOnceId: "DelTasks"

[Code]
// The uninstaller (unlike Setup) does not close running programs: with DupScout open it deleted what it could, left every loaded DLL behind, removed its own
// registry entry and still exited 0. Refuse to start instead. Opening the exe for writing fails while the program is running; nothing is written.
function AppIsRunning(): Boolean;
var
  Exe: String;
  S: TFileStream;
begin
  Result := False;
  Exe := ExpandConstant('{app}\DupScout.exe');
  if not FileExists(Exe) then Exit;
  try
    S := TFileStream.Create(Exe, fmOpenReadWrite or fmShareDenyNone);
    S.Free;
  except
    Result := True;
  end;
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  if AppIsRunning() then
  begin
    if not UninstallSilent then
      MsgBox('DupScout is running. Close it, then run the uninstaller again. Nothing has been removed.', mbError, MB_OK);
    Result := False;
  end;
end;

[Messages]
; Uninstall leaves %LOCALAPPDATA%\DupScout (index, settings) and the review folder untouched on purpose.
