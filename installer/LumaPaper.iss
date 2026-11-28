#ifndef AppVersion
  #error Build with installer/Build-Installers.ps1
#endif
#if TargetArch == "x64"
  #define WindowsArch "x64compatible and not arm64"
#elif TargetArch == "arm64"
  #define WindowsArch "arm64"
#else
  #error Unsupported architecture
#endif

[Setup]
AppId={{F083AC10-118A-4358-BB8F-68B7D117671D}
AppName=LumaPaper
AppVersion={#AppVersion}
AppPublisher=MazingAn
AppPublisherURL=https://github.com/MazingAn/LumaPaper
AppUpdatesURL=https://github.com/MazingAn/LumaPaper/releases
DefaultDirName={localappdata}\Programs\LumaPaper
PrivilegesRequired=lowest
ArchitecturesAllowed={#WindowsArch}
ArchitecturesInstallIn64BitMode={#WindowsArch}
MinVersion=10.0.17763
AppMutex=Local\LumaPaper.Instance
CloseApplications=no
RestartApplications=no
DisableProgramGroupPage=yes
DisableDirPage=auto
UsePreviousTasks=yes
UninstallDisplayIcon={app}\LumaPaper.App.exe
VersionInfoVersion={#AppVersion}.0
VersionInfoDescription=LumaPaper Setup ({#TargetArch})
OutputBaseFilename=LumaPaper-{#AppVersion}-windows-{#TargetArch}-setup
WizardStyle=modern
Compression=lzma2/normal
SolidCompression=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[CustomMessages]
english.StartOnLogin=Start LumaPaper in the notification area when I sign in
chinesesimplified.StartOnLogin=登录 Windows 时在系统托盘启动 LumaPaper
english.StartupWriteFailed=Windows could not update your LumaPaper sign-in setting.
chinesesimplified.StartupWriteFailed=Windows 无法更新 LumaPaper 的登录启动设置。

[Tasks]
Name: "startup"; Description: "{cm:StartOnLogin}"

[InstallDelete]
Type: files; Name: "{app}\LumaPaper.App.dll"
Type: files; Name: "{app}\LumaPaper.App.deps.json"
Type: files; Name: "{app}\LumaPaper.App.runtimeconfig.json"
Type: files; Name: "{app}\LumaPaper.App.pdb"
Type: files; Name: "{app}\H.NotifyIcon.dll"
Type: files; Name: "{app}\H.NotifyIcon.WinUI.dll"

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\LumaPaper"; Filename: "{app}\LumaPaper.App.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\LumaPaper.App.exe"; Description: "{cm:LaunchProgram,LumaPaper}"; Flags: postinstall nowait skipifsilent

[Code]
const
  StartupKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  StartupValue = 'LumaPaper';

function StartupCommand: String;
begin
  Result := '"' + ExpandConstant('{app}\LumaPaper.App.exe') + '" --startup';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Existing, Previous: String;
begin
  if CurStep <> ssPostInstall then Exit;
  if RegValueExists(HKCU, StartupKey, StartupValue) then begin
    Previous := GetPreviousData('StartupCommand', '');
    if not RegQueryStringValue(HKCU, StartupKey, StartupValue, Existing) then Exit;
    if (CompareText(Existing, StartupCommand) <> 0) and
       ((Previous = '') or (CompareText(Existing, Previous) <> 0)) then begin
      Log('Keeping an existing startup command owned by another installation.');
      Exit;
    end;
  end;
  if WizardIsTaskSelected('startup') then begin
    if not RegWriteStringValue(HKCU, StartupKey, StartupValue, StartupCommand) then
      RaiseException(CustomMessage('StartupWriteFailed'));
  end else if RegValueExists(HKCU, StartupKey, StartupValue) then begin
    if not RegDeleteValue(HKCU, StartupKey, StartupValue) then
      RaiseException(CustomMessage('StartupWriteFailed'));
  end;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'StartupCommand', StartupCommand);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Existing: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  if RegQueryStringValue(HKCU, StartupKey, StartupValue, Existing) and
     (CompareText(Existing, StartupCommand) = 0) then
    RegDeleteValue(HKCU, StartupKey, StartupValue);
end;
