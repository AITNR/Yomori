# MiniYuanYuan 16e Q8 Vulkan 接入 Yomori 计划书

## 1. 目标与验收标准

把已经完成训练、GGUF 导出、Q8_0 量化和 Vulkan 推理验证的 **MiniYuanYuan 16e Q8_0** 接入 Yomori 的 GPU 日志模型管线，作为可独立导入的新模型包发布。

验收标准：

- 用户仍通过「设置 → 数据与日志 → 导入 GPU 日志模型」选择该模型 ZIP 导入，导入成功后实际使用 `MiniYuanYuan 16e Q8 Vulkan`，显示名称包含版本 `2026-12-26`。
- 已训练来源隔离 holdout（4,473 行）经打包后的 16e Q8 + Yomori 原生 worker 重放，平标签 Precision/Recall 均不低于 95%，且不低于离线 Q8 基准（99.10% / 99.07%）超过 0.5 个百分点；脚本开始、脚本结束、小任务开始、小任务结束四项 Precision/Recall 均不低于 95%；所有输出关键词必须是当前日志原文的连续子串。
- 真机 Vulkan 上实际加载包内 `model.gguf` 并完成推理，不退回 CPU，不允许软件 Vulkan 设备；推理结果稳定、可复现。
- 资源占用不回退到原 F16 明显更高：目标为预热后推理峰值 Working Set ≤ 200 MiB、私有提交 ≤ 260 MiB、专用显存 ≤ 90 MiB、共享 GPU 内存 ≤ 50 MiB；同机记录并报告与原 15f F16 的对比。以真实采样结果为准，不把测量值当作所有显卡的固定保证。
- 现有 MiniMind3 Q4_0、Vulkan INT8 和 MiniYuanYuan 15f F16 三个包的导入、校验、运行和回退能力保持可用。

本次不改变：

- 日志面板显示语义、现有 0.55 置信度阈值、专用日志适配器优先逻辑；
- 任务状态、通知、错误截图和统计归并；
- 聊天界面、`llama-server` 常驻服务、CUDA 后端；
- 现有 15f 模型包的 ZIP、文件哈希和已安装目录兼容识别。

## 2. 已固定模型与运行产物

### 16e Q8_0 模型

- 文件：`miniyuanyuan-16e-q8_0.gguf`
- 大小：`32,287,968` 字节
- SHA-256：`fd2c06d00fd52006867d15d3d1b50ac17e132d6e2220c9ac39ae1dc226045197`
- 结构：150 个张量，90 个权重张量量化为 Q8_0，60 个 norm/bias/1D scale 保持 F32；GGUF architecture 为 `minibicross`，12 层、6 个 FFN 组、2 个 MoE 组、4 个 router、5 个头、12 个路由专家。
- 词表：不内嵌 tokenizer（`tokenizer.ggml.model = none`），继续使用与 15f 相同的 `miniyuanyuan-vocab.bin`：
  - 大小：`55,821` 字节
  - SHA-256：`9120402f578d8fd0cfa5587a40b90abce86c9da7ad2deef894ce7696dd13402f`

### 已验证的离线能力

- Vulkan + llama.cpp（Vulkan0、`-ngl 99`、`ctx=768`）可以正常加载 Q8_0 并推理。
- 已训练 holdout（4,473 行）：
  - 平标签 Precision 99.10%、Recall 99.07%、F1 99.08%（F16 为 99.12% / 99.10% / 99.11%）。
  - failure Precision 100%、Recall 96.15%；exception Precision 97.18%、Recall 100%。
  - 脚本开始 Recall 98.04%、脚本结束 Recall 100%、小任务开始 Recall 99.78%、小任务结束 Precision/Recall 99.64% / 99.88%。
  - 关键词 exact Precision 99.91%、Recall 99.38%；overlap F1 99.73%。
  - 与 F16 只有 2 / 4,473 行平标签不同，关键词完全一致。
- 未见脚本盲测（OAS + Whimbox，976 行）：Precision 77.93%、Recall 41.60%。这是当前 16e 模型本身的泛化上限，Q8 相对 F16 基本无损，但不把未见脚本 95% 作为本次接入的阻塞条件，只做记录和回归对比。
- 已用现有 15f 发布包中的 `minibicross-tasklog.dll`、`llama.dll`、`ggml-vulkan.dll` 对 Q8 GGUF 做过实际加载和单次推理：设备为 NVIDIA GeForce RTX 4060 Laptop GPU，返回正常，说明本次只更换模型权重即可复用现有 MiniBiCross 原生接口，不要求重新改 llama.cpp 架构。

### 已测资源占用

