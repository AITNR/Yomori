# 初始化向导改为程序内弹窗（2026-12-03）

> 背景：当前首次启动初始化是一个**独立 `Window`**（`InitWizardWindow`），用户反馈「太丑」，
> 要求改为**程序内的弹窗（ContentDialog）**，其他照旧。
>
> 状态：**已完成（2026-12-03）**。全部步骤提交推送完毕，进度见 §7。

---

## 7. 执行进度（每完成一步提交推送后在此标注）

| # | 步骤 | 状态 | commit | 备注 |
|---|------|------|--------|------|
| 1 | 改名与类改造 + 两处入口接线 | ✅ 完成 | `6a29e06` | 合并提交：`git mv` + XAML 根改 ContentDialog + Closing 处理 + 两处入口走 `DialogHelper.ShowAsync`；XML 解析通过、无非 CS0103 错误 |
| 2 | 冒烟断言更新 | ✅ 完成 | `本地` | `_smoke` 非 git：46 条向导断言全 PASS，含 ContentDialog 根 / Closing+Exit / Hide / DialogHelper 入口断言 |
| 3 | 全量自测与收尾 | ✅ 完成 | `6127e6c` | 编译无非 CS0103 错误；两轮冒烟 46 条向导断言全 PASS、总失败 7 项均为既有 C 类时序 flaky、无新增 |

图例：⬜ 待执行 → ✅ 完成（已提交推送）

## 0. 需求边界

| 项 | 现状 | 改后 |
|----|------|------|
| 形态 | 独立 `Window`（`InitWizardWindow.xaml(.cs)`） | 程序内 `ContentDialog`（挂主窗口 XamlRoot） |
| 首次启动判据 | `init-wizard.json` | **不变** |
| 5 个步骤页（欢迎 / 杀软提醒 / 检测 / 3.5 INI / 完成） | 有 | **不变**，原样搬进弹窗 |
| 精简检测 / 四项检测 / 测速解锁（首次 + 3 重试）/ 仅第四项走 INI | 有 | **不变** |
| 重看模式每步可跳过、不写 completed | 有 | **不变** |
| 关闭键语义 | 独立窗口 = 退出程序 | **不变**：首次启动关弹窗 = 退出程序（详见 §2.3） |
| 首次启动「不可跳过」 | 无跳过按钮、Esc 不响应 | **不变**：Esc / 关闭键触发退出程序，不能跳过初始化 |

---

## 1. 为什么用 ContentDialog 而不是别的

- 项目已有统一的弹窗闸门 `DialogHelper.ShowAsync`：自动补 XamlRoot、排队、吞异常——
  **所有 ContentDialog 必须走它**（否则「Only a single ContentDialog can be open at any time」
  未观察异常会掀进程，见 `Helpers/DialogHelper.cs` 类注释）
- `ContentDialog` 天然挂在主窗口上，视觉是「程序内的弹窗」，正是用户要的
- 不引入新的窗口 / 子窗口管理复杂度

**不用 `Flyout` / `TeachingTip`**：它们不适合承载 5 步表单 + 多行 TextBox + 长时间异步流程。

---

## 2. 关键设计

### 2.1 类与文件

把 `Views/InitWizardWindow.xaml(.cs)` 改为 `Views/InitWizardDialog.xaml(.cs)`：

```xml
<ContentDialog x:Class="Yomori.Views.InitWizardDialog" ... Title="首次启动初始化">
    <!-- 原 InitWizardWindow.xaml 的 Grid 原样搬进来 -->
</ContentDialog>
```

C# 侧：`public sealed partial class InitWizardDialog : ContentDialog`。
- `AppWindow.Closing` 订阅改为 `Closing`（ContentDialog 事件）订阅：首次启动 Esc / 关闭键 → 退出程序（§2.3）
- `Application.Current.Exit()` 保留（首次启动关弹窗时调用，见 §2.3）
- 控制器事件接线、`ShowStep` / `ShowDone` / `ShowFailure` / `OnSkipClick` / `Complete` / `CloseReplay` 原样保留
- `Start(config, replay)` 保留（弹窗创建后、ShowAsync 之前调用）

### 2.2 两处入口改法

