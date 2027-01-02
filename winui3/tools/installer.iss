; ═══════════════════════════════════════════════════════════════════════════════
; Yomori · 安装程序（Inno Setup 6）
;
; 被 CI 调用（build.yml）：ISCC 传 MyAppVersion / SrcDir / OutDir / IconFile。
;   ISCC.exe winui3\tools\installer.iss /DMyAppVersion=2.1.0 /DSrcDir=<abs>\dist\app /DOutDir=<abs>\dist
; ⚠️ SrcDir / OutDir 请传**绝对路径** —— 相对路径会被当成「相对本脚本所在目录」解析。
;
; 默认装到公共目录 Program Files\Yomori。主程序 app.manifest 是 requireAdministrator
; （双击即由系统提权），所以往安装目录写 config.json / logs 没问题。
;
; 数据（config.json / logs / runtime_stats）不在 [Files] 里，因此：
;   · 升级安装 = 覆盖程序文件、保留配置；
;   · 卸载后配置和日志也会留在安装目录，需要清掉自己删。
;
; 安装向导结束前调用 `Yomori.exe --deploy-agent` 准备被控端代理副本，
; 并为已配置的本机通道登记登录自启。没有目标账户时只准备副本，不猜账户。
; 升级在写入之前检查主界面与后台已退出，并停止、核验旧代理。未停妥则中止。
;
; ── 为什么还要「改编译器模板」这一步（见 build.yml 的「让安装包强制要求管理员」）──
;   Inno 的引导器（SetupLdr.e32/e64）清单里写死 asInvoker，PrivilegesRequired=admin
;   只是让它在**自己启动之后**再 runas 提权一次 —— 于是双击后先出向导、过一会儿才弹
;   UAC，而主程序是 requireAdministrator（双击立刻弹）。两者体验不一致，且在
;   「双击后才发现没权限」的场景下已经晚了。
;   所以 CI 会先把 SetupLdr 的清单改成 requireAdministrator 再编译，下面那句
;   DisablePrecompiledFileVerifications 就是为这一步准备的（6.7 起会校验模板哈希）。
;   ⚠️ 不要试图改**编好的** setup.exe：它是「PE + 尾部追加的安装数据」，
;      mt.exe / UpdateResource 都会把追加数据整段丢掉，产物只剩 1MB 的残骸。
; ═══════════════════════════════════════════════════════════════════════════════

#ifndef MyAppVersion
  #define MyAppVersion "0.0.0"
#endif

#ifndef SrcDir
  #define SrcDir "dist\app"
#endif

#ifndef OutDir
  #define OutDir "dist"
#endif

; 留空 = 不设安装程序图标（默认图标）
#ifndef IconFile
  #define IconFile ""
#endif

; 中文语言文件：**随仓库入库**（winui3/tools/lang/ChineseSimplified.isl），不在构建时下载。
;
; 教训（2026-10-30）：以前从 issrc 仓库的 Unofficial 目录现场拉这个文件，拉不到就静默
; 退回英文向导、构建照样通过。而 2026-06-23 上游把这个翻译提升为**正式翻译**、挪到了
; Files\Languages\ 下 —— 旧地址从此 404，于是之后每一个安装包都是英文的，没人发现。
; 现在文件在仓库里，缺了就是编译错误（而不是"悄悄变英文"）。
;
; 相对路径按**脚本所在目录**解析（与 Source 一致），所以本地编译不需要额外参数；
; CI 仍传绝对路径。
#ifndef LangFile
  #define LangFile "lang\ChineseSimplified.isl"
#endif

#define MyAppName "Yomori"
#define MyAppExe "Yomori.exe"
#define MyAppPublisher "AITNR"
; 仓库地址（产品已从 Anigame-script-manager 改名为 Yomori，旧名会 301 跳转 —— 这里写新名）
#define MyAppURL "https://github.com/AITNR/Yomori"

; 改名前（v2.1.1 及更早）的默认安装目录和程序名。
#define LegacyDirName "YukinoChan"
#define LegacyAppExe "YukinoChan.exe"