同一 Vulkan benchmark（`--threads 1`、`ctx=768`、3000 次分类推理，RTX 4060 Laptop）稳定结果（两次复测）：

| 指标 | 16e F16 | 16e Q8_0 |
|---|---:|---:|
| 加载后空闲 Working Set | 125.1 MiB | 100.9 MiB |
| 推理峰值 Working Set | 174.9 MiB | 151.1 MiB |
| 推理峰值私有提交 | 225.9 MiB | 201.9 MiB |
| 推理峰值专用显存 | 82.29 MiB | 56.12 MiB |
| 共享 GPU 内存峰值 | 21.71 MiB | 21.71 MiB |
| CPU 平均 / 峰值 | 0.34 / 0.87 核 | 0.34 / 1.00 核 |
| 3000 次推理耗时 | 10.87 s | 12.79 s |

Q8 的首轮进程曾出现一次较高冷启动水位（Working Set 287.7 MiB、私有提交 330.9 MiB、耗时 17.7 s），后续复测回到上表稳定值；正式接入后仍要在 Yomori 原生 worker 内再测一次冷启动。

## 3. 现有入口与改动范围

当前 Yomori 通过以下链路加载 MiniYuanYuan：

1. `winui3/tools/task_log_model_manifest.json` 描述允许导入的 ZIP、后端名、总哈希、逐文件哈希和提取映射。
2. `TaskLogModelPackage.cs` 校验 ZIP 总哈希，按白名单提取文件并校验逐文件哈希，以 `imported-package.sha256` 作为当前安装身份。
3. `TaskLogModelProcess.cs` 识别 `miniyuanyuan-15f-vulkan`，启动原生 `Yomori.TaskLogWorker.exe`，通过匿名管道传递 token 请求和 label 响应。
4. `MiniYuanYuanTaskLogPrompt.cs` 使用外部 `miniyuanyuan-vocab.bin` 做确定性最长匹配分词；`MiniYuanYuanTaskLogOutput.cs` 解码六类和结构化输出；`TaskLogModelWire.SelectLabel` 执行现有阈值选择。
5. `TaskLogModelPackage.LockVerifiedFiles` 在 worker 期间为所有提取文件加读锁；替换包前会先停止旧 worker。

本批改动：

| 文件 | 计划改动 |
| --- | --- |
| `winui3/tools/task_log_model_manifest.json` | 增加 `MiniYuanYuan 16e Q8 Vulkan` 包条目，`backend` 使用 `miniyuanyuan-16e-vulkan`，`version` 使用 `2026-12-26`；固定 ZIP 总哈希、所有文件哈希、提取白名单。保留现有 `miniyuanyuan-15f-vulkan` 条目以支持回退和旧包识别。 |
| `winui3/src/Yomori.App/Services/TaskLogModelPackage.cs` | 识别新 backend 的必需运行时文件（与 15f 相同：`model.gguf`、`miniyuanyuan-vocab.bin`、`minibicross-tasklog.dll`、`llama.dll`、`ggml.dll`、`ggml-base.dll`、`ggml-cpu.dll`、`ggml-vulkan.dll`）；更新不支持包/缺文件提示文字，说明 16e Q8 包。 |
| `winui3/src/Yomori.App/Services/TaskLogModelProcess.cs` | 把单一 `NativeMiniYuanYuanBackend` 判断改为同时识别 `miniyuanyuan-15f-vulkan` 与 `miniyuanyuan-16e-vulkan`，两者都走现有最小原生 worker，不引入新的 worker。 |
| `winui3/src/Yomori.App/Services/TaskLogGpu/TaskLogModelWorker.cs` | 在托管 worker 的 backend switch 中注册 `miniyuanyuan-16e-vulkan`，映射到同一个 `MiniYuanYuanTaskLogRuntime`；原生 worker 仍由 `TaskLogModelProcess` 优先选择，这条映射用于兼容与测试。 |
| `winui3/tools/task-log-worker/main.cpp` | 仅把启动状态行的固定后端名改为通用 `miniyuanyuan-vulkan` 或允许的环境变量值，避免 16e 包日志仍写 15f；不改变协议、参数和 DLL 接口。 |
| `winui3/src/Yomori.App/Views/SettingsPage.xaml.cs` | 导入失败和导入说明文字增加 16e Q8 包；保留现有导入、停机、替换与失败恢复流程。 |
| `winui3/tools/Install-TaskLogModel.ps1` | 旧入口的提示文字同步列出 MiniYuanYuan 16e Q8；脚本仍保持不执行旧模型暂存。 |
| `winui3/tests/RunnerMemoryChecks/TaskLogModelChecks.cs` | 接受新 backend 与新的 GPU 校验 ZIP 文件名；验证新包导入、文件哈希、缺文件/篡改拒绝；保留 15f 夹具，并新增 16e Q8 真机 GPU 校验分支（分词、设备、模型头形状、决策与关键词合法性）。 |
| `.github/workflows/build.yml` | 在测试资产缓存/下载和包校验中加入新 Q8 ZIP（如果该运行所需资产已发布）；云端只做 ZIP、manifest、提取和结构校验，GPU 校验继续产出真机工具在本地运行，不在普通 CI 伪造 Vulkan 结果。 |

