# MiniYuanYuan 最小原生 Worker 改造计划书

- 日期：2026-12-25
- 状态：已实施，待云端构建与实机验证
- 目标后端：`miniyuanyuan-15f-vulkan`

## 1. 目标与验收标准

把 MiniYuanYuan 15f 的日志模型 worker 从「再次启动完整的 `Yomori.exe --task-log-model-worker`」改成独立的最小原生 C++ worker：只包含 Win32 进程/管道代码和 `minibicross-tasklog.dll` 调用，不加载 .NET、WinUI、Windows App SDK 或 Direct3D 图形栈。

验收标准：

1. MiniYuanYuan 15f 运行时启动 `Yomori.TaskLogWorker.exe`，而不是 `Yomori.exe` 的 worker 分支。
2. 模型权重、tokenizer、prompt 文本、阈值、输出规则和现有模型包格式不变；现有 15f 模型包无需重新导入。
3. 已有 Golden、GPU 参考样本和真实日志回放结果中，标签、边界、关键词区间与当前版本完全一致；现有未见脚本的准确率/召回率指标不下降。
4. 在同一台机器、同一 Vulkan 设备上，worker 空闲和推理峰值的 `GPU Process Memory`（专用 + 共享合计）降到独立 llama.cpp 基准附近，目标为空闲不超过 120 MiB、推理峰值不超过 150 MiB。
5. worker 空闲 CPU 接近 0；工作集和私有提交明显低于当前完整 `Yomori.exe` worker（当前约 700 MB 工作集、890 MB 私有提交）。
6. 所有编译仍只在 GitHub Actions 完成，本地只做源码检查和差异检查。

## 2. 现状与已确认证据

- 当前实现通过 `TaskLogModelProcess.StartAsync` 启动完整 `Yomori.exe`，参数为 `--task-log-model-worker`，见 `winui3/src/Yomori.App/Services/TaskLogModelProcess.cs`。
- `Program.cs` 在 XAML 初始化前进入 `TaskLogModelWorker.Run`，但进程仍是完整 WinUI/Windows App SDK 自包含宿主。
- 同一份 `model.gguf`（60.86 MB）、同一份 `minibicross-tasklog.dll`、同一组生产 Vulkan 环境变量，用独立 `minibicross-bench.exe` 测量：
  - 空闲：专用显存 74.9 MiB，共享 12.9 MiB；
  - 推理峰值：专用 82.3 MiB，共享 21.7 MiB。
- 当前生产 worker 实测约 256.4 MiB 专用 + 404.6 MiB 共享，合计 661.1 MiB；此前也出现过 627.7 MiB 专用 + 32.7 MiB 共享，总量基本不变。WDDM 会随显存压力在专用/共享之间迁移，因此不能只看专用一项。
- 结论：高占用不是 15f 权重或 llama.cpp Vulkan 配置引起，而是 worker 承载了完整 Yomori 宿主运行时。改动重点应是把推理 worker 从主程序中拆出来，而不是继续调整模型。

## 3. 范围与非目标

### 范围

- 新增独立 C++ 原生 worker 可执行文件，只支持 MiniYuanYuan 15f 的 token 推理。
- 调整主控侧进程启动、管道协议、模型文件锁定和结果解析。
- 把原生 worker 加入 GitHub Actions 构建、输出目录、发布包和安装包校验。
- 增加协议、Golden 一致性、真实 GPU 和资源占用验证。

### 非目标

- 不改模型权重、量化格式、Vulkan 参数或 `minibicross-tasklog.dll` 的计算逻辑。
- 不改 `TaskLogPanel`、任务状态判定、通知、截图和日志展示规则。
- 不改 `MiniMind3 Q4_0` 和 `Vulkan INT8` 两个旧后端；它们继续使用现有 `Yomori.exe --task-log-model-worker`，避免为了 15f 重写不相关的特征抽取和 Vulkan 计算代码。
- 不改变 15f 模型包的导入格式、目录布局和校验清单。
- 不在本轮顺便调整 worker 的按需加载生命周期；现有 `Acquire`/`Dispose` 共享会话和 2 秒单请求超时语义保持不变。

## 4. 方案总览

### 4.1 职责拆分

主控 `Yomori.exe` 负责：

