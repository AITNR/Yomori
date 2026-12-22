# MAS 后端随安装包内置计划书

> 历史文档：MAS 插件宿主已移除，本文件仅保留历史设计记录，不再代表当前版本。

状态：已实施（只内置 MAS 运行时后端，不内置插件；插件继续按需下载），待 GitHub Actions 构建验证。范围仅限打包、CI 组件交付、运行时本地取用与相关回归测试；不改上游 MAS 版本、不改插件配置界面、不改跨机协议格式。

## 目标与结论

每次打包（`main` 测试版、PR 构建、手动触发与正式版发布）时，把当前受信清单对应的 MAS 私有后端一起放进安装目录，使：

- 绿色版 ZIP 和安装版 EXE 都带 MAS 后端运行时与组件校验清单；
- 用户首次安装插件时直接从安装包内置归档校验并解压，不再必须先访问 GitHub；
- 插件本身不内置，继续按清单从对应 Release 下载并校验；
- 在线目录刷新、更新到更新的远程版本仍沿用现有下载链路；
- 内置归档缺失、损坏或与当前受信版本不一致时，能明确报错并回退到现有在线下载；
- 应用更新器、Mirror 酱上传与现有用户数据不受影响。

当前实测依据：`ci.yml` 的 `mas-compatibility` 只在 `workflow_dispatch` 且分支为 `feat/mas-plugin-host` 时运行；`main` 推送和 `release.yml` 都不传 `mas_tag`，`build.yml` 只在 `mas_tag` 非空时嵌入 `winui3/src/Yomori.App/mas-components.json`，且只嵌入清单、不打包任何组件 ZIP。因此当前 `main`/正式版构建没有可用的 MAS 受信清单，也没有内置后端。

## 内置内容与放置位置

只内置 MAS 运行时后端，不内置任何插件：

| 内容 | 来源 | 数量/体积 |
| --- | --- | --- |
| 私有 Python 3.12 + MAS SDK 运行时 | `package_runtime.py` 生成的 `mas-runtime.zip` | 约 196 MB（见 `docs/mas-ci-cache-plan.md`） |
| 受信组件清单 | `mas-components.json`（schema 2，标签为本次构建标签） | 几十 KB |

放置到发布包根目录的独立子目录：

```text
<app>/
  Yomori.exe
  mas-components/
    mas-components.json
    mas-runtime.zip
```

插件归档不进入安装包。安装插件时，运行时从内置 `mas-runtime.zip` 校验并解压，插件 ZIP 仍从清单标签对应的 Release 下载。测试版由 CI 归档任务发布这些插件 ZIP；正式版由 `release.yml` 同步上传到 `v<版本>` Release，保证插件下载地址有效。

运行时也采用“内置归档、首次使用时由现有 `MasComponents` 校验并解压到 `%ProgramFiles%\Yomori.Components\MAS`”的方式，不在 Inno Setup 安装阶段预先解压：现有版本目录、`.files` 封条、`tree_sha256`、`.ready` 标记与元数据写入都由 C# 安装逻辑统一生成，安装器重复实现会带来校验漂移与磁盘双份占用。首次安装运行时是本地解压，不再需要联网；插件另行下载。

## 现有接入点

