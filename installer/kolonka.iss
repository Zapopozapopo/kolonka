; Inno Setup script for Kolonka. Built by scripts\build-release.ps1:
;   ISCC /DAppVersion=0.1.0 /DSourceDir=<publish dir> /DOutputDir=<artifacts dir> installer\kolonka.iss
; Installs to Program Files (needs admin: the firewall rule is added during setup and removed on uninstall).

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef SourceDir
  #error SourceDir is required (folder with Kolonka.exe, Kolonka.Cli.exe, LICENSE, THIRD-PARTY-NOTICES.txt, scripts\allow-firewall.ps1)
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif

[Setup]
AppId={{6F0B3C9E-5D2A-4C57-9E43-7B1C0F8A2D61}
AppName=Kolonka
AppVersion={#AppVersion}
AppVerName=Kolonka {#AppVersion}
AppPublisher=Maksym Kalin
AppCopyright=Copyright (c) 2026 Maksym Kalin. MIT License.
DefaultDirName={autopf}\Kolonka
DefaultGroupName=Kolonka
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\Kolonka.exe
UninstallDisplayName=Kolonka
SetupIconFile=..\assets\kolonka.ico
LicenseFile={#SourceDir}\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=Kolonka-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
; Ask the user to close a running Kolonka (tray app has no window, so detect it by its single-instance mutex).
AppMutex=Local\Kolonka.SingleInstance
CloseApplications=no

[Tasks]
Name: "autostart"; Description: "Start Kolonka when I sign in to Windows"; Flags: unchecked

[Files]
Source: "{#SourceDir}\Kolonka.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\Kolonka.Cli.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\README.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\scripts\allow-firewall.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "{#SourceDir}\browser-extension\extension\*"; DestDir: "{app}\browser-extension\extension"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Kolonka"; Filename: "{app}\Kolonka.exe"
Name: "{group}\Uninstall Kolonka"; Filename: "{uninstallexe}"

[Run]
; Firewall rule for the exes (UDP inbound for the receivers' timing/control packets). Hidden, runs elevated like the installer.
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\scripts\allow-firewall.ps1"" -Exe ""{app}\Kolonka.exe"",""{app}\Kolonka.Cli.exe"""; \
  Flags: runhidden waituntilterminated; StatusMsg: "Allowing Kolonka through the Windows Firewall..."
; Autostart is a per-user setting: let the app write its own HKCU Run value, as the user who started setup.
Filename: "{app}\Kolonka.exe"; Parameters: "--enable-autostart"; Flags: runasoriginaluser waituntilterminated runhidden; Tasks: autostart
Filename: "{app}\Kolonka.exe"; Description: "Start Kolonka now"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{app}\Kolonka.exe"; Parameters: "--remove-autostart"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveAutostart"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\scripts\allow-firewall.ps1"" -Exe ""{app}\Kolonka.exe"",""{app}\Kolonka.Cli.exe"" -Remove"; \
  Flags: runhidden waituntilterminated; RunOnceId: "RemoveFirewall"

; Settings and logs in %APPDATA%\Kolonka are deliberately kept on uninstall (they are the user's data).

[Code]
{ Upgrade in place: before files are replaced, ask a running Kolonka to quit cleanly (it tears the speakers down and saves its settings).
  The settings in %APPDATA%\Kolonka are never touched by an upgrade. The firewall rule is rewritten by the [Run] entry above on every install. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  Exe: String;
begin
  Result := '';
  Exe := ExpandConstant('{app}\Kolonka.exe');
  if FileExists(Exe) then
  begin
    Exec(Exe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(2500); { shutdown tears the receivers down; AppMutex still asks the user if it did not exit }
  end;
end;

{ Uninstall removes the program, its firewall rule and autostart entry (see [UninstallRun]). Settings and logs are the user's data:
  ask, default No, and skip the question for silent uninstalls. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
    if MsgBox('Also delete your Kolonka settings and logs?' + #13#10 + ExpandConstant('{userappdata}\Kolonka'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(ExpandConstant('{userappdata}\Kolonka'), True, True, True);
end;
