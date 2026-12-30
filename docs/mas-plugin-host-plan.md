# Yomori 接入 AUTO-MAS 插件中心与执行器计划

> 普通 AUTO-MAS 脚本不同于已撤下的插件宿主。当前兼容规则见[脚本目录与旧任务](../llmdoc/scripts/adaptations.mdx)，不要按下列旧方案安装后端。

> 历史文档：MAS 插件宿主已移除，本文件仅保留历史设计记录，不再代表当前版本。

状态为待确认。分支 `feat/mas-plugin-host`，基线 Yomori 5da811c54258390f630f84040630e23bf9083672。上游固定为 [AUTO-MAS dev 0fa1cba](https://github.com/AUTO-MAS-Project/AUTO-MAS/tree/0fa1cbabc0df397ab80b0ad5622f52da9601f18c)，升级时重跑协议与插件兼容测试。

## 目标与约束

复用上游插件及其账号、配置和运行判定逻辑。Yomori 保留任务队列、会话管理、画面、统计和通知。使用 MAS 任务时主控最多启动一份私有无界面后端。目标账户只由现有 Rust Agent 按任务拉起 Python Worker，结束后回收。用户无需安装 Python 或 MAS。脚本自身的依赖仍按其要求处理。普通任务不下载、不加载 MAS 组件。保留手动添加、原生预设和现有 RDP 行为。

## 第一阶段　验证同机调用链

1. 检查上游 main.py 中 prepare_plugins、Config.init_config 与 API 生命周期，确定不启动 Electron 时初始化插件注册表和配置的最小入口。使用独立数据目录、固定运行时和插件版本，禁止接管用户现有 MAS 实例。先用测试插件验证协议，再用 BetterGI 原版插件验证配置和运行，检查 ScriptTypeDecl.execution_session_check 拒绝的配置。记录缺失的宿主服务和插件前端依赖。若需要修改插件才可运行，单列限制，不宣称通用兼容。
2. 在主控侧实现 YomoriSessionProvider，按 app/execution_session/provider.py 的 ExecutionSessionProvider 和 WorkerHandle 合约对接 ensure_ready、spawn_worker、等待和终止。local_user_session/PROTOCOL.md 仅为接入约定。将通道 ID 映射到目标 SID、Session ID 和登录代次，复用 Yomori 的连接与租约，禁止 MAS 自行注销会话或重复调度。
3. 由 app/execution_session/remote_runner.py 的 RemoteL3Runner 生成请求并处理账号锁、下载、配置回写和历史 RPC。主控通过受当前用户访问控制的本机管道连接适配进程。winui3/src/Yomori.App/Services/AgentSessionServer.cs 的 SendCommand 绑定 expectedGeneration，ReadLoopAsync 分流新消息。以通道、命令 ID、执行 ID 和登录代次关联双向帧，旧代理缺少能力时在派发前提示更新。
4. winui3/agent-rs/src/task.rs 的 parse_tasks 解析可选执行类型，proto.rs 协商能力。runner.rs 的 run_one_task_core 分派 MAS 任务，普通任务沿用原路径。新增独立模块用受控入口启动 worker_entry.py 的 --execution-worker，重定向标准输入输出，标准错误单独记录。执行前复核目标和运行时清单。禁止从插件消息指定任意解释器或提升权限，使用目标用户普通权限运行插件。验证上游所需权限，无法满足时明确阻止执行。
5. 依据 protocol.py 使用 4 字节大端长度和 UTF-8 JSON，单帧上限 32 MiB。按 hello、ready、run、双向 RPC、terminal 顺序处理。核对版本、握手令牌和进程身份。先核实 Yomori 外层帧容量，必要时分片、有界排队并为心跳与取消保留通路。按本次 Worker 生命周期管理进程树，插件输出污染协议时报告错误。
6. 区分执行器终态和脚本业务结果，对照任务树、历史记录及异常判定成功、失败或取消。缺少结果不得按退出码零报成功。复用 runner.rs 的 task_done 和通道收尾，命令去重，仅主控通知。停止、掉线、超时或换用户时取消旧执行，限时等待后回收本次进程树和账号锁，拒绝迟到事件，禁止自动重跑已启动任务。

## 第二阶段　插件中心与组件交付

- 在 Views/TasksPage.ScriptCatalog.cs 的 ScriptCompatibilityBadges 和 SetCatalogScriptPath 附近接入目录与任务绑定。参考上游 app/plugin/runtime/market.py 读取官方索引，区分脚本、服务、模拟器和工具插件。目录可缓存浏览，安装后再按插件声明核实能力。搜索、选目录、脚本更新与手动添加保持原有流程。先验证插件专属配置页能否抽取结构化字段，缺少编辑能力时明确标注。
- 任务保存稳定插件包名、脚本类型和配置引用。旧任务缺少执行类型时沿用原生路径。敏感配置按账户隔离，日志隐藏凭据、握手令牌与配置正文。账号锁和配置回写由主控统一处理，避免并发覆盖。
- 首次使用时按需安装私有运行时、宿主、SDK 及依赖。核对许可证、来源、锁定版本及可信清单哈希，第三方代码安装前展示来源和权限。共享只读版本目录，账户数据独立。更新先在新目录验证，运行中固定旧版，失败回退，禁止覆盖正在使用的文件。沿用应用代理，不修改脚本 Mirror 酱开关。

## 第三阶段　扩大覆盖与跨电脑验证

用 MAA 验证模拟器和账号隔离，用 ok-ww 验证桌面操作。按插件版本记录可用模式、限制和依赖。跨电脑需映射 import_roots、工作目录、资源与脚本路径，校验远端组件版本和目标账户权限，验证下载结果在目标端可读。通过前只开放已验证的同机能力，远端普通任务保持可用。

## 验证和验收

- 本地限源码、配置解析和差异检查。获准推送后由 GitHub Actions 构建，按运行 ID 与 SHA 独立归档。协议测试覆盖拆包、超长帧、错误版本、乱序、旧代次、重复终态、异常退出、取消和断连。云端模拟通过后再进行授权的真机会话测试。
- 在未安装系统 Python 和 MAS 的环境验证首次安装、离线缓存、更新失败回退和普通任务回归。两个 Windows 账户并发，检查实际进程 SID、插件版本、文件落点、账号隔离、任务结果和单次通知。停止其中一路不得影响另一路或注销桌面。
- 同负载采集未启用、主控空闲、单路、双路、四路及结束后 60 秒数据。按 PID 分列后端、Worker、Agent、脚本和游戏的专用工作集、专用提交、峰值及启动耗时。验收要求主控后端最多一份、目标端无完整后端、结束无残留 Worker。既有后端采样不可当作 Worker 预算。
- 第一阶段通过条件为原版插件任务经 Rust Agent 完成一次真实执行、一次取消及一次异常收尾，有可核对的结果与内存记录。若插件依赖完整界面、权限无法隔离或终态无法判定，记录具体阻塞点后再决定兼容范围。