**App 首次启动**（`App.xaml.cs` 现有接线）：
```csharp
var dialog = new Views.InitWizardDialog();
dialog.Start(ViewModel.Config);                 // 不 replay
var result = await Helpers.DialogHelper.ShowAsync(dialog);
// 完成标记由 dialog.Complete() 内部写；此处只需 Activate 主窗口
MainWindow!.Activate();
```

**设置页「重新观看引导」**（`SettingsPage.OnRestartOnboarding`）：
```csharp
var dialog = new InitWizardDialog();
dialog.Start(VM.Config, replay: true);
_ = DialogHelper.ShowAsync(dialog);
```

注意：
- `DialogHelper.ShowAsync` 内部会补 `XamlRoot`（取 `App.MainWindow.Content.XamlRoot`），无需手动设置
- 首次启动时主窗口照常 Activate（HWND / 看门狗依赖它），不用再 Hide——弹窗会盖在上面
- 弹窗显示期间 `DialogHelper` 的闸门会挡住其它弹窗，正好符合「初始化不能并发」

### 2.3 关闭键与「不可跳过」的边界【已确认：首次启动关弹窗 = 退出程序】

用户明确要求：**首次启动仍然不可跳过，关闭弹窗等于退出程序**（与独立窗口版一致）。

实现：用 `ContentDialog.Closing` 事件拦截 Esc / 关闭键：

```csharp
Closing += (_, args) =>
{
    // 点「完成」正常关闭（写 completed 后触发），或重看模式正常关闭 —— 放行
    if (_completing || _replay)
    {
        return;
    }

    // 首次启动其余关闭途径（Esc / 关闭键 / 代码 Hide）：退出程序，不写 completed
    args.Cancel = true;          // 先留住弹窗，避免一闪而过
    Application.Current.Exit();  // 进程退出 → 下次启动仍弹
};
```

要点：
- `args.Cancel = true` 让弹窗不被关掉，紧接着 `Exit()` 让整个进程退出 —— 用户看到的是
  「关不掉，程序直接退了」，而不是「弹窗关了但程序还在后台」。
- `_completing` 在 `Complete()` 里置位（点「完成」、写 completed），此时 Closing 必须放行，
  否则正常完成也会被 Exit 掉。
- `_replay`（重看模式）放行：用户已经在主程序里，关弹窗只回设置页，不退出程序。
- 不写 completed 的前提自然成立：`Exit()` 发生在写标记之前。
- `DialogHelper.ShowAsync` 的返回值在这条路径上拿不到（`Exit()` 已启动关闭流程），
  App 里 ShowAsync 之后的 `MainWindow.Activate()` 不会造成问题（进程正在退）。

首次启动无「跳过」按钮、`Esc` 不推进步骤 —— 与独立窗口版完全一致。

### 2.4 首次启动主窗口的处理【已确认：照常显示，弹窗盖上面】

独立窗口版会在向导期间 `MainWindow.AppWindow.Hide()`（不让用户看到主窗口）。
**结论**：主窗口照常显示，弹窗盖在上面 —— ContentDialog 自带遮罩变暗背景，
这正是「程序内弹窗」的自然形态。Hide 主窗口有风险：弹窗依赖主窗口 XamlRoot，
Hide 之后弹窗可能跟着不可见。App 接线里去掉 `MainWindow.AppWindow.Hide()`。

### 2.5 「重新观看」模式的显示位置

设置页点「重新观看引导」时，弹窗挂主窗口 XamlRoot 显示在正中间——
和设置页其它弹窗（新建用户、导入配置）一致，符合用户预期。

---

## 3. 代码组织（改动清单）

