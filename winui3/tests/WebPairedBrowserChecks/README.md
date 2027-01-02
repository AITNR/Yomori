# 同机配对、观察与单次输入检查

在已准备 .NET、Go、Node、Vue 依赖、Python 3.13、Playwright 和 Chromium 的 Windows 验证环境，从仓库根目录运行。每次使用独立归档。省略 `-WithInput` 时仍执行原只读检查，不加载输入测试宿主。

```powershell
pwsh.exe -NoProfile -File winui3/tests/WebPairedBrowserChecks/run.ps1 -BuildRoot $env:RUNNER_TEMP -WithInput
```

同一个无头 Chromium 页面通过 TestServer 配对，先拒绝一次观察，再单独批准新连接。生产 Vue、WSS、Bridge、Lan、Pion 和系统单调时钟贯穿整个流程。合成源只发送 1280×720 明暗 H.264 帧，独立采样只读取生产 video 的像素。每个浏览器回执按原顺序转交一次，逐帧核对 RTP、真实发送序号、颜色和 Lan 回执。保留默认地址掩蔽、端口确认与同机地址限制。

输入模式只为测试程序引入 WebInputEndToEndChecks 的记录端。模拟宿主把同一选择绑定到 W4 审批，登记原始采集帧头。新申请须通过正式输入管道、独立桌面审批和 350 毫秒帧龄限制。检查用 W4 审批号代替输入审批、重复批准、等待期间的旧手势均不生效。页面收到批准后需要新回执和新手势。保持按下时撤销配对，虚拟端必须只记录一次按下及一次松开，松开发生在撤权开始后且早于帧过期。关闭后再松开浏览器鼠标并重放旧页面事件，等待超过 350 毫秒，检查无重连、残留画面、额外投递或重复释放。

退出码为 0 且归档中 result-*.json 的 result 为 PASS 才通过。输入模式要求 withInput 为 true，observationBinding 与 inputBinding 为同一轮的相同脱敏标识。requestSequence 和 actionSequence 对应 timing 中的真实帧，captureToApprovalMs 与 captureToDownMs 从采集时刻起算。virtualDown 与 virtualUp 都应为 1，preApprovalDeliveries、armedDeliveries 和 replayed 都应为 0。

不启动实际 HTTP 服务，不接触真实窗口、系统输入或用户账户。结果仅覆盖同机合成链路，不验证真实 TLS、跨设备网络、真实采集和系统输入。此检查保持两个产品验收开关关闭。