不修改：

- llama.cpp 的 `minibicross` 架构实现、原生接口源码和 DLL 构建矩阵（除非 16e Q8 在现有 CI 产物上验证失败，才另开任务重编）。
- 15f 现有发布包和它的哈希。
- 推理协议、label 0..5 语义、模型会话共享/单飞/空闲释放机制。

## 4. 模型包内容与数据流

建议新增独立 ZIP：

`yomori-miniyuanyuan-16e-vulkan-20261226.zip`

ZIP 内容与 15f 包一致，只替换 `model.gguf`：

- `model.gguf`：`miniyuanyuan-16e-q8_0.gguf`，SHA-256 见第 2 节。
- `miniyuanyuan-vocab.bin`：沿用相同词表文件。
- `runtime/minibicross-tasklog.dll`、`runtime/llama.dll`、`runtime/ggml.dll`、`runtime/ggml-base.dll`、`runtime/ggml-cpu.dll`、`runtime/ggml-vulkan.dll`：使用云端 `task-log-model-native` 工作流产出的固定 DLL，不直接使用开发机实验目录中的二进制。
- `LICENSE-MiniYuanYuan.txt`、`LICENSE-Yomori.txt`、`LICENSE-llama.cpp.txt`、`NOTICE.txt`、`README.md`、内部 `manifest.json`。

数据流不变：

```text
日志面板 / ExternalLogPipeline
  → TaskLogModel.Session（共享、串行）
  → Yomori.TaskLogWorker.exe
  → minibicross-tasklog.dll（Minibicross 接口）
  → model.gguf（16e Q8_0）+ llama.cpp Vulkan0
  → 16 维序列输出 / 3×N 关键词输出
  → MiniYuanYuanTaskLogOutput + TaskLogModelWire.SelectLabel
  → 现有 0..5 日志展示
```

分词继续由 `TaskLogMiniYuanYuanPrompt` 读取包内 `miniyuanyuan-vocab.bin` 完成；16e 与 15f 的词表哈希相同，训练时文本截断和 768 token 预算规则不变。

## 5. 生命周期与失败路径

### 导入与替换

1. 用户选择 ZIP 后先校验整体 SHA-256；仅当哈希匹配新 manifest 条目才继续。
2. 逐条目校验文件清单，拒绝目录穿越、额外文件、重名、符号链接/重解析点和超限展开；只提取白名单文件。
3. 校验全部文件哈希后，暂停并等待旧 GPU worker 退出，再执行临时目录替换；替换失败恢复旧目录。
4. 导入成功后，`TaskLogModelPackage.Current` 返回 16e 条目；下一次按需启动 worker 时加载新 `model.gguf`。

### 运行时

- 仍按需加载：只有面板日志需要模型分析或历史异常详情待整理时才启动 worker。
- 同一模型身份共享一个 worker；请求串行；空闲释放进程，释放显存和内存。
- 启动时校验 marker、文件清单和每个文件哈希，worker 对全部文件持有读锁。
- 启动 smoke 必须通过后才写 ready；若模型加载失败、Vulkan 不可用、误选软件设备、层未完成 offload、eval 返回非零、logits 为 NaN/Inf、管道断开或响应非法，终止 worker，日志显示回退到现有规则输出，不出现空白或半加载结果。
- 模型包缺失/损坏/被替换时拒绝启动，错误记入现有 `FailureLog`，不记录用户日志正文和模型路径。

## 6. 验证与验收

### 离线与云端检查

