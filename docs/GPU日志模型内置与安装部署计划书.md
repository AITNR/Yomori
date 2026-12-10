# GPU 日志模型内置与安装部署计划书

## 范围

Windows x64 安装包和绿色包随主控交付当前已验证的 MiniMind3 V27 Q4_0、配套 tokenizer 及 llama.cpp b12977 Vulkan 运行库。安装包离线安装时自动将组件写入主控目录，绿色包解压即可取得同一套组件。「设置 → 数据与日志 → GPU 日志模型」默认开启，覆盖新建配置和缺少该字段的旧配置。升级保留已保存的开关状态。模型继续按需加载、共享会话并在空闲后释放。

## 当前实现与接入点

| 位置 | 处理方式 |
|---|---|
| `winui3/tools/Install-TaskLogModel.ps1`、`TaskLogModel.cs` 的 `Installed` 和 `StartAsync` | 当前需手动安装到 `assets/task-log-model`。复用现有目录、模型与 tokenizer 哈希及 Vulkan 启动参数，保留手动脚本作为修复入口。 |
| `.github/workflows/build.yml` 中调用 `package_release.py` 的步骤 | 在生成 `dist/app` 前取得固定版本的模型载荷，核对下载和缓存的 SHA-256。测试构建和正式构建共用此入口。 |
| `winui3/tools/package_release.py` 的 `main`、`_verify` | 增加模型载荷输入，完成现有裁剪后把已验证目录复制到 `dist/app/assets/task-log-model`。`_verify` 检查元件、大小和版本；绿色包从同一个 `dist/app` 生成。 |
| `winui3/tools/installer.iss` 的 `[Files]`、`CurStepChanged` | 从 `dist/app` 随主控安装模型组件。优先用现有 `[Files]` 递归规则，避免第二份安装载荷。`CurStepChanged` 现有代理部署和 UU 修复安装流程保持原行为。 |
| `AppConfig.UseTaskLogModel`、`ConfigManager.Load`、`MainViewModel.SetTaskLogModelEnabled`、`SettingsPage.xaml` | 在配置属性初始化时设默认 `true`，核对新建和反序列化路径。`config.json` 中已有 `use_task_log_model: false` 或 `true` 时按原值读取。设置页提示组件已随包部署和 Vulkan 要求，缺失或损坏时给出同版本包的修复指引。同步 `winui3/docs/live-script-logs.md`，发布前在 `winui3/CHANGELOG.md` 合并交付及默认值变化。 |

## 载荷与数据流

1. 核对 V27 权重和 tokenizer 的来源、再分发条款及随附说明，收齐 llama.cpp、运行库和 OpenMP 的许可文本。以现有验证通过的权重、tokenizer 和 Vulkan 文件集为基准。源代码仓库登记版本、固定下载地址、文件清单和摘要。载荷拟放到独立的版本化 GitHub 预发布资产，供 CI 下载。预发布使用 `task-log-model-v27-b12977` 标签，不设为最新版本。发布该资产是独立操作，需得到授权。第三方说明记录基础模型、微调版本和运行库出处。
2. GitHub Actions 在构建时下载版本固定的载荷，允许以摘要作缓存键。下载、解包和校验使用专用暂存目录。对 ZIP 和目录校验 SHA-256、条目白名单、展开体积和必需文件，拒绝路径越界、缺件及混合版本。校验失败即停止此次打包，避免交付缺少模型的包。安装阶段不访问网络或从用户本机实验目录取文件。
3. 将同一个模型目录交给 ZIP 和 Inno Setup。在安装和覆盖升级时随主控落盘，保持现有配置、任务、统计和日志。升级使用同一套文件清单覆盖已部署的手动版。处理被占用的模型文件时，先让主控释放会话，仍有占用则按安装目录中的可执行文件全路径定位并提示关闭或重试。只处理该安装目录的实例。升级测试验证组件完整；卸载按安装器登记清理随包文件。
4. 主控加载配置后，通过现有 `TaskLogModel.SetEnabled` 应用开关。首次收到需要推理的面板日志或打开待整理的异常详情时，从 `assets/task-log-model` 启动 Vulkan 推理。GPU 不支持 Vulkan 或初始化失败时，使用现有日志显示回退并保留已保存的偏好。会话代理只回传日志，主控共享单份模型。

## 体积与边界

加入许可和来源说明后，固定载荷 ZIP 为 61,420,109 字节，展开为 110,452,817 字节。权重为 37,508,256 字节。当前文件集展开体积高于 100 MB 的目标，低于 200 MB 上限。首版沿用已完成 GPU 冒烟验证的权重和运行库，记录模型目录、安装包和绿色包各自的实测增量。安装包最终增量受 Inno Setup 压缩影响，以云端产物为准。构建同时核对现有归档和镜像分发能否接收新体积。

## 验证与验收

- GitHub Actions 同一次构建生成安装 EXE 和绿色 ZIP。核对两份包里必需文件、SHA-256、许可和版本一致，记录压缩与落盘体积。验证载荷缺文件、摘要不符或超出上限时构建明确失败。
- 在隔离 Windows 环境验证离线全新安装、从无模型的版本升级、覆盖旧手动模型和卸载。分别使用全新配置、缺少 `use_task_log_model` 的旧配置、显式开启及显式关闭的配置，确认前两种默认开启，后两种保留已保存的选择。检查任务与历史数据，以及占用文件时的重试和安装结果。
- 在支持 Vulkan 的 x64 真机验证新安装和绿色版。启动主控后的空闲期无模型进程。默认开启时，首次有待推理日志会启动模型，用同一段真实日志核对关键提示与现版一致，再确认空闲退出。手动关闭后验证原有日志显示。另验证不支持 Vulkan 时的界面提示和回退。GitHub Windows runner 没有可用 GPU 时，包内容和安装验证由 CI 完成，GPU 验收以真机记录为准。
