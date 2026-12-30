# RDP Wrapper 源码集成计划书

> 此处保留组件来源和集成决策，不是当前用户操作指南。分发来源见[第三方说明](../winui3/third_party/rdpwrap/README.md)，当前构建和归档核验见[开发验证](../llmdoc/development/checks.mdx)。

日期 2026-12-12 · 已确认 · 核对基线 `b50b65ac618cfadbf1be0dd206d8148a19f652b9`

## 实施进度

固定提交的 C++ 源码和上游许可已接入 [Yomori 构建与打包工作流](../.github/workflows/build.yml)。首次启用改用随包 DLL，同步内容限于 INI。旧版部署仍可从原入口卸载。云端编译、两种真实产物和 Defender 实机验收待完成。

上游 INI 标记为 `2018-10-10`，最高版本段为 `10.0.17763.1`。包内分发的是这份上游配置。Yomori 通过原有更新代理按需从社区仓库获取新版 INI，也接受手工输入。现代系统首次离线启用需要已有匹配配置。配置检查要求当前构建和架构有对应条目，实际服务兼容性以运行回读和实机连接为准。 [上游配置](https://github.com/stascorp/rdpwrap/blob/a5c64a43319e4e375b391ad42c41504bcb349b4a/res/rdpwrap.ini) · [社区配置仓库](https://github.com/sebaxakerhtc/rdpwrap.ini/tree/314105a95bd2458c05863952414b9ba0661a7dc1)

## 目标与交付

把用户指定的 `stascorp/rdpwrap` C++ 源码纳入 Yomori，由 GitHub Actions 构建独立的 x64 `rdpwrap.dll`。安装版和绿色版随包提供该 DLL、上游初始配置和第三方许可。用户仍通过设置里的「多用户并发远程桌面（RDP）」或初始化向导显式选择解锁。安装或升级 Yomori 时，只将组件放入应用目录，实际启用走现有本机管理员操作和服务重启确认。首批验收覆盖 Windows 10/11 x64 的家庭版和专业版，按系统构建、授权条件和实测结果公布可用范围。

集成范围限于本机 RDP Wrapper 的部署、诊断和移除。继续使用现有账户与连接设置。主程序、Rust 会话代理和 FreeRDP 客户端各自维持原有加载路径。部署使用正常编译产物，Defender 保持默认防护，包被阻止时记录具体检测并停止该次启用或交付流程。 [Defender 检测技术](https://learn.microsoft.com/zh-cn/defender-endpoint/adv-tech-of-mdav)

## 原有入口与接入点

| 入口 | 当前行为与实施接入点 |
| --- | --- |
| [SettingsPage.xaml.cs](../winui3/src/Yomori.App/Views/SettingsPage.xaml.cs)、[InitWizardController.cs](../winui3/src/Yomori.App/Views/InitWizardController.cs) | `OnRdpUnlock` 与向导调用 `RdpUnlockService.UnlockAsync`，设置页 `OnRdpUninstall` 调用 `RdpUninstallService.UninstallAsync`。两处复用同一套随包组件预检、用户确认和结果显示。 |
| [RdpUnlockService.cs](../winui3/src/Yomori.App/Services/RdpUnlockService.cs)、[RdpReleaseResolver.cs](../winui3/src/Yomori.App/Services/RdpReleaseResolver.cs) | 原首次安装使用 `sebaxakerhtc/rdpwrap` 发布工具或用户选定的安装包。随包组件接入 `UnlockAsync` 的首次启用分支，发布解析入口用于旧版卸载。 |
| [RdpReadOnlyDetector.cs](../winui3/src/Yomori.App/Services/RdpReadOnlyDetector.cs) | `Detect` 读取 Wrapper、服务、RDP-Tcp 监听和 INI 覆盖。沿用这四项，在诊断中补充组件来源、版本、文件摘要和部署路径。 |
| [RdpRegistryService.cs](../winui3/src/Yomori.App/Services/RdpRegistryService.cs)、[RdpServiceControl.cs](../winui3/src/Yomori.App/Services/RdpServiceControl.cs)、[RdpTransactionStore.cs](../winui3/src/Yomori.App/Services/RdpTransactionStore.cs) | 复用注册表读写与回读、服务控制、互斥锁和事务账本。为随包装配增加 DLL 的前后状态、来源和安装归属，旧账本缺少字段时按旧流程识别。 |
| [RdpUninstallService.cs](../winui3/src/Yomori.App/Services/RdpUninstallService.cs) | `UninstallAsync` 按部署归属选择路径。随包部署使用本机事务恢复和文件清理。既有第三方安装沿用原有卸载和诊断入口。 |

## 源码、构建与分发

1. 计划以 `stascorp/rdpwrap` 的 `a5c64a43319e4e375b391ad42c41504bcb349b4a` 为首次审查基线。把 `src-x86-x64-Fusix` 里 DLL 所需的 C++ 源码、头文件和导出定义放入拟建的 `winui3/third_party/rdpwrap/`，记录上游提交、导入文件、许可证及构建适配改动。保留原文件声明，在修改文件中注明变更。先在云端验证现代 MSVC 构建和服务加载所需的运行库，避免拿旧版 VS 工程能打开当成可交付。 [上游 C++ 源码](https://github.com/stascorp/rdpwrap/tree/a5c64a43319e4e375b391ad42c41504bcb349b4a/src-x86-x64-Fusix) · [Apache-2.0 许可](https://github.com/stascorp/rdpwrap/blob/a5c64a43319e4e375b391ad42c41504bcb349b4a/LICENSE)
2. 组件包只纳入本次构建的 `rdpwrap.dll`、通过兼容性验证的 INI、构建清单和许可材料。官方 `v1.6.2` ZIP 的 `RDPWInst.exe` 内含微软 `rdpclip.exe` 与 `rfxvmt.dll`，因此 `src-installer/resource.res`、上游 EXE/MSI 和微软系统文件均排除在源码导入与分发范围外。云端检查组件目录的允许清单及产物依赖。 [官方发布](https://github.com/stascorp/rdpwrap/releases/tag/v1.6.2) · [上游安装器资源引用](https://github.com/stascorp/rdpwrap/blob/v1.6.2/src-installer/RDPWInst.dpr#L689)
3. 在 [.github/workflows/build.yml](../.github/workflows/build.yml) 增加独立构建步骤，把 DLL、INI 和含上游 SHA、架构及文件 SHA-256 的清单交给 [package_release.py](../winui3/tools/package_release.py)。打包脚本将组件放入 `dist/app` 的独立子目录，核对两种包的组件内容和哈希。CI 与正式发布复用同一构建入口，每次按 Actions 运行 ID 和 `headSha` 独立归档。编译和需编译的验证全部走 GitHub Actions。
4. 在 [components.json](../winui3/third_party/components.json) 登记来源、归属和 Apache-2.0，让 `THIRD-PARTY-NOTICES.txt` 与「设置 → 关于 → 开源许可」同步显示，随包提供许可证全文。若选定版本带 `NOTICE`，一并提供适用内容。发布的对应源码包含实际使用的组件源码、补丁和构建配置。

## 启用、更新与恢复

1. **只读预检。** 获取当前系统组件完整性、`termsrv.dll` 实际版本、Wrapper 归属、服务和活动会话状态。检查随包清单、文件完整性和 x64 匹配。发现未知服务配置、系统文件异常或缺件时，在改动前返回具体原因。家用版按真实构建和实测结果判定。用户明确继续后获取 `RdpOperationLock`，重新读取同一台本机的状态。运行任务或存在可能断开的会话时沿用现有影响确认。
2. **确认可用配置。** 首次启用在改动系统前，使用 `RdpReadOnlyDetector.AnalyzeIni` 检查待用 INI 是否覆盖当前 `termsrv.dll` 版本及架构。优先使用本机或随包的有效配置。缺少覆盖时，通过已配置的应用代理从 `sebaxakerhtc/rdpwrap.ini` 同步，或使用用户提交的配置。先校验候选再部署，服务加载和监听回读通过后才结案。找不到可用配置时显示当前版本，停在诊断并保留原服务和文件。
3. **备份后部署。** 在 `RdpTransactionStore.Begin` 创建并持久化快照，记录服务配置、原服务状态、注册表值、DLL 和 INI 的原有状态与摘要。现有安装路径归属不明时先诊断。组件部署到独立于 Yomori 安装目录的受保护系统级目录，确认目录只允许管理员和 SYSTEM 写入，并核验复制件。使用 `RdpServiceControl.RestartWithWork` 协调受影响服务的停启，在事务内应用允许的配置和文件变更。部署目录持久化后才允许服务引用它，避免便携目录移动或应用覆盖升级导致服务引用失效。远程配置、认证和防火墙沿用现有设置，Windows 系统二进制保持原样。
4. **回读与失败处理。** 通过 `Detect` 回读实际服务路径、服务恢复结果、RDP-Tcp 监听和 INI 版本。文件存在、系统调用成功或写入配置成功只算对应步骤通过。启用失败时按事务恢复原本的服务配置、文件和服务运行状态，再次检测并保留具体错误。出现第三方改动、服务状态不明或异常中断时，复用 `ResolveStale` 的对账逻辑，先核对当前状态，再决定继续恢复。用户取消发生在系统变更前时直接结束，进入写入阶段后的取消按事务收尾，避免半套部署。
5. **已装用户与卸载。** 已装上游版的用户可继续检测、更新 INI 和卸载，应用升级时沿用原部署。更换已装 DLL 时，先在设置页卸载当前部署，再确认启用随包版本。Yomori 管理的部署按账本恢复启用前的服务配置和注册表，服务恢复后才清理由本次部署创建的 DLL 和 INI，清理前保存 INI 备份。应用卸载前可用同一入口先移除已启用的服务组件。
6. **界面状态。** 设置页与向导用同一条本机事务路径，沿用既有警告、进度和回读。随包路径对应的确认文案说明管理员权限以及服务重启可能断开会话。对缺失或启动受阻的文件显示路径和操作错误，并提示从 Windows「保护历史记录」核对实际原因。取消和失败回到真实检测状态。

## 验证与验收

| 场景 | 通过条件 |
| --- | --- |
| 云端构建、许可与两种包 | Actions 对应 SHA 成功产出 `app-package`。安装版与绿色版携带同次构建的组件和许可，组件清单及其 SHA-256 一致，检查安装器及组件未携带上游安装工具、`rdpclip.exe` 或 `rfxvmt.dll`。正常启动、现有 FreeRDP 连接和第三方许可页通过冒烟。 |
| 干净 Windows 与 Defender | 在默认防护的 Windows 10/11 x64 测试机从实际交付渠道下载，分别安装 EXE、解压绿色版、启动应用并触发启用。记录 Windows 构建、Defender 安全情报版本、包哈希、阶段及保护历史记录。发生检测时记录检测名、受影响路径和处置结果，疑似误判时可提交微软复核。应用包或组件被阻止的交付场景视为未通过。 |
| 首装与断网 | 使用已覆盖的系统构建，断网条件下可用随包组件完成启用，后台无安装器下载。启用前受保护的系统部署目录和服务状态无变化。确认后由本机控制台操作，按许可范围用测试账户实际连接并验证所需会话，服务监听只是中间证据。 |
| 缺件、取消及部分失败 | 覆盖错误架构、摘要不符、INI 缺段、复制失败、拒绝权限、服务启动失败和应用中断。可预检的失败发生在系统写入前。写入后的失败可按账本恢复或在复查后明确提示人工处理，原配置和服务状态可核对。 |
| 升级、旧安装及卸载 | 覆盖已有上游版和已有 Yomori 部署。应用升级不触发替换或重启，显式更新和卸载后可回读恢复值与服务状态。测试从本机控制台执行，必要时按结果提示重新连接，使用测试账户验证实际登录。 |

公开发布前需取得匹配包哈希的实机结果。若上游基线在现代受支持构建上无法正常加载，先提交兼容性证据和受影响矩阵，再决定是否调整源码基线。若 Defender 拦截最终产物，报告对应测试结果，发布状态保持待验证。 [Windows 保护历史记录](https://support.microsoft.com/en-us/windows/security/windows-security/protection-history-in-the-windows-security-app) · [微软样本提交](https://www.microsoft.com/en-us/wdsi/filesubmission)
