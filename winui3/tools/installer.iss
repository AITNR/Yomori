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
; 完成页显示结果，失败不阻断主程序安装。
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

; 改名前（v2.1.1 及更早）的安装目录名。仅用于升级后收掉旧目录的空壳，
; 不参与任何路径安装逻辑 —— 见 [Setup] 里 UsePreviousAppDir 的说明。
#define LegacyDirName "YukinoChan"

[Setup]
AppId={{D7A2C45E-9F3B-4A61-8C2D-1E5B7F0A93C6}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
; ⚠️ 别写 UpdatesInfoURL / AppUpdatesInfoURL —— 这指令在新版 Inno 才有，
;    runner 上装的版本（6.2.x）不认，编译直接 abort。

; 公共目录（Program Files）—— 装这里必须管理员，下面显式要求
DefaultDirName={pf}\Yomori
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
DisableDirPage=auto

; ⚠️ 必须显式关掉：默认值 yes 会让 Inno 把**旧安装的 InstallLocation** 当作默认目录，
;    直接盖掉上面的 DefaultDirName。改名前旧版装在 {pf}\YukinoChan，于是新版本
;    （AppId 不变，走升级）不声不响又装回 YukinoChan —— 目录名与产品名就此脱节，
;    卸载项、开始菜单、任务栏固定项全指向旧路径。
;    关掉之后：升级仍会先静默卸载旧版（同 AppId 的标准升级流程），再把文件铺到 {pf}\Yomori。
;    代价是用户当年手动改过的安装目录不再被沿用 —— 对这个产品可接受（路径规范、极少自定义）。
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
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes
OutputBaseFilename=Yomori-{#MyAppVersion}-setup
OutputDir={#OutDir}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
UninstallDisplayIcon={app}\{#MyAppExe}
SetupLogging=yes
; Restart Manager 根据安装文件路径检查占用，包含主控目录里的 Vulkan 运行时。
CloseApplications=yes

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
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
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
; ⚠️ 这一段是「快速路径」，**不是**唯一保障：Inno 处理 [UninstallDelete] 时遇到被占用的
;    文件只会静默跳过（日志里记一条失败，界面上什么都不提示），而卸载时代理多半还常驻着。
;    真正的兜底在 [Code] 的 CurUninstallStepChanged(usPostUninstall)：先结束代理进程、
;    再 DelTree 一遍，还删不掉就明确弹框告诉用户路径。
Type: files; Name: "{commonstartup}\Yomori RDP 会话代理.lnk"
; 改名前（v2.1.1 及更早）留下的自启项：指向 %ProgramData%\YukinoChan\agent，
; 那份副本早就没人创建了，留着只会让每个账户登录时白试一次。
Type: files; Name: "{commonstartup}\雪乃酱 RDP 会话代理.lnk"
Type: files; Name: "{commonstartup}\YukinoChan RDP 会话代理.lnk"
Type: filesandordirs; Name: "{commonappdata}\Yomori\agent"
Type: filesandordirs; Name: "{commonappdata}\Yomori\agent_b"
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
var
  AiPage: TInputOptionWizardPage;
  InstallMcp, McpNotSaved: Boolean;

function GetCustomSetupExitCode: Integer;
begin
  Result := 0;
  if WizardSilent and McpNotSaved then Result := 21;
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
begin
  AiPage := CreateInputOptionPage(wpSelectTasks, '本机 AI 助手（可选）',
    '不勾选也能正常使用 Yomori。',
    '勾选后，启动主控时将开启本机 MCP 并允许控制。其他本机应用也可能查看画面、发送输入和管理任务。可在「设置 → 开发者」关闭。', False, False);
  AiPage.Add('允许本机 AI 助手协助配置 Yomori');
  AiPage.Values[0] := False;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if PageID = AiPage.ID then Result := not FreshInstall;
end;

procedure ApplyInstallMcp();
var
  Code: Integer;
begin
  if not InstallMcp then Exit;
  McpNotSaved := True;
  if Exec(ExpandConstant('{app}\{#MyAppExe}'), '--install-mcp-defaults',
          ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0) then
  begin
    McpNotSaved := False;
    Log('已保存新装 MCP 授权；主控启动后按设置和环境变量生效。');
  end
  else begin
    Log('未能写入新装 MCP 授权，请在「设置 → 开发者」核对。');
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
    MsgBox('本安装程序需要管理员权限，才能把程序装到 Program Files。' + #13#10 + #13#10 +
           '请右键点击安装包，选择「以管理员身份运行」。', mbError, MB_OK);
    Result := False;
  end;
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
    // 读不出来（被独占、权限不足）就当「不同」：宁可多写一次，不能少写一次
    Exit;
  end;

  Result := (A <> '') and (A = B);
end;

procedure InstallUuFixPayload();
var
  Temp, Target, Pending: String;
begin
  ExtractTemporaryFile('uu_session_fix.dll');
  Temp := ExpandConstant('{tmp}\uu_session_fix.dll');
  if not FileExists(Temp) then
  begin
    Log('取不出 uu_session_fix.dll（安装包不完整？），跳过这一步');
    Exit;
  end;

  Target := ExpandConstant('{app}\uu_session_fix.dll');

  if IsSameFile(Target, Temp) then
  begin
    Log('uu_session_fix.dll 内容未变，保留现有文件（不停 UU 服务、不断远控）');
    Exit;
  end;

  if FileCopy(Temp, Target, False) then
  begin
    Log('uu_session_fix.dll 已更新：' + Target);
    Exit;
  end;

  // 覆盖失败 = 文件正被映像锁定（「UU 远程修复」注入着 GameViewerService）。
  // ⚠️ 这里**不要**去停服务：停 UU 服务 = 断掉用户可能正在用的远控，而这正是修复要治的事。
  // 改为排到下次启动时替换。在那之前旧 DLL 继续用，行为与新版本一致（内容差异只在被替换那一刻生效）。
  Pending := Target + '.new';
  if not FileCopy(Temp, Pending, True) then
  begin
    Log('uu_session_fix.dll 无法更新，临时件也写不进去：' + Pending);
    Exit;
  end;

  try
    RestartReplace(Pending, Target);
    Log('uu_session_fix.dll 被占用（多半是 UU 服务正在运行），已排到下次启动时替换：' + Pending);
  except
    // 同一个目标已经有挂起的替换操作时会冲突；那就留着 .new 让人看得见
    Log('uu_session_fix.dll 被占用，登记「重启后替换」失败，保留临时件：' + Pending);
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
    Log('会话代理自动部署没能启动（Exec 失败）：' + SysErrorMessage(ResultCode));
    Exit;
  end;

  Log('会话代理自动部署结束，退出码 ' + IntToStr(ResultCode));
  case ResultCode of
    0: AgentDeploySummary := '被控端代理已部署。目标账户下次登录时启动。';
    2: AgentDeploySummary := '无法确认旧代理已退出或副本仍被占用，本次未更新代理。';
    4: AgentDeploySummary := '代理副本已就绪。请在「通道管理」配置目标账户。';
    5: AgentDeploySummary := '代理副本已就绪，但登录自启未全部注册。可在「通道管理」重试。';
  else
    AgentDeploySummary := '被控端代理未部署成功。可在「通道管理」重试。';
  end;
  Log(AgentDeploySummary + ' 详情：' + ExpandConstant('{app}\logs\agent_deploy.log'));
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

// 从旧版（装在 {pf}\YukinoChan）升级上来时，同 AppId 会让 Inno 先静默跑一遍旧卸载器，
// 但卸载器只删它自己登记过的文件，目录本身会留下一个空壳。
// 这里在文件全部铺完之后收掉它 —— RemoveDir 只删空目录，里面还有用户放的东西就不动。
procedure CurStepChanged(CurStep: TSetupStep);
var
  LegacyDir: String;
begin
  // 在落盘前识别升级；文件落盘后卸载键和主程序都会存在。
  if CurStep = ssInstall then
  begin
    if WizardSilent then
      InstallMcp := ExpandConstant('{param:ALLOWAIMCP|0}') = '1'
    else
      InstallMcp := AiPage.Values[0];
    McpNotSaved := InstallMcp and not FreshInstall;
    if McpNotSaved then InstallMcp := False;
  end;
  if CurStep = ssPostInstall then
  begin
    LegacyDir := ExpandConstant('{pf}\{#LegacyDirName}');
    if DirExists(LegacyDir) then
    begin
      if RemoveDir(LegacyDir) then
        Log('已删除旧版遗留的空安装目录：' + LegacyDir)
      else
        Log('旧安装目录非空，予以保留：' + LegacyDir);
    end;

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
begin
  if not Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM "' + ImageName + '" /T',
              '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('结束 ' + ImageName + ' 时没能启动 taskkill：' + SysErrorMessage(ResultCode));
    Exit;
  end;

  // 0 = 至少结束了一个；128 = 本来就没有这个进程（正常，不是错误）
  if ResultCode = 0 then
    Log('已结束会话代理进程：' + ImageName);
end;

// 旧形态代理（v2.1.x 及更早的部署）：把整个程序目录复制到 ProgramData，
// 跑的是主控端那份 Yomori.exe。
// ⚠️ 不能直接 taskkill /IM Yomori.exe —— 那会把用户正开着的主控端界面一起杀掉。
//    这里按可执行文件路径精确匹配，只结束副本目录里的那些。
procedure KillLegacyAgentCopy();
var
  ResultCode: Integer;
begin
  if not FileExists(ExpandConstant('{commonappdata}\Yomori\agent\Yomori.exe')) then
    Exit;

  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
       '-NoProfile -NonInteractive -Command "Get-Process -Name Yomori -ErrorAction SilentlyContinue'
       + ' | Where-Object { $_.Path -like ''*\Yomori\agent\*'' } | Stop-Process -Force"',
       '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

procedure RemoveAgentCopies();
var
  Dir: String;
begin
  Dir := ExpandConstant('{commonappdata}\Yomori\agent');
  if DirExists(Dir) then
  begin
    if DelTree(Dir, True, True, True) then
      Log('已删除代理副本：' + Dir)
    else
      Log('代理副本删不干净（文件仍被占用）：' + Dir);
  end;

  Dir := ExpandConstant('{commonappdata}\Yomori\agent_b');
  if DirExists(Dir) then
  begin
    if DelTree(Dir, True, True, True) then
      Log('已删除备用代理副本：' + Dir)
    else
      Log('备用代理副本删不干净：' + Dir);
  end;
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
var
  ResultCode: Integer;
begin
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
              '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "'
              + 'Get-ScheduledTask -TaskName ''YomoriAgent_*'' -ErrorAction SilentlyContinue'
              + ' | Unregister-ScheduledTask -Confirm:$false -ErrorAction SilentlyContinue"',
              '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('删除登录自启任务时没能启动 PowerShell：' + SysErrorMessage(ResultCode));
    Exit;
  end;

  Log('已尝试删除登录自启任务（YomoriAgent_*），退出码 ' + IntToStr(ResultCode));
end;

// ── 卸载：删掉代理密钥与桥上属于本产品的固定文件 ─────────────────────────
// agent.key 是通道密码派生出来的密钥。ACL 只挡普通用户 —— 管理员和后续任何提权
// 程序都读得到；卸载之后用户可能已经改了密码，甚至这个账户已经删了，
// 留在盘上就是一份长期有效的凭据。
//
// ⚠️ 只删这几个**固定文件名**，绝不 DelTree 整个 rdp\<账户>：
//    那里还有 screenshots\ 与日志，可能被用户当资料。
procedure RemoveAgentSecrets();
var
  ResultCode: Integer;
begin
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
              '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "'
              + '$root = Join-Path $env:ProgramData ''Yomori\rdp''; '
              + 'if (Test-Path $root) { '
              + 'Get-ChildItem $root -Directory | ForEach-Object { '
              + '$d = $_.FullName; '
              + '@(''agent.key'',''status.json'',''command.json'',''stop.json'',''stats.json'') '
              + '| ForEach-Object { Remove-Item (Join-Path $d $_) -Force -ErrorAction SilentlyContinue }; '
              + 'Get-ChildItem $d -Filter ''live-log-*.ndjson'' -ErrorAction SilentlyContinue '
              + '| Remove-Item -Force -ErrorAction SilentlyContinue } }"',
              '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('清理代理密钥时没能启动 PowerShell：' + SysErrorMessage(ResultCode));
    Exit;
  end;

  Log('已清理代理密钥与桥上的固定文件，退出码 ' + IntToStr(ResultCode));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AgentDir: String;
  BackupDir: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;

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
  RemoveDir(ExpandConstant('{commonappdata}\Yomori'));

  AgentDir := ExpandConstant('{commonappdata}\Yomori\agent');
  BackupDir := ExpandConstant('{commonappdata}\Yomori\agent_b');

  // 静默卸载（升级安装时 Inno 会静默跑一遍旧版卸载器）绝不能弹框 —— 无人值守，弹了就卡死。
  if (DirExists(AgentDir) or DirExists(BackupDir)) and (UninstallSilent = False) then
    MsgBox('会话代理的程序副本没能删掉：' + #13#10#13#10
           + AgentDir + #13#10#13#10
           + '常见原因是那个目录里的程序还在运行 —— 只要还有账户登录着，代理就会常驻，'
           + '被占用的文件 Windows 不允许删除。' + #13#10
           + '注销所有账户（或重启）后手动删掉该目录即可；其余内容已正常卸载。',
           mbInformation, MB_OK);
end;
