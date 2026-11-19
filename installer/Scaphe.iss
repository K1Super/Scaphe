#define AppName "中国时间"
#define AppExeName "Scaphe.exe"

[Setup]
AppId={{8D145E3B-FF77-4815-83CF-D22E9829C293}
AppName={#AppName}
AppVerName={#AppName}
AppPublisher=Scaphe
DefaultDirName={localappdata}\Programs\Scaphe
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=Scaphe-Setup
SetupIconFile=..\Assets\Scaphe.ico
UninstallDisplayIcon={app}\{#AppExeName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
UsePreviousAppDir=yes
AllowNoIcons=yes
SetupLogging=yes
CloseApplications=no
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\artifacts\publish\win-x64\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent; Check: ShouldOfferLaunch

[Code]
const
  RuntimeDownloadUrl = 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe';

var
  WasRunning: Boolean;

function HasRuntime10Under(const RootDir: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if not DirExists(RootDir) then
    Exit;

  if FindFirst(RootDir + '\10.*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Exit;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

// 应用目标为 net10.0，主版本不跨级回滚，因此只接受 10.x 桌面运行时。
function HasDesktopRuntime10(): Boolean;
var
  RuntimeRoot: String;
begin
  Result := HasRuntime10Under(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App'));
  if Result then
    Exit;

  RuntimeRoot := GetEnv('DOTNET_ROOT');
  if RuntimeRoot <> '' then
    Result := HasRuntime10Under(RuntimeRoot + '\shared\Microsoft.WindowsDesktop.App');
end;

function InitializeSetup(): Boolean;
var
  ErrorCode: Integer;
begin
  Result := HasDesktopRuntime10();
  if Result then
    Exit;

  if not WizardSilent then
  begin
    if MsgBox('未检测到 .NET 10 Desktop Runtime。' + #13#10 + #13#10 +
              '本应用需要该运行时才能启动。是否打开微软官方下载页面？' + #13#10 +
              '安装完成后请重新运行本安装程序。',
              mbConfirmation, MB_YESNO) = IDYES then
      ShellExec('open', RuntimeDownloadUrl, '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
  end;
  Result := False;
end;

function RunKeyPath(): String;
begin
  Result := 'Software\Microsoft\Windows\CurrentVersion\Run';
end;

function AppExePath(): String;
begin
  Result := ExpandConstant('{app}\Scaphe.exe');
end;

function IsAppRunning(): Boolean;
begin
  Result := CheckForMutexes('Local\Scaphe.SingleInstance,Scaphe.SingleInstance');
end;

procedure QuitRunningInstance();
var
  ResultCode: Integer;
begin
  if FileExists(AppExePath()) then
    Exec(AppExePath(), '--quit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

procedure WaitForInstanceExit();
var
  Attempt: Integer;
begin
  // 退出信号是异步投递的，必须等实例真正释放文件后再覆盖或删除。
  for Attempt := 1 to 50 do
  begin
    if not IsAppRunning() then
      Exit;
    Sleep(100);
  end;
end;

function ShouldOfferLaunch(): Boolean;
begin
  Result := not WasRunning;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  NeedsRestart := False;
  // 互斥体检测用于决定安装后是否自动恢复运行，退出动作始终执行以免文件被占用。
  WasRunning := IsAppRunning();
  QuitRunningInstance();
  WaitForInstanceExit();
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  RunValue: String;
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    // 用户此前开启过开机启动时，把注册表路径迁移到安装目录，保持原有意图。
    if RegQueryStringValue(HKCU, RunKeyPath(), 'Scaphe', RunValue) then
      RegWriteStringValue(HKCU, RunKeyPath(), 'Scaphe', '"' + AppExePath() + '"');

    if WasRunning and not WizardSilent then
      Exec(AppExePath(), '', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RunValue: String;
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    if FileExists(AppExePath()) then
      Exec(AppExePath(), '--quit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    WaitForInstanceExit();
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    // 只清理指向本安装目录的自启项，避免误删仍在使用的便携版配置。
    if RegQueryStringValue(HKCU, RunKeyPath(), 'Scaphe', RunValue) and
       (CompareText(RemoveQuotes(RunValue), AppExePath()) = 0) then
      RegDeleteValue(HKCU, RunKeyPath(), 'Scaphe');

    if not UninstallSilent then
    begin
      if MsgBox('是否同时删除配置与窗口位置？', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(ExpandConstant('{localappdata}\Scaphe'), True, True, True);
    end;
  end;
end;
