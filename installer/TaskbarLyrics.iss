#ifndef AppVersion
  #error AppVersion must be supplied by publish-release.ps1
#endif
#ifndef PayloadDir
  #error PayloadDir must be supplied by publish-release.ps1
#endif

[Setup]
AppId={{57D2A16D-FF9A-4EA7-BF8D-9C2D4CE30C51}
AppName=BarTune
AppVersion={#AppVersion}
AppPublisher=BarTune
AppPublisherURL=https://github.com/YmiracleR/BarTune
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
UninstallDisplayIcon={app}\BarTune.exe
VersionInfoVersion={#AppVersion}
SetupIconFile={#PayloadDir}\Assets\AppIcon\BarTune.ico
WizardStyle=modern dynamic windows11
OutputBaseFilename=BarTune-{#AppVersion}-Setup
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "zhcn"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "zhtw"; MessagesFile: "compiler:Languages\ChineseTraditional.isl"

[CustomMessages]
en.CloseBarTune=Quit BarTune from the notification area, then try again.
zhcn.CloseBarTune=请从系统托盘退出 BarTune，然后重试。
zhtw.CloseBarTune=請從系統匣結束 BarTune，然後重試。
en.ForceCloseBarTune=Force BarTune to close and continue installation?
zhcn.ForceCloseBarTune=是否强制关闭 BarTune 并继续安装？
zhtw.ForceCloseBarTune=是否強制結束 BarTune 並繼續安裝？
en.NewerVersion=This folder already contains a newer version of BarTune. Run the installer for that version or a later one.
zhcn.NewerVersion=此目录中已有更新版本的 BarTune。请使用该版本或更高版本的安装器。
zhtw.NewerVersion=此資料夾中已有較新版本的 BarTune。請使用該版本或更新版本的安裝程式。
en.GetWebView2=Open the Microsoft download page for the WebView2 Runtime used by Settings
zhcn.GetWebView2=打开微软下载页，获取设置界面所需的 WebView2 Runtime
zhtw.GetWebView2=開啟 Microsoft 下載頁面，取得設定介面所需的 WebView2 Runtime

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{userprograms}\BarTune"; Filename: "{app}\BarTune.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\BarTune.exe"; Description: "{cm:LaunchProgram,BarTune}"; WorkingDir: "{app}"; Flags: postinstall nowait skipifsilent
Filename: "https://developer.microsoft.com/microsoft-edge/webview2/#download-section"; Description: "{cm:GetWebView2}"; Flags: postinstall shellexec nowait skipifsilent; Check: not WebView2Installed

[Code]
const
  InvalidHandle = -1;
  ReadWriteAccess = $C0000000;
  OpenAlways = 4;
  NormalFile = $80;
  InstallFolderName = 'BarTune';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  WebView2RuntimeKey = 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

var
  InstanceLock: THandle;
  OriginalDirBrowseClick: TNotifyEvent;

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

  // Share BarTune's per-user lock while replacing files.
  Directory := ExpandConstant('{localappdata}\BarTune');
  if ForceDirectories(Directory) then
    InstanceLock := CreateFileForLock(AddBackslash(Directory) + 'BarTune.lock',
      ReadWriteAccess, 0, 0, OpenAlways, NormalFile, 0);

  if InstanceLock = InvalidHandle then
    InstanceLock := 0;
  Result := InstanceLock <> 0;
end;

function AcquireInstallLock: Boolean;
var
  SessionId: Cardinal;
  Arguments: String;
  Attempt, ExitCode: Integer;
begin
  Result := AcquireInstanceLock;
  if Result or WizardSilent then
    Exit;

  if SuppressibleMsgBox(CustomMessage('ForceCloseBarTune'), mbConfirmation,
      MB_YESNO or MB_DEFBUTTON2, IDNO) <> IDYES then
    Exit;

  if not ProcessIdToSessionId(GetCurrentProcessId, SessionId) then
    Exit;

  Arguments := '/F /FI "SESSION eq ' + IntToStr(SessionId) + '" /FI "USERNAME eq ' +
    GetUserNameString + '" /IM BarTune.exe';
  if Exec(ExpandConstant('{sys}\taskkill.exe'), Arguments, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then
    Log('BarTune termination exit code: ' + IntToStr(ExitCode));

  // Check the lock even if taskkill did not find BarTune.exe.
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
  InstalledVersion, SetupVersion: Int64;
begin
  Result := '';
  if not AcquireInstallLock then
    Result := CustomMessage('CloseBarTune')
  else if GetPackedVersion(ExpandConstant('{app}\BarTune.exe'), InstalledVersion) and
      GetPackedVersion(ExpandConstant('{srcexe}'), SetupVersion) and
      (ComparePackedVersion(InstalledVersion, SetupVersion) > 0) then
  begin
    ReleaseInstanceLock;
    Result := CustomMessage('NewerVersion');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    ReleaseInstanceLock;
end;

procedure DeinitializeSetup;
begin
  ReleaseInstanceLock;
end;

function InitializeUninstall: Boolean;
begin
  Result := AcquireInstanceLock;
  if not Result then
    SuppressibleMsgBox(CustomMessage('CloseBarTune'), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  StartupCommand, InstalledCommand: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    InstalledCommand := '"' + ExpandConstant('{app}\BarTune.exe') + '"';
    if RegQueryStringValue(HKCU, RunKey, 'BarTune', StartupCommand) and
        (CompareText(StartupCommand, InstalledCommand) = 0) then
      RegDeleteValue(HKCU, RunKey, 'BarTune');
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
