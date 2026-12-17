# 优先适配四个代表项目

沿用现有「脚本设置」及隔离工作树。本轮只重点打通 MaaEnd、三月七小助手、Maa_bbb、ok-ap。不改变其他项目默认策略，也不尝试绕过脚本自身的配置存储。

| 项目 | 有效文件与主要验证点 |
|---|---|
| MaaEnd（MXU） | 根据安装内 PI 和上游实际配置命名选择文件。展示和区分实例、当前控制方式、任务选项；确认自动运行目标写入脚本原本读取的实例 ID，而不是显示名。 |
| 三月七小助手 | 根据正式版的数据布局定位共享 YAML 和独立方案；常用设置显示中文名称和原生范围。原样保留注释、账号运行态、凭据与未编辑键，不改迁移文件。 |
| Maa_bbb（MFW-PyQt6） | 用多配置索引标明原脚本当前实例，沿用真实选项类型；重点验证启用、下拉、输入及新旧条件分支格式的读取和保存。 |
| ok-ap（ok-script） | 识别实际运行目录中的任务 JSON，而不修改启动器状态文件。为优先任务提供开关、范围及说明，不读写登录、Cookie、账号索引。 |

验证同时记录证据层次：上游源码和公开资源、静态核对、已编译夹具、真机点击。只有前两项成功时不能宣称真机通过。按仓库约定，仅 GitHub Actions 编译；本机只在授权范围内读源、取公开测试资料并清理副本。在进一步授权前不推送、不合并、不发布。


## 已核对的存储规则

- **MaaEnd**：优先选择 EXE 同目录下的 `config/mxu-MaaEnd.json`；只有标准文件不在、旧文件结构仍像 MXU 时才列为候选。启动目标保存的是原实例 ID，当前控制方式的勾选同时保留运行器读取的通用状态。支持根据本包 PI 补写缺失的常见选项，但不猜测运行时扫描、密码或联网设置。依据：[MXU 写盘与命名](https://github.com/MaaXYZ/MXU/blob/main/src-tauri/src/commands/app_config.rs)、[Windows 数据目录](https://github.com/MaaXYZ/MXU/blob/main/src-tauri/src/commands/utils.rs)。
- **三月七小助手**：根据官方迁移状态在 `userdata/config.yaml` 与旧版 `config.yaml` 之间确定优先文件，独立账号方案单列，且仅在原脚本选择独立计划时生效。55 个常用键对照桌面注册表和 YAML 模板，覆盖体力、日常、奖励、前后台、OCR 等；不展示账号、状态或凭据。依据：[桌面设置注册表](https://github.com/moesnow/March7thAssistant/blob/main/module/settings_registry.py)、[原生布局判定](https://github.com/moesnow/March7thAssistant/blob/main/utils/paths.py)。
- **Maa_bbb**：按 `config/multi_config.json` 的当前 ID 找出 `config/configs/*.json` 中正在使用的实例。对能完整识别的分组式配置，父选项与子分支的 `hidden` 状态一起写回；旧的扁平分支可以改已激活的已知子设置，不强切不确定的分支。依据：[原运行器的分支规则](https://github.com/overflow65537/MFW-PyQt6/blob/main/app/core/utils/pipeline_helper.py)、[新旧字段兼容](https://github.com/overflow65537/MFW-PyQt6/blob/main/app/core/utils/option_branches_compat.py)。
- **ok-ap**：发布包优先用 `data/apps/ok-ap/working/configs`，源码形式回退到运行目录的 `configs`。独立云端目录单列；优先覆盖一键日常、自动拾取、自动战斗、快速奔跑、基础设置及触发开关。没有生成设置文件时，不创建猜测文件；不编辑账号索引、Cookie 或启动器配置。依据：[ok-ap 的实际配置目录](https://github.com/longer-sausage/ok-ap/blob/v0.10.3/docs/index.md)、[任务配置由类名定位](https://github.com/ok-oldking/ok-script/blob/master/ok/task/task.py)。

## 本轮本机验证

| 官方发行 | 只读抽查（未运行程序） |
|---|---|
| [MaaEnd v3.5.0](https://github.com/MaaEnd/MaaEnd/releases/tag/v3.5.0) | x64 ZIP 根目录为 `MaaEnd.exe` 与 `interface.json`；PI 名为 MaaEnd，84 个直接导入、5 种语言，路径全在包内。声明与语言约 7.36 MB；其中 `DeliveryJobs.json` 为 2,351,091 字节。已为确认身份的 MaaEnd 定义放宽单文件限额，但保留总量上限，只保留设置所需元数据。 |
| [三月七 v2026.12.16](https://github.com/moesnow/March7thAssistant/releases/tag/v2026.12.16) | 完整 Windows ZIP 含助手 EXE 和 YAML 桌面模板，列入专项编辑的 55 项在实际模板中均存在。 |
| [Maa_bbb v1.13.25](https://github.com/miaojiuqing/Maa_bbb/releases/tag/v1.13.25) | x64 ZIP 根目录为 `mab.exe` 与 `interface.json`；PI 的 35 个直接导入均在包内，共约 498 KB。 |
| [ok-ap v0.11.1](https://github.com/longer-sausage/ok-ap/releases/tag/v0.11.1) | 官方国际服 ZIP 同时含 `ok-ap.exe`、`ok-ap.cmd` 和 `data/apps/ok-ap/app.json`；启动清单的应用 ID 是 `ok-ap`，实际 `working` 内有对应 `main.py`。 |

以上通过范围读取发行 ZIP 实现，只取目录和少量入口声明/模板，没有完整下载或启动这些包。已增加四种源格式的可重复夹具，覆盖有效文件定位、实例 ID、缺省选项、大小写布尔值、受控分支写回、字段隐私与数值范围。夹具的源码语法及现有仓库静态检查通过，**尚未在 GitHub Actions 编译执行，尚未真机点击页面或验证脚本重启后的回读**。