1. 用 `TaskLogModelPackage.LockVerifiedFiles` 校验并锁定模型目录内的文件；
2. 加载 `miniyuanyuan-vocab.bin`，继续使用现有 `TaskLogMiniYuanYuanPrompt` 完成 tokenizer 和 prompt 编码；
3. 启动原生 worker，管理管道、超时、进程退出和失败回退；
4. 接收原始 logits，继续使用现有 `TaskLogMiniYuanYuanOutput.Decode` 生成标签、边界和关键词区间。

原生 `Yomori.TaskLogWorker.exe` 只负责：

1. 从继承的匿名管道读取请求；
2. 从模型目录动态加载 `minibicross-tasklog.dll` 及其同目录的 llama/ggml 依赖；
3. 调用 `minibicross_tasklog_create`、`minibicross_tasklog_eval`、`minibicross_tasklog_destroy`；
4. 返回原始 logits；
5. 退出时让进程结束，释放 llama.cpp/Vulkan 后端注册状态。

这样可以把 tokenizer、prompt 和输出判定留在现有 C# 实现中，避免把容易出精度偏差的中文分词和边界合并规则重写一遍。原生 worker 不需要 JSON 解析、不需要 llama 头文件、不需要 Vulkan 头文件，只依赖 Win32 API。

### 4.2 新二进制协议

仅用于 `miniyuanyuan-15f-vulkan` 原生 worker；旧后端的 JSON 协议保持不变。

- 请求（主控 → worker）：
  - `int32 id`：请求序号，必须大于 0；
  - `int32 tokenCount`：1..768；
  - `int32 tokens[tokenCount]`：现有 prompt 编码结果。
- 响应（worker → 主控）：
  - `int32 id`：与请求一致；
  - `int32 status`：0 表示成功，非 0 表示 shim 返回失败；
  - 成功时追加 `float32 sequence[16]` 和 `float32 keywordLogits[tokenCount * 3]`。

所有整数和浮点数按小端读取/写入，沿用当前管道的同步一问一答模式。主控仍然用 `_slots` 串行化请求，不增加并发。

启动握手继续使用现有 `TaskLogModelWire.Ready`（`0x594f4d47`）作为第一个 `int32`。worker 加载模型并完成一次烟雾推理后才写 Ready；主控保留 15 秒启动超时。

### 4.3 启动与退出顺序

1. 主控进入 `TaskLogModel.Session.GetWorkerAsync`，识别 manifest 后端为 `miniyuanyuan-15f-vulkan`。
2. 主控调用 `TaskLogModelPackage.LockVerifiedFiles(manifest)`，校验并持有所有模型文件和 runtime DLL 的只读句柄。
3. 主控创建两条匿名管道，启动 `Yomori.TaskLogWorker.exe`，通过环境变量传递模型目录、关联 ID 和 `GGML_VK_*` 参数。
4. worker 使用 `SetDefaultDllDirectories` + `AddDllDirectory` 后从模型目录加载 `minibicross-tasklog.dll`，创建 Vulkan 运行时并完成烟雾推理，写入 Ready。
5. 主控加载同一已锁定目录下的 vocabulary（或复用会话内的 prompt 对象），等待每个请求时只发送 token。
6. `TaskLogModel.Session.StopAsync` 或 `Dispose` 先终止并等待 worker 退出，再释放模型文件锁；模型导入流程必须继续等待该停止任务完成后再替换目录。

## 5. 代码接入点

### 新增原生 worker

- `winui3/tools/task-log-worker/CMakeLists.txt`
  - 新建 `Yomori.TaskLogWorker` 可执行文件，C++17，x64，Release；
  - 使用静态 MSVC CRT（`/MT`），不依赖 VC++ 运行库；只链接 Win32 基础库；
  - 产物名 `Yomori.TaskLogWorker.exe`，不链接 llama/Vulkan，运行时动态加载模型目录中的 shim。
- `winui3/tools/task-log-worker/main.cpp`
  - 解析两个管道句柄参数和模型目录环境变量；
  - Win32 `ReadFile`/`WriteFile` 实现固定长度读写；
  - `LoadLibraryExW` + `GetProcAddress` 绑定 `minibicross_tasklog_create/eval/destroy/device_info`；
  - 实现 Ready 和原始 logits 协议；
  - 将所有诊断信息限制为固定阶段码，通过 stderr 输出 `Yomori GPU log model: ...`，不输出日志正文、输入文本和文件路径。