| 文件/位置 | 现状与问题 | 计划改动 |
| --- | --- | --- |
| `.github/workflows/ci.yml` `mas-compatibility`（约 43 行起） | 仅在 `feat/mas-plugin-host` 手动触发；产出 `mas-components` 工件与 `tag` | 抽成可复用工作流，并在 `main`、PR、手动触发时都运行；标签沿用 `pr-<PR号>-<run>` / `build-<run>`，与归档标签一致 |
| `.github/workflows/build.yml` 输入 `mas_tag`（约 18 行）与嵌入步骤（约 114-125 行） | 只下载并嵌入 `mas-components.json`，不把 ZIP 交给打包脚本；`mas_tag` 可为空 | `mas_tag` 改为必需；新增归档完整性校验（复用 `package_runtime.py --verify-manifest`）；把 `mas-assets` 传给 `package_release.py`；校验嵌入清单与归档清单为同一份 |
| `.github/workflows/release.yml`（约 37-44、100-135 行） | 调用 `build.yml` 时未提供 `mas_tag` | 新增组件作业，传入 `tag: v<版本号>`；正式 Release 同步上传组件 ZIP 与清单，作为在线修复/回退源；Mirror 酱现有匹配规则只选 `Yomori-*-setup.exe` 与 `Yomori-winui3-*-x64.zip`，不受影响 |
| `winui3/tools/package_release.py` `main` / `_verify` / `_write_archive` | 只收拢 build/publish/assets/agent/gui，不识别 MAS 组件 | 新增 `--mas-assets` 参数；校验清单与运行时归档的大小、SHA-256；只复制 `mas-components.json` 与 `mas-runtime.zip` 到 `dist/app/mas-components/`，并断言未内置任何插件 ZIP；纳入自检后再生成 ZIP；安装版复用同一 `dist/app` |
| `winui3/tools/installer.iss` `[Files]` / `[InstallDelete]` | 递归复制 `dist/app/*`，天然会带上 `mas-components` | 在 `[InstallDelete]` 清理旧 `{app}\mas-components`，避免升级残留旧版本归档；不改用户组件目录 `Program Files\Yomori.Components\MAS` |
| `winui3/src/Yomori.App/Services/MasComponents.cs`：`InstallAsync`、`InstallAssetAsync`、`DownloadTrustedAssetAsync`、`MissingPackageBytes` | 始终按 `AssetUrl(tag, asset.Name)` 在线下载；跨机同步也先在线下载再上传 | 新增 `BundledAssetRoot`（默认 `Path.Combine(AppContext.BaseDirectory, "mas-components")`，可测试覆盖）与 `TryResolveBundledArchive`；运行时验证非重解析点、大小、SHA-256 后优先用本地归档，插件因包内不存在归档自动走原在线下载；内置运行时缺失/损坏时回退在线下载 |
| `winui3/src/Yomori.App/Services/AgentSessionGateway.cs` `RunRemoteMasAsync`（约 518 行） | 通过 `DownloadTrustedAssetAsync` 取文件后上传目标代理 | 复用同一本地优先逻辑，主控可直接把内置归档上传给目标代理；目标端原有独立清单校验不变 |
| `winui3/src/Yomori.App/Views/TasksPage.ScriptCatalog.cs`、`TasksPage.Mas.cs` | 界面固定显示“需下载 X MiB”“本次预计下载” | 运行时已内置时明确提示“运行时已内置，插件需下载 X MiB”，不再把运行时计入下载体积；在线更新到远程新版本时仍显示下载体积和进度 |
| `winui3/src/Yomori.App/Services/UpdateService.cs` `ParseRelease`（约 795-845 行） | 把任意第一个 `.zip` 当绿色包、任意 `-setup.exe` 当安装包；Release 混入组件 ZIP 后可能误选 `mas-runtime.zip` | 改为仅匹配 `Yomori-*-setup.exe` 与 `Yomori-winui3-*-x64.zip`；补充对应回归断言 |
| `.gitignore` | 未忽略生成的清单与组件目录 | 忽略 `mas-assets/` 与 `winui3/src/Yomori.App/mas-components.json`，防止误提交生成物 |

## 关键数据流

### 1. 构建与打包

1. 可复用工作流 `.github/workflows/mas-components.yml`（从现 `mas-compatibility` 抽取）检出固定上游提交、恢复 Cargo/uv/运行时缓存、执行现有 MAS 兼容与独立环境测试，再运行：
   `python winui3/mas-host/package_runtime.py --tag <本次标签> --runtime-cache-dir ...`