1. ZIP 与 manifest 校验：新 ZIP 总哈希、所有文件哈希、提取白名单、文件数为 14；篡改模型/DLL/词表、删除必需文件、添加额外文件均拒绝。
2. 回归现有 3 个模型包：MiniMind3 Q4_0、Vulkan INT8、MiniYuanYuan 15f 仍可识别、导入和通过原有检查。
3. Native worker 回归：`miniyuanyuan-15f-vulkan` 与 `miniyuanyuan-16e-vulkan` 都走 `Yomori.TaskLogWorker.exe`；新包导入后旧 worker 已退出、文件锁已释放；失败时回退原有日志路径。
4. 分词/输出夹具：现有 `CheckMiniYuanYuanFixture` 保持通过；16e Q8 的新增 GPU 夹具验证实际 Vulkan 设备名、`-ngl` 全层 offload、输出形状和至少一组开始/结束/失败/异常/坐标动作/状态读数样本的决策。
5. 真实日志回放：用打包后的 ZIP 解包目录重放 4,473 行 holdout，平标签 P/R、四类结构化边界 P/R、关键词 exact/overlap 指标按第 1 节门槛验收；另外记录 976 行未见脚本盲测结果，不把其当作训练内指标。
6. 资源回归：在真实 GPU 上分别记录加载后空闲、推理峰值、推理后空闲和冷启动；输出 Working Set、私有提交、专用显存、共享 GPU 内存、CPU 平均/峰值、GPU 引擎/整卡占用和推理耗时，并与 15f F16、16e F16 与本计划第 2 节基准对比。

### 真机 GPU 验收

GitHub 托管运行器没有目标 Vulkan 硬件，因此云端只校验包结构和构建产物；使用 `task-log-model-gpu-checks` 真机产物在 RTX 4060 Laptop 或目标测试机执行：

- 确认设备为硬件 Vulkan 0，不是 llvmpipe/lavapipe/SwiftShader/basic render；
- 用包内 DLL + 16e Q8 `model.gguf` 跑完整夹具和至少一条真实长日志样本；
- 同一输入重复运行结果一致，不同样本之间清理状态、不串预测。

### 用户可见验收

- 设置页导入 `yomori-miniyuanyuan-16e-vulkan-20261226.zip` 成功，显示 `MiniYuanYuan 16e Q8 Vulkan · 2026-12-26`；
- 模型按需启动一个最小原生 worker，进程名 `Yomori.TaskLogWorker.exe`；
- 关闭/空闲后 worker 退出，专用显存回到系统基线；
- 日志面板继续正常显示模型整理结果与原有适配器结果，任务状态/通知/截图行为不变。

## 7. 发布与回退

- 新 ZIP 作为不可变资产独立发布，不放入 Yomori 安装包，不自动下载、不自动替换用户当前模型。
- 在 `winui3/tools/task_log_model_manifest.json` 固定 ZIP 与所有文件哈希后才能导入。
- 保留 `miniyuanyuan-15f-vulkan` 条目及旧包识别；用户重新导入 15f 包、MiniMind3 或 Vulkan INT8 即可回退，模型身份变化会先停止旧 worker。
- 若真机验证发现 Q8 在某目标显卡上加载失败、精度不达标或资源回退，暂不发布该 manifest 条目，继续使用 15f F16 或更换后端实现后再验证。
- 依据项目规则，所有 Yomori 编译和 CI 校验走 GitHub Actions；提交/推送前把用户可见变化写入 `winui3/CHANGELOG.md` 并只暂存本次范围。发布/推送动作按用户明确授权执行。

## 8. 许可证边界

- MiniYuanYuan 上游权重与语料为 CC BY-NC 4.0；16e 是从该工作流继续训练的衍生物，仍按非商业范围处理。
- llama.cpp 为 MIT，Yomori 为 GPL-3.0；ZIP 内保留各自许可证与 `NOTICE.txt`，不把第三方许可证写成 Yomori 许可证。
- 在获得作者另行授权前，不将该权重并入商业安装包或商业发布；本次只作为独立非商业模型包资产提供。

## 9. 实施顺序

1. 在本机实验目录生成 `yomori-miniyuanyuan-16e-vulkan-20261226.zip`，记录 ZIP 总哈希与逐文件哈希；优先复用已固定在 15f 包中的云端产物 DLL，核对它们来自 `task-log-model-native` 工作流而非开发机临时构建。
2. 加入 manifest 新条目并更新 `TaskLogModelPackage`、`TaskLogModelProcess`、`TaskLogModelWorker`、设置文字和原生 worker 状态文本。
3. 更新 `RunnerMemoryChecks`：保留 15f 回归，增加 16e Q8 包导入/篡改/缺文件测试与真机 GPU 校验分支；必要时按项目流程让云端构建并下载 `task-log-model-gpu-checks`。
4. 在真机运行新包 GPU 校验、完整 holdout 回放和资源采样；把结果与 15f、16e F16 对比。
5. 达标后向用户汇报实际 ZIP、哈希、测试结果和安装步骤；是否替换 15f 的推荐展示、是否保留旧包由用户确认，提交/推送/发布另行按授权执行。
