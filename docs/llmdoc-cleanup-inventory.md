# 全仓文档逐文件处置清单

基线 `7a5dea2` 加工作树已有的流程调整。此表为[迁移方案](llmdoc-cleanup-plan.md)的审查附件，每行保留原始路径和初审分类。**实际移出 81 份，另有 63 份候选保留。** 请按[执行核对表](#执行核对表)区分，不能按原始 M/R 标记重复删除。

- **K 保留**：原位维护；许可证、隐私、来源、资源和测试输入不改动。现有 MDX 可补充。
- **S 保址整理**：保留路径和被引用章节，校正入口、缩短历史过程、链接现行知识；不删文件。
- **M 迁后清理候选**：有长期价值，核实并合并到主题页或专项原文，补测、消除引用且确认无待办后才可移除旧件。
- **R 退役候选**：阶段记录或已被替代的设计。复核没有独有约束、证据、待办、依赖后才可移除；若发现价值转 M，证据不明转 H。
- **H 暂留**：待办、验收缺口、特殊实测、旧版发行资料等。只允许在知识库提炼可核实的部分；本批不删。

## 入口、协议外的长期资产与测试夹具

| 类 | 路径 | 去向或理由 |
| --- | --- | --- |
| S | `AGENTS.md` | 只改文档生命周期，保留风险审批与授权 |
| K | `LICENSE` | 项目许可 |
| K | `PRIVACY.md` | 应用嵌入及外部链接 |
| S | `README.md` | 面向用户，校正 MCP 入口并链接知识导航 |
| S | `docs/README.md` | 人类导航，不再扩充计划目录 |
| K | `script-adaptations/README.md` | 适配库维护入口 |
| K | `script-adaptations/icons/SOURCES.md` | build.py 读取的来源清单 |
| K | `site/index.html` | 公开站点，不改部署资源 |
| K | `site/quickstart.html` | 公开教程 |
| K | `winui3/CHANGELOG.md` | 版本历史 |
| S | `winui3/README.md` | 开发入口和旧链接；指向实际 CI |
| S | `winui3/USER_GUIDE.md` | 打包说明引用，修复根手册断链 |
| K | `winui3/src/Yomori.App/Assets/ScriptIcons/SOURCES.md` | 随附图标来源 |
| K | `winui3/src/Yomori.App/Services/TaskLogGpu/LICENSE-Silk.NET.txt` | 第三方许可 |
| K | `winui3/src/Yomori.App/Services/TaskLogGpu/LICENSE-Unicode.txt` | 第三方许可 |
| K | `winui3/tests/RunnerMemoryChecks/README.md` | 行为用例说明 |
| K | `winui3/tests/SkydiveProbe/README.md` | 探针说明 |
| K | `winui3/tests/SkydiveProbe/target.html` | 测试输入，非说明页 |
| K | `winui3/tests/WindowInputProbe/Skydive.md` | 输入验收说明 |
| K | `winui3/tests/Yomori.LogChecks/README.md` | 日志回归说明 |
| K | `winui3/tests/fixtures/README.md` | 样本约定 |
| K | `winui3/tests/fixtures/agent/README.md` | 代理协议样本来源 |
| K | `winui3/third_party/licenses/cjson.txt` | 第三方许可 |
| K | `winui3/third_party/licenses/ffmpeg.txt` | 第三方许可 |
| K | `winui3/third_party/licenses/freerdp.txt` | 第三方许可 |
| K | `winui3/third_party/licenses/markdig.txt` | 第三方许可 |
| K | `winui3/third_party/licenses/openssl.txt` | 第三方许可 |
| K | `winui3/third_party/licenses/zlib.txt` | 第三方许可 |
| K | `winui3/third_party/opendive/LICENSE` | 许可 |
| K | `winui3/third_party/opendive/NOTICE` | 归属声明 |
| K | `winui3/third_party/opendyv/LICENSE` | 许可 |
| K | `winui3/third_party/opendyv/NOTICE` | 归属声明 |
| K | `winui3/third_party/rdpwrap/LICENSE` | 许可 |
| K | `winui3/third_party/rdpwrap/README.md` | 第三方来源与限制 |

## 现有工程知识页

| 类 | 路径 | 去向或理由 |
| --- | --- | --- |
| K | `llmdoc/architecture.mdx` | 唯一工程总览 |
| K | `llmdoc/application/save.mdx` | 配置提交与回滚 |
| K | `llmdoc/desktop/capture.mdx` | 取帧与呈现 |
| K | `llmdoc/desktop/surface.mdx` | 挂载与窗口 |
| K | `llmdoc/development/checks.mdx` | 开发与验证 |
| K | `llmdoc/environment/preflight.mdx` | 会话与代理 |
| K | `llmdoc/execution/lifecycle.mdx` | 运行所有权 |
| K | `llmdoc/execution/remote.mdx` | 远程写入与回执 |
| K | `llmdoc/feedback/logs.mdx` | 展示、归档、通知 |
| K | `llmdoc/scheduling/calendar.mdx` | 调度与认领 |
| K | `llmdoc/scripts/catalog.mdx` | 目录与安装 |
| K | `llmdoc/skydive/ownership.mdx` | 占用与释放 |
| K | `llmdoc/skydive/session.mdx` | 会话与委派 |
| K | `llmdoc/tasks/edit.mdx` | 编排、排序与撤销 |

## 架构、调度、交付与界面

| 类 | 路径 | 去向或理由 |
| --- | --- | --- |
| M | `docs/yomori-modular-architecture-plan.md` | 架构演进；四层八域不是当前边界 |
| M | `docs/dev38-r2-r4-plan.md` | 架构与契约测试 |
| M | `docs/dev38-channel-removal-plan.md` | 任务编辑、删除回退 |
| M | `docs/dev45-r5-r10-plan.md` | 业务接口、MCP 与批次 |
| M | `docs/dev45-r11-r16-plan.md` | 编辑会话、输入与订阅 |
| M | `docs/dev49-r17-r22-plan.md` | 运行登记与日历交接；先改导航 |
| M | `docs/dev569-r23-r29-architecture-reduction-plan.md` | 去重边界、单次写许可与验证口径 |
| R | `docs/llmdoc-pilot-plan.md` | 首轮评测已有固定用例，核对可复现性 |
| S | `docs/overview.md` | 旧迁移报告改为历史索引；保留反向探针 |
| M | `docs/calendar-dispatch-auto-connect-plan.md` | 调度策略、改正旧 VM 入口 |
| M | `docs/task-library-and-calendar-scheduling-plan.md` | 任务库修订与计划派发，区分提案和现况 |
| H | `docs/header-execution-scope-plan.md` | 原文标待确认，先对照现行选择范围 |
| H | `docs/任务类型与收尾计划书.md` | 未裁定项，不能当已完成 |
| H | `docs/任务卡死检测与自动续跑计划书.md` | 识别、提醒与自动重跑授权分开 |
| S | `docs/visual-stall-monitor.md` | 用户排障，保留支持方式、默认值与限制 |
| H | `docs/停止清理名单缺位修复计划书.md` | 第一批实施与剩余决策分开 |
| H | `docs/进程清理登记自动适配计划书.md` | 清理范围与未决条件 |
| M | `docs/GUI定位与子任务计划书-2026-12-02.md` | 子任务调度、定位证据与 DPI 验收 |
| H | `docs/Yomori-启动后动作录制回放计划书-2026-11-30.md` | 动作顺序与未决录制范围 |
| M | `docs/配置自动保存计划书.md` | 配置保存、失败回拨 |
| M | `docs/ci-exact-validation-reuse-plan.md` | CI 复用边界，核对实际工作流 |
| M | `docs/release-mirrorchyan-links-plan.md` | 更新渠道与发布资产 |
| M | `docs/Yomori 自定义安装目录覆盖升级计划书.md` | 安装目录与升级路径 |
| M | `docs/安装器未变更组件跳过计划书.md` | 安装器与应用部署逻辑分开 |
| R | `docs/Yomori 安装器跟随系统主题计划书.md` | 对照安装器主题实现及回归 |
| S | `docs/helptip-hover-delay-plan.md` | 保留现有反向探针与原路径，短注指向实现和测试 |
| R | `docs/issue-20-首次启动窗口与向导退出修复计划书.md` | 核对窗口边界和退出回归 |
| R | `docs/主窗口启动完整可见修复计划书.md` | 与首次启动验收对照 |
| R | `docs/初始化向导失败提示精简计划书.md` | 核实重试与日志保留 |
| M | `docs/两次崩溃修复计划书.md` | 诊断与回归反例 |
| M | `docs/任务设置与编排页顶部悬浮岛修复计划书.md` | 页面状态与旧调度引用 |
| H | `docs/新版编排任务开关与悬浮岛切换计划书.md` | 修订稿，保留未决取舍 |
| R | `docs/orchestration-motion-parity-plan.md` | 核对动画一致性回归 |
| M | `docs/project-motion-coverage-plan.md` | 页面交互与动画约束 |
| M | `docs/通知界面重构方案.md` | 通知展示与事件来源 |
| H | `docs/script-settings-navigation-design.md` | 尚有验收缺口，保留导航设计 |
| H | `docs/task-orchestration-layouts.html` | 静态原型，独立设计资产 |
| H | `docs/task-orchestration-options.html` | 交互方案原型，不能直接视为废稿 |
| H | `docs/项目全面审查与优化建议-2026-11-05.md` | 逐项核对剩余审查问题 |
| M | `docs/yomori-performance-merge-2026-12-17.md` | 性能合入范围与测量口径 |
| H | `docs/内存优化计划书-2026-11-03.md` | 基线与未结采样拆分 |
| M | `docs/全项目错误与异常日志覆盖计划书.md` | 异常分类与 CI 审核 |

## 用户资料、隐私与共享资源

| 类 | 路径 | 去向或理由 |
| --- | --- | --- |
| H | `docs/Yomori-2.4.0-使用指南.md` | 历史版本和 7 张缺图，不能套用新版界面 |
| H | `docs/xiaoheihe_article_v2.1.0.md` | 历史发行稿，核对发布环境图片路径 |
| H | `docs/xiaoheihe_article_v2.1.0_plain.txt` | 纯文本渠道稿 |
| H | `docs/xiaoheihe_article_v2.6.0.md` | 社区发行稿 |
| K | `docs/images/screenshot-channels.jpg` | 社区稿图片 |
| K | `docs/images/screenshot-channels.png` | 项目首页图片 |
| K | `docs/images/screenshot-multiview.jpg` | 社区稿图片 |
| K | `docs/images/screenshot-multiview.png` | 项目首页图片 |
| K | `docs/images/screenshot-stats-timeline.png` | 统计说明图片 |
| K | `docs/images/screenshot-tasks.png` | 首页与社区稿共用 |
| R | `docs/Yomori-官网动效计划书.md` | 核对现行站点动效与无障碍要求 |
| M | `docs/Yomori-官网建设计划书.md` | 站点构建与发布入口 |
| S | `docs/用户数据采集与上报计划书.md` | TelemetryService.cs 引用，保留出处和边界 |
| M | `docs/2.6.5升级默认开启使用数据与脚本日志上报计划书.md` | 区分后续迁移、显式选择和缺字段 |
| M | `docs/使用数据统计与脚本日志统一开关计划书.md` | 配置和同意边界 |
| M | `docs/使用数据统计同意迁入引导向导计划书.md` | 向导同意路径 |
| M | `docs/首次启动引导隐私政策接入计划书.md` | 应用嵌入、用户确认流程 |
| M | `docs/外部脚本原始日志打包上报计划书.md` | 明确采集范围，不能等同 rawLogV1 |
| M | `docs/崩溃与失败操作统计采集计划书.md` | 脱敏与诊断边界 |

## 远程桌面、代理和环境

| 类 | 路径 | 去向或理由 |
| --- | --- | --- |
| M | `docs/FreeRDP 内嵌画面恢复修复计划书.md` | 桌面恢复与首帧 |
| M | `docs/FreeRDP停图与共享显存连接模式计划书.md` | 直显和回退条件 |
| M | `docs/H.264硬解改造计划书.md` | 协商、解码、呈现分层 |
| R | `docs/_plan_rdp_avc.md` | 旧 AVC 草案，核对独有决策 |
| S | `docs/RDP Wrapper 源码集成计划书.md` | 第三方 README 有入链，保留构建来源 |
| M | `docs/RDP Wrapper 部署目录 ACL 修复计划书.md` | 目录权限及恢复 |
| M | `docs/RDP 登录验证与断开诊断计划书.md` | 登录证据和退出诊断 |
| H | `docs/RDP 设置页补充 INI 入口计划书.md` | 核查是否仍待确认 |
| S | `docs/RDP一键化向导计划书.md` | 原方案被后续记录引用，标版本与替代关系 |
| M | `docs/RDP抓帧推送架构判断与计划书-2026-11-12.md` | 选型原因，核对现用采集源 |
| H | `docs/RDP解锁集成计划书-按用户确认范围.md` | 变更授权与未实施范围 |
| M | `docs/WGC原始错误与桌面切换日志计划书.md` | 桌面切换与诊断证据 |
| M | `docs/Yomori-mstscax一进程一路计划书-2026-11-29.md` | ActiveX 进程隔离依据 |
| H | `docs/Yomori-mstscax四操作计划书-2026-11-29.md` | 旧窗口能力限制需实证 |
| M | `docs/Yomori-mstscax纹理模式移植计划书-2026-12-04.md` | WGC 与宿主生命周期 |
| R | `docs/Yomori-mstsc画面嵌入适配计划书-2026-11-28.md` | 对比五种现行模式，不将未实施方案转正 |
| M | `docs/Yomori-代理Rust重写计划书-2026-11-30.md` | 新旧代理兼容与协议样本 |
| M | `docs/Yomori-代理提权计划书-2026-11-30.md` | 自启、部署与权限 |
| M | `docs/mstscax内嵌预览引擎计划书-2026-11-27.md` | 历史容器方案与替代原因 |
| M | `docs/预览画面层增量重构计划书-2026-11-27.md` | 对比宿主方式和渲染选择 |
| M | `docs/issue-50-continuous-window-stream-plan.md` | 连续帧订阅与单帧区别 |
| M | `docs/issue-50-window-activation-video-plan.md` | 激活前后窗口绑定 |
| M | `docs/issue-50-window-video-publisher-plan.md` | 发布器、借帧与停止 |
| M | `docs/local-agent-autostart-preflight.md` | 自启缺失、访问拒绝和未知三态 |
| R | `docs/multiview-layout-picker-splitter-fix-plan.md` | 核实分隔条验收，未验则暂留 |
| M | `docs/multiview-relative-mouse-plan.md` | 相对输入与失焦释放 |
| R | `docs/multiview-responsive-topbar-plan.md` | 核实窄窗口回归 |
| M | `docs/multiview-swap-target-plan.md` | 主画面切换及目标身份 |
| H | `docs/post-connect-working-set-trim-plan.md` | 真机内存对照不能从计划推导 |
| S | `docs/rdp-runtime-release.md` | 发布锁、ABI 与回退规范 |
| M | `docs/内置 RDP Wrapper INI 替换计划书.md` | 版本与本地覆盖策略 |
| M | `docs/显存直传 WGC 采集崩溃修复计划书.md` | 采集异常清理 |
| M | `docs/显存直传UAC与桌面切换恢复计划书.md` | 桌面变化与授权边界 |
| M | `docs/显存直传共享纹理最高优先级计划书.md` | 共享纹理优先级及限制 |
| M | `docs/显存直传写入超时自动恢复计划书.md` | 超时、同源恢复及旧帧隔离 |
| M | `docs/通道画面自定义分辨率计划书.md` | 分辨率、缩放与坐标 |
| M | `docs/通道系统账户排除主控账号计划书.md` | 账户选择边界 |
| M | `docs/通道账户统一管理员授权-增量修改计划书.md` | 授权范围与失败补偿 |

## 脚本、日志和模型

| 类 | 路径 | 去向或理由 |
| --- | --- | --- |
| M | `docs/Mirror酱缺项自动化脚本适配计划书.md` | 目录准入与来源核实 |
| K | `docs/Mirror酱自动化项目命令行启动能力.xlsx` | 多表原始资料，包含未核实项目 |
| S | `docs/Mirror酱项目分类与文档地址.md` | 来源索引，两表与当前目录分开 |
| K | `docs/Mirror酱项目日志位置速查.xlsx` | 六表资料，保留版本和例外 |
| M | `docs/OK系列脚本窗口完成判断计划书.md` | 进程与窗口退出证据 |
| M | `docs/issue-26-三月七小助手收尾预设修复计划书.md` | 预设边界与回归 |
| M | `docs/new-task-script-catalog-host-plan.md` | 旧队列与任务库草稿，保留未验项 |
| M | `docs/ok-ap-Mirror酱下载适配计划书.md` | 下载来源、手动勾选 |
| M | `docs/ok-ap便携版启动入口适配计划书.md` | 便携版入口识别 |
| M | `docs/ok-ap系列归类与日志路径修正计划书.md` | 目录归类和日志入口 |
| R | `docs/手动添加脚本按钮崩溃修复计划.md` | 对照手动分支和焦点恢复回归 |
| M | `docs/添加脚本弹窗适配更新计划书.md` | 安装与绑定时机 |
| H | `docs/游戏进程名待核实清单.md` | 未核实对象不能导入正式目录 |
| M | `docs/脚本单个安装包手动安装计划书.md` | 文件落地不等于安装完成 |
| M | `docs/脚本安装包按所选目录安装计划书.md` | 工作区归属与原地更新 |
| M | `docs/脚本适配图标热更新计划书.md` | 图标来源、版本与缓存 |
| M | `docs/脚本适配热更新计划书.md` | 下载验证与失败回退 |
| H | `docs/自动化项目启动方式快捷配置计划书-v2.md` | 未裁定选项和旧版迁移 |
| R | `docs/自动化项目快捷配置计划书.md` | 先与 v2 和实际预设比较，不凭后缀判替代 |
| M | `docs/蔚蓝助手适配计划书.md` | 适配规则，源码锚点改为真实符号 |
| M | `docs/GPU日志模型内置与安装部署计划书.md` | 资源包校验、运行时部署 |
| H | `docs/GPU日志模型后端压力测试计划书.md` | 数据集、指标与实测缺口 |
| H | `docs/MiniYuanYuan-16e-Q8-Vulkan接入计划书.md` | 量化与 GPU 卸载验证 |
| H | `docs/MiniYuanYuan最小原生Worker改造计划书.md` | 记录指向待云端和真机核验 |
| H | `docs/OK-AP日志模型GPU续训计划书.md` | 训练集与回放证据 |
| H | `docs/Yomori Vulkan 小分类器离线试验计划书.md` | 离线实验不能作默认部署结论 |
| M | `docs/双模型客户端接入计划.md` | 模型准入、资源生命周期 |
| R | `docs/双模型接入编译修复计划.md` | 先核对历史构建限制与测试 |
| S | `docs/双模型日志展示与独立验收计划.md` | 模型试验计划有入链，保留验收依据 |
| S | `docs/外部脚本实时日志深度适配计划书-BetterGI.md` | 代码引用 §1.3 和 §3，保留样本与章节 |
| S | `docs/外部脚本实时日志深度适配计划书-MAA_bbb.md` | 代码引用 §5.1、框架族判别 |
| S | `docs/外部脚本实时日志深度适配计划书-MaaEnd.md` | 代码引用 §2、§5.1，保留依据 |
| M | `docs/外部脚本实时日志深度适配计划书-March7th.md` | 适配指南及回归样本，核对标题式引用 |
| M | `docs/外部脚本实时日志适配计划书-v2.md` | 日志族与实际管线差异 |
| R | `docs/外部脚本实时日志适配计划书.md` | 与 v2 对照，未决不删 |
| M | `docs/外部脚本实时日志降噪计划书.md` | 降噪证据和适配指南中的反向引用 |
| M | `docs/外部脚本日志报错截图计划书.md` | 截图触发资格与去重 |
| M | `docs/恢复原有异常识别与模型异常开关计划书.md` | 模型开关与异常规则独立 |
| H | `docs/日志解读小模型_实施计划书_v1.2.md` | 模型选型与独有评测口径 |
| M | `docs/模型确认异常截图恢复计划书.md` | 核对截图证据来源，不以模型定终态 |
| M | `docs/模型辅助异常识别切换计划书.md` | 模型与规则回退 |
| M | `docs/统计异常详情日志自动整理修复计划书.md` | 重放、缓存与陈旧结果 |
| M | `docs/统计时间线异常点判定计划书.md` | 统计显示与实际结果 |

## MCP 与旧 MAS 宿主

| 类 | 路径 | 去向或理由 |
| --- | --- | --- |
| S | `docs/mcp-agent-integration.md` | 外部入口；按当前注册表修正旧工具示例 |
| H | `docs/mcp-agent-runtime-plan.md` | 编辑占用与 ZIP 实例待核 |
| M | `docs/mcp-background-desktop-snapshot.md` | 最小化超时证据与实际回退 |
| M | `docs/mcp-browse-phase1.md` | 摘要、分页；移除失效队列链接 |
| M | `docs/mcp-conditional-queue-recovery-plan.md` | 迟到回执反例，不恢复已撤接口 |
| M | `docs/mcp-conditional-queue.md` | 历史操作号与当前运行查询对照 |
| M | `docs/mcp-full-access-plan.md` | 核对监听器、令牌和特定写入条件 |
| M | `docs/mcp-managed-script-settings.md` | 包装器识别与现行脚本权限 |
| M | `docs/mcp-relative-mouse-plan.md` | 现行批输入与旧字段差异 |
| M | `docs/mcp-script-package-verification.md` | 摘要不匹配和离线验证边界 |
| M | `docs/mcp-simplification-plan.md` | 工具发现、别名与调用分发 |
| M | `docs/mcp-task-index-consistency-plan.md` | 全局序号先于筛选 |
| H | `docs/mcp-window-input-diagnostics-plan.md` | 独有延迟对照，真机证据需单独判断 |
| M | `docs/mcp-window-input-v2.md` | 窗口身份与投递证据，旧入口勿复用 |
| R | `docs/mas-account-switch-crash-plan.md` | 旧插件编辑器，先排除通用崩溃依据 |
| R | `docs/mas-backend-bundling-plan.md` | 旧 Python 后端，核对迁移约束 |
| R | `docs/mas-ci-cache-plan.md` | 已移除宿主缓存，不照搬到当前 CI |
| H | `docs/mas-official-runtime-install-plan.md` | P0 受限结论，非安装成功记录 |
| R | `docs/mas-plugin-center-separate-dialog-plan.md` | 已撤插件中心界面 |
| S | `docs/mas-plugin-host-plan.md` | 历史验证记录有入链，保留旧宿主边界和移除说明 |
| H | `docs/mas-plugin-validation.md` | 留存合成与真实测试差异、已移除的测试入口 |
| M | `docs/mas-removal-plan.md` | 插件任务与普通 AUTO-MAS 的兼容边界 |
| R | `docs/mas-ui-background-status-plan.md` | 旧中心状态展示 |
| H | `docs/mas-upstream-plugin-compatibility-plan.md` | 版本来源与解算反例 |

## Skydive

| 类 | 路径 | 去向或理由 |
| --- | --- | --- |
| M | `docs/skydive-525-input-audio-542-fix-plan.md` | 设备枚举、EOF 与应答拒绝分层 |
| M | `docs/skydive-526-live-console-stage13-plan.md` | 信令阶段与建会证据 |
| M | `docs/skydive-528-opendive-native-session-plan.md` | 上游身份、许可和原生边界 |
| M | `docs/skydive-529-h264-input-texture-fix-plan.md` | H.264 输入纹理与诊断 |
| M | `docs/skydive-531-opendive-command-pipeline-plan.md` | 命令聚合与注记分流 |
| M | `docs/skydive-532-unified-mcp-input-plan.md` | 批输入与请求去重 |
| M | `docs/skydive-533-diagnostics-plan.md` | 阶段证据，核实后续分类 |
| M | `docs/skydive-534-wgc-idle-recovery-plan.md` | 静态桌面与采集失败区分 |
| M | `docs/skydive-535-static-desktop-cancel-plan.md` | 取消时序和低频帧 |
| M | `docs/skydive-539-input-dispatch-plan.md` | 原会话身份、未决标记恢复 |
| H | `docs/skydive-540-end-to-end-notepad-plan.md` | 正式入口失败与验收样本 |
| H | `docs/skydive-542-no-commands-plan.md` | 零命令现场，非服务端收帧结论 |
| M | `docs/skydive-543-opendive-official-parity-plan.md` | 协商沿革，与 545 对照 |
| M | `docs/skydive-544-opendive-previews-plan.md` | 预览和扩展字段兼容 |
| H | `docs/skydive-545-continuous-stream-plan.md` | 独立客户端与产品入口证据分开 |
| M | `docs/skydive-546-input-policy-and-partial-receipts-plan.md` | 部分投递、未知与禁止重放 |
| H | `docs/skydive-548-session-desktop-control-plan.md` | 投递与实际命中证明分开 |
| M | `docs/skydive-550-desktop-voice-recovery-plan.md` | 续轮与开麦限制 |
| H | `docs/skydive-551-game-relative-camera-plan.md` | 游戏相对视角独立实测 |
| M | `docs/skydive-554-direct-control-plan.md` | 定向投递、释放与新帧 |
| H | `docs/skydive-555-opendive-continuous-session-plan.md` | 旧包合成边界与当前验收分开 |
| M | `docs/skydive-556-desktop-continuity-plan.md` | 视频源与输入目标跨窗切换 |
| H | `docs/skydive-557-desktop-developer-gate-plan.md` | 非已实施声明；逐项复核设置与撤权 |
| M | `docs/skydive-agent-unified-control-plan.md` | 外部入口与整屏授权边界 |
| M | `docs/skydive-automatic-input-plan.md` | 队列确认与远端释放差异 |
| M | `docs/skydive-channel-control-plan.md` | 隔离实验及现行通道占用 |
| M | `docs/skydive-command-island-control-plan.md` | 顶栏控制与分层验收 |
| M | `docs/skydive-discovery-and-naming-plan.md` | 发现、命名与错误分类 |
| S | `docs/skydive-domain-integration-plan.md` | 融合决策、历史验证和反向探针锚点 |
| M | `docs/skydive-engine-diagnostics-plan.md` | 诊断模式与交付边界 |
| M | `docs/skydive-http400-plan.md` | 请求错误不能推导开麦策略 |
| R | `docs/skydive-live-connection-plan.md` | 旧版连接流程，先核对历史引用 |
| M | `docs/skydive-marycomplex-opendive-plan.md` | 上游来源与版本差异 |
| M | `docs/skydive-opendive-subscription-plan.md` | 参考来源与实际分发区分 |
| M | `docs/skydive-settings-plan.md` | 账号目录、旧配置和窗口隔离 |
| M | `docs/skydive-voice-control-plan.md` | 点击开关、断开与恢复 |

## WinUI 专项原文和历史证据

| 类 | 路径 | 去向或理由 |
| --- | --- | --- |
| S | `winui3/docs/agent-protocol.md` | 通信契约原址，保留代理和夹具引用 |
| S | `winui3/docs/channel-menu-multiview-plan.md` | XAML、代码和手册引用，保留 §4.2 等 |
| S | `winui3/docs/close-to-tray-plan.md` | 旧审查指向此处，保留托盘行为与断点恢复区别 |
| M | `winui3/docs/embed-occlusion-fix-plan-2026-11-08.md` | 遮挡、订阅和安装版验收条件 |
| S | `winui3/docs/external-log-adapter-guide.md` | 适配规范；移除旧通用审批要求 |
| S | `winui3/docs/init-wizard-dialog-plan-2026-12-03.md` | XAML 引用；现行对话框生命周期 |
| M | `winui3/docs/init-wizard-plan-2026-12-03.md` | 旧窗口向对话框演进 |
| S | `winui3/docs/known-limits-and-roadmap.md` | 明确已知限制与未决路线，不混用 |
| S | `winui3/docs/live-script-logs.md` | 区分文本、原字节与历史文件桥 |
| S | `winui3/docs/mcp-scripts.md` | 公开脚本 API、全局任务序号 |
| H | `winui3/docs/memory-audit-2026-10-17.md` | 优化前后采样条件和已更正数据 |
| S | `winui3/docs/migration-from-python.md` | 公开迁移记录，保留兼容决策 |
| H | `winui3/docs/performance-optimization-plan-2026-10-31.md` | 真实解码路径与性能证据 |
| H | `winui3/docs/rdp-avc444-aux-drop-plan-2026-11-14.md` | W5 更新与 A/B 实测边界 |
| M | `winui3/docs/rdp-channel-password-expiry-plan.md` | 本机适用范围和回退条件 |
| H | `winui3/docs/rdp-cpu-followup-2026-10-31.md` | 解码协商实测，README 引用 |
| S | `winui3/docs/rdp-embed-freerdp-plan.md` | 原生头引用附录 C，保留 ABI 选型 |
| H | `winui3/docs/rdp-hang-and-heap-corruption-2026-10-16.md` | 分开已证卡死和未证根因 |
| H | `winui3/docs/rdp-hardware-decode-implementation-2026-10-31.md` | 首版硬解证据，不能外推直显 |
| M | `winui3/docs/rdp-hardware-decode-plan-2026-10-31.md` | 迁移前先改 WinUI README 的目标 |
| H | `winui3/docs/rdp-mstscax-process-isolation-2026-11-30.md` | 多路实测与后续全屏边界 |
| S | `winui3/docs/rdp-multi-channel-plan.md` | 保留用户手册入口，区分旧菜单 |
| M | `winui3/docs/rdp-unlock-download-acceleration-plan-2026-11-06.md` | 以实施记录核对测速和 UI 线程 |
| H | `winui3/docs/rdp-unlock-review-2026-10-26.md` | 操作回退与隔离环境验收 |
| S | `winui3/docs/runtime-memory-optimization.md` | 内存审计的更正来源，保留原比较条件与后续修正 |
| S | `winui3/docs/shared-frames.md` | 共享帧契约、预算与锁归还 |
| S | `winui3/docs/tasks-by-channel-plan.md` | 代码与 XAML 引用，保留 §3 等 |
| S | `winui3/docs/ui-hang-watchdog.md` | 保留诊断证据，注明进程内外版本差异 |
| S | `winui3/docs/window-mcp.md` | 窗口工具契约、投递与效果 |
| H | `winui3/docs/任务编排页-失败重试待办-2026-12-03.md` | 逐项结果和稳定标识不代表可重试 |

## 执行核对表

编号是上方清单**原始文件行号**（第 15 行起，保持前 334 行位置不变）。定位方法：按行号查原路径、类别与具体主题，再查下表的处理、目标页和证据入口。旧件以 `7a5dea2` 的 Git 对象复查；路径是历史记录，不表示当前仍存在该文件。原件中的时间、现场测量与计划目标不得当作本轮测试结果。

### 已具备替代入口的旧件

以下每个编号只出现一次。M 的现行规则已合入目标；R 的原方案由现行机制替代或无单独维护价值。只有确认保留文件无活引用、基线内容未变、验证通过才执行移除。表内相对目标以 `llmdoc/` 为根，另列源码或回归用例，具体路径查各页 `code.paths`。

| 清理编号 | 现行入口 | 核实依据及取舍 |
| --- | --- | --- |
| 74,75 | `tasks/edit.mdx` | ChannelRemovalPlan、ChannelRemovalChecks；删除前只读准备，提交失败不释放。旧分层方案另见架构页，任务编号以 McpTaskStart 为准。 |
| 80 | `development/checks.mdx` | 试点版本与检索指标保留；沿用原有探针，不保存第二套流程。 |
| 83 | `scheduling/calendar.mdx` | CalendarPlan、CalendarImportCommands、CalendarV2Checks；任务定义、休息日、认领与手动例外分开。 |
| 92 | `application/save.mdx` | ConfigAutoSaver、ConfigManager；去抖、退出刷新与原子发布。 |
| 94,130,131 | `development/checks.mdx` | ci.yml、release.yml、site.yml、site/motion.js；发布入口与静态站点独立。旧动效提案不再作为要求。 |
| 95,97 | `application/updates.mdx` | installer.iss、build.yml；保留原目录判断，主题由安装器实际配置决定。 |
| 99,100,101,311 | `application/onboarding.mdx` | App.xaml.cs、MainWindow、InitWizardFailureReport；只保留当前对话框与工作区定位，原向导引用已改。 |
| 105,106 | `architecture.mdx` | DailyOrchestrationPage.Motion、verify_tasks_script_settings.py；取消不写入，后台刷新不逐帧动画。 |
| 107 | `feedback/logs.mdx` | NotificationCenter、NotificationChecks；铃铛、进度和通知分开，不恢复独立通知页设计。 |
| 133,134,135,136,138 | `application/onboarding.mdx` | NormalizeLegacyKeys、TelemetryService、PrivacyPolicyView；分开旧字段、显式同意、初值和实际生效，隐私原文不变。 |
| 158,176 | `desktop/recovery.mdx` | MstscaxSurface、DirectGpuDesktopWait、DirectGpuBridge；宿主与等待分开，不把黑帧当断开。 |
| 164 | `desktop/capture.mdx` | WindowVideoRun、WindowFrameFanoutChecks；旧逐帧方案已由发布器接续，专项验收原件另留。 |
| 167,174,180,327 | `environment/preflight.mdx` | ProcessHelperChecks、LocalUserDirectory、RdpUnlockService、package_rdp_wrapper.py；保留只读三态、账号过滤和独立 INI 来源，旧下载方案不是默认策略。 |
| 169,171 | `desktop/surface.mdx` | RelativeMouseController、SurfaceSwapChecks；失焦释放、松手重算和旧窗口隔离。 |
| 191,195,198,200,201,244 | `scripts/catalog.mdx` | ScriptMonitorPolicy、ScriptPackageService、ScriptMcpChecks；安装器改为手装，入口绑定与进程退出分开，已知错误摘要拒绝。 |
| 192,194,196,202,203,205,206 | `scripts/adaptations.mdx` | LaunchPresetResolver、ScriptAdaptationChecks、项目与样本 JSON；显式选择、包型和更新快照优先于旧预设草案。 |
| 214,224,226,227,229 | `feedback/model.mdx` | TaskLogModelChecks、StatsPage.LogAnalysis、AgentSessionGateway；模型不再触发 PNG，时间线与截图分别判定。 |
| 238,239,240,241,242,243,245,246,248 | `execution/mcp.mdx` | YomoriMcpServer、McpBrowseChecks、McpTaskStartChecks；旧恢复、逐任务授权和输入票据不能套用，接入指南已改用当前发现和查询。 |
| 250,251,253,257 | `scripts/adaptations.mdx` | TaskCompatibilityGuard、verify_packaging.py、verify_tasks_script_settings.py；旧宿主、缓存和插件中心已撤，普通 AUTO-MAS 不受牵连。 |
| 266,268,270,276,277,291,293,294,295,296,297,299 | `skydive/media.mdx` | SkydiveRuntime、SkydiveEngine、signaling.rs、session.rs、SkydiveChecks；旧订阅与目录发现不是建会，语音开关和信令协商独立。旧方案间链接随组退役。 |
| 269,273,279,288,289,290 | `skydive/input-evidence.mdx` | BoundControlExecutor、ControlPolicy、UnifiedInputChecks、SkyTarget；区分探针类型、聚合、成功前缀和未知回执。 |
| 298 | `skydive/session.mdx` | SkydiveConfigChecks、设置页与顶栏；旧图文临时线程不代表当前共享。 |

### 由候选降为暂留

已将可确认的结论写入相应主题，以下原件不动。未获证据的测试不计作失败，也不计为通过。

| 暂留编号 | 保留原因 |
| --- | --- |
| 73,76,77,78,79 | 独有架构对照、阶段数据、旧用例边界；未提交工作流计划仍点名两份，保留依赖链。 |
| 82,90,102,103 | 日历冷启动、定位回放、崩溃收尾与实际交互验收存在缺口。 |
| 93,96,112,114,137 | 旧稿引用、安装器占用、性能口径、诊断覆盖矩阵与上传回执证据。 |
| 144,145,146,147,153,324 | 关键帧恢复与停图尚有实现差异；编解码、跨会话与实测条件具有独立价值。 |
| 149,150,160,161,181,319 | ACL 和登录原因对照、迁移兼容、授权及密码策略尚需隔离环境与实机依据。 |
| 155,156,159,162,163,165,166,168,170,175,177,178,179,308 | 宿主隔离、窗口激活与连续帧、布局、异常注入和硬件实测不能用源码断言代替。 |
| 187,193,197,207,213 | 实际脚本包、首次点击、崩溃原因、历史模型包体与后端对照资料。 |
| 219,220,221,222,223,228 | 独有行形状与样本分布、待裁定及互引；错误截图现场、异常详情取样问题未闭环。 |
| 237,249,256 | 双路最小化超时与崩溃现场、旧宿主升级兼容矩阵。 |
| 264,265,267,271,272,281,283,285,287 | 历史设备与信令错误、编码器反例、静态帧和正式入口语音/控制验收，保留原始证据。 |

## 执行结果

- 清理编号对应的 81 份已移出工作树：M 67、R 14。`docs/` 移出 79 份，`winui3/docs/` 移出 2 份。处理过的引用改为现行入口，组内旧引用随旧件一起退役。未发现保留文本中的有效文件名引用。基线对象逐件试恢复成功，原始路径可用 `git show 7a5dea2:原路径` 查阅。
- 降为暂留的 63 份、初审 H 49 份和非知识页 K 保持原始内容。S 36 份在原路径更新。工作树原有未跟踪稿件不在 280 项内，未移动。
- 旧路径缺口由 23 组降至 18 组，无新增。第 120、121 行旧版指南和社区稿共 10 组图片路径；第 255 行 MAS 验证资料引用 4 个旧测试入口；第 73、82、103、256 行中的旧日历派发路径对应现行 `winui3/src/Yomori.App/Application/Scheduling/CalendarDispatch.cs`。这 7 份历史原件因暂留而不改写。
- 官方 CLI 3.9.0：22 页，255 个不重复的 `code.paths`，95/95 项通过（原 65 条保留）。49 个中文问题逐题查询，首位 46、第二位 2、第三位 1。未修改知识库增长阈值，未将未提交内容标为已核实。
