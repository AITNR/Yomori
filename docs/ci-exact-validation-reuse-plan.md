# CI 精确验证复用（脚本适配）

状态：当前实现只复用 `.github/workflows/ci.yml` 中 `adaptations` 作业的完整验证。MAS 插件宿主已移除，原先的 `mas-components` 工作流、MAS 验证输入及下游工件复用链路已删除；本文末尾的 MAS 基线只保留为历史记录。

## 为什么做

脚本适配检查包含配置、客户端日志规则和图标验证。输入没有变化时，重复执行同一组测试不会增加结论；输入变化时必须重新执行完整验证。精确复用只跳过已经由同仓库主线完整验证过的同一份输入，不改变每次构建独立归档的规则。

## 复用条件及文件入口

1. 在 `.github/workflows/ci.yml::adaptations` 中使用一套精确指纹。由 `winui3/tools/ci_validation_reuse.py` 和 `winui3/tools/ci_validation_inputs.json` 统一计算、验证、记录来源。指纹按版本化且排序的路径、模式、文件内容与关键参数计算，覆盖文件新增、删除、重命名和可选文件缺失状态。**不是“上一次 push 没改此目录就放行”。**
2. 适配输入包含 `script-adaptations/` 全树（`build.py`、配置、样本、图标）；`winui3/src/Yomori.App/Presets/` 下的启动预设与 revision；`winui3/tests/RunnerMemoryChecks/`、该 csproj 的全部链接源、资源、项目引用及运行时读取的夹具；相关 C# 源目录、MSBuild/NuGet 配置、Python/.NET 工具链和 runner 镜像。动态导入、目录规则或潜在依赖不能证明无关时，一律完整执行。
3. 当前变更范围分类、`data_only` 和工作流摘要每轮重新计算，不从上一轮复制。适配数据改动时仍须执行真实验证，并按原规则决定是否需要应用构建；`calendar-v2` 等必跑门不受影响。
4. 复用范围严格限定为 `adaptations`：PR（含 fork）、正式发布、手动触发和重试沿用完整链路。复用命中只跳过第 2 项中的重型步骤，工作流、作业及证明步骤仍然存在并给出明确结论。

## 可信来源、冷/热路径

- 只优化本仓库 `main` 的正常 push。查找上一份**输入相同且完整跑过**的证明，而不是只看上一 SHA；只读 GitHub Actions 记录与不可变 artifact ID，不使用滚动 Release 或模糊前缀。结果缓存只作加速/索引，不是信任凭据。
- 只有同仓库、受信工作流、`main` push、确定的 run/attempt/SHA、来源作业及运行均已成功、精确键及摘要校验吻合，且未过期的**完整**记录可以作为种子。每个作业携带版本化结果记录，记录来源和覆盖的测试。命中不能自己续期；七天后过期，缺少首份记录时走冷路径。使用只读 `contents`/`actions` 权限；现有归档作业的写权限不扩大。
- 适配不需要跨 run 传递工作区或验证产物。精确命中只复用已通过的 Python 产物和 .NET 消费验证结论；该门没有下游工件需要下载或重新打标签。未命中按原参数执行 `script-adaptations/build.py` 和 `RunnerMemoryChecks --adaptations`。
- 证据被清理、网络或权限不足、回执损坏、键未命中、检测到工具链/依赖漂移或出现未知输入时，都回退到完整执行；完整验证失败仍然失败，不能为后续构建提供虚假的“已通过”。摘要标明“本轮实跑”或“复用已通过”，并链接真正执行重型测试的 run。
- 临时停用复用：仓库变量 `DISABLE_VALIDATION_REUSE=true`，无需改代码。手动运行、正式发布、PR 和重试不会尝试命中或播种。不要用未受信分支测试产物给 `main` 播种。

## 验收和回退

所有需要编译的验证只在 GitHub Actions 执行；本地只做不编译的静态检查。云端验收使用不发正式版的对照方式：

1. 冷构建覆盖现有脚本适配检查；仅改与适配输入无关的界面或文档时，证明复用命中且没有重复执行重型步骤，同时确认应用构建和独立归档仍正常。
2. 修改 `script-adaptations/` 样本、图标、预设或项目实际链接的 C# 测试源时，适配键必须失效；覆盖新增、删除、重命名和合并提交。
3. 覆盖错误/缺失回执、过期、失败或取消源 run、PR 来源、不同 runner、手动强制全量等场景；命中也不能掩盖证据无法消费的问题。保留总开关恢复完整执行。
4. 用同一代码、同类 runner 对照冷暖作业，报告关键路径和整条流水线用时；不预先承诺固定加速。

参考：[脚本适配作业](https://github.com/AITNR/Yomori/actions/runs/50728901893/job/156537990039) · [GitHub 缓存边界](https://docs.github.com/en/actions/reference/workflows-and-actions/dependency-caching) · [GitHub 工作流工件](https://docs.github.com/en/actions/how-tos/writing-workflows/choosing-what-your-workflow-does/storing-and-sharing-data-from-a-workflow)。

## 实现与操作

- 本地非编译验证：使用 Python 3.12 执行 `python -B winui3/tests/test_ci_validation_reuse.py`、`python -B winui3/tests/verify_packaging.py`；环境提供 actionlint 时可对 `ci.yml` 等变更工作流运行静态检查。
- 主线 CI 使用 GitHub API 按精确指纹查找 7 天内的不可变证明，确认源主线 push、workflow、作业和实际重型步骤。不可用时继续完整执行。
- 复用命中时仍核对 GitHub 工件摘要与回执 ZIP 内容；适配数据有变化或变更基线不可用时，实际执行适配检查；NuGet 解析结果与工具链也参与键。
- 真实云端验收要在授权部署后比较两个 run：第一轮正常 `main` push 完成完整验证，再比较同 runner 镜像、无关内容变动后的复用结果；以实际记录报告节省时间。

## 历史基线（MAS 宿主已移除）

[CI #422](https://github.com/AITNR/Yomori/actions/runs/50734142020) 曾记录首次主线实跑：MAS 作业 6 分 54 秒、脚本适配 55 秒、日历回归 48 秒。MAS 作业及其复用链路随 MAS 插件宿主移除，这些数字仅用于说明当时的优化背景，不代表当前工作流。
