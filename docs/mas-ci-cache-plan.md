# MAS CI 缓存与单次编译技术计划

> 历史文档：MAS 插件宿主已移除，本文件仅保留历史设计记录，不再代表当前版本。

状态：已确认并实施，待 GitHub Actions 冷热运行验证。范围仅为 `.github/workflows/ci.yml` 中 `mas-compatibility` 作业的缓存与 Rust 单测编译复用，不改变测试过滤和断言，也不改变组件格式、发布流程或每次归档规则。

## 结论与证据

可以缓存，但应拆成三层：Cargo/uv 依赖缓存、本轮只编译一次的 Rust 测试二进制、按精确指纹命中的 MAS 运行时 ZIP。组件清单、插件包、隔离加载验证和新归档不能复用旧结果。

已实查 GitHub Actions 运行 `50574661737`、作业 `156054225679`：

- 作业总计 `528` 秒，出现 `6` 次 `Compiling yomori-agent`，前五个 Cargo 测试步骤合计约 `81` 秒。
- `winui3/agent-rs/build.rs` 为当前不存在的 `../src/Yomori.App/mas-components.json` 输出 `cargo:rerun-if-changed`，可能使后续每次 Cargo 调用重新运行构建脚本并再次编译。
- “创建私有 Python 和插件组件”步骤约 `171` 秒，包含清单校验与 `relocated.py` 隔离加载；其中 `mas-runtime.zip` 为 `196157800` 字节。运行时缓存只能省去重复组装和安装，不能省略后续验证。

单次编译可消除重复的 `yomori-agent` 编译；依赖缓存减少下载和构建准备；精确运行时缓存才可能缩短组件步骤。

## 接入文件与函数

| 文件 | 接入点 | 处理 |
| --- | --- | --- |
| `.github/workflows/ci.yml` | `mas-compatibility` 的依赖、Cargo、组件步骤 | 增加缓存恢复/保存；把五次按过滤条件执行的 `cargo test` 改为先编译一次，再运行同一测试可执行文件；运行时缓存命中时走受校验的复用入口。 |
| `winui3/tools/Run-MasCiSuite.ps1`（新增） | `Invoke-CargoTestBuild`、`Get-CargoTestExecutable`、`Invoke-CargoTestBinary` | 解析 `cargo test --no-run --message-format=json` 的 `compiler-artifact`，校验唯一测试可执行文件和路径，再按原过滤条件及工作目录直接运行；保留 stderr 和退出码。 |
| `winui3/mas-host/package_runtime.py` | `runtime_cache_identity`、`_cached_runtime`（新增），`build`、`_verify_archive`（复用） | 生成规范化的精确输入指纹和缓存键；仅在缓存元数据、键、来源、大小、哈希及 ZIP 条目全部匹配时复用运行时。保留 `_reused_runtime` 和 `--reuse-runtime-zip/--reuse-runtime-manifest`，避免影响 `mas-catalog-release.yml` 的显式运行时复用。 |
| `winui3/mas-host/tests/relocated.py` | 原样运行 | 缓存命中和冷构建都必须执行，不增加跳过分支。 |

## 单次编译与测试

1. 在固定上游源码检出和 `setup-python` 后，执行一次：
   `cargo test --locked --manifest-path winui3/agent-rs/Cargo.toml --lib --no-run --message-format=json`
2. 从 JSON 中取 `profile.test == true`、目标为库且 `executable` 非空的唯一产物，确认文件存在并位于本次 target 目录。
3. 在 `winui3/agent-rs` 工作目录直接运行该二进制，依次保留原过滤条件：
   `mas::tests::`、`mas_transport::tests::`、`mas_assets::tests::`、`zip_safe::tests::`、`mas_downloads::tests::`。
4. 原版 Worker 握手步骤仍先设置 `MAS_PYTHON`、`MAS_ROOTS`、`MAS_PATHS` 和 `PYTHONPATH`，再用同一二进制执行
   `mas::tests:: --ignored --nocapture --test-threads=1`。
5. 任一编译或测试失败立即失败作业。`build.rs` 的嵌入和失败关闭语义不改，单次调用使缺失清单最多触发一次构建脚本重跑。

## 缓存设计

