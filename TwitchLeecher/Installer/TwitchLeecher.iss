; The Windows installer, made with Inno Setup 6 from a finished publish folder:
;   ISCC /DPublishDir=<full path of the publish folder> TwitchLeecher.iss
; It installs for the current user only: no admin rights, and an installed 3.x is left alone. Both use the same settings.

#ifndef PublishDir
  #error Pass the publish folder: /DPublishDir=<full path>
#endif

#define AppName "Twitch Leecher DX"
#define AppVersion GetStringFileInfo(PublishDir + "\TwitchLeecher.exe", "FileVersion")

[Setup]
; never change the AppId: it is how a newer version finds the installed one
AppId={{A2F9C3D4-7B61-4E0A-9C58-41D6E37F0B92}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisherURL=https://github.com/schneidermanuel/TwitchLeecher-Dx
VersionInfoVersion={#AppVersion}
PrivilegesRequired=lowest
DefaultDirName={autopf}\Twitch Leecher DX 4
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\Resources\Images\TL_Icon.ico
UninstallDisplayIcon={app}\TwitchLeecher.exe
OutputDir=..\..\installer
OutputBaseFilename=twitchleecher-dx-{#AppVersion}-setup

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "de"; MessagesFile: "compiler:Languages\German.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "fr"; MessagesFile: "compiler:Languages\French.isl"
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; "4" tells it apart from an installed 3.x
Name: "{autoprograms}\{#AppName} 4"; Filename: "{app}\TwitchLeecher.exe"
Name: "{autodesktop}\{#AppName} 4"; Filename: "{app}\TwitchLeecher.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\TwitchLeecher.exe"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

// Asks to close the running app first. Otherwise Setup stops halfway on Windows on ARM, where it can't close the app
// itself, and the uninstaller leaves the files that are in use.
// Not the AppMutex directive: that would also end a silent update, where Setup closes the app without asking.
function AskToCloseApp(const Question: String): Boolean;
begin
  Result := True;
  while Result and CheckForMutexes('TwitchLeecher') do
    Result := MsgBox(FmtMessage(Question, ['{#AppName}']), mbError, MB_OKCANCEL) = IDOK;
end;

function InitializeSetup: Boolean;
begin
  Result := WizardSilent or AskToCloseApp(SetupMessage(msgSetupAppRunningError));
end;

function InitializeUninstall: Boolean;
begin
  Result := UninstallSilent or AskToCloseApp(SetupMessage(msgUninstallAppRunningError));
end;

// "Start with Windows" is set by the app itself (AutoStart.cs), so remove it here, but only when it starts this copy.
// The settings, the sign-in and the downloads stay.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
begin
  if (CurUninstallStep = usUninstall) and RegQueryStringValue(HKCU, RunKey, 'TwitchLeecher', Command)
    and (Pos(Lowercase(ExpandConstant('{app}\')), Lowercase(Command)) > 0) then
    RegDeleteValue(HKCU, RunKey, 'TwitchLeecher');
end;
