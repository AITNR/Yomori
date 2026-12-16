# 脚本目录多格式启动入口与 ok-ap 便携版适配计划书

## 现象与原因

维护者本机已安装 `2.6.2-dev.219`，适配配置和图标缓存均为 v5。现有 `okap` 队列任务还没有绑定路径。上游 `v0.10.3` 国服免安装包的实际入口是 `ok-ap/ok-ap.cmd`。当前在线配置只声明了 `ok-ap.exe`。本地「选择目录」的子目录扫描只枚举 `*.exe`，远端「填写远端路径」也只接受 `.exe`。手动添加任务的浏览入口可以选择 `.cmd`。[上游发行包](https://github.com/longer-sausage/ok-ap/releases/tag/v0.10.3) · [当前项目配置](../script-adaptations/projects/okap.json)

便携包的批处理设置运行环境，再用 `start` 启动包内的 `pythonw.exe` 执行 `main.py`，随后批处理退出。使用「等启动的进程退出即完成」直接跟踪 `cmd.exe` 会提前结算。需要同时适配入口选择和任务跟踪。

## 入口识别与配置

- 对整个脚本目录统一支持 `.exe`、`.cmd`、`.bat`、`.py`。这四种格式已经有本地和通道代理的启动逻辑，入口匹配忽略扩展名及文件名的大小写。其中 `.py` 由执行机器上配置的 Python 解释器运行。
- 在 [`okap.json`](../script-adaptations/projects/okap.json) 同时登记 `ok-ap.cmd` 和 `ok-ap.exe`。更新提示，说明便携版选 `ok-ap.cmd`，安装版选安装后的 EXE，两者均按上游所选地区发行。参数 `-t 1 -e` 继续对应一次性任务列表中的第 1 项。[上游参数说明](https://github.com/longer-sausage/ok-ap/tree/v0.10.3#%EF%B8%8F-命令行参数)
- 扩展 [`ScriptPackageService.FindEntries`](../winui3/src/Yomori.App/Services/ScriptPackageService.cs) 的子目录扫描，按适配登记的入口文件名匹配这四种格式，保留搜索深度与跳过重解析点的规则。支持直接选择脚本根目录，也支持选择解压后的上一层。发现多个入口时复用现有入口选择弹窗。下载和解包后的自动绑定同样使用已登记的入口。
- 在 [`OnChooseScriptDirectory`](../winui3/src/Yomori.App/Views/TasksPage.ScriptCatalog.cs) 找不到已登记的入口时，提供「手动选择启动文件」，复用 [`DialogHelper.PickOpenFileAsync`](../winui3/src/Yomori.App/Helpers/DialogHelper.cs) 让用户在这四种格式中明确选择。项目身份仍由目录里选中的项目确定。对手选的未登记入口，暂缓套用项目启动参数和完成判定建议，由用户确认该入口是否适用。已有的远端路径对话框接受这四种格式的完整路径，由执行端核对文件是否存在。
- 重新绑定入口时保留用户已有的参数和显式完成设置。ok-ap 便携版的日志推荐优先使用已核实的 `data/apps/ok-ap/working/logs`。

## 执行与完成判定

- 本地和通道代理继续通过 [`CommandLine.BuildTaskCommand`](../winui3/src/Yomori.App/Services/CommandLine.cs) 和 [Rust `build_command`](../winui3/agent-rs/src/runner.rs) 调用上游批处理，由它设置工作目录和运行环境。验证带空格的路径和 `-t 1 -e` 参数传递。启动命令和安装目录由用户选择，在线数据只提供入口文件名及参数。
- 针对 `ok-ap.cmd` 的直接退出等待，在 [`ScriptRunner`](../winui3/src/Yomori.App/Services/ScriptRunner.cs) 和 [Rust Runner](../winui3/agent-rs/src/runner.rs) 中复用现有超时和收尾逻辑。批处理以管理员权限启动，避免上游再次提权重启批处理。启动前记时间，持有启动器句柄，再按直接父子关系、同一 Windows 会话、启动时间和包内 `data/apps/ok-ap/python/pythonw.exe` 的完整路径确认工作进程。持有工作进程的句柄直到退出、停止或超时。此方法排除启动前已存在的实例和其它目录的 Python。
- 启动器退出但期限内未找到工作进程时走现有启动失败处理。首次 UAC 提权被取消、便携包缺残件、进程查询失败均应给出可排查提示。已显式选择窗口或目标进程监控的任务沿用其配置。安装版 EXE 和其他脚本维持现有执行方式。

## 验收与交付

- 用无游戏副作用的夹具覆盖 `.exe`、`.cmd`、`.bat`、`.py`，包括目录直选、父目录扫描、多入口选择、手动选取未登记入口、远端路径校验和重解析点跳过。验证空格路径、参数传递、启动器立即退出但工作进程还在、无工作进程以及同名无关进程并存。以 GitHub Actions 验证 WinUI、Rust 代理和适配载荷。
- 真机分别验证本地执行组与通道代理。绑定官方 China 或 Global 便携版，再选择一个已配置的一次性任务，确认批处理退出后队列仍等待对应工作进程。任务结束或停止后只结算一次，日志来自此次绑定的目录。复测旧的 `ok-ap.exe` 路径。
- 先验证带新入口识别和完成判定的客户端及 Rust 会话代理 3.2.6，再发布含 `ok-ap.cmd` 的适配包。交付时给出客户端版本、适配版本，以及升级通道代理后重新绑定原目录的步骤。