| 缓存 | 路径 | 键与复用规则 |
| --- | --- | --- |
| Cargo 依赖 | `%USERPROFILE%\.cargo\registry`、`%USERPROFILE%\.cargo\git` | 键包含缓存版本、OS/架构、精确 `rustc`/`cargo` 版本和 `Cargo.lock` 哈希；可沿用同工具链前缀恢复。不缓存 `target/`，本轮测试二进制只来自本次 `--no-run`。 |
| uv 依赖 | `${{ runner.temp }}/uv-cache`（显式 `UV_CACHE_DIR`，并与 `uv cache dir` 核对） | 固定 `uv` 的精确版本；键包含缓存版本、OS/架构、精确 Python 版本、`uv` 版本及 `uv.lock`/`pyproject.toml` 内容。缓存只保存下载包，系统 Python 安装和运行时安装仍由 `uv` 按锁文件执行并校验。 |
| MAS 运行时 | 隔离的临时目录，内容为专用的 `mas-runtime.zip` 与 `runtime-cache.json` | 仅精确键命中，不配置 `restore-keys`。键是规范化输入清单的 SHA-256，清单包含：缓存 schema、Windows x64、精确 CPython 版本及实际复制基础文件的路径/大小/哈希、上游 MAS 仓库与固定提交、实际复制源树和 `winui3/mas-host` 运行时文件的哈希、`package_runtime.py` 哈希、`uv` 版本及导出的 `requirements-runtime.txt` 哈希。 |

运行时缓存元数据只记录 schema、缓存键、规范化输入、运行时来源/版本/许可/权限要求、SHA-256 和字节数，不保存旧标签、旧 `mas-components.json`、插件包或上次运行号。插件源码继续使用工作流中写死的提交，每次重新检查声明、打包并写入本次清单。

命中运行时缓存后，`package_runtime.py` 仍生成当前 `tag` 的全部插件 ZIP 和 `mas-components.json`，只复用经过校验的运行时 ZIP；随后照常执行 `--verify-manifest`、`relocated.py`、`core` 测试及构件上传。任何一次运行都不从历史 Release、滚动标签或旧工件查找缓存。

## 失效、异常与回退

- 恢复后重新计算精确指纹，并要求与缓存键、元数据中的输入一致；同时复核运行时来源固定提交、SDK、许可、权限字段、大小、SHA-256、`python.exe` 和 ZIP 安全条目。任一项不符或文件不完整，丢弃该缓存并走冷构建。
- 缓存服务恢复或保存失败只记日志并降级为冷构建，不改变测试结论，也不阻断新组件归档。运行时缓存先恢复到独立目录，失败或校验不通过时删除该目录，绝不覆盖工作区文件。
- 旧标签、旧清单、未知 schema、键或来源不匹配一律拒绝。GitHub Cache 条目不可覆盖，损坏条目只在本轮降级冷构建，不复用；后续通过缓存版本升级或清理修复。
- 紧急回退只需移除缓存步骤或关闭缓存恢复，恢复为现有冷构建。测试过滤、隔离验证、清单校验、`tag` 生成和 `upload-artifact` 始终保留。

## 权限与安全边界

作业继续保持 `contents: read`，不增加仓库写权限，不向缓存写入令牌、账号数据或用户配置；检出继续设置 `persist-credentials: false`。缓存服务仅通过 `actions/cache` 的运行时令牌访问，保存动作只接收当前作业生成的校验产物。Windows 缓存目录使用运行器用户现有权限，不修改 ACL；运行时 ZIP 只作为不可信输入重新校验，解压仍限制在运行器临时目录。

## 云端验证与验收

获得实施确认后，只通过 GitHub Actions 验证，记录运行 ID、`headSha` 和实际步骤耗时：

1. **冷启动**：使用空缓存运行一次，现有全部断言通过，原版 Worker 握手和隔离加载通过，生成新标签并上传新 `mas-components` 工件。记录步骤耗时、运行时 ZIP 大小/哈希和 `yomori_agent` 编译次数。
2. **热命中**：同一提交再跑一次，Cargo、uv 和运行时均显示精确键命中；`Compiling yomori-agent` 只出现一次，测试数量及过滤范围与冷启动一致；运行时 ZIP 与冷启动产物哈希/大小一致，但清单标签、插件包和上传工件为本次新生成。
3. **失效矩阵**：分别改动 Rust 源码、`Cargo.lock`、上游 MAS 提交、宿主运行时文件、`uv.lock` 或 `uv` 版本，确认对应缓存失效并重新生成；确认旧标签、旧清单、错误来源或损坏 ZIP 不会被采用。
4. **回退**：模拟缓存恢复失败或保存失败，作业仍完成冷构建、完整验证和新归档；不得以缓存命中替代任何原有测试。

验收以冷暖运行的实测差值为准，只报告实际命中情况和耗时，不预先承诺固定秒数。