2. 继续运行现有 `--verify-manifest` 校验，上传 `mas-components` 工件（`mas-runtime.zip`、16 个插件 ZIP、`mas-components.json`），输出 `tag`；插件 ZIP 用于发布归档与下载，不进入安装包。
3. `ci.yml` 的 `mas-compatibility` 调用上述工作流：PR 标签 `pr-<PR号>-<run>`，其余 `build-<run>`；`release.yml` 以 `v<版本>` 调用同一工作流。
4. `build.yml` 始终下载 `mas-components` 工件，验证标签与清单、逐归档核对大小和 SHA-256，再把清单写入 `winui3/src/Yomori.App/mas-components.json`，确保主程序和 Rust 代理嵌入同一份受信清单。
5. 打包步骤调用 `package_release.py --mas-assets mas-assets`：脚本再次核对清单与运行时归档，只把 `mas-components.json` 与 `mas-runtime.zip` 放入 `dist/app/mas-components/`，自检确认没有内置插件 ZIP 后生成绿色版 ZIP；安装版由同一 `dist/app` 编译，因此两种包内容一致。
6. `release.yml` 把同一份 `mas-assets/` 中的插件 ZIP 与运行时 ZIP 发布到 `v<版本>` Release，供插件下载和运行时在线回退使用；更新器只匹配应用安装包/绿色包，不会误选组件 ZIP。

### 2. 本地首次安装组件

1. 用户选择插件并确认安装，进入 `MasComponents.InstallAsync`。
2. 对运行时与依赖插件依次执行 `InstallAssetAsync`（运行时先于插件）。
3. 若 `%ProgramFiles%\Yomori.Components\MAS\<asset>\<hash>` 已就绪（含全部维护标记与封条），直接跳过。
4. 否则在 `mas-components/<asset.Name>.zip` 查找内置归档：目前安装包只提供 `mas-runtime.zip`。要求普通文件（非符号链接/重解析点）、长度与 `asset.Bytes` 一致、SHA-256 与 `asset.Hash` 一致。
5. 运行时通过后直接使用内置 ZIP 进入现有解压、写入 `.files` 封条、元数据、`.ready` 与原子激活流程；不再调用 `UpdateService.DownloadAsync`。
6. 插件没有内置归档，继续走现有 GitHub 下载与校验；若内置运行时缺失、损坏或不匹配，记录 `FailureLog` 后回退在线下载，下载也失败时保留两端失败原因供日志排查。

### 3. 跨机执行同步

`AgentSessionGateway.RunRemoteMasAsync` 通过 `MasComponents.DownloadTrustedAssetAsync` 获取归档。新增逻辑先复制并校验内置归档到临时路径，再按原流程分片上传目标代理；目标代理仍按自身嵌入清单复核名称、大小与摘要，安全边界不减。内置不可用时回退在线下载。

### 4. 在线目录与版本更新

`RefreshCatalogAsync` 与远程清单合并逻辑不变。若用户在插件中心刷新到比内置版本更新的插件，目标版本摘要与内置归档不同，`TryResolveBundledArchive` 判定不匹配后自动走原在线下载与校验路径，不把旧内置归档当作新版本使用。

## 边界与异常处理

- **归档篡改/缺失**：只有大小与 SHA-256 同时匹配当前受信清单才允许使用；失败不回退到“跳过校验”，而是记录日志后尝试在线下载。
- **不内置插件**：`mas-components/` 只允许出现 `mas-components.json` 与 `mas-runtime.zip`；打包自检发现 `auto-mas-*.zip` 直接失败，插件始终走在线下载。
- **路径安全**：内置归档路径固定在程序目录 `mas-components` 下；拒绝符号链接/重解析点与目录穿越名称。解压仍使用现有受限 ZIP 解压逻辑。
- **清单不一致**：`build.yml` 与 `package_release.py` 双重校验，标签、运行时、插件集合任一不一致即中断构建，避免发出“清单与内置文件对不上”的包。
- **旧版本升级**：安装器清理旧 `{app}\mas-components` 后铺设新归档；已安装组件目录按哈希分版本保留，不覆盖正在使用的版本，用户配置不变。
- **在线更新**：内置只覆盖当前嵌入版本；远程目录出现更新版本时照常在线下载。回退下载所需的组件 ZIP 同时保留在本次归档 Release（测试版）与正式 Release（正式版）。
- **应用更新器**：先收紧 `ParseRelease` 资产匹配，再在正式 Release 追加组件资产，确保更新器只选应用安装包/绿色包。
- **体积影响**：预计每个安装包和绿色包增加约 190-200 MB（仅 `mas-runtime.zip`）；安装后 `Yomori.Components\MAS` 解压占用与现行首次安装后相同。若安装器编译耗时明显增加，再把 `mas-components` 单列为 `nocompression` 条目，不改变包内文件与校验。
- **CI 成本**：所有构建都会运行 MAS 组件作业；保留现有 Cargo/uv/运行时缓存与测试，不因缓存跳过清单、插件打包或隔离加载验证。首次冷构建与既有 `mas-compatibility` 耗时相近。