[Setup]
AppId={{D7A2C45E-9F3B-4A61-8C2D-1E5B7F0A93C6}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoProductTextVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
; ⚠️ 别写 UpdatesInfoURL / AppUpdatesInfoURL —— 这指令在新版 Inno 才有，
;    runner 上装的版本（6.2.x）不认，编译直接 abort。

; 首次安装默认用 Program Files，升级由目录解析函数选择原目录。
DefaultDirName={code:GetDefaultInstallDir}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
DisableDirPage=no

; 由 GetDefaultInstallDir 复用已验证的目录，并处理改名前的默认安装路径。
UsePreviousAppDir=no

; 装到 Program Files 就要管理员：不降权装到用户目录（那样数据与程序就分家了）
PrivilegesRequired=admin
; ⚠️ 不要加 PrivilegesRequiredOverridesAllowed —— 它允许 `setup.exe /LOWEST` 强行按
;    非管理员方式装到用户目录，跟「装到 Program Files」这个前提冲突，也绕过了本文件要求的提权。

; 6.7 起编译器会校验 SetupLdr.e32/e64 的哈希（.issig）；CI 为了让安装包自带
; requireAdministrator 会先改它们的清单，所以这里必须放行。
; 老版本（<6.7）没有这项校验，也不需要这条指令（写了反而报未知指令）。
#if Ver >= EncodeVer(6,7,0)
DisablePrecompiledFileVerifications=setupldr
#endif

ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern dynamic
Compression=lzma2/max
SolidCompression=yes
; Keep the shared runtime and both standalone workspace executables in one dictionary.
; The 64-bit compressor uses about 4 GiB. Framework-dependent packages keep the default.
#if FileExists(AddBackslash(SrcDir) + "System.Private.CoreLib.dll") && FileExists(AddBackslash(SrcDir) + "server\Yomori.Host.exe")
LZMADictionarySize=393216
#endif
LZMAUseSeparateProcess=yes
OutputBaseFilename=Yomori-{#MyAppVersion}-setup
OutputDir={#OutDir}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExe}
SetupLogging=yes
UninstallLogging=yes
; Restart Manager 根据安装文件路径检查占用，包含主控目录里的 Vulkan 运行时。
CloseApplications=yes
; 禁止重启管理器自动重放旧命令行。完成页只启动无参主程序。
RestartApplications=no

; ⚠️ 别写 VersionInfoVersion：CI 传的版本可能是 2.0.0-dev.42 这种带后缀的，
;    Inno 只接受纯点分数字，写了会编译失败。

#if IconFile != ""
SetupIconFile={#IconFile}
#endif

; 恒有中文（单语言 → 不弹语言选择框）。文件缺失时 ISCC 会直接报错，
; 这正是要的：宁可构建红，也不要再发出一个英文向导的安装包。
[Languages]
Name: "chinesesimplified"; MessagesFile: "{#LangFile}"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加图标："

[InstallDelete]
; 清除旧安装包铺设的 .NET 代理目录，目标会话副本由代理部署流程迁移。
Type: filesandordirs; Name: "{app}\agent"

[Files]
; 主程序与其余文件：照旧全部覆盖（ignoreversion 是有意的 —— 界面/服务里的时间戳不可靠）。
; UU 修复载荷单列，按内容决定是否更新；同时显式排除用户运行期文件（config.json / init-wizard.json / logs / runtime_stats），
; 避免本地曾试跑 dist\app\Yomori.exe 后打包进安装包、覆盖用户既有配置。
Source: "{#SrcDir}\*"; DestDir: "{app}"; Excludes: "\uu_session_fix.dll,\config.json,\config.broken.json,\config.json*.tmp,\init-wizard.json,\logs\*,\runtime_stats\*"; Flags: recursesubdirs createallsubdirs ignoreversion

; GUI 操作录制 / 回放脚本（2026-12-01）：装到公共目录，代理在目标会话里以脚本任务
; 调用它们。录的是控件身份（ControlType + Name + AutomationId + 同名序号）而不是
; 屏幕坐标，换分辨率 / DPI / 窗口位置后回放仍能命中原控件。
; 来源用本脚本所在目录（tools\）的相对路径 —— 它们不随主控 publish 产物走。
Source: "GuiRecord.ps1"; DestDir: "{commonappdata}\Yomori\gui"; Flags: ignoreversion
Source: "GuiReplay.ps1"; DestDir: "{commonappdata}\Yomori\gui"; Flags: ignoreversion
; G1：标注点换算与回放脚本共用同一份实现（Add-Type 加载）；夹具 JSON 便于用户照格式改。
Source: "GuiLocatorMath.cs"; DestDir: "{commonappdata}\Yomori\gui"; Flags: ignoreversion
Source: "GuiProfile-Sample.json"; DestDir: "{commonappdata}\Yomori\gui"; Flags: ignoreversion
; G2 模板匹配：回放脚本 Add-Type 加载它；夹具 JSON 演示 scaleMin/scaleMax 写法
Source: "GuiTemplateMatch.cs"; DestDir: "{commonappdata}\Yomori\gui"; Flags: ignoreversion
Source: "GuiProfile-Template-Sample.json"; DestDir: "{commonappdata}\Yomori\gui"; Flags: ignoreversion

; UU 远程修复载荷（uu_session_fix.dll）——**刻意不放进普通 [Files] 条目**。
;
; 这个 DLL 在「UU 远程修复」开启时会被注入 `GameViewerService`（SYSTEM 常驻服务）。
; 只要它出现在安装列表里，Inno 的占用检查（关闭应用/重启管理器）就会把该服务列进
; 「需要关闭的应用」，用户被迫停服务 —— 而停 UU 服务 = 断远控，正好是修复功能要治的那件事；
; 更荒唐的是，多数升级里这个 DLL 根本没有变化。
;
; 所以改成 dontcopy 提取到临时目录，由 [Code] 的 InstallUuFixPayload 比对内容后决定是否落盘：
;   · 文件不在安装列表 ⇒ 不参与占用检查 ⇒ 不会出现那条提示；
;   · 内容一致 ⇒ 一个字节都不写，服务不受影响；
;   · 内容不同 ⇒ 直接覆盖；被占用则排到下次启动时替换（不停服务、不断远控）。
; 代价：手工落盘的文件不进卸载日志，所以 [UninstallDelete] 里补了登记。
Source: "{#SrcDir}\uu_session_fix.dll"; DestDir: "{tmp}"; Flags: dontcopy

[Icons]
; 图标统一指向 exe 自己（ApplicationIcon 编译期嵌入 icon.ico），不再依赖外部 .ico 副本 ——
; 升级安装时若换了图标，这里也不会漏改。
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"; IconFilename: "{app}\{#MyAppExe}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"; Parameters: "/LOG"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"; IconFilename: "{app}\{#MyAppExe}"; Tasks: desktopicon

; ⚠️ 必须带 runascurrentuser —— 少了它会报「CreateProcess failed; code 740 请求的操作需要提升」。
;    Inno 对带 postinstall 的 [Run] 条目**默认用 runasoriginaluser**（提权之前那个普通令牌，
;    即 explorer 的 medium 完整性级别）。而主程序 app.manifest 是 requireAdministrator，
;    拿普通令牌 CreateProcess 一定被拒 → 用户点「完成」就弹错误框，程序反而没起来。
;    （日志里能直接看到 `Run as: Original user` 紧跟 `code 740`。）
;    runascurrentuser = 继承 Setup 自己的令牌；Setup 本身就是管理员，所以必定能启动。
[Run]
Filename: "{app}\{#MyAppExe}"; Description: "安装完成后启动 {#MyAppName}"; Flags: nowait postinstall runascurrentuser skipifsilent

[UninstallDelete]
; 代理副本与自启项是「安装时自动部署」的产物（不归 [Files] 管），卸载要自己收尾：
; 否则程序文件删干净了，ProgramData 里还留着 73MB 副本，外加一个永远指向不存在程序的
; 启动项 —— 那东西会让每个账户登录时都白试一次。
;
; ⚠️ 只删 agent 子目录，**不要**删整个 {commonappdata}\Yomori：那里还有指令桥 rdp\，
;    里面是任务状态、耗时统计与日志，属于用户数据，卸载程序不该替用户清。
;
; 代理目录由 [Code] 的 CurUninstallStepChanged(usPostUninstall) 清理，
; 先结束代理进程和删除自启任务，再处理可能被占用的副本。
Type: files; Name: "{commonstartup}\Yomori RDP 会话代理.lnk"
; 改名前（v2.1.1 及更早）留下的自启项：指向 %ProgramData%\YukinoChan\agent，
; 那份副本早就没人创建了，留着只会让每个账户登录时白试一次。
Type: files; Name: "{commonstartup}\雪乃酱 RDP 会话代理.lnk"
Type: files; Name: "{commonstartup}\YukinoChan RDP 会话代理.lnk"
; GUI 录制 / 回放脚本是安装时落盘的程序文件，不是用户的录制数据 ——
; 用户录的 JSON 也在这个目录下，卸载时一并清掉（避免留下一堆指向旧控件的配置）。
Type: filesandordirs; Name: "{commonappdata}\Yomori\gui"
; P7：Rust 载荷（{app}\agent-rust\）与它部署出的副本同属"安装时产生、不归用户"的东西。
Type: filesandordirs; Name: "{app}\agent-rust"

; UU 修复载荷是 [Code] 手工落盘的（见 [Files] 里那条 dontcopy），不在 Inno 的卸载日志里，
; 不补这两条的话卸载会把它们留在 Program Files 里。
; .new 是「被占用、已排到下次启动替换」时的临时件，正常情况下不存在。
Type: files; Name: "{app}\uu_session_fix.dll"
Type: files; Name: "{app}\uu_session_fix.dll.new"

[Code]
const
  InstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{D7A2C45E-9F3B-4A61-8C2D-1E5B7F0A93C6}_is1';
function CopyPayloadW(ExistingFile, NewFile: String; FailIfExists: LongInt): LongInt;
  external 'CopyFileW@kernel32.dll stdcall';
function RemoveEmptyDirectoryW(Directory: String): LongInt;
  external 'RemoveDirectoryW@kernel32.dll stdcall';
function GetMaintenanceFileAttributes(Path: String): DWORD;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function GetMaintenanceProcessID(): DWORD;
  external 'GetCurrentProcessId@kernel32.dll stdcall';
function OpenHostFile(Name: String; Access, Share, Security, Creation, Flags, Template: DWORD): Integer;
  external 'CreateFileW@kernel32.dll stdcall';
function CloseHostFile(Handle: Integer): LongBool;
  external 'CloseHandle@kernel32.dll stdcall';
type
  TWorkspaceFileInfo = record
    Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
      Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow: DWORD;
  end;
function WorkspaceFileInfo(Handle: Integer; var Info: TWorkspaceFileInfo): LongBool;
  external 'GetFileInformationByHandle@kernel32.dll stdcall';
procedure OutputMaintenanceDebugString(Text: String);
  external 'OutputDebugStringW@kernel32.dll stdcall';

var
  AiPage: TInputOptionWizardPage;
  InstallMcp, McpNotSaved: Boolean;
  MaintenanceFilename, MaintenanceLogPath: String;
  MaintenanceErrors: Integer;
  SuggestedInstallDir, RegisteredInstallDir, InstallDirProblem: String;
  WorkspaceProblem: String;
  HasExplicitInstallDir: Boolean;

function AppendMaintenanceLine(const Path, Line: String): Boolean;
var
  Lines: TArrayOfString;
begin
  Result := False;
  try
    if not ForceDirectories(ExtractFileDir(Path)) then
      Exit;
    SetArrayLength(Lines, 1);
    Lines[0] := Line;
    Result := SaveStringsToUTF8File(Path, Lines, True);
  except
    OutputMaintenanceDebugString('[yomori-maintenance] log write failed: ' + GetExceptionMessage);
  end;
end;

procedure MaintenanceLog(const Stage, Detail: String);
var
  Line, Candidate: String;
begin
  Line := Copy(Detail, 1, 768);
  StringChangeEx(Line, #13, ' ', True);
  StringChangeEx(Line, #10, ' ', True);
  Line := '[yomori-maintenance] ' + Stage + ' ' + Line;
  Log(Line);
  if ExpandConstant('{log}') <> '' then
    Exit;

  Line := GetDateTimeString('yyyy-mm-dd hh:nn:ss', '-', ':') + ' ' + Line;
  if MaintenanceLogPath <> '' then
    if AppendMaintenanceLine(MaintenanceLogPath, Line) then
      Exit;

  if MaintenanceFilename = '' then
    MaintenanceFilename := 'installer-' + GetDateTimeString('yyyymmdd-hhnnss', '-', ':') + '-' +
      IntToStr(Integer(GetMaintenanceProcessID())) + '.log';
  Candidate := ExpandConstant('{commonappdata}\Yomori\logs\') + MaintenanceFilename;
  if AppendMaintenanceLine(Candidate, Line) then
  begin
    MaintenanceLogPath := Candidate;
    Exit;
  end;

  Candidate := ExpandConstant('{localappdata}\Yomori\diagnostics\') + MaintenanceFilename;
  if AppendMaintenanceLine(Candidate, Line + ' (ProgramData log unavailable)') then
  begin
    MaintenanceLogPath := Candidate;
    Exit;
  end;
  OutputMaintenanceDebugString(Line);
end;

procedure MaintenanceError(const Stage, Detail: String);
begin
  MaintenanceErrors := MaintenanceErrors + 1;
  MaintenanceLog(Stage, 'error ' + Detail);
end;

procedure LogCommandLines(const Stage, Stream: String; const Lines: TArrayOfString);
var
  Index, Count: Integer;
begin
  Count := GetArrayLength(Lines);
  for Index := 0 to Count - 1 do
  begin
    // 留住开头的首个具体错误与末尾的操作合计。
    if (Index < 20) or (Index >= Count - 4) then
      MaintenanceLog(Stage, Stream + ' ' + Lines[Index])
    else if Index = 20 then
      MaintenanceLog(Stage, Stream + ' omitted_lines=' + IntToStr(Count - 24));
  end;
end;

function RunMaintenanceCommand(const Stage, ProgramPath, Arguments: String; var ResultCode: Integer): Boolean;
var
  Output: TExecOutput;
begin
  Result := False;
  MaintenanceLog(Stage, 'started');
  try
    if not ExecAndCaptureOutput(ProgramPath, Arguments, '', SW_HIDE, ewWaitUntilTerminated, ResultCode, Output) then
    begin
      MaintenanceError(Stage, 'start_failed win32=' + IntToStr(ResultCode) + ' ' + SysErrorMessage(ResultCode));
      Exit;
    end;
  except
    MaintenanceError(Stage, 'exec_exception ' + GetExceptionMessage);
    Exit;
  end;

  LogCommandLines(Stage, 'stdout', Output.StdOut);
  LogCommandLines(Stage, 'stderr', Output.StdErr);
  if Output.Error then
    MaintenanceError(Stage, 'output_incomplete');
  MaintenanceLog(Stage, 'exit=' + IntToStr(ResultCode));
  Result := True;
end;

procedure RemoveEmptyMaintenanceDirectory(const Stage, Directory: String);
var
  ErrorCode: Integer;
begin
  if RemoveEmptyDirectoryW(Directory) <> 0 then
  begin
    MaintenanceLog(Stage, 'removed ' + Directory);
    Exit;
  end;
  ErrorCode := DLLGetLastError;
  if ErrorCode = 145 then
    MaintenanceLog(Stage, 'kept_nonempty ' + Directory)
  else if (ErrorCode <> 2) and (ErrorCode <> 3) then
    MaintenanceError(Stage, 'win32=' + IntToStr(ErrorCode) + ' ' + SysErrorMessage(ErrorCode) + ' ' + Directory);
end;

function GetCustomSetupExitCode: Integer;
begin
  Result := 0;
  if WizardSilent and McpNotSaved then Result := 21;
end;

function NormalizeInstallDir(const Path: String): String;
var
  Candidate, Drive: String;
begin
  Result := '';
  Candidate := Trim(Path);
  Drive := ExtractFileDrive(Candidate);
  if (Drive = '') or (Copy(Candidate, Length(Drive) + 1, 1) <> '\') or
     PathHasInvalidCharacters(Candidate, True) then
    Exit;
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Candidate));
end;

procedure ResolveInstallDir();
var
  RecordedPath, Source, Root: String;
begin
  SuggestedInstallDir := ExpandConstant('{pf}\{#MyAppName}');
  HasExplicitInstallDir := Trim(ExpandConstant('{param:DIR|}')) <> '';
  if not RegKeyExists(HKLM64, InstallKey) then
  begin
    MaintenanceLog('install.directory', 'source=default suggested="' + SuggestedInstallDir + '"');
    Exit;
  end;

  if not RegQueryStringValue(HKLM64, InstallKey, 'Inno Setup: App Path', RecordedPath) or
     (Trim(RecordedPath) = '') then
    RegQueryStringValue(HKLM64, InstallKey, 'InstallLocation', RecordedPath);

  RegisteredInstallDir := NormalizeInstallDir(RecordedPath);
  Root := AddBackslash(RegisteredInstallDir);
  Source := 'registered';
  if RegisteredInstallDir = '' then
    InstallDirProblem := '安装记录中没有有效的原安装位置。'
  else if not DirExists(RegisteredInstallDir) then
    InstallDirProblem := '原安装目录无法访问。请确认原磁盘已连接。'
  else if FileExists(Root + '{#MyAppExe}') then
    SuggestedInstallDir := RegisteredInstallDir
  else if FileExists(Root + '{#LegacyAppExe}') then
  begin
    if CompareText(RegisteredInstallDir, ExpandConstant('{pf}\{#LegacyDirName}')) = 0 then
      Source := 'legacy-default'
    else
      SuggestedInstallDir := RegisteredInstallDir;
  end
  else
    InstallDirProblem := '原安装目录中找不到已安装的 Yomori 程序。';

  if InstallDirProblem <> '' then
    Source := 'unavailable';
  MaintenanceLog('install.directory', 'source=' + Source + ' recorded="' + RecordedPath +
    '" suggested="' + SuggestedInstallDir + '" ' + InstallDirProblem);
end;

function GetDefaultInstallDir(Param: String): String;
begin
  Result := SuggestedInstallDir;
end;

function FreshInstall: Boolean;
var
  Root: String;
begin
  Root := AddBackslash(WizardDirValue);
  Result := not (RegKeyExists(HKLM64, InstallKey) or RegKeyExists(HKCU64, InstallKey) or
    RegKeyExists(HKLM32, InstallKey) or RegKeyExists(HKCU32, InstallKey) or
    FileExists(Root + 'Yomori.exe') or FileExists(Root + 'config.json') or
    FileExists(Root + 'config.broken.json') or FileExists(Root + 'config.json.tmp') or
    FileExists(Root + 'init-wizard.json') or DirExists(Root + 'runtime_stats'));
end;

// 不使用任务列表：/TASKS、/LOADINF 和上次安装记录均不能替用户勾选。
procedure InitializeWizard();
var
  ExtraHeight: Integer;
begin
  if (InstallDirProblem <> '') and not WizardSilent then
  begin
    if not HasExplicitInstallDir then
      WizardForm.DirEdit.Text := RegisteredInstallDir;
    WizardForm.SelectDirBrowseLabel.Caption := InstallDirProblem + ' 请核对或选择安装目录。';
    ExtraHeight := WizardForm.AdjustLabelHeight(WizardForm.SelectDirBrowseLabel);
    WizardForm.DirEdit.Top := WizardForm.DirEdit.Top + ExtraHeight;
    WizardForm.DirBrowseButton.Top := WizardForm.DirBrowseButton.Top + ExtraHeight;
  end;

  AiPage := CreateInputOptionPage(wpSelectTasks, '本机 AI 助手（可选）',
    '不勾选也能正常使用 Yomori。',
    '勾选后，启动主控时将开启本机 MCP 并允许控制。其他本机应用也可能查看画面、发送输入和管理任务。可在「设置 → 开发者」关闭。', False, False);
  AiPage.Add('允许本机 AI 助手协助配置 Yomori');
  AiPage.Values[0] := False;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if PageID = wpSelectDir then
    Result := (RegisteredInstallDir <> '') and (InstallDirProblem = '') and
      (CompareText(WizardDirValue, SuggestedInstallDir) = 0);
  if PageID = AiPage.ID then Result := not FreshInstall;
end;

{ Check every existing parent, including the install directory itself. A missing
  subtree is normal on first install. Never treat an access failure as absence. }
function WorkspaceDirectorySafe(Directory: String): Boolean;
var
  Parent: String;
  Attributes: DWORD;
  ErrorCode: Integer;
begin
  Result := False;
  Parent := ExtractFileDir(Directory);
  if (Parent <> '') and (Parent <> Directory) then
    if not WorkspaceDirectorySafe(Parent) then Exit;
  Attributes := GetMaintenanceFileAttributes(Directory);
  if Attributes = $FFFFFFFF then
  begin
    ErrorCode := DLLGetLastError;
    Result := (ErrorCode = 2) or (ErrorCode = 3);
  end
  else
    Result := ((Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
              ((Attributes and FILE_ATTRIBUTE_REPARSE_POINT) = 0);
  if not Result then
    WorkspaceProblem := '无法安全访问目录，请检查权限和目录联接，或改用空目录。' + #13#10 + Directory;
end;

function WorkspaceFileAvailable(Directory, RelativeName: String): Boolean;
var
  Filename: String;
  Handle, Attempt, ErrorCode: Integer;
  Info: TWorkspaceFileInfo;
begin
  Filename := AddBackslash(Directory) + RelativeName;
  Result := False;
  if not WorkspaceDirectorySafe(ExtractFileDir(Filename)) then Exit;
  WorkspaceProblem := '工作区文件被占用或不可访问。请停止远程 Web 及画面共享，选择「退出全部」，关闭独立控制客户端后重试。' + #13#10 + Filename;
  { A process exit can precede the last file handle release. Never proceed on a timeout. }
  for Attempt := 1 to 21 do
  begin
    { Request write access to detect mapped images too. OPEN_EXISTING and
      FILE_FLAG_OPEN_REPARSE_POINT never create a file or follow a leaf link. }
    Handle := OpenHostFile(Filename, $C0000000, 0, 0, 3, $00200000, 0);
    if Handle <> -1 then
    begin
      if WorkspaceFileInfo(Handle, Info) then
        Result := (Info.Links = 1) and
                  ((Info.Attributes and (FILE_ATTRIBUTE_DIRECTORY or FILE_ATTRIBUTE_REPARSE_POINT)) = 0);
      if not CloseHostFile(Handle) then Result := False;
      if not Result then
        WorkspaceProblem := '无法确认文件身份，请检查链接或改用空目录。' + #13#10 + Filename;
      if Attempt > 1 then MaintenanceLog('install.host-lock', 'retry=' + IntToStr(Attempt - 1) + ' exclusive-open');
      Exit;
    end;
    ErrorCode := DLLGetLastError;
    if (ErrorCode = 2) or (ErrorCode = 3) then
    begin
      Result := True;
      Exit;
    end;
    if (Attempt = 1) or (Attempt = 21) then
      MaintenanceLog('install.host-lock', RelativeName + ' attempt=' + IntToStr(Attempt) + ' win32=' + IntToStr(ErrorCode));
    if (ErrorCode <> 32) and (ErrorCode <> 33) then Exit;
    if Attempt < 21 then Sleep(250);
  end;
end;

{ Empty pin means that this installer does not ship the file. Never replace
  or uninstall an unidentified payload, even when no process is holding it. }
function WorkspacePayloadMatches(Directory, RelativeName, Pin: String; RequirePresent: Boolean): Boolean;
var
  Filename: String;
  ErrorCode: Integer;
begin
  Result := False;
  if not WorkspaceFileAvailable(Directory, RelativeName) then Exit;
  Filename := AddBackslash(Directory) + RelativeName;
  if GetMaintenanceFileAttributes(Filename) = $FFFFFFFF then
  begin
    ErrorCode := DLLGetLastError;
    Result := ((ErrorCode = 2) or (ErrorCode = 3)) and ((Pin = '') or not RequirePresent);
  end
  else if Pin <> '' then
  begin
    try
      Result := CompareText(GetSHA256OfFile(Filename), Pin) = 0;
    except
      MaintenanceLog('install.workspace-payload', 'read_failed ' + GetExceptionMessage);
    end;
  end;
  if not Result then
  begin
    WorkspaceProblem := '工作区组件与安装包不匹配，已阻止混装。' + #13#10 + Filename + #13#10 +
      '请保留原目录并备份工作区。若更新中断，请用同一完整安装包修复。' +
      '没有可信原包或文件已被改动时，请保留原文件，在新的空目录安装。';
    if not RequirePresent and not IsUninstaller then
      WorkspaceProblem := WorkspaceProblem + #13#10 +
        '从专项版换包时，可用两版绿色 ZIP 和可信 SHA256 运行 workspace_rollback.py diff，再按清单执行 quarantine。' +
        '用 --candidate 指定已装版，--previous 指定目标版。隔离完成后保留备份，再运行目标安装器。';
    MaintenanceLog('install.workspace-payload', 'mismatch ' + RelativeName);
  end;
end;

function WorkspaceWebFile(Directory, RelativeName, Pin: String; RequirePresent: Boolean): Boolean;
begin
  { A regular Web upgrade may change bytes in place, including index.html. }
  if RequirePresent or IsUninstaller then
    Result := WorkspacePayloadMatches(Directory, RelativeName, Pin, RequirePresent)
  else
    Result := WorkspaceFileAvailable(Directory, RelativeName);
end;

function WorkspacePayloadsMatch(Directory: String; RequirePresent: Boolean): Boolean;
begin
  Result := WorkspaceDirectorySafe(AddBackslash(Directory) + 'web\wwwroot\assets');
  { Enumerate the staged site at compile time only. The installed directory
    can contain unrelated files and assets from another release. }
#define WebIndex "web\wwwroot\index.html"
#define WebExe "web\Yomori.Web.exe"
#define WebBridgeExe "webbridge\Yomori.WebBridge.exe"
#define Staged(str RelativeName) FileExists(AddBackslash(SrcDir) + RelativeName)
#define NonEmptyWebFile(str RelativeName) (Staged(RelativeName) && (FileSize(AddBackslash(SrcDir) + RelativeName) > 0))
  { Framework-dependent workspaces also require the complete Web site. }
#define RequiresWeb Staged("server\Yomori.Host.exe") || Staged("client\Yomori.Control.exe") || Staged(WebExe) || Staged(WebBridgeExe)
#if RequiresWeb
  #if !NonEmptyWebFile(WebExe) || !NonEmptyWebFile(WebBridgeExe) || !NonEmptyWebFile(WebIndex)
    #error Incomplete workspace Web payload. Restage the entire package.
  #endif
#endif
#define AssetRoot "web\wwwroot\assets\"
#define AssetHandle
#define AssetFound
#sub EmitAssetCheck
  #define AssetName FindGetFileName(AssetHandle)
  #if Pos("'", AssetName)
    #error Invalid staged Web asset name.
  #endif
  #define AssetPath AssetRoot + AssetName
  #if RequiresWeb && !NonEmptyWebFile(AssetPath)
    #if LowerCase(ExtractFileExt(AssetName)) == "js"
      #error Empty staged Web script.
    #else
      #error Empty staged Web style sheet.
    #endif
  #endif
  if Result then Result := WorkspaceWebFile(Directory, '{#AssetPath}', '{#GetSHA256OfFile(AddBackslash(SrcDir) + AssetPath)}', RequirePresent);
#endsub
#if FileExists(AddBackslash(SrcDir) + WebIndex)
  if Result then Result := WorkspaceWebFile(Directory, '{#WebIndex}', '{#GetSHA256OfFile(AddBackslash(SrcDir) + WebIndex)}', RequirePresent);
#define AssetSource AddBackslash(SrcDir) + AssetRoot
#for {AssetHandle = AssetFound = FindFirst(AssetSource + "*.js", 0); AssetFound; AssetFound = FindNext(AssetHandle)} EmitAssetCheck
  #if !AssetHandle
    #error Missing staged Web script.
  #endif
  #expr FindClose(AssetHandle)
#for {AssetHandle = AssetFound = FindFirst(AssetSource + "*.css", 0); AssetFound; AssetFound = FindNext(AssetHandle)} EmitAssetCheck
  #if !AssetHandle
    #error Missing staged Web style sheet.
  #endif
  #expr FindClose(AssetHandle)
#endif
  { package_release.py stages either the complete 1+8+2 set or none. Pin the
    actual source bytes at compile time. No directory scan of the user's files. }
#dim public Media[11]
#expr Media[0] = "server\Yomori.WebCapture.Windows.dll"
#expr Media[1] = "server\webcapture\WinRT.Runtime.dll"
#expr Media[2] = "server\webcapture\Microsoft.Windows.SDK.NET.dll"
#expr Media[3] = "server\webcapture\SharpGen.Runtime.dll"
#expr Media[4] = "server\webcapture\SharpGen.Runtime.COM.dll"
#expr Media[5] = "server\webcapture\Vortice.Mathematics.dll"
#expr Media[6] = "server\webcapture\Vortice.DirectX.dll"
#expr Media[7] = "server\webcapture\Vortice.DXGI.dll"
#expr Media[8] = "server\webcapture\Vortice.Direct3D11.dll"
#expr Media[9] = "webbridge\Yomori.WebMedia.Pion.exe"
#expr Media[10] = "webbridge\Yomori.WebMedia.NOTICES.txt"
#define public HasMedia FileExists(AddBackslash(SrcDir) + Media[0])
#define public MediaIndex
#sub EmitMediaCheck
  #define Relative Media[MediaIndex]
  #define SourceFile AddBackslash(SrcDir) + Relative
  #if (FileExists(SourceFile) != HasMedia) || (HasMedia && (FileSize(SourceFile) <= 0))
    #error Incomplete workspace media payload. Restage the entire package.
  #endif
  #define Pin HasMedia ? GetSHA256OfFile(SourceFile) : ""
  if Result then Result := WorkspacePayloadMatches(Directory, '{#Relative}', '{#Pin}', RequirePresent);
#endsub
#for {MediaIndex = 0; MediaIndex < 11; MediaIndex++} EmitMediaCheck
end;

{ Verify the actual files before executing even a maintenance switch. The
  inert Web-only compiler fixtures do not contain a desktop assembly. }
function DesktopPayloadsMatch(Directory: String): Boolean;
begin
  Result := True;
#if defined(VerifyOriginalDesktop) || Staged("Yomori.dll") || Staged("Yomori.pri")
#dim public DesktopFiles[8]
#expr DesktopFiles[0] = "Yomori.exe"
#expr DesktopFiles[1] = "Yomori.dll"
#expr DesktopFiles[2] = "Yomori.runtimeconfig.json"
#expr DesktopFiles[3] = "Yomori.pri"
#expr DesktopFiles[4] = "Views\MainWindow.xbf"
#expr DesktopFiles[5] = "server\Yomori.Host.exe"
#expr DesktopFiles[6] = "client\Yomori.Control.exe"
#expr DesktopFiles[7] = "agent-rust\Yomori.Agent.exe"
#define public DesktopIndex
#sub EmitDesktopCheck
  #define DesktopName DesktopFiles[DesktopIndex]
  #if !Staged(DesktopName)
    #error Incomplete Yomori desktop payload. Restage the entire package.
  #endif
  if Result then Result := WorkspacePayloadMatches(Directory, '{#DesktopName}', '{#GetSHA256OfFile(AddBackslash(SrcDir) + DesktopName)}', True);
#endsub
#for {DesktopIndex = 0; DesktopIndex < 8; DesktopIndex++} EmitDesktopCheck
#endif
end;

function DesktopStopped(Directory: String): Boolean;
begin
  Result := WorkspaceFileAvailable(Directory, '{#MyAppExe}');
  if Result then Result := WorkspaceFileAvailable(Directory, '{#LegacyAppExe}');
  if Result then Result := WorkspaceFileAvailable(Directory, 'Yomori.dll');
  if Result then Result := WorkspaceFileAvailable(Directory, 'Yomori.Watchdog.exe');
  if Result then Result := WorkspaceFileAvailable(Directory, 'agent-rust\Yomori.Agent.exe');
end;

function HostCanBeReplaced(Directory: String): Boolean;
begin
  { Each workspace process can outlive the Host. Missing files are valid on an older install. }
  Result := WorkspaceFileAvailable(Directory, 'server\Yomori.Host.exe');
  if Result then Result := WorkspaceFileAvailable(Directory, 'client\Yomori.Control.exe');
  if Result then Result := WorkspaceFileAvailable(Directory, 'webbridge\Yomori.WebBridge.exe');
  if Result then Result := WorkspaceFileAvailable(Directory, 'web\Yomori.Web.exe');
  if Result then Result := DesktopStopped(Directory);
  if Result then Result := WorkspacePayloadsMatch(Directory, False);
end;

function InitializeUninstall(): Boolean;
begin
  Result := HostCanBeReplaced(ExpandConstant('{app}'));
  if not Result then
    SuppressibleMsgBox(WorkspaceProblem, mbError, MB_OK, IDOK);
end;

{ A change of installation directory does not retire an already running
  scheduler. Check the registered installation, without comparing versions. }
function PreviousInstallStopped(Target: String): Boolean;
begin
  Result := True;
  if (RegisteredInstallDir = '') or (CompareText(Target, RegisteredInstallDir) = 0) or
     not DirExists(RegisteredInstallDir) then Exit;
  Result := DesktopStopped(RegisteredInstallDir);
  if Result then Result := WorkspaceFileAvailable(RegisteredInstallDir, 'server\Yomori.Host.exe');
  if Result then Result := WorkspaceFileAvailable(RegisteredInstallDir, 'client\Yomori.Control.exe');
end;

function AgentCopiesAvailable(): Boolean;
var
  Root: String;
begin
  Root := ExpandConstant('{commonappdata}\Yomori');
  Result := WorkspaceFileAvailable(Root, 'agent\Yomori.Agent.exe');
  if Result then Result := WorkspaceFileAvailable(Root, 'agent\Yomori.exe');
  if Result then Result := WorkspaceFileAvailable(Root, 'agent_b\Yomori.Agent.exe');
  if Result then Result := WorkspaceFileAvailable(Root, 'agent_b\Yomori.exe');
  if not Result then
    WorkspaceProblem := '旧代理副本仍被占用或无法安全访问，已中止覆盖。' + #13#10 + WorkspaceProblem;
end;

{ Mirror RdpSessionService.TryStopAgentForInstall before [InstallDelete].
  Never run an old program from the destination with the installer token. }
function StopDeployedAgents(): Boolean;
var
  Root, Command: String;
  Code: Integer;
begin
  Result := False;
  Root := ExpandConstant('{commonappdata}\Yomori');
  if not WorkspaceDirectorySafe(Root + '\agent') or
     not WorkspaceDirectorySafe(Root + '\agent_b') then Exit;
  if DirExists(Root + '\agent') or DirExists(Root + '\agent_b') then
  begin
    WorkspaceProblem := '无法确认旧会话代理已经退出，已中止覆盖。请检查代理状态后重试。';
    Command := '$ErrorActionPreference = ''Stop''; try { '
      + '$root = [IO.Path]::Combine([Environment]::GetFolderPath(''CommonApplicationData''), ''Yomori''); '
      + 'foreach ($name in ''Yomori.Agent'', ''Yomori'') { '
      + '$images = foreach ($slot in ''agent'', ''agent_b'') { [IO.Path]::Combine($root, $slot, $name + ''.exe'') }; '
      + 'foreach ($p in [Diagnostics.Process]::GetProcessesByName($name)) { try { '
      + 'try { $null = $p.Handle; $image = $p.MainModule.FileName } catch { continue }; '
      + 'if ($images -inotcontains $image -or $p.HasExited) { continue }; '
      + 'try { $p.Kill() } catch { if (-not $p.HasExited) { throw } }; '
      + 'if (-not $p.WaitForExit(5000)) { exit 2 } '
      + '} finally { $p.Dispose() } } }; exit 0 } catch { exit 2 }';
    if not RunMaintenanceCommand('install.stop-agent', ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
       '-NoProfile -NonInteractive -OutputFormat Text -Command "' + Command + '"', Code) then Exit;
    if Code <> 0 then Exit;
  end;
  { Also covers uninspectable images and handles still open after process exit. }
  Result := AgentCopiesAvailable();
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Target: String;
begin
  Result := '';
  Target := WizardDirValue;
  if not HostCanBeReplaced(Target) then
    Result := WorkspaceProblem
  else if WizardSilent and (InstallDirProblem <> '') and not HasExplicitInstallDir then
    Result := InstallDirProblem + ' 请在安装向导中确认目录，或使用 /DIR 明确指定目标目录。'
  else if (RegisteredInstallDir <> '') and (CompareText(Target, RegisteredInstallDir) = 0) and
          not DirExists(Target) then
    Result := '原安装目录无法访问。请接回原磁盘后重试，或明确选择其他安装目录。'
  else if not PreviousInstallStopped(Target) then
    Result := WorkspaceProblem
  else if not StopDeployedAgents() then
    Result := WorkspaceProblem;

  if Result <> '' then
    MaintenanceLog('install.directory', 'blocked target="' + Target + '" ' + Result)
  else
    MaintenanceLog('install.directory', 'final="' + Target + '"');
end;

procedure ApplyInstallMcp();
var
  Code: Integer;
  Started: Boolean;
begin
  if not InstallMcp then Exit;
  McpNotSaved := True;
  Started := Exec(ExpandConstant('{app}\{#MyAppExe}'), '--install-mcp-defaults',
    ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Code);
  if Started and (Code = 0) then
  begin
    McpNotSaved := False;
    MaintenanceLog('install-mcp-defaults', 'exit=0');
  end
  else begin
    if Started then
      MaintenanceLog('install-mcp-defaults', 'failed exit=' + IntToStr(Code))
    else
      MaintenanceLog('install-mcp-defaults', 'start_failed win32=' + IntToStr(Code) + ' ' + SysErrorMessage(Code));
    if not WizardSilent then
      MsgBox('未能保存 MCP 授权。请启动 Yomori，在「设置 → 开发者」核对。', mbInformation, MB_OK);
  end;
end;

// 兜底：万一谁用「没打补丁的编译器模板」编出这个安装包（外层清单还是 asInvoker），
// 至少别让它静默地以普通用户身份往 Program Files 里写 —— 那样会装一半失败，报错还看不懂。
// ⚠️ [Code] 是 Pascal Script：注释只能写 // 或 { }，不能用分号（分号是语句分隔符）。
function InitializeSetup(): Boolean;
begin
  Result := True;
  if not IsAdminInstallMode then
  begin
    MaintenanceError('install.permissions', 'administrator token unavailable');
    MsgBox('本安装程序需要管理员权限，才能把程序装到 Program Files。' + #13#10 + #13#10 +
           '请右键点击安装包，选择「以管理员身份运行」。', mbError, MB_OK);
    Result := False;
  end
  else
    ResolveInstallDir();
end;

// ── UU 远程修复载荷：内容没变就不碰 ─────────────────────────────────────
// 判据是内容（SHA-256）—— 这个 DLL 没有版本号可用，也不该为它另发明一个。
// 为什么用 dontcopy 而不是普通 [Files] 条目、为什么被占用时不停服务：
// 见 [Files] 里那条注释。
function IsSameFile(const Left, Right: String): Boolean;
var
  A, B: String;
begin
  Result := False;
  if (not FileExists(Left)) or (not FileExists(Right)) then
    Exit;

  try
    A := GetSHA256OfFile(Left);
    B := GetSHA256OfFile(Right);
  except
    MaintenanceLog('install.uu-payload.hash', 'read_failed ' + GetExceptionMessage);
    Exit;
  end;

  if (A = '') or (B = '') then
    MaintenanceLog('install.uu-payload.hash', 'empty_hash');
  Result := (A <> '') and (A = B);
end;

procedure InstallUuFixPayload();
var
  Temp, Target, Pending: String;
  ErrorCode: Integer;
begin
  try
    ExtractTemporaryFile('uu_session_fix.dll');
  except
    MaintenanceError('install.uu-payload.extract', GetExceptionMessage);
    Exit;
  end;
  Temp := ExpandConstant('{tmp}\uu_session_fix.dll');
  if not FileExists(Temp) then
  begin
    MaintenanceError('install.uu-payload.extract', 'extracted_file_missing');
    Exit;
  end;

  Target := ExpandConstant('{app}\uu_session_fix.dll');

  if IsSameFile(Target, Temp) then
  begin
    MaintenanceLog('install.uu-payload.hash', 'unchanged');
    Exit;
  end;

  if CopyPayloadW(Temp, Target, 0) <> 0 then
  begin
    MaintenanceLog('install.uu-payload.copy', 'updated ' + Target);
    Exit;
  end;
  ErrorCode := DLLGetLastError;
  MaintenanceLog('install.uu-payload.copy', 'failed win32=' + IntToStr(ErrorCode) + ' ' + SysErrorMessage(ErrorCode));

  // 覆盖失败 = 文件正被映像锁定（「UU 远程修复」注入着 GameViewerService）。
  // ⚠️ 这里**不要**去停服务：停 UU 服务 = 断掉用户可能正在用的远控，而这正是修复要治的事。
  // 改为排到下次启动时替换。在那之前旧 DLL 继续用，行为与新版本一致（内容差异只在被替换那一刻生效）。
  Pending := Target + '.new';
  if CopyPayloadW(Temp, Pending, 1) = 0 then
  begin
    ErrorCode := DLLGetLastError;
    MaintenanceError('install.uu-payload.stage', 'win32=' + IntToStr(ErrorCode) + ' ' + SysErrorMessage(ErrorCode) + ' ' + Pending);
    Exit;
  end;

  try
    RestartReplace(Pending, Target);
    MaintenanceLog('install.uu-payload.restart-replace', 'scheduled ' + Pending);
  except
    // 同一个目标已经有挂起的替换操作时会冲突；那就留着 .new 让人看得见
    MaintenanceError('install.uu-payload.restart-replace', GetExceptionMessage + ' staged=' + Pending);
  end;
end;

// ── 安装时自动部署会话代理 ───────────────────────────────────────────────
// 同步等待部署结果；即使不勾选启动主程序，或使用静默安装，也会执行。
var
  AgentDeploySummary: String;
  AgentDeploySummaryShown: Boolean;

procedure DeploySessionAgent();
var
  ResultCode: Integer;
begin
  WizardForm.StatusLabel.Caption := '正在停止旧代理并部署被控端会话代理…';
  WizardForm.StatusLabel.Update;
  if not Exec(ExpandConstant('{app}\{#MyAppExe}'), '--deploy-agent',
              ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    AgentDeploySummary := '被控端代理部署未能启动。可在「通道管理」重试。';
    MaintenanceError('install.deploy-agent', 'start_failed win32=' + IntToStr(ResultCode) + ' ' + SysErrorMessage(ResultCode));
    Exit;
  end;

  MaintenanceLog('install.deploy-agent', 'exit=' + IntToStr(ResultCode));
  case ResultCode of
    0: AgentDeploySummary := '被控端代理已部署。目标账户下次登录时启动。';
    2: AgentDeploySummary := '无法确认旧代理已退出或副本仍被占用，本次未更新代理。';
    4: AgentDeploySummary := '代理副本已就绪。请在「通道管理」配置目标账户。';
    5: AgentDeploySummary := '代理副本已就绪，但登录自启未全部注册。可在「通道管理」重试。';
  else
    AgentDeploySummary := '被控端代理未部署成功。可在「通道管理」重试。';
  end;
  MaintenanceLog('install.deploy-agent', AgentDeploySummary + ' 详情：' + ExpandConstant('{app}\logs\agent_deploy.log'));
  if ResultCode = 2 then RaiseException(AgentDeploySummary);
end;

procedure CurPageChanged(CurPageID: Integer);
var
  OldHeight, ExtraHeight: Integer;
begin
  if (CurPageID = wpFinished) and (AgentDeploySummary <> '') and not AgentDeploySummaryShown then
  begin
    AgentDeploySummaryShown := True;
    OldHeight := WizardForm.FinishedLabel.Height;
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 + AgentDeploySummary;
    WizardForm.AdjustLabelHeight(WizardForm.FinishedLabel);
    ExtraHeight := WizardForm.FinishedLabel.Height - OldHeight;
    if ExtraHeight > 0 then
    begin
      WizardForm.RunList.Top := WizardForm.RunList.Top + ExtraHeight;
      if WizardForm.RunList.Height > ExtraHeight then
        WizardForm.RunList.Height := WizardForm.RunList.Height - ExtraHeight;
      WizardForm.YesRadio.Top := WizardForm.YesRadio.Top + ExtraHeight;
      WizardForm.NoRadio.Top := WizardForm.NoRadio.Top + ExtraHeight;
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // 在落盘前识别升级；文件落盘后卸载键和主程序都会存在。
  if CurStep = ssInstall then
  begin
    if not HostCanBeReplaced(WizardDirValue) then RaiseException(WorkspaceProblem);
    if not PreviousInstallStopped(WizardDirValue) then RaiseException(WorkspaceProblem);
    if not AgentCopiesAvailable() then RaiseException(WorkspaceProblem);
    if WizardSilent then
      InstallMcp := ExpandConstant('{param:ALLOWAIMCP|0}') = '1'
    else
      InstallMcp := AiPage.Values[0];
    McpNotSaved := InstallMcp and not FreshInstall;
    if McpNotSaved then InstallMcp := False;
  end;
  if CurStep = ssPostInstall then
  begin
    if not DesktopPayloadsMatch(ExpandConstant('{app}')) then RaiseException(WorkspaceProblem);
    if not WorkspacePayloadsMatch(ExpandConstant('{app}'), True) then RaiseException(WorkspaceProblem);
    // 只收掉改名前默认目录的空壳。
    RemoveEmptyMaintenanceDirectory('install.legacy-directory', ExpandConstant('{pf}\{#LegacyDirName}'));

    // 主程序与载荷落盘后立即部署，先于可选的「安装完成后启动」。
    DeploySessionAgent();
    InstallUuFixPayload();
    ApplyInstallMcp();
  end;
end;

// ── 卸载：收掉会话代理的程序副本 ─────────────────────────────────────────
// 代理是「随目标账户登录自启、常驻」的，卸载时它多半正在运行。运行中的 exe/dll 被映像
// 锁住，而 Inno 处理 [UninstallDelete] 时遇到占用只会静默跳过 —— 结果就是程序目录删干净了，
// {commonappdata}\Yomori\agent 里还留着 70MB+ 的副本，卸载完看不出任何异常。
//
// 所以收尾时自己再来一遍：先结束进程，再删目录；还删不掉就明确告诉用户去哪删。
// 用 usPostUninstall 而不是 usUninstall 是因为它**肯定**排在 [UninstallDelete] 之后
// （后者是卸载的最后一步），不会出现"先杀进程、后又被别的阶段重新拉起"的窗口。
procedure KillAgentImage(const ImageName: String);
var
  ResultCode: Integer;
  Stage: String;
begin
  Stage := 'uninstall.stop-image.' + ImageName;
  if not RunMaintenanceCommand(Stage, ExpandConstant('{sys}\taskkill.exe'),
       '/F /IM "' + ImageName + '" /T', ResultCode) then
    Exit;

  // 0 = 至少结束了一个；128 = 本来就没有这个进程（正常，不是错误）
  if ResultCode = 0 then
    MaintenanceLog(Stage, 'stopped')
  else if ResultCode = 128 then
    MaintenanceLog(Stage, 'not_running')
  else
    MaintenanceError(Stage, 'stop_failed exit=' + IntToStr(ResultCode));
end;

function CleanupPowerShellPrelude(): String;
begin
  Result := '$ErrorActionPreference = ''Stop''; '
    + 'function Report-Failure($phase, $record, $target) { '
    + '$cause = $record.Exception.GetBaseException(); '
    + '[Console]::WriteLine((''phase={0} HRESULT=0x{1:X8} category={2} target={3}'' -f '
    + '$phase, $cause.HResult, $record.CategoryInfo.Category, $target)); '
    + 'if ($cause -is [System.ComponentModel.Win32Exception]) { '
    + '[Console]::WriteLine((''phase={0} Win32={1}'' -f $phase, $cause.NativeErrorCode)) } }; ';
end;

procedure RunPowerShellCleanup(const Stage, Command: String);
var
  ResultCode: Integer;
begin
  if RunMaintenanceCommand(Stage, ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
       '-NoProfile -NonInteractive -ExecutionPolicy Bypass -OutputFormat Text -Command "'
       + CleanupPowerShellPrelude() + Command + '"', ResultCode) then
    if ResultCode <> 0 then
      MaintenanceError(Stage, 'cleanup_failed exit=' + IntToStr(ResultCode));
end;

// 旧形态代理（v2.1.x 及更早的部署）：把整个程序目录复制到 ProgramData，
// 跑的是主控端那份 Yomori.exe。
// ⚠️ 不能直接 taskkill /IM Yomori.exe —— 那会把用户正开着的主控端界面一起杀掉。
//    这里按可执行文件路径精确匹配，只结束副本目录里的那些。
procedure KillLegacyAgentCopy();
begin
  if not FileExists(ExpandConstant('{commonappdata}\Yomori\agent\Yomori.exe')) then
    Exit;

  RunPowerShellCleanup('uninstall.stop-legacy-copy',
    '$root = [IO.Path]::GetFullPath((Join-Path $env:ProgramData ''Yomori\agent'')) + [IO.Path]::DirectorySeparatorChar; '
    + 'try { $items = @(Get-Process -Name Yomori -ErrorAction Stop) } catch { '
    + 'if ($_.CategoryInfo.Category -eq ''ObjectNotFound'') { [Console]::WriteLine(''stopped=0 failed=0''); exit 0 }; '
    + 'Report-Failure ''enumerate-processes'' $_ ''Yomori''; exit 2 }; '
    + '$stopped = 0; $failed = 0; $unidentified = 0; '
    + 'foreach ($item in $items) { try { $path = $item.Path; '
    + 'if (-not $path) { $unidentified++; continue }; '
    + 'if ($path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { Stop-Process -InputObject $item -Force -ErrorAction Stop; $stopped++ } '
    + '} catch { $failed++; Report-Failure ''stop-legacy-process'' $_ $item.Id } }; '
    + '[Console]::WriteLine((''stopped={0} failed={1} unidentified={2}'' -f $stopped, $failed, $unidentified)); '
    + 'if ($failed -gt 0 -or $unidentified -gt 0) { exit 1 }; exit 0');
end;

procedure RemoveAgentCopy(const Stage, Directory: String);
var
  Attributes: DWORD;
  ErrorCode: Integer;
begin
  Attributes := GetMaintenanceFileAttributes(Directory);
  if Attributes = $FFFFFFFF then
  begin
    ErrorCode := DLLGetLastError;
    if (ErrorCode <> 2) and (ErrorCode <> 3) then
      MaintenanceError(Stage, 'inspect_failed win32=' + IntToStr(ErrorCode) + ' ' + Directory);
    Exit;
  end;
  if (Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
  begin
    MaintenanceError(Stage, 'expected_directory ' + Directory);
    Exit;
  end;
  if DelTree(Directory, True, True, True) then
    MaintenanceLog(Stage, 'removed ' + Directory)
  else
    MaintenanceError(Stage, 'delete_incomplete ' + Directory);
end;

procedure RemoveAgentCopies();
var
  Root: String;
  Attributes: DWORD;
  ErrorCode: Integer;
begin
  Root := ExpandConstant('{commonappdata}\Yomori');
  Attributes := GetMaintenanceFileAttributes(Root);
  if Attributes = $FFFFFFFF then
  begin
    ErrorCode := DLLGetLastError;
    if (ErrorCode <> 2) and (ErrorCode <> 3) then
      MaintenanceError('uninstall.agent-copy-root', 'inspect_failed win32=' + IntToStr(ErrorCode) + ' ' + Root);
    Exit;
  end;
  // DelTree 已避开子目录重解析点。先确认公共父目录，避免把目录联接当作安装目录进入。
  if ((Attributes and FILE_ATTRIBUTE_REPARSE_POINT) <> 0) or ((Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0) then
  begin
    MaintenanceError('uninstall.agent-copy-root', 'unexpected_root ' + Root);
    Exit;
  end;
  RemoveAgentCopy('uninstall.delete-agent-copy', Root + '\agent');
  RemoveAgentCopy('uninstall.delete-backup-agent-copy', Root + '\agent_b');
end;

// ── 卸载：收掉登录自启计划任务 ───────────────────────────────────────────
// P6 起代理由计划任务（HighestAvailable）拉起。必须删掉，否则：
//   ① 任务指向的 exe 已经被删了，每次登录任务计划都会白跑一次并失败；
//   ② 用户重装后新旧任务并存，可能拉起两个代理抢同一路通道。
//
// 为什么用 PowerShell 而不是逐条 schtasks：安装器不知道本机有哪些通道账户，
// 只能按 `YomoriAgent_*` 前缀枚举；PowerShell 一行就能做完，而且在 Pascal 里
// 解析 `schtasks /query` 的 CSV 输出（OEM 编码、引号）是纯粹的坑。
// 顺序固定：先 taskkill（见调用处），再删任务，最后 DelTree 副本 ——
// 任务还在时删目录，任务计划可能把进程又拉起来。
procedure DeleteAgentTasks();
begin
  RunPowerShellCleanup('uninstall.delete-agent-tasks',
    'function Get-AgentTasks { Get-ScheduledTask -ErrorAction Stop | Where-Object { $_.TaskName -like ''YomoriAgent_*'' } }; '
    + 'try { $tasks = @(Get-AgentTasks) } catch { Report-Failure ''enumerate-tasks'' $_ ''YomoriAgent_*''; exit 2 }; '
    + '$removed = 0; $failed = 0; foreach ($task in $tasks) { '
    + 'try { Unregister-ScheduledTask -InputObject $task -Confirm:$false -ErrorAction Stop; $removed++ } '
    + 'catch { $failed++; Report-Failure ''unregister-task'' $_ ($task.TaskPath + $task.TaskName) } }; '
    + '[Console]::WriteLine((''matched={0} removed={1} failed={2}'' -f $tasks.Count, $removed, $failed)); '
    + 'try { $remaining = @(Get-AgentTasks) } catch { Report-Failure ''verify-tasks'' $_ ''YomoriAgent_*''; exit 2 }; '
    + '[Console]::WriteLine((''remaining={0}'' -f $remaining.Count)); '
    + 'if ($failed -gt 0 -or $remaining.Count -gt 0) { exit 1 }; exit 0');
end;

// ── 卸载：删掉代理密钥与桥上属于本产品的固定文件 ─────────────────────────
// agent.key 是通道密码派生出来的密钥。ACL 只挡普通用户 —— 管理员和后续任何提权
// 程序都读得到；卸载之后用户可能已经改了密码，甚至这个账户已经删了，
// 留在盘上就是一份长期有效的凭据。
//
// ⚠️ 只删这几个**固定文件名**，绝不 DelTree 整个 rdp\<账户>：
//    那里还有 screenshots\ 与日志，可能被用户当资料。
procedure RemoveAgentSecrets();
begin
  RunPowerShellCleanup('uninstall.clean-bridge-files',
    '$root = Join-Path $env:ProgramData ''Yomori\rdp''; '
    + 'try { $bridge = Get-Item -LiteralPath $root -Force -ErrorAction Stop } catch { '
    + 'if ($_.CategoryInfo.Category -eq ''ObjectNotFound'') { [Console]::WriteLine(''bridge_missing''); exit 0 }; '
    + 'Report-Failure ''read-bridge'' $_ $root; exit 2 }; '
    + 'if (-not $bridge.PSIsContainer -or ($bridge.Attributes -band [IO.FileAttributes]::ReparsePoint) '
    + '-or ($bridge.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) { '
    + '[Console]::WriteLine(''unsafe_bridge_root''); exit 2 }; '
    + 'try { $accounts = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop) } catch { '
    + 'Report-Failure ''enumerate-accounts'' $_ $root; exit 2 }; '
    + '$script:removed = 0; $script:failed = 0; '
    + 'function Remove-BridgeFile($path) { try { $file = Get-Item -LiteralPath $path -Force -ErrorAction Stop; '
    + 'if ($null -eq $file) { return }; '
    + 'if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { '
    + '$script:failed++; [Console]::WriteLine((''skip_unexpected_entry {0}'' -f $path)); return }; '
    + 'Remove-Item -LiteralPath $path -Force -ErrorAction Stop; $script:removed++ '
    + '} catch { if ($_.CategoryInfo.Category -ne ''ObjectNotFound'') { '
    + '$script:failed++; Report-Failure ''remove-bridge-file'' $_ $path } } }; '
    + 'foreach ($account in $accounts) { if ($account.Attributes -band [IO.FileAttributes]::ReparsePoint) { '
    + '$script:failed++; [Console]::WriteLine((''skip_linked_account {0}'' -f $account.FullName)); continue }; '
    + 'foreach ($name in @(''agent.key'',''status.json'',''command.json'',''stop.json'',''stats.json'')) { '
    + 'Remove-BridgeFile (Join-Path $account.FullName $name) }; '
    + 'try { $live = @(Get-ChildItem -LiteralPath $account.FullName -File -Filter ''live-log-*.ndjson'' -ErrorAction Stop); '
    + 'foreach ($file in $live) { Remove-BridgeFile $file.FullName } } catch { '
    + 'if ($_.CategoryInfo.Category -ne ''ObjectNotFound'') { $script:failed++; Report-Failure ''enumerate-live-logs'' $_ $account.FullName } } }; '
    + '[Console]::WriteLine((''accounts={0} removed={1} failed={2}'' -f $accounts.Count, $script:removed, $script:failed)); '
    + 'if ($script:failed -gt 0) { exit 1 }; exit 0');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AgentDir, BackupDir, CleanupLogPath, MessageText: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;

  MaintenanceLog('uninstall.cleanup', 'started');
  KillAgentImage('Yomori.Agent.exe');
  KillAgentImage('YukinoChan.exe');          // 改名前（v2.1.1 及更早）
  KillAgentImage('YukinoChan.Agent.exe');    // 曾经用过的独立代理名
  KillLegacyAgentCopy();

  // 顺序：进程 → 任务 → 副本 → 密钥。任务排在副本之前，否则删目录时它可能又把进程拉起来。
  DeleteAgentTasks();

  // taskkill /F 返回之后句柄释放还有几十毫秒的延迟，删太快会撞上"正在被占用"
  Sleep(500);
  RemoveAgentCopies();
  RemoveAgentSecrets();

  // 空目录才收（RemoveDir 语义）：rdp\ 里有任务状态与耗时统计，属于用户数据，
  // 卸载程序不该替用户清 —— 它在就留着整个 Yomori 目录。
  RemoveEmptyMaintenanceDirectory('uninstall.data-directory', ExpandConstant('{commonappdata}\Yomori'));

  AgentDir := ExpandConstant('{commonappdata}\Yomori\agent');
  BackupDir := ExpandConstant('{commonappdata}\Yomori\agent_b');
  if DirExists(AgentDir) or DirExists(BackupDir) then
    MaintenanceError('uninstall.verify-agent-copies', 'copy_directory_remaining');

  MaintenanceLog('uninstall.cleanup', 'finished errors=' + IntToStr(MaintenanceErrors));
  if (MaintenanceErrors > 0) and (UninstallSilent = False) then
  begin
    MessageText := '部分卸载回收步骤失败。';
    if DirExists(AgentDir) then
      MessageText := MessageText + #13#10 + '代理副本仍在：' + AgentDir;
    if DirExists(BackupDir) then
      MessageText := MessageText + #13#10 + '备用代理副本仍在：' + BackupDir;
    CleanupLogPath := ExpandConstant('{log}');
    if CleanupLogPath = '' then
      CleanupLogPath := MaintenanceLogPath;
    if CleanupLogPath <> '' then
      MessageText := MessageText + #13#10#13#10 + '卸载日志：' + CleanupLogPath;
    MsgBox(MessageText, mbInformation, MB_OK);
  end;
end;
