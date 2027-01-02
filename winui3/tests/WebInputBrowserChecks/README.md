# Web 输入浏览器隔离检查

在 GitHub Actions 的 Windows 运行器上，从仓库根目录用 PowerShell 7 运行以下命令。需要 .NET 8 SDK、Node 24、已安装依赖的 `web/remote-client`、Python 3.13、Playwright 和它的 Chromium。脚本不安装依赖。

```powershell
pwsh.exe -NoProfile -File winui3/tests/WebInputBrowserChecks/run.ps1
```

需要指定归档位置时，在命令末尾加上 `-BuildRoot "$env:RUNNER_TEMP"`。根目录必须是运行器上已存在的本地目录。每次运行在其中新建独立的 `WebInputBrowserChecks-<GUID>` 子目录，产物和日志保存在该目录，`TEMP`、`TMP` 和 `TMPDIR` 指向其 `temp` 子目录。脚本退出时恢复环境，失败也保留归档。

省略 `-BuildRoot` 时，脚本在 `%TEMP%\Yomori-WebInputBrowserChecks\<时间戳>` 单独保存产物和 `build.log`、`vue.log`、`test.log`。退出码为 0 且 `clean`、`unknown` 均通过才算成功。测试项目复用 `WebInputEndToEndChecks` 的程序集名、内部可见性和测试映像分发规则，入口为 `BrowserProgram`。请保持输出目录独立。

- 无头 Chromium 加载真实的 `ObservationVideo.vue`、接收器和输入控制器。视频来自画布，实际呈现回调附上合成发送端的 RTP 时间戳。无时间戳时不允许申请输入。
- Playwright 拦截页面 WebSocket。网页发送的原文经 TestServer 内存 WSS、生产解析器、本机管道和 Lan 逐次审批到达虚拟记录器，服务端原始回复交回网页。夹具控制通道只同步审批、合成帧和断言。配对由共享夹具准备。
- 正常场景检查拒绝、批准前手势失效、新帧和新手势、单击和拖动序号、物理坐标、停止和再次可申请。异常场景让记录器无法确认松开，检查新帧后页面仍冻结、Lan 核验失败、Host 保持占用且不重复松开。

不监听网络端口，不采集桌面，不调用真实窗口输入。测试不覆盖真实 TLS、配对页面、Pion、ICE、H.264 编解码、跨设备画面或系统输入，不开启产品验收开关。