## 验证方法与验收标准

### 本地（不编译）

- Python 语法检查 `package_release.py`、`package_runtime.py` 与 workflow YAML 解析；
- C# 源码语法解析；`git diff --check`；日志覆盖分类检查；
- 运行 `python -B winui3/tests/verify_mas_packaging.py`，静态断言 `mas-components` 目录写入、清单归档双重校验、更新器资产名匹配规则与“只内置运行时、不内置插件”。

### GitHub Actions（所有编译与运行测试）

1. **组件作业**：`mas-compatibility` 在 `main` 推送/PR/手动触发下运行成功，产出 `mas-components` 工件；标签与归档标签一致，清单哈希、运行时空闲缓存命中路径与原有兼容性测试全部通过。
2. **打包与安装自检**：`build.yml` 成功；解压绿色版 ZIP 核对 `mas-components/` 只有清单和 `mas-runtime.zip`，大小、SHA-256 与清单一致且没有插件 ZIP；安装版静默安装后核对 `<app>\mas-components` 同样完整，升级保留用户 `config.json`/日志/统计且替换为新归档。
3. **运行时回归**（`MasComponentsChecks` 扩展或新增用例）：内置运行时存在且匹配时不调用运行时下载，插件仍走下载处理器；内置运行时缺失或 SHA-256 篡改时回退下载；不匹配版本拒绝使用内置归档；`DownloadTrustedAssetAsync` 优先使用内置运行时；重解析点/路径越界拒绝。
4. **更新器回归**：在包含 `mas-runtime.zip`、`auto-mas-*.zip` 与应用包的模拟 Release JSON 中，`ParseRelease`/`PickDownload` 只选中 `Yomori-*-setup.exe` 或 `Yomori-winui3-*-x64.zip`。
5. **正式发布链路验证**（获准触发后）：`release.yml` 的 `v<版本>` 归档包含应用安装包/绿色包与组件回退资产；Mirror 酱仅上传两种应用包；归档标签、SHA 与运行 ID 记录一致。

### 真机验收（需另行授权）

在未安装系统 Python 与 AUTO-MAS 的电脑安装本版本，断开网络或不提供 GitHub 访问，在插件中心安装一个内置插件并执行一次最小任务：

- 插件中心显示“已内置，可本地安装”，安装过程不发起组件下载；
- `C:\Program Files\Yomori.Components\MAS` 下出现对应运行时/插件目录与 `.ready` 标记，哈希与内置清单一致；
- 无 Python/MAS 系统依赖，任务可启动并在结束后无残留 Worker；
- 恢复网络后刷新目录、升级到更高远程插件版本仍能正常下载与校验。

### 验收标准

- 之后每次成功产出的绿色版和安装版都内置非空受信清单与 MAS 运行时后端，不内置任何插件；运行时首次安装无需联网，插件按清单下载；
- 组件来源、哈希、封条和权限档校验不弱化，在线回退、目录更新和跨机同步行为完整保留；
- 应用更新器、Mirror 酱上传、普通脚本任务与用户数据升级不回归；
- 包体积增量与 MAS 组件作业耗时在 CI 中实测并写入报告，不凭空估算。

## 已确认口径

1. 只内置 MAS 运行时后端（`mas-runtime.zip` 与清单），不内置插件；插件继续按需下载。
2. 运行时采用“内置归档、首次使用时本地校验解压”，不预先解压到组件目录。
3. 正式 Release 同步上传插件 ZIP 与运行时 ZIP，作为插件下载源和运行时在线回退源；先收紧 `UpdateService` 资产匹配，避免误选组件 ZIP。
