#ifndef AppVersion
  #error AppVersion must be supplied by publish-release.ps1
#endif
#ifndef PayloadDir
  #error PayloadDir must be supplied by publish-release.ps1
#endif

[Setup]
AppId={{57D2A16D-FF9A-4EA7-BF8D-9C2D4CE30C51}
AppName=TuneBar
AppVersion={#AppVersion}
AppPublisher=TuneBar
AppPublisherURL=https://github.com/YmiracleR/TuneBar
DefaultDirName={code:GetDefaultInstallDir}
UsePreviousAppDir=yes
AppendDefaultDirName=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.22000
DisableDirPage=auto
AlwaysShowDirOnReadyPage=yes
DisableProgramGroupPage=yes
CloseApplications=no
UninstallDisplayIcon={app}\TuneBar.exe
VersionInfoVersion={#AppVersion}
SetupIconFile={#PayloadDir}\Assets\AppIcon\TuneBar.ico
WizardStyle=modern dynamic windows11
OutputBaseFilename=TuneBar-{#AppVersion}-Setup
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zhcn"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "zhtw"; MessagesFile: "compiler:Languages\ChineseTraditional.isl"

[CustomMessages]
en.CloseTuneBar=Quit TuneBar from the notification area, then try again.
zhcn.CloseTuneBar=请从系统托盘退出 TuneBar，然后重试。
zhtw.CloseTuneBar=請從系統匣結束 TuneBar，然後重試。
en.ForceCloseTuneBar=Force TuneBar to close and continue installation?
zhcn.ForceCloseTuneBar=是否强制关闭 TuneBar 并继续安装？
zhtw.ForceCloseTuneBar=是否強制結束 TuneBar 並繼續安裝？
en.NewerVersion=This folder already contains a newer version of TuneBar. Run the installer for that version or a later one.
zhcn.NewerVersion=此目录中已有更新版本的 TuneBar。请使用该版本或更高版本的安装器。
zhtw.NewerVersion=此資料夾中已有較新版本的 TuneBar。請使用該版本或更新版本的安裝程式。
en.GetWebView2=Open the Microsoft download page for the WebView2 Runtime used by Settings
zhcn.GetWebView2=打开微软下载页，获取设置界面所需的 WebView2 Runtime
zhtw.GetWebView2=開啟 Microsoft 下載頁面，取得設定介面所需的 WebView2 Runtime

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{userprograms}\TuneBar"; Filename: "{app}\TuneBar.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\TuneBar.exe"; Description: "{cm:LaunchProgram,TuneBar}"; WorkingDir: "{app}"; Flags: postinstall nowait skipifsilent
Filename: "https://developer.microsoft.com/microsoft-edge/webview2/#download-section"; Description: "{cm:GetWebView2}"; Flags: postinstall shellexec nowait skipifsilent; Check: not WebView2Installed

[Code]
const
  InvalidHandle = -1;
  ReadWriteAccess = $C0000000;
  OpenAlways = 4;
  NormalFile = $80;
  InstallFolderName = 'TuneBar';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  WebView2RuntimeKey = 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

var
  InstanceLock: THandle;
  OriginalDirBrowseClick: TNotifyEvent;
  UpgradingBarTune: Boolean;

function CreateFileForLock(FileName: String; Access, ShareMode, Security, CreationMode, Attributes: Cardinal;
  Template: THandle): THandle;
  external 'CreateFileW@kernel32.dll stdcall';

function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function GetCurrentProcessId: Cardinal;
  external 'GetCurrentProcessId@kernel32.dll stdcall';

function ProcessIdToSessionId(ProcessId: Cardinal; var SessionId: Cardinal): Boolean;
  external 'ProcessIdToSessionId@kernel32.dll stdcall';

function GetDefaultInstallDir(Param: String): String;
begin
  if DirExists('D:\') then
    Result := 'D:\Program Files\' + InstallFolderName
  else
    Result := ExpandConstant('{localappdata}\Programs\') + InstallFolderName;
end;

procedure BrowseInstallDir(Sender: TObject);
var
  PreviousDir, SelectedDir, ParentDir: String;
begin
  PreviousDir := WizardForm.DirEdit.Text;
  OriginalDirBrowseClick(Sender);
  if WizardForm.DirEdit.Text = PreviousDir then
    Exit;

  // The native dialog also appends the name when the selected folder already has it.
  SelectedDir := RemoveBackslashUnlessRoot(WizardForm.DirEdit.Text);
  ParentDir := ExtractFileDir(SelectedDir);
  if (CompareText(ExtractFileName(SelectedDir), InstallFolderName) = 0) and
      (CompareText(ExtractFileName(ParentDir), InstallFolderName) = 0) then
    WizardForm.DirEdit.Text := ParentDir;
end;

procedure InitializeWizard;
begin
  OriginalDirBrowseClick := WizardForm.DirBrowseButton.OnClick;
  WizardForm.DirBrowseButton.OnClick := @BrowseInstallDir;
end;

function AcquireInstanceLock: Boolean;
var
  Directory: String;
begin
  Result := True;
  if InstanceLock <> 0 then
    Exit;

  // Both versions use the same lock during an upgrade.
  Directory := ExpandConstant('{localappdata}\BarTune');
  if ForceDirectories(Directory) then
    InstanceLock := CreateFileForLock(AddBackslash(Directory) + 'BarTune.lock',
      ReadWriteAccess, 0, 0, OpenAlways, NormalFile, 0);

  if InstanceLock = InvalidHandle then
    InstanceLock := 0;
  Result := InstanceLock <> 0;
end;

procedure StopInSession(Executable: String; SessionId: Cardinal);
var
  Arguments: String;
  ExitCode: Integer;
begin
  Arguments := '/F /FI "SESSION eq ' + IntToStr(SessionId) + '" /FI "USERNAME eq ' +
    GetUserNameString + '" /IM ' + Executable;
  if Exec(ExpandConstant('{sys}\taskkill.exe'), Arguments, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
    Log(Executable + ' termination exit code: ' + IntToStr(ExitCode));
end;

function AcquireInstallLock: Boolean;
var
  SessionId: Cardinal;
  Attempt: Integer;
begin
  Result := AcquireInstanceLock;
  if Result or WizardSilent then
    Exit;

  if SuppressibleMsgBox(CustomMessage('ForceCloseTuneBar'), mbConfirmation,
      MB_YESNO or MB_DEFBUTTON2, IDNO) <> IDYES then
    Exit;

  if not ProcessIdToSessionId(GetCurrentProcessId, SessionId) then
    Exit;

  StopInSession('TuneBar.exe', SessionId);
  StopInSession('BarTune.exe', SessionId);

  for Attempt := 1 to 20 do
  begin
    Result := AcquireInstanceLock;
    if Result then
      Exit;
    Sleep(100);
  end;
end;

procedure ReleaseInstanceLock;
begin
  if InstanceLock <> 0 then
  begin
    CloseHandle(InstanceLock);
    InstanceLock := 0;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  InstalledVersion, LegacyVersion, SetupVersion: Int64;
  HasVersion: Boolean;
begin
  Result := '';
  if not AcquireInstallLock then
  begin
    Result := CustomMessage('CloseTuneBar');
    Exit;
  end;
  HasVersion := GetPackedVersion(ExpandConstant('{app}\TuneBar.exe'), InstalledVersion);
  UpgradingBarTune := GetPackedVersion(ExpandConstant('{app}\BarTune.exe'), LegacyVersion);
  if UpgradingBarTune and (not HasVersion or (ComparePackedVersion(LegacyVersion, InstalledVersion) > 0)) then
    InstalledVersion := LegacyVersion;
  if (HasVersion or UpgradingBarTune) and GetPackedVersion(ExpandConstant('{srcexe}'), SetupVersion) and
      (ComparePackedVersion(InstalledVersion, SetupVersion) > 0) then
  begin
    ReleaseInstanceLock;
    Result := CustomMessage('NewerVersion');
  end;
end;

procedure FinishBarTuneUpgrade;
var
  OldExecutable, StartupCommand, CurrentCommand: String;
begin
  OldExecutable := ExpandConstant('{app}\BarTune.exe');
  if RegQueryStringValue(HKCU, RunKey, 'BarTune', StartupCommand) and
      (CompareText(StartupCommand, '"' + OldExecutable + '"') = 0) then
  begin
    if not RegQueryStringValue(HKCU, RunKey, 'TuneBar', CurrentCommand) and
        not RegWriteStringValue(HKCU, RunKey, 'TuneBar', '"' + ExpandConstant('{app}\TuneBar.exe') + '"') then
      Exit;
    RegDeleteValue(HKCU, RunKey, 'BarTune');
  end;
  if DeleteFile(OldExecutable) then
    DeleteFile(ExpandConstant('{userprograms}\BarTune.lnk'));
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if UpgradingBarTune then
      FinishBarTuneUpgrade;
    ReleaseInstanceLock;
  end;
end;

procedure DeinitializeSetup;
begin
  ReleaseInstanceLock;
end;

function InitializeUninstall: Boolean;
begin
  Result := AcquireInstanceLock;
  if not Result then
    SuppressibleMsgBox(CustomMessage('CloseTuneBar'), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  StartupCommand, InstalledCommand: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    InstalledCommand := '"' + ExpandConstant('{app}\TuneBar.exe') + '"';
    if RegQueryStringValue(HKCU, RunKey, 'TuneBar', StartupCommand) and
        (CompareText(StartupCommand, InstalledCommand) = 0) then
      RegDeleteValue(HKCU, RunKey, 'TuneBar');
  end;
end;

procedure DeinitializeUninstall;
begin
  ReleaseInstanceLock;
end;

function WebView2Installed: Boolean;
var
  Version: String;
begin
  Result := (RegQueryStringValue(HKLM32, WebView2RuntimeKey, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, WebView2RuntimeKey, 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0'));
end;
