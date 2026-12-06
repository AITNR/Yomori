<!-- markdownlint-disable MD033 MD041 -->
<div align="center">

<img alt="Yomori" src="assets/logo.png" width="150" />

# Yomori

_✨ 二游脚本统合管理器 ✨_

[![C#](https://img.shields.io/badge/C%23-512BD4?logo=dotnet&logoColor=%23FFFFFF)](https://github.com/AITNR/Yomori/tree/main/winui3)
[![WinUI 3](https://img.shields.io/badge/WinUI%203-0067C0)](https://github.com/AITNR/Yomori/tree/main/winui3)
[![C](https://img.shields.io/badge/C-A8B9CC?logo=c&logoColor=%23000000)](https://github.com/AITNR/Yomori/tree/main/winui3/src/Yomori.RdpNative)
[![Python](https://img.shields.io/badge/Python-3776AB?logo=python&logoColor=%23FFFFFF)](https://github.com/AITNR/Yomori/tree/main/winui3/tools)
[![license](https://img.shields.io/github/license/AITNR/Yomori)](https://github.com/AITNR/Yomori/blob/main/LICENSE)
[![platform](https://img.shields.io/badge/platform-Windows-blueviolet)](https://github.com/AITNR/Yomori#6-运行环境)
[![release](https://img.shields.io/github/v/release/AITNR/Yomori?label=release)](https://github.com/AITNR/Yomori/releases)
[![downloads](https://img.shields.io/github/downloads/AITNR/Yomori/latest/total)](https://github.com/AITNR/Yomori/releases/latest)
[![stars](https://img.shields.io/github/stars/AITNR/Yomori?style=flat)](https://github.com/AITNR/Yomori/stargazers)
[![commit activity](https://img.shields.io/github/commit-activity/m/AITNR/Yomori)](https://github.com/AITNR/Yomori/commits/main)
[![QQ 群](https://img.shields.io/badge/QQ%20%E7%BE%A4-1070749681-12B7F5)](https://qm.qq.com/q/Zm2aC5L10u)

**会话隔离 · 多路并行 · FreeRDP 原生内嵌**

[下载最新版](https://github.com/AITNR/Yomori/releases/latest) | [使用手册](winui3/USER_GUIDE.md) | [构建说明](winui3/README.md)

</div>

> **仓库迁移提示：** 本项目原位于 [AITNR/Yomori-old](https://github.com/AITNR/Yomori-old)，现已迁移至本仓库（`AITNR/Yomori`）。本仓库是项目唯一活跃仓库；旧仓库仅作历史存档，不再维护、不再接受 Issue 与 Pull Request。

Windows 桌面应用，使用 C# 与 WinUI 3（Windows App SDK）开发。最新正式发行版为 **v2.5.0**；主线持续迭代，未发布变更见 [变更记录](winui3/CHANGELOG.md)。

用途：统一管理多个 Windows 账户下的每日自动化任务 —— 配置执行环境、按通道编排任务、监控执行状态，
并在任务结束后按配置完成收尾（保持会话 / 断开 / 注销 / 关机）。

![多画面：主画面与缩略画面并行监控](docs/images/screenshot-multiview.png)

---

## 1. 背景与设计目标

常见的游戏自动化工具（如 BetterGI、MaaEnd）通过模拟点击与键鼠注入实现操作，依赖桌面前台窗口与单一鼠标焦点。
这带来两个固有约束：

- **同一桌面内无法并行执行。** 两个实例同时运行时会相互干扰，实际只能串行排队。
- **执行期间桌面处于被占用状态。** 鼠标与窗口焦点受自动化程序控制，操作者无法同时进行其他工作。

多账户场景还伴随另外三项成本：账户切换耗时（注销、登录、等待桌面加载）、执行状态不可见、结束后无人收尾。

本程序不以"多开进程"作为解决方案 —— 进程隔离无法解决焦点争用。其基础是**会话隔离**：每个账户运行在独立的
Windows 会话中，每个会话拥有各自的桌面、鼠标与输入焦点。因此多个通道可以真正并行，各通道的输入事件也不会落到
其他会话的窗口上。

并行数量仍受目标系统的会话数限制，见第 2 节。

---

## 2. 前置条件：多会话支持

通道功能依赖目标机器允许**同时存在多个交互式会话**。该条件不满足时，第二条通道会顶替第一条的桌面，通道功能无法正常使用。

本机多会话的解锁能力由 **RDP Wrapper** 提供。程序已将解锁流程整合到设置页：进入「设置」页面点击「解锁 RDP」按钮，程序会下载 RDP Wrapper 并自动完成安装与配置，无需再按照外部文档逐步操作。若一次没有成功，可以多尝试几次——失败多与网络有关（下载源不可达、连接超时或下载中断）。

RDP Wrapper 项目地址：<https://github.com/stascorp/rdpwrap>

| 目标 | 是否需额外配置 |
|---|---|
| 另一台机器（跨机器通道） | 不需要。各机器使用各自的会话，天然并行 |
| 本机其他账户 | 在「设置」页点击「解锁 RDP」，由程序下载并自动执行 RDP Wrapper |
| Windows Server | 不需要。配置远程桌面会话主机即可支持多会话 |

解锁针对 Windows 的系统 RDP 限制，仍可能受系统版本、系统更新或安全软件影响。点击「解锁 RDP」后，切换至目标账户登录一次并同时连接两条通道；两个画面均正常刷新表示多会话已生效。
若仅有一个画面正常、另一个将当前桌面顶回锁屏，或解锁过程报错，请先确认网络可用（必要时关闭代理或放行防火墙），再重试点击「解锁 RDP」。

---

## 3. 功能界面

### 3.1 通道管理：配置执行环境

![通道管理界面](docs/images/screenshot-channels.png)

一条**会话通道**由以下要素构成：目标机器、目标账户、该账户的凭据、一条专用指令通道、一路画面连接。

配置通道的目的在于建立一套独立的桌面环境。独立账户对应独立会话，独立会话对应独立的鼠标焦点与前台窗口；
多个通道即多套桌面，可同时运行。

配置流程共三步（通道功能恒为开启，没有总开关）：

1. 新建通道，填写通道名称、**目标主机**（本机其他账户填 `127.0.0.1`，另一台机器填 IP，可带端口）、**目标账户**；
2. 在密码框中输入该账户密码，点击「**保存凭据**」。密码仅存入 Windows 凭据管理器，不写入 `config.json`；
3. 安装程序时会自动部署会话代理，正常使用无需手动部署；完成配置后点击「重新预检」，直至无阻塞项。

> **会话代理的部署原因**：Windows 上跨会话启动进程只能由目标会话一侧发起。安装时程序会将自身复制到
> `C:\ProgramData\Yomori\agent\`（所有账户可读），并在公共启动目录创建快捷方式，目标账户下次登录时代理被拉起并常驻，
> 等待指令。安装完成后如目标账户已经登录，建议注销目标账户并重新连接一次，使代理进入该会话。

预检区域显示以下检查结果：账户是否存在、远程桌面是否开启、代理是否在线。目标账户至少成功登录过一次，代理才能被拉起。

### 3.2 任务编排：按通道配置队列

![任务编排界面](docs/images/screenshot-tasks.png)

页面分三栏，依次管理执行通道、该通道的任务队列和选中任务的参数：

| 栏 | 内容 |
|---|---|
| 左：执行通道 | 「本地执行（当前会话）」及各条通道 |
| 中：该通道的任务 | 序号即执行顺序，支持上移、下移、添加、删除 |
| 右：任务详情 | 启动命令与参数、工作目录、最大运行时间、超时处理方式、完成判定 |

「本地执行」固定为第一项，也是新建任务的默认归属，以避免任务在未选定通道时被下发到其他账户。

**并行规则：通道之间并行，通道内部串行。** 多条通道各自执行任务队列，互不等待；同一条通道内的任务按顺序依次执行。
一次最多并行 8 条通道，超出部分会被截断，并明确列出未执行的通道。任务类型包括等待、脚本和系统收尾；图像定位点击可作为任务中的 GUI 子任务。

### 3.3 多画面：执行监控

即本文开头的截图。多画面页提供自动、均等网格、主画面与缩略栏、左右 / 上下分栏及自由布局；布局和比例可保存，主画面可从右侧缩略栏切换。
远程桌面连接方式可选择系统 `mstscax` 控件内嵌、`mstscax` 纹理、FreeRDP 内嵌或系统 `mstsc` 独立窗口。内嵌画面可直接操作鼠标与键盘；FreeRDP 模式支持硬件解码及 D3D11 渲染。

- 每页最多 4 路；通道数超过四条时提供翻页；
- 每格可弹为独立窗口并移至其他显示器；
- 单条通道另有独立页面：画面占满，下方附该通道的事件列表。

窗口右侧为状态面板，显示当前状态、进度与耗时，可收起为窄条或整列关闭。

---

## 4. 快速上手

| 步骤 | 位置 | 操作 |
|---|---|---|
| 1 | 设置 | 点击「解锁 RDP」（由程序下载并执行 RDP Wrapper；跨机器通道可跳过） |
| 2 | 会话通道 → 通道管理… | 配置通道、保存凭据、完成预检（安装时自动部署会话代理） |
| 3 | 任务编排 | 选择通道、添加任务、填写启动命令与超时设置 |
| 4 | 顶栏「开始执行」 | 通过多画面监控执行，结束后按配置收尾 |

收尾行为可配置：任务全部结束后自动关机（带可取消倒计时）、异常报告、开机自启。
点击窗口关闭按钮不会直接结束程序，默认询问「收进状态栏」或「退出」；收进状态栏时任务与画面继续运行，
可通过托盘图标恢复主界面。

对于 UU 远程，目前已修复远程控制落到错误被控会话的问题，能够优先连接目标会话。该能力仍属实验性功能，
若遇到会话选择异常，请重新连接并再次尝试。

---

## 5. 功能概览

| 能力 | 说明 |
|---|---|
| 任务编排 | 按通道组织等待、脚本（exe / bat / py 等）与收尾任务；支持并发组（全部完成 / 任一完成即继续）、超时处理、按窗口标题或进程名判定完成，以及图像定位点击子任务 |
| 会话通道 | 任务分发至不同账户或不同机器并行执行；每个通道为独立 Windows 会话，互不争用焦点；通道间并行、通道内串行，上限 8 条 |
| 远程画面 | `mstscax` / FreeRDP 内嵌或 `mstsc` 独立窗口；多画面布局、主画面切换、FreeRDP 硬件解码与分辨率设置 |
| 运行反馈 | 状态面板、运行日志、按来源区分的脚本耗时统计 |
| 凭据存储 | 密码仅保存于 Windows 凭据管理器；导出配置时剥离密码字段 |
| 系统会话解锁 | 设置页「解锁 RDP」一键下载并安装 RDP Wrapper，解除客户端版单会话限制；提供还原注册表与卸载回退 |
| UU 远程修复 | 实验性开关，修正 UU 远程连到被控会话而非主控桌面的问题，不修改 UU 自身文件 |
| 主控会话保护 | 本机通道连上后可自动切回主控会话；单账户单会话策略生效时，连接前给出提示 |
| 本机 MCP 服务 | 可选开启仅监听本机回环地址的 Streamable HTTP 服务；支持只读观察或授权控制 |
| 收尾 | 自动关机（可取消）、异常报告、开机自启 |
| 其他 | 单实例运行、托盘常驻、`F8` 停止执行、`Ctrl+Alt+F8` 紧急停止、跟随系统主题、高 DPI 多显示器支持 |

界面采用原生 Fluent 设计：Mica 背景、自定义标题栏、浅色 / 深色跟随系统、高 DPI 下不模糊。

---

## 6. 运行环境

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 1809（build 17763）及以上，推荐 Windows 11；x64 |
| 运行时 | 绿色版需 .NET 8 桌面运行时；自包含版无需安装 |
| 权限 | 主控端建议以管理员权限运行（部署代理需要）；被控端代理以普通权限运行 |
| 远程桌面 | 目标账户**必须设置登录密码**；目标机需能接受 RDP 连接 |

## 7. 构建

```bash
cd winui3
dotnet restore
dotnet build -c Release -p:Platform=x64
```

产物为 `unpackaged` 模式，双击即可运行，无需 MSIX 安装或侧载：

```text
winui3/src/Yomori.App/bin/x64/Release/Yomori.exe
```

两点注意事项：

- **内嵌画面依赖原生层 `ycn_rdp.dll`**（FreeRDP 桥接层）。该文件为构建产物，未纳入版本库，全新克隆后需自行编译一次，
  步骤见 [winui3/README.md](winui3/README.md) 第三节。
- **程序运行期间不要直接执行 `dotnet build`**：exe 被占用会导致资源包 `Yomori.pri` 未更新，启动后切换页面可能崩溃。
  须先完全退出程序再构建。

---

## 8. 文档

| 内容 | 位置 |
|---|---|
| 完整技术说明：环境、构建、目录结构、实现原理 | [winui3/README.md](winui3/README.md) |
| 使用手册：界面说明、逐字段配置、故障排查 | [winui3/USER_GUIDE.md](winui3/USER_GUIDE.md) |
| 变更记录 | [winui3/CHANGELOG.md](winui3/CHANGELOG.md) |
| 设计文档与计划书 | [winui3/docs/](winui3/docs/) |
| Python / PySide6 版本移植记录 | [winui3/docs/migration-from-python.md](winui3/docs/migration-from-python.md) |
| 已知限制与后续计划 | [winui3/docs/known-limits-and-roadmap.md](winui3/docs/known-limits-and-roadmap.md) |

---

## 9. 已知限制

- **本机多账户的并行数量取决于 Windows 版本与授权。** 多数客户端版同时仅允许一个交互式会话，连接后当前桌面会被锁定。
  建议在无人值守场景使用；需要同时操作本机时，请使用跨机器通道，或按第 2 节启用多会话支持。
- **目标账户必须设置密码**，空密码账户无法通过 RDP 登录。
- **安装后如目标账户已经登录，建议注销并重新连接一次**，使自动部署的代理进入该会话；否则可能表现为"连接成功但任务不执行"。
- **一条通道对应一个账户**，两条通道共用同一账户会争用同一会话。
- **一次最多 8 条通道并行**，超出部分会被截断并说明原因。
- **断线告警最长约 90 秒**：心跳判定保留 90 秒启动宽限期，以避免将正常登录过程误报为失联。
- **收进状态栏不等于任务隔离**：仍为同一进程，仅窗口不可见。退出程序时本地任务会被清理，远程通道的任务在被控机上继续运行。

---

## 10. 仓库结构

```text
winui3/       C# / WinUI 3 主工程（Yomori.sln、src/、docs/、tools/）
assets/       应用图标（icon.ico）与 logo 源图 —— 同时作为程序定位根目录的标记，请勿删除
config.json   运行时配置（任务、会话通道、窗口几何）
docs/         文档截图
```

数据目录（`config.json` / `logs/` / `runtime_stats/`）均位于程序根目录下。程序通过「同级目录存在 `config.json` 或 `assets/`」
向上回溯定位根目录，因此 `assets/` 需随程序一同分发。

---

## 11. 旧版本与仓库迁移

仓库早期包含一套 Python + PySide6 实现（v1.0 RC1），已于 2026-09-28 移除；当前 `winui3/` 为唯一主线。
如需旧代码，可从移除前的 Git 历史中获取。

项目原仓库为 [AITNR/Yomori-old](https://github.com/AITNR/Yomori-old)，现已迁移至本仓库（`AITNR/Yomori`）。
旧仓库仅作历史存档，不再维护，也不再接收 Issue 与 Pull Request；源码、文档、发布与问题跟踪均以本仓库为准。

---

## 12. 反馈与交流

缺陷与功能建议可在 [Issues](https://github.com/AITNR/Yomori/issues) 提交，附上版本号、复现步骤与日志
（`logs/` 目录，必要时脱敏）能显著缩短定位时间。

使用问题、安装配置讨论与版本通知发布在 QQ 群，点击群号可直接加入：

**QQ 群：[1070749681](https://qm.qq.com/q/Zm2aC5L10u)**

---

## 13. 许可证

本程序以 [GNU General Public License v3.0](LICENSE) 发布。Copyright (c) 2026 YukinoChan。

GPL-3.0 要求在分发目标代码时一并提供对应源码，并随附许可证全文。源码即本仓库
（<https://github.com/AITNR/Yomori>），与各次发布的版本一致；发布包与安装目录内也带有
许可证全文（`LICENSE.txt`）。

分发修改后的版本时，整份作品仍须以 GPL-3.0 发布并提供源码 —— 这是该许可证的义务，
不因改动多少而豁免。

程序在分发时包含下列第三方组件：FreeRDP、WinPR（FreeRDP 的 Windows 平台抽象层）、OpenSSL（以上均为 Apache License 2.0），以及 zlib、cJSON（zlib License / MIT）；托管层为 .NET 8 运行时、Windows App SDK 与若干 NuGet 包（均为 MIT）。上述许可均与 GPL-3.0 兼容，各自的原始条款不被本项目的许可取代。

各组件的完整版权与许可条款见安装目录或发布包内的 `THIRD-PARTY-NOTICES.txt`，也可在程序内「设置 → 关于 → 开源许可」查看清单。

组件清单维护于 `winui3/third_party/components.json`，是程序界面与打包脚本共用的唯一数据源；`THIRD-PARTY-NOTICES.txt` 由 `winui3/tools/gen_third_party_notices.py` 在打包时依据该清单与构建所用 vcpkg 的许可证原文生成，不随仓库静态维护。

---

<p align="right">
  <img alt="访问量" src="https://count.getloli.com/@Yomori?theme=booru-lewd&amp;padding=7&amp;offset=0&amp;align=top&amp;scale=1&amp;pixelated=1&amp;darkmode=auto">
</p>
