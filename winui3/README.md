# Yomori · Windows 工程

本分支的[原版 WinUI 与后台使用指南](../docs/yomori-host-workspace-guide.md)说明首次接入、数据找回、本次授权和退出。已发布版本可另查[会话与任务手册](USER_GUIDE.md)。定位实现从[四层九域](../llmdoc/architecture.mdx)开始。需要查旧版实现时用 Git 历史，不按旧版命令构建当前分支。

## 一、工程入口

| 目录 | 职责 |
| --- | --- |
| [Yomori.App](src/Yomori.App/) | 原版 WinUI 主窗口。无参启动和旧快捷方式走同一窗口，页面通过 `HostPageModels` 和 `HostSession` 读取状态、提交操作。 |
| [Yomori.Host](src/Yomori.Host/) | 配套后台。处理数据迁移、日历调度、批次执行、结算和维护。关闭前端可保留后台。 |
| [Yomori.Client](src/Yomori.Client/) · [Yomori.Control](src/Yomori.Control/) | 前端与独立控制工具使用同一客户端核对协议、构建、进程和后台代次。使用范围见[本机管道](docs/agent-protocol.md#工作区本机管道)。 |
| [Yomori.Core](src/Yomori.Core/) | 不依赖 WinUI 的领域规则。依赖方向是 App → Core。 |
| [agent-rs](agent-rs/) | 目标会话内的 Rust 代理。传输和执行的约定见[代理协议](docs/agent-protocol.md)。 |
| [Yomori.RdpNative](src/Yomori.RdpNative/) | FreeRDP 原生桥接。实际使用的二进制由[运行时锁与构建记录](../docs/rdp-runtime-release.md)确定。 |
| [skydive-rs](skydive-rs/) 与 [Yomori.SkydiveNative](src/Yomori.SkydiveNative/) | 实时会话、媒体和输入。区分[会话授权](../llmdoc/skydive/session.mdx)与[操作证据](../llmdoc/skydive/input-evidence.mdx)。 |
| [Yomori.Watchdog](src/Yomori.Watchdog/) | 主控进程外的响应检测与故障诊断。 |
| [tests](tests/) 与 [tools](tools/) | 生产用例回归、协议夹具、构建和交付检查。 |

## 二、环境要求

发布目标为 Windows x64。最低系统、运行时与包的使用方式见[安装与运行](../README.md#安装与运行)。开发依赖以[主工程](src/Yomori.App/Yomori.App.csproj)、[原生依赖锁](native-deps/)及工作流实际选择为准。运行应用不需要安装 llmdoc，查文档也可以直接打开 MDX。

## 三、编译与运行

### GitHub Actions

所有编译、需要编译的回归和安装包构建均在 GitHub Actions 执行。工作流参数和锁定版本以对应提交为准。

- [CI](../.github/workflows/ci.yml)：PR、主线推送或手动检查。先核对运行 ID、源提交和实际检出的提交，再查作业结果。
- [构建与打包](../.github/workflows/build.yml)：准备运行时、编译各组件、生成安装版和绿色版，并核对载荷及许可证。
- [正式发布](../.github/workflows/release.yml)：独立授权操作。不要把测试版归档或滚动标签当成正式发布结果。

下列是工作流打包阶段的等价参数，供在 **Actions 作业** 内对照已有构建产物，不是本地编译步骤。`$name` 与 `$version` 来自本次作业；自包含构建另加 `--publish-dir ci-publish`。

```powershell
python winui3/tools/package_release.py --build-dir ci-build --backend-dir ci-backend `
  --web-dist web/remote-client/dist `
  --assets assets --agent-rust-dir winui3/agent-rs/target/release `
  --out dist --name $name --version $version
```

[分离验证](../.github/workflows/verify-host-split.yml)和[整包验证](../.github/workflows/verify-host-package.yml)分别核对源码与候选包。按[验收矩阵](../docs/yomori-original-winui-host-frontend-plan.md#候选包验收矩阵)记录同一构建的激活、重接、数据恢复、真机与回退证据。源码检查不会放行 S9。

拿到 PR 包时选择对应成功运行的 `app-package`，核验安装程序版本、大小和 SHA-256。验收要区分打包目录、实际安装目录和正在运行的代理副本。详见[开发检查](../llmdoc/development/checks.mdx)。

## 排障

| 问题 | 从哪里查 |
| --- | --- |
| 通道已连接但任务未开始 | [代理预检](../llmdoc/environment/preflight.mdx) → [命令回执](../llmdoc/execution/remote.mdx) → [运行终态](../llmdoc/execution/lifecycle.mdx) |
| 多画面切换、全屏或恢复失败 | [窗口租约](../llmdoc/desktop/surface.mdx) · [呈现与恢复](../llmdoc/desktop/recovery.mdx) |
| 外部调用或脚本适配 | [MCP 接入](../docs/mcp-agent-integration.md) · [脚本适配库](../script-adaptations/README.md) · [日志适配](docs/external-log-adapter-guide.md) |
| 日志与实际结果不符 | [展示与归档](../llmdoc/feedback/logs.mdx) · [模型与缓存](../llmdoc/feedback/model.mdx) |

更改业务约束时更新相应知识页和检索用例。命令见[文档导航](../docs/README.md)，开发与授权边界见[项目规则](../AGENTS.md)。