### 主控接入

- `winui3/src/Yomori.App/Services/TaskLogModelProcess.cs`
  - `StartAsync` 按 `manifest.Backend` 选择 worker：
    - `miniyuanyuan-15f-vulkan`：启动 `Yomori.TaskLogWorker.exe`；
    - 其他后端：保持现有 `Yomori.exe --task-log-model-worker`；
  - 为原生路径创建并持有 `TaskLogModelPackage.LockVerifiedFiles` 返回的租约；
  - 把 `GGML_VK_DISABLE_ASYNC=1`、`GGML_VK_SUBALLOCATION_BLOCK_SIZE=8388608`、`GGML_VK_DISABLE_COOPMAT2=1` 写入 `ProcessStartInfo.Environment`，不再污染主进程环境；
  - `ScoreAsync` 根据 worker 类型分支：原生路径用会话内的 `TaskLogMiniYuanYuanPrompt.Encode(input)` 生成 token，发送二进制请求，读取 raw logits，调用 `TaskLogMiniYuanYuanOutput.Decode`；
  - 保留现有 `TaskLogModelWire.ReadResponsePayload` 给旧后端使用，新增 `TaskLogMiniYuanYuanWire` 负责新协议的读写和边界校验；
  - `Dispose` 在 worker 退出并确认后释放模型文件租约。
- `winui3/src/Yomori.App/Services/TaskLogGpu/MiniYuanYuanTaskLogPrompt.cs`
  - 保持现有 tokenizer 和 prompt 逻辑不变；原生路径在 `Yomori.exe` 内实例化它。
- `winui3/src/Yomori.App/Services/TaskLogGpu/MiniYuanYuanTaskLogRuntime.cs`
  - 保持现有托管运行时作为旧后端/旧 worker 的实现，不删除；
  - MiniYuanYuan 15f 原生路径不再通过它加载 DLL 或创建 Vulkan 上下文。
- `winui3/src/Yomori.App/Services/TaskLogModelPackage.cs`
  - 复用 `LockVerifiedFiles`；必要时只补充注释和返回值，不改变校验规则。

### 构建与打包

- `.github/workflows/build.yml`
  - 在 `dotnet build`/`dotnet publish` 前增加 CMake 构建 `Yomori.TaskLogWorker.exe` 的步骤；
  - 把产物复制到 `Yomori.App` 期望的路径；
  - 在 `ci-build`、`ci-publish` 和发布目录中校验 exe 存在，并把它纳入调试符号归档（保留 PDB，不放进安装包）。
- `winui3/src/Yomori.App/Yomori.App.csproj`
  - 增加 `None Include`，把 `Yomori.TaskLogWorker.exe` 复制到输出和发布目录；
  - 沿用本机无构建产物时不阻塞开发构建的条件方式，但 CI 必须显式校验。
- `winui3/tools/package_release.py`
  - 在自检中加入 `Yomori.TaskLogWorker.exe` 必需文件断言；
  - 发布包目录说明补充原生 worker。
- `winui3/tools/installer.iss`
  - 现有 `{SrcDir}\*` 通配会自动收录 exe，无需为它新增排除项；CI 增加产物存在性断言。

### 测试

- `winui3/tests/RunnerMemoryChecks/TaskLogModelChecks.cs`
  - 新增原生协议的 id、token 数、截断、非法 token 数、错误 status 和边界响应测试；
  - 把 MiniYuanYuan prompt 编码结果与现有 Golden 输入对齐；
  - 让现有 GPU 参考样本路径支持打印/校验原生 worker 输出，验证标签、scope/phase/outcome 和关键词 span 完全一致。
- 新增或复用真实机器测量脚本（放在实验目录即可）对比专用/共享显存、工作集、提交和 CPU，不把机器相关路径写进产品代码。

## 6. 边界与异常处理

