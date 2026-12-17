; Blackout setup (Inno Setup 6.7 or newer). Built by build.ps1, which passes /DAppVersion=x.y.z.
; Installs for the current user only (no admin rights), into the same folder the old script installer used,
; so it also upgrades those installs.

#ifndef AppVersion
  #error Build with build.ps1, which passes /DAppVersion
#endif
#if VER < EncodeVer(6, 7, 0)
  #error Inno Setup 6.7 or newer is needed for the dark wizard style
#endif

#define AppExe "Blackout.exe"

[Setup]
AppId={{6C1E3F52-8A4B-4D7E-9B21-3F5A7C0D9E84}
AppName=Blackout
AppVersion={#AppVersion}
AppVerName=Blackout {#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoDescription=Blackout Setup
VersionInfoProductName=Blackout
DefaultDirName={localappdata}\Programs\Blackout
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=Blackout-Setup
SetupIconFile=..\src\Blackout.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName=Blackout
Compression=lzma2/max
SolidCompression=yes
ShowLanguageDialog=auto
; Blackout is closed by the code below (it reconnects its monitors on the way out), not by the Restart Manager.
CloseApplications=no
; The night look of the Blackout artwork: dark wizard, dark title bar, navy pages.
WizardStyle=modern dark includetitlebar hidebevels
WizardBackColor=#000e2b
WizardImageFile=wizard-large-*.png
WizardSmallImageFile=wizard-small-*.png

[Languages]
; Picked from the Windows display language; the language list only shows for other languages.
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"

[Messages]
en.FinishedLabel=Blackout is installed.%n%nIt runs in the system tray: look for the crescent moon. DDC/CI has to be on in your monitor's own menu (it is on most monitors).
de.FinishedLabel=Blackout ist installiert.%n%nEs läuft im Infobereich der Taskleiste: Achten Sie auf die Mondsichel. DDC/CI muss im Menü Ihres Monitors eingeschaltet sein (bei den meisten Monitoren ist es das bereits).

[CustomMessages]
en.AutostartTask=Start Blackout when I sign in to Windows
de.AutostartTask=Blackout bei der Anmeldung an Windows starten
en.LaunchBlackout=Start Blackout now
de.LaunchBlackout=Blackout jetzt starten
en.StillRunning=Blackout could not be closed. Please exit it from its tray menu and try again.
de.StillRunning=Blackout konnte nicht beendet werden. Bitte beenden Sie es über sein Menü im Infobereich und versuchen Sie es erneut.

[Tasks]
Name: "autostart"; Description: "{cm:AutostartTask}"

[InstallDelete]
; Left over from the old script installer.
Type: files; Name: "{app}\uninstall.ps1"

[Files]
Source: "..\app\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Blackout"; Filename: "{app}\{#AppExe}"

[Run]
; "Start with Windows" is the logon task "Blackout", the same one the tray menu switches.
Filename: "{app}\{#AppExe}"; Parameters: "--autostart on"; Tasks: autostart; Flags: runhidden
Filename: "{app}\{#AppExe}"; Parameters: "--autostart off"; Tasks: not autostart; Flags: runhidden
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchBlackout}"; Flags: nowait postinstall

[UninstallDelete]
; Its log, settings and remembered icon places.
Type: filesandordirs; Name: "{app}"

[Code]
const
  BlackoutMutex = 'Local\Blackout.Single';
  BlackoutQuitEvent = 'Local\Blackout.Quit';
  EVENT_MODIFY_STATE = $0002;

function OpenEvent(DesiredAccess: DWORD; InheritHandle: BOOL; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Event: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

function BlackoutRunning: Boolean;
begin
  Result := CheckForMutexes(BlackoutMutex);
end;

function WaitForBlackoutToClose(TimeoutMs: Integer): Boolean;
var
  Waited: Integer;
begin
  Waited := 0;
  while BlackoutRunning and (Waited < TimeoutMs) do
  begin
    Sleep(250);
    Waited := Waited + 250;
  end;
  Result := not BlackoutRunning;
end;

{ Same as "Blackout.exe --quit": Blackout reconnects every monitor it disconnected, then exits.
  Only if it hasn't closed after 20 s is it ended by force; if it had a monitor disconnected then,
  Win+P "Extend" brings that monitor back. }
function CloseBlackout: Boolean;
var
  H: THandle;
  Code: Integer;
begin
  Result := True;
  if not BlackoutRunning then Exit;
  H := OpenEvent(EVENT_MODIFY_STATE, False, BlackoutQuitEvent);
  if H <> 0 then
  begin
    SetEvent(H);
    CloseHandle(H);
  end;
  if WaitForBlackoutToClose(20000) then Exit;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe} /FI "USERNAME eq ' + GetUserNameString + '"',
    '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := WaitForBlackoutToClose(5000);
  { DisplaySwitch.exe exists only in the 64-bit System32 ("Sysnative" when seen from a 32-bit process). }
  if FileExists(ExpandConstant('{app}\state.txt')) then
    if not Exec(ExpandConstant('{win}\Sysnative\DisplaySwitch.exe'), '/extend', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Exec(ExpandConstant('{win}\System32\DisplaySwitch.exe'), '/extend', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not CloseBlackout then Result := CustomMessage('StillRunning');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    CloseBlackout;
    { Removes the logon task "Blackout". }
    Exec(ExpandConstant('{app}\{#AppExe}'), '--autostart remove', '', SW_HIDE, ewWaitUntilTerminated, Code);
  end;
end;