| 文件 | 改动 |
|------|------|
| `Views/InitWizardWindow.xaml` → `Views/InitWizardDialog.xaml` | 根元素 `Window` → `ContentDialog`；内部 XAML 原样搬；加 `Title="首次启动初始化"` |
| `Views/InitWizardWindow.xaml.cs` → `Views/InitWizardDialog.xaml.cs` | 类名 / 基类改；`AppWindow.Closing` 换 `ContentDialog.Closing`（首次启动关弹窗 = 退出程序，见 §2.3）；其余逻辑保留 |
| `App.xaml.cs` | 首次启动触发从 `new InitWizardWindow()` 改 `new InitWizardDialog()` + `DialogHelper.ShowAsync`；去掉 `MainWindow.AppWindow.Hide()`；ShowAsync 返回后 Activate 主窗口 |
| `Views/SettingsPage.xaml.cs` | `OnRestartOnboarding` 改用 `InitWizardDialog` + `DialogHelper.ShowAsync` |
| `Models/InitWizardPlan.cs` | 不变（纯数据 / 文案） |
| `Services/InitWizardState.cs` | 不变（判据） |
| `Services/RdpSystemIntegrity.cs` | 不变（精简检测） |
| `Views/InitWizardController.cs` | 不变（异步编排）—— 它不依赖宿主是 Window 还是 Dialog |
| `_smoke/InitWizardCheck.cs` | 形状断言更新：`InitWizardWindow` → `InitWizardDialog`；XAML 根断言改 ContentDialog；两处入口断言改走 `DialogHelper.ShowAsync`；新增「不出现独立 Window / AppWindow.Closing」断言，保留「首次启动关弹窗走 Closing + Exit」断言 |
| [向导生命周期](../../llmdoc/application/onboarding.mdx) | 首次与重看的完成标记、退出语义和用户选择。早期独立窗口方案已由主窗口内对话框替代。 |

**重要**：`Views/InitWizardWindow.xaml(.cs)` 用 `git mv` 改名，保留历史。

---

## 4. 验证计划

### 4.1 冒烟（本地 `_smoke`，非 git 仓库）
- 更新 `InitWizardCheck.cs` 的形状断言后全跑
- 目标：41 条向导断言仍全 PASS（文案锚点不变），形状断言适配弹窗形态
- 总失败数应与当前基线（13 项时序 flaky）持平，无新增失败

### 4.2 编译
- `dotnet build Yomori.sln -p:Platform=x64`，确认无非 CS0103 错误
- 本机安全策略仍拦 XamlCompiler 的话，沿用「非 CS0103 错误 = 0」作为语法确认，真机编译放行后补验

### 4.3 真机（用户侧）
- 首次启动：主窗口显示 + 弹窗盖在上面；5 步流程能走完；完成页点「完成」写 completed
- Esc / 关闭键关弹窗 = 退出程序、下次启动仍弹（不写 completed）；点「完成」正常写入
- 设置页「重新观看引导」：弹窗显示在设置页之上，每步「跳过」能进下一步，不写 completed
- 3.5 步粘贴 INI 真跑（会重启 TermService，需允许中断的环境）

---

## 5. 风险与纪律

1. **DialogHelper 闸门**：必须用 `DialogHelper.ShowAsync`，不许裸 `dialog.ShowAsync()`（冒烟有断言，且是既有踩坑）
2. **XamlRoot**：交给 `DialogHelper.ShowAsync` 自动补，不手动设（除非入口在主窗口未建好时——不会发生）
3. **`await` 后的线程**：`DialogHelper.ShowAsync` 内部已把续体搬回 UI 线程（见 `ReturnToUiThreadAsync`），但 App 里 ShowAsync 之后的 `MainWindow.Activate()` 仍要确认在 UI 线程——OnLaunched 的 `TryEnqueue` 回调本身就在 UI 线程，安全
4. **跨线程改绑定**：控制器事件仍经 DispatcherQueue 回 UI 线程，不变
5. **弹窗里跑长流程**：解锁流程仍在 `Task.Run`，Progress 仍用 `DispatcherProgress`，不变
6. **完成标记只在点「完成」时写**：关弹窗 / Esc 走 Exit、跳过都不写，与旧行为一致

---

## 6. 确认结果（2026-12-03 用户拍板）

| # | 问题 | 结论 | 影响 |
|---|------|------|------|
| 1 | 首次启动弹窗的 Esc / 关闭键 | **关弹窗 = 退出程序**（用户 2026-12-03 更正）；用 `Closing` + `args.Cancel` + `Application.Current.Exit()`，点「完成」与重看模式放行（§2.3） | 与独立窗口版「不可跳过」一致，不写 completed |
| 2 | 弹窗期间主窗口是否 Hide | **不 Hide**，弹窗盖在上面（§2.4） | App 接线去掉 `AppWindow.Hide()` |

按顺序实现：改名与类改造 → 两处入口改接线 → 冒烟断言更新 → 编译 + 冒烟自测 → 等用户指示提交。
