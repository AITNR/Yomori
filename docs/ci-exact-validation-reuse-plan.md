# CI 重用已通过的 MAS 与脚本适配验证

状态：已部署到主线；以下记录实现范围及冷、热构建的验收方法。基线：AITNR/Yomori 的 main，bc6568023614cd3881d1d829512b12b9bbad094d。只改这两道门，不更改日历回归、Windows 构建、安装包或归档规则。不是恢复此前的 WinUI 或 Rust Release 缓存实验。

## 为什么做

[CI #421](https://github.com/AITNR/Yomori/actions/runs/50728901893) 中，MAS 7:49，脚本适配 0:39，日历 0:53；这三项并行。MAS 中独立环境加载占 115 秒、Rust 测试编译 70 秒、SDK/插件声明核对 61 秒，此外还有多次固定源码检出。已有 Cargo、uv、运行时 ZIP 缓存，但热命中并不代表这些测试被复用。脚本适配的配置和客户端检查占 25 秒。先优化阻塞构建的 MAS，两个 job 的秒数不能相加作为整条 CI 节省。节省量待实测。

## 复用条件及文件入口

1. 在 `.github/workflows/mas-components.yml::components`、`.github/workflows/ci.yml::adaptations` 中加入两套独立的精确指纹。提议新建 `winui3/tools/ci_validation_reuse.py` 和显式输入清单以统一计算、验证、记录来源。指纹按版本化且排序的路径、模式、文件内容与关键参数计算，编码文件新增、删除、重命名和可选文件的缺失状态。**不是“上一次 push 没改此目录就放行”。**
2. MAS 的输入包含：本地 MAS 宿主、打包/测试/权限策略、Rust crate 全树（含锁文件、build.rs 和可选嵌入清单）、Run-MasCiSuite.ps1、测试实际读取的 C# 源和其他仓库文件，例如 MasRunHost、AgentSessionGateway、ScriptRunner、MasHostSchema；MAS 与所有适配器的精确 commit、动作/工作流版本、锁定依赖、Windows runner 镜像版本、架构及实际 Rust/Cargo、Python、uv、编译器等环境。流动的 action 标签须锁为提交或按解析的实际版本失效；未能复现的环境依赖不允许走快路径。
3. 适配输入包含 `script-adaptations/` 全树（build.py、配置、样本、图标）；`launch_presets.json` 及计算出的 revision；`winui3/tests/RunnerMemoryChecks/`、该 csproj 的全部链接源/资源/项目引用、有效 MSBuild/NuGet 配置及运行时读取的测试夹具；Python/.NET 具体工具链和 runner。如对动态导入、目录规则或潜在依赖不能证明是无关改动，一律全跑。先保守纳入目录，再按覆盖测试收窄。
4. 两个 job 每轮仍存在、仍给出明确结论。执行当前 diff 的 `data_only` 路由每次重新计算，不从上一轮复制。按适配数据改动时仍须跑真实适配验证，并保持原规则决定是否需要应用构建；日历引导及任何其他必跑门不受影响。构建不因复用而绕过 MAS 工件缺失，冷、热路径都须发布本轮 `tag` 输出。

## 可信来源、冷/热路径

- 第一版只优化本库 main 的正常 push。PR（含 fork）、正式 release、手动强制全量和 mas_measure 一律沿用完整链路；不允许发布到主线的结果来自 PR。查找上一份**输入相同且完整跑过**的证明，而不是只看上一 SHA；只读 GitHub Actions 记录与不可变 artifact ID，不使用滚动 release 或模糊前缀。结果缓存只作加速/索引，不是信任凭据。
- 只有同仓库、受信工作流、main push、确定的 run/attempt/SHA、来源作业及运行均已成功、精确键及摘要校验吻合，且未过期的**全跑**记录可以作为种子。每个 job 携带版本化结果记录，记录来源和所覆盖的测试/资产清单。命中不能自己续期，避免无限链式复用；建议七天内复用，过期或缺少首份记录走冷路径。使用只读 contents/actions 权限；现有归档 job 的写权限不扩大。
- MAS 冷路径照常检出固定上游、构建并执行全部测试、产出运行时和插件 ZIP 与清单，归档成功的原始证据。热路径下载精确种子工件，核对平台提供的 artifact 来源及摘要、预期文件集合、每个 ZIP 的哈希与大小、清单结构/权限策略、ZIP 条目；任何不可信内容不得执行。由 `winui3/mas-host/package_runtime.py` 的专用入口按本轮 tag 派生**新** manifest，限制只变动被定义为标签相关的字段，其余字段与已验证输入保持一致，再用已有 `--verify-manifest ... --assets ... --tag <本轮标签>` 复验。新增轻量消费冒烟，至少校验本轮打包入口可读清单、运行时及各插件文件。上传当次 `mas-components`，继续给 build/archive 使用。只对**确切相同**的字节和运行环境沿用重型验证结论；不可验证、出现新增标签语义或工件格式变更则全量运行、重建组件，不通过拼改旧 URL 放行。
- 适配不需要跨 run 传整个工作区。精确命中仅复用已通过的 Python 产物和 .NET 消费验证结论；该门没有需要下游下载的验证包。当前变更范围分类、data_only、工作流摘要每轮新算；未命中按原参数执行 `script-adaptations/build.py` 和 `RunnerMemoryChecks --adaptations`。签名发布及其他独立流程不使用这个结论。
- 工件被清理、网络或权限不足、证据损坏、键未命中或检测到工具链/依赖漂移，都回退到原 job；全跑失败仍红，后续构建不能获得虚假的“已通过”。摘要标明“本轮实跑”或“复用已通过”，并链接真正执行重型测试的 run；分别记录下载、核验、生成和上传耗时。

## 验收和回退

所有需编译的验证只在 GitHub Actions，实施及运行按进一步授权处理。使用不发正式版的对照方式：
1. 冷构建覆盖现有全部测试；仅改与两道门真正无关的界面/文档时，证明两个独立结果均命中、没有重复跑重型步骤。校验新标签、当前运行工件、独立安装包/归档均有效。
2. 改 MAS 上游锁定提交、宿主或 MAS 测试 → 仅对应键失效；单改脚本样本、图标、预设或实际链接到 .NET 测试的文件 → 适配失效；共同输入变动时两者都必须重跑。覆盖新增/删除文件、合并提交、适配数据专改时不误编译。
3. 覆盖错误/缺失工件、过期、失败或取消源 run、PR 来源、不同 runner、手动强制全量与 mas_measure；命中也不能掩盖工件无法消费。保留总开关恢复全跑。
4. 用同一代码、同类 runner，对照冷暖 job、到编译开始的关键路径、整条流水线用时；单独报告两个 job，不把平行验证耗时相加，也不预先承诺固定加速。

参考：[本次 MAS 作业](https://github.com/AITNR/Yomori/actions/runs/50728901893/job/156537990052) · [本次脚本适配作业](https://github.com/AITNR/Yomori/actions/runs/50728901893/job/156537990039) · [GitHub 缓存边界](https://docs.github.com/en/actions/reference/workflows-and-actions/dependency-caching) · [GitHub 工作流工件](https://docs.github.com/en/actions/how-tos/writing-workflows/choosing-what-your-workflow-does/storing-and-sharing-data-from-a-workflow)。

## 实现与操作

- 本地非编译验证：使用 Python 3.12 执行 `python winui3/tests/test_ci_validation_reuse.py`、`python winui3/tests/verify_mas_packaging.py`；对两个变更工作流运行 actionlint。
- 主线 CI 使用 GitHub API 按精确指纹找 7 天内的不可变证明，确认源主线 push、workflow、作业和实际重型步骤。不可用时继续全跑。MAS payload 复用现有 `mas-components` 工件，不为种子复制一套二百兆的包。
- 复用命中时仍核对 GitHub 工件摘要与 ZIP 内容、严格校验服务/权限/文件清单、派生当次 tag 并上传当轮工件。适配数据有变化或变更基线不可用时，实际执行适配检查；NuGet 解析结果与工具链也参与键。
- 临时停用：仓库变量 `DISABLE_VALIDATION_REUSE=true`，无需改代码。手动运行、正式发布、PR 和重试不会尝试命中或播种。不要用未受信分支测试产物给 main 播种。
- 真实云验收要在授权部署后比较两个 run：第一轮正常 main push 完整验证，待整条 CI 成功后，再比较同 runner 镜像、无关内容变动的构建。在摘要检查两条真实种子链接、当轮 MAS 标签和打包归档；以实际记录报告节省时间。

## 云端冷构建基线

[CI #422](https://github.com/AITNR/Yomori/actions/runs/50734142020) 是首次主线实跑。MAS 作业用时 6 分 54 秒，脚本适配用时 55 秒，日历回归用时 48 秒。三项并行，从工作流创建到首个编译作业开始用时 6 分 59 秒。

工作流完成后，同一仓库的下一次主线推送应能使用两份完整验证证明。本次验收用于确认只改本文档不改变两道门的输入；复用构建仍须核对本轮 MAS 清单标签、编译并归档。
