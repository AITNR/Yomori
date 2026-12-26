using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private enum SkyAction { None, Restore, Check, Login, Logout, List, Preview, Run, Test }
    private SkyAction _skyAction;
    private CodexWindow? _skyWindow;
    private CodexTarget? _skyListedTarget;
    private Action? _skyChange;
    private CodexProposal? _skyProposal;
    private int _skyWidth, _skyHeight;
    private CodexTarget? SkyTarget => SkySelectedChannel is { } channel ? VM.CodexTargetFor(channel.Id) : null;

    private void ConfirmSkyChange(string message, string accept, Action change)
    {
        _skyChange = change;
        SkyChangeText.Text = message;
        SkyConfirmChange.Content = accept;
        SkyChangeBox.Visibility = Visibility.Visible;
        UpdateSky();
    }

    private void HideSkyChange()
    {
        _skyChange = null;
        SkyChangeBox.Visibility = Visibility.Collapsed;
        if (_skyActive) UpdateSky();
    }

    private void RequestSkySwitch(string name, Action change)
    {
        if (_skyChange != null || _skyStopping) return;
        if (_skyAction == SkyAction.Run || SkySession.Preview != null)
            ConfirmSkyChange($"停止「{_skyWindow?.Target.Name} · {_skyWindow?.Exe}」并切换到「{name}」？新窗口需要重新预览。", "停止并切换", change);
        else if (SkyIdle) change();
    }

    private void SelectSkyWindow()
    {
        if (_skySync || !_skyActive || SkyWindows.SelectedItem is not CodexWindow next || ReferenceEquals(next, _skyWindow)) return;
        SkySync(() => SkyWindows.SelectedItem = _skyWindow);
        RequestSkySwitch(next.Label, () =>
        {
            if (_skyListedTarget != next.Target || SkyTarget != next.Target) { ClearSkyPreview(true); UpdateSky(); return; }
            ClearSkyPreview();
            if (_skyWindow != null) SkyTask.Text = SkyCurrentTemplate;
            _skyWindow = next;
            SkySync(() => SkyWindows.SelectedItem = next);
            UpdateSky();
        });
    }

    private void ResetSkyVisuals(bool clearList)
    {
        SkyTestEnabled.IsOn = false;
        SkyTestSteps.SelectedIndex = 0;
        _skyProposal = null;
        SkyMarker.Visibility = SkyImageArea.Visibility = Visibility.Collapsed;
        SkyImage.Source = null;
        SkyResult.Text = "";
        SkyFrameStatus.Visibility = Visibility.Collapsed;
        SkyFrameStatus.Text = "";
        if (!clearList) return;
        if (_skyActive && _skyWindow != null)
            SkySync(() => SkyTask.Text = SkyCurrentTemplate);
        _skyListedTarget = null;
        _skyWindow = null;
        SkySync(() => SkyWindows.ItemsSource = null);
    }

    private void ClearSkyPreview(bool clearList = false)
    {
        if (SkySession.Busy || SkySession.HeaderOwns) return;
        if (SkySession.Preview != null) StopSky("已停止本地采集，请重新预览。");
        ResetSkyVisuals(clearList);
    }

    private async void StopSky(string reason, Action? after = null)
    {
        if (!_skyActive || _skyStopping || SkySession.HeaderOwns) return;
        _skyStopping = true;
        int epoch = ++_skyEpoch;
        var stopping = SkySession.StopAsync();
        if (_skyAction is SkyAction.Restore or SkyAction.Login or SkyAction.Check or SkyAction.Logout)
        {
            var code = _skyNative && _skyAction == SkyAction.Check ? CodexIssue.QueryCancelled : CodexIssue.Cancelled;
            SkyAccount.Text = $"[SKY-{(int)code}] 操作已取消，请重新{SkyQueryLabel}。";
        }
        HideSkyChange();
        ResetSkyVisuals(clearList: false);
        SkySync(() => SkyContinuous.IsOn = false);
        await stopping;
        if (!_skyActive || epoch != _skyEpoch) return;
        _skyStopping = false;
        _skyAction = SkyAction.None;
        SkyResult.Text = SkySession.InputUncertain ? FreeRdpChannelInput.UncertainMessage : reason;
        if (!SkySession.Blocked && !SkySession.InputUncertain) after?.Invoke();
        UpdateSky();
    }

    private void WatchSkyTarget()
    {
        if (!_skyActive || _skyStopping || SkySession.Blocked || SkySession.Releasing) return;
        if (SkySession.HeaderOwns) { UpdateSky(); return; }
        if (_skyAction == SkyAction.Test && VM.IsSurfaceInputLocked(SkySelectedChannel?.Id))
        {
            StopSky("通道输入已锁定，本轮实测停止。");
            return;
        }
        var current = SkyTarget;
        if (SkySession.Revoked || (_skyListedTarget != null && _skyListedTarget != current))
        {
            bool involved = _skyAction is SkyAction.Preview or SkyAction.Run || SkySession.Preview != null;
            if (involved) StopSky("目标已变化或其他操作接管，请刷新窗口。", () => ResetStaleSkyList());
            else ResetStaleSkyList();
            return;
        }
        if (SkyIdle && SkySession.PreviewExpired)
        {
            StopSky("本地预览已过期，请刷新窗口并重新预览。");
            return;
        }
        if (SkyPreview.IsEnabled && _skyWindow?.ReferenceExpired == true) UpdateSky();
        if (SkyRefresh.IsEnabled != (SkyIdle && current != null && _skyChange == null)) UpdateSky();
    }

    private void ResetStaleSkyList()
    {
        ResetSkyVisuals(clearList: true);
        SkyResult.Text = "原窗口引用已失效，请刷新窗口后重新预览。";
        UpdateSky();
    }

    private void UpdateSky()
    {
        if (!_skyActive) return;
        bool idle = SkyIdle && _skyChange == null;
        bool canSwitch = idle || (_skyAction == SkyAction.Run && !_skyStopping && _skyChange == null);
        var target = SkyTarget;
        var selection = SkyEffectiveEngine?.ToString() ?? SkyEffectiveModel;
        SkyMode.IsEnabled = canSwitch;
        bool ready = target != null && target == _skyWindow?.Target;
        bool preview = !SkySession.HeaderOwns && ready && ReferenceEquals(_skyWindow, SkySession.Preview) && !SkySession.Revoked && !SkySession.PreviewExpired;
        bool hasTask = !string.IsNullOrWhiteSpace(SkyTask.Text);
        SkyLogin.IsEnabled = idle && _skyAccount == null;
        SkyLogout.IsEnabled = canSwitch && _skyAccount != null;
        SkyCheck.IsEnabled = idle && SkyModeValid;
        SkyContinuous.IsEnabled = idle && SkyModeValid && !_skyNative;
        SkyDefault.IsEnabled = idle && SkyHasCatalog;
        SkyProfiles.IsEnabled = canSwitch && SkyConfig.Profiles.Count > 0;
        SkyNew.IsEnabled = canSwitch;
        SkyDelete.IsEnabled = idle && _skyProfile != null;
        SkyName.IsEnabled = SkyChannel.IsEnabled = SkyExe.IsEnabled = idle;
        SkySave.IsEnabled = idle && SkyModeValid;
        SkyModel.IsEnabled = idle && (SkyHasCatalog || SkyOverride.Length > 0);
        SkyUseExe.IsEnabled = idle && ready;
        SkyRefresh.IsEnabled = idle && target != null;
        SkyWindows.IsEnabled = canSwitch && target != null && _skyListedTarget == target;
        SkyPreview.IsEnabled = idle && SkyModeValid && ready && !preview && _skyWindow?.ReferenceExpired == false;
        bool testWindow = !SkyLocalVideo && ready && _skyWindow!.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase);
        SkyTestArea.Visibility = testWindow ? Visibility.Visible : Visibility.Collapsed;
        SkyTestEnabled.IsEnabled = idle && preview && SkySession.CanTest;
        SkyTestSteps.IsEnabled = SkyTestEnabled.IsEnabled && SkyTestEnabled.IsOn;
        SkyTestStart.IsEnabled = SkyTestSteps.IsEnabled && SkyTestSteps.SelectedIndex is 0 or 1;
        SkyTask.IsEnabled = idle && !SkyTestEnabled.IsOn;
        SkyTemplate.IsEnabled = idle && SkyModeValid && hasTask;
        SkyForget.IsEnabled = idle && SkyModeValid && SkyCurrentTemplate.Length > 0;
        SkyStart.IsEnabled = idle && SkyModeValid && preview && SkySession.Continuous == SkyLocalVideo &&
            !SkyTestEnabled.IsOn && !SkySession.InputUncertain && _skyAccount?.Workspace != null && selection != null && hasTask;
        SkyReady.Text = !SkyModeValid ? "已保存的连接模式无效，请重新选择。" :
            SkySelectedChannel == null ? "先选择本机通道。未连接时也能编辑配置。" :
            target == null ? "请在多画面连接此本机显存直连通道，等待代理和画面就绪、任务结束，并关闭弹出窗口和输入验证模式。" :
            !preview && _skyWindow?.ReferenceExpired == true ? "窗口列表已过期，请刷新并重新选择窗口。" :
            $"{target.Name} · {target.User}　请选择实际游戏窗口，同名窗口请逐个预览。";
        SkyConsent.Text = _skyAccount == null ? "请先登录并刷新账号状态。" :
            !SkyHasCatalog ? $"请先{SkyQueryLabel}。" :
            _skyAccount.Workspace == null ? "[SKY-505] 未确认工作区，请重新查询。不能共享画面。" :
            selection == null ? (_skyNative ? "[SKY-541] 已保存的引擎不可用，请重新选择。" : "[SKY-202] 已保存的模型不可用，请重新选择。") :
            $"{MaskSkyAccount(_skyAccount)} · {selection} · " + (ready ? $"{target!.Name} / {_skyWindow!.Label}" : "尚未选窗");
        bool pending = !SkySession.HeaderOwns && (_skyAction != SkyAction.None || _skyStopping || SkySession.Preview != null);
        SkyLiveBar.Visibility = pending || _skyChange != null || SkySession.Blocked ? Visibility.Visible : Visibility.Collapsed;
        SkyStop.Visibility = pending && !SkySession.Blocked ? Visibility.Visible : Visibility.Collapsed;
        SkyStop.IsEnabled = !_skyStopping;
        var label = _skyWindow == null ? "" : $"{_skyWindow.Target.Name} · {_skyWindow.Label}";
        SkyLiveText.Text = SkySession.InputUncertain && !_skyStopping ? FreeRdpChannelInput.UncertainMessage :
            SkySession.Blocked ? "无法确认采集或收发资源已释放，已暂停 Skydive。请重启 Yomori。" :
            _skyStopping ? "正在停止，请稍候…" : _skyAction switch
            {
                SkyAction.Restore => "正在恢复登录状态…",
                SkyAction.Check => $"正在{SkyQueryLabel}，不共享画面…",
                SkyAction.Login => "等待 ChatGPT 登录…",
                SkyAction.Logout => "正在注销…",
                SkyAction.List => "正在读取窗口列表，不上传画面…",
                SkyAction.Preview => "正在读取本地画面 · " + label,
                SkyAction.Run => (_skyNative ? "本轮连续共享窗口视频 · " : "本轮按需共享窗口图片 · ") + label,
                SkyAction.Test => "自动键鼠实测 · " + label,
                _ => preview ? (SkySession.Continuous ? "仅本地连续采集 · " : "仅本地预览 · ") + label : "窗口配置"
            };
    }

    private async void BeginSky(SkyAction action)
    {
        if (!SkyIdle || _skyChange != null) return;
        if (!SkyModeValid && action is SkyAction.Check or SkyAction.Preview or SkyAction.Run) return;
        if (action is not (SkyAction.Run or SkyAction.Test) && SkySession.Preview != null)
        {
            StopSky("", () => BeginSky(action));
            return;
        }
        if (action is not (SkyAction.Run or SkyAction.Test)) ClearSkyPreview(clearList: action is SkyAction.List or SkyAction.Logout);
        if (SkySession.Blocked) { UpdateSky(); return; }
        int epoch = ++_skyEpoch;
        bool native = _skyNative;
        bool continuous = SkyLocalVideo;
        _skyAction = action;
        try
        {
            await SkySession.ExecuteAsync(async ct =>
            {
                UpdateSky();
                if (action is SkyAction.Restore or SkyAction.Check or SkyAction.Login or SkyAction.Logout)
                {
                    await ReadSkyAccountAsync(action, ct);
                    return;
                }
                var target = SkyTarget ?? throw new CodexFailure("通道未就绪，请检查显存直连和代理。");
                if (action == SkyAction.List)
                {
                    var windows = await Task.Run(() => WindowGpuCapture.ListAsync(target, ct), ct);
                    ct.ThrowIfCancellationRequested();
                    if (epoch != _skyEpoch || SkyTarget != target) throw new CodexFailure("通道已切换，请刷新窗口。");
                    _skyListedTarget = target;
                    string exe = SkyExe.Text.Trim();
                    SkySync(() =>
                    {
                        SkyWindows.ItemsSource = windows.OrderByDescending(w => string.Equals(w.Exe, exe, StringComparison.OrdinalIgnoreCase)).ToArray();
                        SkyWindows.SelectedIndex = -1;
                    });
                    SkyResult.Text = windows.Count == 0 ? "未发现可用窗口，请启动游戏后刷新。" : "请选定窗口并在本地预览。";
                    return;
                }
                var window = _skyWindow ?? throw new CodexFailure("请先选择窗口。");
                void Validate()
                {
                    ct.ThrowIfCancellationRequested();
                    if (!_skyActive || epoch != _skyEpoch || native != _skyNative || continuous != SkyLocalVideo || !ReferenceEquals(window, _skyWindow) || target != window.Target ||
                        !target.Current || SkyTarget != target || SkySession.Revoked) throw new CodexFailure("窗口或通道已变化，请重新选窗。");
                }
                Validate();
                if (action == SkyAction.Preview)
                {
                    await SkySession.PreviewAsync(window, Validate, ShowSkyFrameAsync, ct,
                        continuous ? Math.Clamp(VM.Config.McpWindowVideoFps, 1, 60) : 0);
                    Validate();
                    SkyResult.Text = SkySession.TestHint ?? (continuous
                        ? "正在本地连续采集。此处只显示取样图片，尚未上传。请确认窗口与任务。"
                        : "本地预览，尚未共享。请确认目标、账号和任务。");
                    return;
                }
                if (action == SkyAction.Test)
                {
                    void CheckInput()
                    {
                        Validate();
                        if (!SkyTestEnabled.IsOn || VM.IsSurfaceInputLocked(target.Channel)) throw SkyReceipt.Invalid();
                    }
                    CheckInput();
                    if (SkyTestSteps.SelectedIndex is not (0 or 1)) throw SkyReceipt.Invalid();
                    await SkySession.TestAsync(window, SkyTestSteps.SelectedIndex == 0, CheckInput, ShowSkyFrameAsync,
                        text => { if (_skyActive && epoch == _skyEpoch) SkyResult.Text = text; }, ct);
                    return;
                }
                if (action != SkyAction.Run || SkyTestEnabled.IsOn || SkySession.InputUncertain) throw new CodexFailure("请先结束并核实本地实测。");
                var engine = SkyEffectiveEngine;
                var model = SkyEffectiveModel;
                if (_skyAccount == null || (native ? engine == null : model == null))
                    throw new CodexFailure($"请先{SkyQueryLabel}。", native ? CodexIssue.EngineChanged : CodexIssue.ModelUnavailable);
                if (continuous != SkySession.Continuous) throw new CodexFailure("取帧方式变化，请重新预览。");
                void Submitted(int count)
                {
                    Validate();
                    SkyFrameStatus.Visibility = Visibility.Visible;
                    SkyFrameStatus.Text = $"本轮已提交 {count} 张窗口图片 · 未执行键鼠";
                }
                if (!native) Submitted(0);
                SkyResult.Text = native ? "正在核对账号、引擎和窗口…" : "正在核对账号、模型和窗口…";
                var proposal = await SkySession.RunAsync(window, _skyAccount, engine, model, SkyTask.Text.Trim(), Validate,
                    ShowSkyFrameAsync, message => SkyResult.Text = message, ct, Submitted);
                Validate();
                _skyProposal = proposal;
                PositionSkyMarker();
            }, retainPreview: action == SkyAction.Preview);
        }
        catch (Exception ex)
        {
            if (!_skyActive || epoch != _skyEpoch) return;
            var issue = ex switch
            {
                CodexFailure { Issue: CodexIssue reason } => reason,
                OperationCanceledException when SkySession.Revoked => CodexIssue.Cancelled,
                OperationCanceledException or TimeoutException => CodexIssue.Timeout,
                _ when action == SkyAction.Logout => CodexIssue.Logout,
                _ when action is SkyAction.Restore or SkyAction.Login or SkyAction.Check =>
                    _skyAccount == null ? CodexIssue.Account : CodexIssue.Catalog,
                _ when action == SkyAction.Test => CodexIssue.LocalTest,
                _ when action == SkyAction.Run && ex is not CodexFailure => CodexIssue.Protocol,
                _ => CodexIssue.Target
            };
            FailureLog.Write("codex.settings-operation", code: (int)issue, level: FailureLog.Level.Warning);
            if (ex is CodexFailure failure) failure.LogAssignmentShape();
            ResetSkyVisuals(clearList: false);
            if (continuous) SkySync(() => SkyContinuous.IsOn = false);
            var error = $"[SKY-{(int)issue}] " + (ex switch
            {
                CodexFailure known => known.Message,
                OperationCanceledException => "操作超时、连接中断或其他操作接管，已停止。",
                _ => "操作未完成，请核对 Codex、通道和显存直连状态。"
            });
            bool resetAccount = issue is CodexIssue.AccountChanged or CodexIssue.Isolation or CodexIssue.Identity or CodexIssue.Unauthorized or CodexIssue.Workspace;
            if (resetAccount || issue is CodexIssue.ModelUnavailable or CodexIssue.Interrupted ||
                (native && action == SkyAction.Run && (int)issue >= 500))
            {
                if (resetAccount)
                {
                    _skyAccount = null;
                    SkyTask.Text = "";
                }
                ClearSkyCatalog(SkyOverride);
                SkyAccount.Text = error;
            }
            else if (action is SkyAction.Restore or SkyAction.Login or SkyAction.Check or SkyAction.Logout)
                SkyAccount.Text = (action == SkyAction.Logout ? "未能确认注销。" : _skyAccount == null ? "账号状态待核实。" :
                    native ? "引擎查询失败。" : "模型列表读取失败。") + error;
            if (action is SkyAction.Run or SkyAction.List or SkyAction.Preview or SkyAction.Test)
                SkyResult.Text = SkySession.InputUncertain ? FreeRdpChannelInput.UncertainMessage : error;
        }
        finally
        {
            if (_skyActive && epoch == _skyEpoch)
            {
                _skyAction = SkyAction.None;
                if (action == SkyAction.Run) SkySync(() => SkyContinuous.IsOn = false);
                if (action == SkyAction.Test) { SkyTestEnabled.IsOn = false; SkyTestSteps.SelectedIndex = 0; }
                UpdateSky();
            }
        }
    }

    private async Task ShowSkyFrameAsync(CodexFrame frame, CancellationToken ct)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(Convert.FromBase64String(frame.Png));
            await writer.StoreAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        ct.ThrowIfCancellationRequested();
        if (!_skyActive || SkySession.Revoked || SkyTarget != _skyWindow?.Target) throw new CodexFailure("窗口已变化，请重新预览。");
        _skyWidth = frame.Width;
        _skyHeight = frame.Height;
        SkyImage.Source = bitmap;
        SkyImageArea.Visibility = Visibility.Visible;
    }

    private void PositionSkyMarker()
    {
        if (_skyProposal is not { X: int x, Y: int y } || _skyWidth == 0 || _skyHeight == 0) return;
        double w = SkyImageArea.ActualWidth, h = SkyImageArea.ActualHeight;
        double scale = Math.Min(w / _skyWidth, h / _skyHeight);
        Canvas.SetLeft(SkyMarker, (w - _skyWidth * scale) / 2 + (x + .5) * scale - SkyMarker.Width / 2);
        Canvas.SetTop(SkyMarker, (h - _skyHeight * scale) / 2 + (y + .5) * scale - SkyMarker.Height / 2);
        SkyMarker.Visibility = Visibility.Visible;
    }
}
