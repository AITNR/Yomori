# 接入已发布的 FreeRDP 运行时

> 使用的是哪个运行时，先查[依赖锁](../winui3/native-deps/rdp-runtime.lock.json)与本次构建日志。区分打包、协商与真实呈现的验证方法见[桌面恢复](../llmdoc/desktop/recovery.mdx)。

Yomori 的 Windows x64 构建默认使用 [Yomori-core/rdp-runtime v0.1.0-rc.2](https://github.com/Yomori-core/rdp-runtime/releases/tag/v0.1.0-rc.2) 中的原生桥接和运行时。安装版和便携版仍在应用目录携带相同的原生 DLL，不写系统 DLL，也不需要额外安装依赖。

- `winui3/native-deps/rdp-runtime.lock.json` 同时锁定 Windows x64 发布包、验证工具提交和发布包和验证文件的 SHA-256；更新时一起修改锁并做同样的包体验证。
- `winui3/tools/stage_shared_rdp.ps1` 在 CI 下载并先核 SHA，再校验发行包结构、原生桥接 ABI、WinUI 分支的 FreeRDP 补丁指纹、实际装载和软件解码。不重新编译共享库，也不在失败时改用历史构建或缓存。
- `.github/workflows/build.yml` 上传同名的 `native-dlls` 产物。安装包的隔离安装、覆盖安装和生成的便携 ZIP 都核对 13 个 DLL。打包许可证仍保留本仓库与固定第三方依赖的归档，发布锁链接提供对应源代码。
- `build_native.ps1` 继续用于原生库维护和生成上游候选，**不是** Yomori 默认 Windows 发布构建的备用路线。这里使用的是原生 C 桥接 ABI 1，不是独立会话 SDK。

开发者可在 `test/shared-rdp-rollout/*` 候选分支上使用仅保存 Actions Artifacts 的工作流，不生成 GitHub Release 或滚动标签。实际远程会话、首帧、重连、输入归属与 AVC444/GPU 路径仍应在真机测试。