1. **exe 缺失或路径不存在**：15f 本次请求不静默回退到完整 `Yomori.exe` worker；按当前 `log-model.worker-unavailable` 路径报告一次，再回退到原始日志展示。CI 必须保证发布包不会缺 exe。
2. **模型文件校验失败**：由主控的 `LockVerifiedFiles` 抛出 `InvalidDataException`，沿用现有启动失败处理；不启动 worker。
3. **DLL/模型加载失败、Vulkan 初始化失败、烟雾推理失败**：worker 以固定非零退出码结束，向 stderr 写阶段码；主控 `OnWorkerErrorData` 继续只接受 `Yomori GPU log model: ` 前缀，不记录日志正文或模型路径。
4. **启动超时**：保留 15 秒 Ready 超时，超时后终止并等待 worker；不得留下孤立子进程。
5. **请求超时/取消/管道损坏**：保留现有 2 秒请求 deadline 和 `Abort` 语义；协议序号不一致、EOF、截断、非法 token 数或非有限 logit 都按运行时失败处理并杀掉 worker，避免管道失步。
6. **模型导入期间**：`SuspendForImportAsync` 继续等待 worker 退出和文件租约释放后再替换目录；不能因为改为原生 worker 绕过这个顺序。
7. **并发与重入**：继续使用当前 `_slots` 单并发和共享会话；worker 不自行缓存请求、不跨请求保留输入文本。
8. **资源释放**：正常管道关闭时先销毁 shim 句柄再退出；异常退出由主控 `Kill` 兜底；进程结束后由 Windows 释放 Vulkan 后端注册。
9. **旧后端兼容**：`MiniMind3 Q4_0` 和 `Vulkan INT8` 不进入原生 worker；现有 `Program.cs` 的 `--task-log-model-worker` 分支和 `TaskLogModelWorker.Run` 保持不变。

## 7. 验证方法

### 云端构建与静态检查

1. GitHub Actions 构建 `Yomori.TaskLogWorker.exe` 成功，确认是 x64 GUI 可控的 console exe（配合 `CreateNoWindow=true` 不弹窗）、静态 CRT、只依赖系统 DLL。
2. 运行 `RunnerMemoryChecks`，通过协议、Golden、原 worker 兼容和既有任务日志测试。
3. 检查 `ci-build`、`ci-publish`、`dist/app` 和安装包清单都包含 `Yomori.TaskLogWorker.exe`。
4. 核对 15f 模型包不需要修改 SHA、文件列表或导入流程。

### 真实模型回放

1. 用当前生产 15f 模型包分别运行旧 worker 和原生 worker，对同一批 Golden 输入比较：
   - token 序列完全一致；
   - sequence logits 在实现可接受的浮点误差内（同 shim、同 tokens 应完全一致，至少逐元素比较）；
   - 最终标签、scope、phase、outcome 和所有关键词区间完全一致。
2. 使用现有真实日志回放和未见脚本集，报告准确率、召回率、误报数；不得低于本轮改造前的基线。
3. 确认运行期间 worker 进程名为 `Yomori.TaskLogWorker.exe`，不是 `Yomori.exe`；记录实际命令行（不含文本内容）。

### 资源验收

在相同分辨率/可见通道/其他 GPU 负载可比的条件下，用 PDH `GPU Process Memory` 分别记录 PID 的专用、共享和 total committed，并同时记录工作集与私有提交：

- worker 空闲：total committed <= 120 MiB；
- 推理峰值：total committed <= 150 MiB；
- 推理结束后的空闲不回升到 600 MiB 级；
- 空闲 CPU 接近 0；
- 不以整卡 `nvidia-smi` 的绝对值为唯一依据，必须看该 PID 的进程级计数，并尽量与独立 `minibicross-bench.exe` 的 75～82 MiB 专用 / 13～22 MiB 共享作对照。

## 8. 实施顺序

第一批（最小可验证版本）：

1. 新增 `winui3/tools/task-log-worker` 的 C++ 源码与 CMake；
2. 增加协议和原生 worker 启动路径，主控继续生成 prompt、解码输出；
3. 加入 GitHub Actions 构建和产物断言；
4. 补充协议与 Golden 一致性测试。

第二批（完成发布闭环）：

1. 接入 `package_release.py` 和安装包自检；
2. 在云端完成 CI、编译和发布包验证；
3. 在实机做资源对比与真实日志回放，确认后再考虑提交/推送。

## 9. 回滚方式

如果现实机验证发现原生 worker 存在兼容或精度问题，可只把 15f 的 worker 选择切回现有 `Yomori.exe --task-log-model-worker` 路径；模型包、tokenizer 和输出解码都不需要回滚。旧后端的托管 worker 代码始终保留。

## 10. 待确认

请确认按本计划实施。确认后先做第一批最小可验证版本，不动模型包、不改旧后端，也不进行本地编译。
