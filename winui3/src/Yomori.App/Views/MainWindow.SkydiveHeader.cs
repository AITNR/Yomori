using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Yomori.Models;
using Yomori.Services;

namespace Yomori;

public sealed partial class MainWindow
{
    private bool _headerDrive, _driveBusy, _driveStopping;
    private int _driveGeneration, _pickerGeneration;
    private CodexWindow? _driveTarget, _selection;
    private SkydiveConfig? _driveConfig;
    private bool _explicitTarget, _selectingWindow;
    private string? _driveResult;
    private string _driveText = "";
    private SkyRunControl? _driveControl;
    private bool _composingDrive;
    private int _compositionVersion, _draftVersion, _sentVersion;
    private string? _driveSendId;
    private long _sentNoticeUntil, _notSentUntil;
    private string? _driveHint;
    private InputPolicy DrivePolicy => _external != null ? new(_externalStrategy) :
        _driveConfig?.DriveProfile is { } profile && profile.ChannelId == _driveTarget?.Target.Channel &&
        string.Equals(profile.ProcessExe, _driveTarget?.Exe, StringComparison.OrdinalIgnoreCase)
            ? new(profile.Strategy, profile.Horizontal, profile.Vertical, profile.Invert) : new("auto");
    private bool CanSendDrive => _headerDrive && !_driveStopping && !_composingDrive && !DriveConflict &&
        _driveControl is { LocalConsole: true, Connected: true, WaitingForFrame: false, Paused: false, Sending: false, ClosingRound: false } &&
        _external == null && !DriveSession.Revoked && !string.IsNullOrWhiteSpace(DriveCommand.Text);

    private void SendDriveText()
    {
        if (!CanSendDrive || _driveControl is not { } control || _driveTarget is not { } target || !DriveCurrent(target)) return;
        if (!control.SubmitLocal(DriveCommand.Text.Trim())) DriveMessage("未发送，请检查文字长度和连接状态。");
        DriveCommand.Focus(FocusState.Programmatic);
        RefreshDriveHeader();
    }

    private readonly DispatcherTimer _driveWatch = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private CodexSessionCoordinator DriveSession => VM.CodexSessions;
    private bool PersistentHeader => _headerDrive && _external == null && DriveSession.HeaderOwns &&
        _driveTarget?.Controlled == true && HeaderDriveGroup.Visibility == Visibility.Visible &&
        DriveStop.Visibility == Visibility.Visible && DriveStop.IsEnabled;
    private bool OtherWork => _headerStarting || _legacyPageStarting || _stopPending || VM.IsRunning || VM.CanStop;
    private bool LocalSharing => DriveSession.HeaderOwns && _external == null && _driveTarget?.Controlled == true;
    private bool DriveConflict => _exiting || (_scriptSettingsTransitionActive && !PersistentHeader) ||
        ((_external != null || _driveTarget is { Controlled: false }) && OtherWork);

    private bool _exitDriveAfterStop;
    internal void RevokeSkydive()
    {
        ++_pickerGeneration;
        ++_skyAccessEpoch;
        _skyChoices.Clear();
        _skyHistory.Clear();
        _skyRetention.Stop();
        if (_headerDrive || DriveSession.HeaderOwns || _external != null)
        {
            _exitDriveAfterStop = true;
            CancelHeaderDrive("已关闭 Skydive。");
        }
        else _ = DriveSession.StopAsync();
    }

    internal void RefreshSkydiveAccess()
    {
        ++_channelFlyoutGeneration;
        if (CurrentChannelFlyout.IsOpen) CurrentChannelFlyout.Hide();
        UpdateCurrentChannelButton();
        SyncHeaderRunVisibility();
        UpdateTrayState();
    }

    private void AddSkydiveChoice()
    {
        if (!VM.Config.Skydive.Enabled) return;
        var page = ContentFrame.Content;
        var generation = _channelFlyoutGeneration;
        var item = new Button
        {
            Content = (_headerDrive ? "✓　" : "　　") + "Skydive",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            IsEnabled = !DriveConflict && !_driveStopping
        };
        AutomationProperties.SetName(item, _headerDrive ? "Skydive，已选择" : "Skydive");
        item.Click += (_, _) =>
        {
            CurrentChannelFlyout.Hide();
            if (!VM.Config.Skydive.Enabled || _headerDrive || DriveConflict || _driveStopping || generation != _channelFlyoutGeneration ||
                !ReferenceEquals(page, ContentFrame.Content) || page is not FrameworkElement { IsLoaded: true }) return;
            SetDriveHeader(true);
            SyncHeaderRunVisibility();
        };
        CurrentChannelFlyoutPanel.Children.Add(item);

    }

    private void SetDriveHeader(bool enabled)
    {
        if (_headerDrive == enabled || enabled && !VM.Config.Skydive.Enabled) return;
        _headerDrive = enabled;
        if (enabled)
        {
            _driveWatch.Start();
            _explicitTarget = false;
            _nextDefaultCheck = 0;
            _selection = null;
            DriveCommand.Text = "";
            SelectDefault();
        }
        else
        {
            _driveWatch.Stop();
            CancelHeaderDrive("已退出 Skydive。");
            if (_explicitTarget) _ = ForgetSelectionAsync(_selection);
            _selection = null;
            _driveResult = null;
            DriveCommand.Text = "";
        }
        UpdateCurrentChannelButton();
        UpdateHeaderSpace();
        RefreshDriveHeader();
    }

    private CodexWindow? Chosen => _externalChoice?.Window ?? _selection;
    private bool _checkingDefault;
    private long _nextDefaultCheck;
    private async void SelectDefault()
    {
        int generation = _driveGeneration;
        bool Eligible() => VM.Config.Skydive.Enabled && generation == _driveGeneration && _headerDrive && _external == null && !_driveBusy &&
            !_driveStopping && !_explicitTarget && !DriveConflict && !DriveTargetFlyout.IsOpen;
        if (_checkingDefault || !Eligible()) return;
        if (!VM.Config.Skydive.ControlEnabled) { _selection = null; return; }
        if (_selection != null && VM.CodexTargetFor(_selection.Target.Channel) != _selection.Target) _selection = null;
        if (Environment.TickCount64 < _nextDefaultCheck) return;
        _checkingDefault = true;
        try
        {
            foreach (var c in VM.Config.Rdp.Channels.Where(c => c != null).OrderByDescending(c =>
                string.Equals(c.Id, VM.Config.Window.SurfaceMainChannel, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                if (VM.CodexTargetFor(c.Id) is not { } t) continue;
                bool available = false;
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    available = await Task.Run(() => WindowGpuCapture.MonitorAvailableAsync(t, timeout.Token), timeout.Token);
                }
                catch (Exception ex)
                {
                    FailureLog.Write("sky.monitor-unavailable", code: ex.HResult, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                }
                if (!Eligible() || !VM.Config.Skydive.ControlEnabled) return;
                if (!available || VM.CodexTargetFor(c.Id) != t) continue;
                if (_selection?.Target != t) _selection = CodexWindow.Desktop(t);
                return;
            }
            _selection = null;
        }
        finally
        {
            _checkingDefault = false;
            if (Eligible()) { _nextDefaultCheck = Environment.TickCount64 + 4000; RefreshDriveHeader(); }
        }
    }

    private void InitializeDriveHeader()
    {
        _skyRetention.Tick += (_, _) => ExpireAgentData();
        DriveCommand.TextChanged += (_, _) =>
        {
            ++_draftVersion;
            if (!_headerDrive) return;
            RefreshDriveHeader();
        };
        DriveCommand.TextCompositionStarted += (_, _) => { ++_compositionVersion; _composingDrive = true; DriveSend.IsEnabled = false; };
        DriveCommand.TextCompositionEnded += (_, _) =>
        {
            int version = _compositionVersion;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (version != _compositionVersion) return;
                _composingDrive = false;
                RefreshDriveHeader();
            });
        };
        DriveCommand.KeyDown += (_, e) =>
        {
            if (e.Handled || e.Key != Windows.System.VirtualKey.Enter || _composingDrive) return;
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) SendDriveText();
        };
        DriveSend.Click += (_, _) => SendDriveText();
        DriveMic.Click += (_, _) =>
        {
            if (_external != null || _driveStopping || DriveConflict) return;
            if (_driveControl is { Connected: true, VoiceAllowed: true } control)
            {
                if (control.Voice.Enabled || control.PreparingMic ||
                    _driveTarget is { } target && DriveCurrent(target) && !DriveSession.Revoked)
                    control.ToggleMic(Environment.TickCount64);
            }
            else
            {
                _driveHint = _driveControl == null ? "请先开启" : "请选麦克风";
                DriveMessage(_driveControl == null ? "开启后点麦克风说话。" : "请在设置 → Skydive 选择录音输入，未开麦。文字不受影响。");
            }
            RefreshDriveHeader();
        };
        DriveTargetFlyout.Opened += async (_, _) => await ListDriveWindowsAsync();
        DriveTargetFlyout.Closed += (_, _) => ++_pickerGeneration;
        DriveStart.Click += async (_, _) =>
        {
            if (_driveControl is { } control)
            {
                if (_driveTarget?.Monitor == true && _external == null && control.Connected)
                {
                    CancelHeaderDrive("整屏控制已暂停并撤销，重新开始时不会重放原指令。");
                    return;
                }
                if (control.CanResume) { _pausedLocally = false; control.Resume(); }
                else if (control.Connected) { _pausedLocally = true; control.Pause(); }
                RefreshDriveHeader();
                return;
            }
            if (_driveBusy || _driveStopping || DriveConflict || _composingDrive) return;
            if (Chosen is not { } selected) { _driveHint = "无可用通道"; RefreshDriveHeader(); return; }
            await StartDriveAsync(selected);
        };
        DriveStop.Click += (_, _) => CancelHeaderDrive("已请求停止，不会重放未确认操作。");
        _driveWatch.Tick += (_, _) =>
        {
            if (!_headerDrive || _driveStopping || DriveSession.Releasing) return;
            if (_external != null && (!ExternalCurrent || DriveConflict))
            {
                CancelHeaderDrive("外部请求已过期、调用方失联或授权已撤销。", SkyStopReason.External);
                return;
            }
            if (DriveSession.HeaderOwns && (DriveConflict || DriveSession.Revoked ||
                (!_driveBusy && DriveSession.PreviewExpired) || (_driveTarget is { } w && !DriveCurrent(w))))
            {
                CancelHeaderDrive("窗口、配置、输入锁或连接状态变化，请重新选择目标。", DriveInvalidReason());
                return;
            }
            SelectDefault();
            RefreshDriveHeader();
        };
    }

    private void DriveMessage(string text)
    {
        _driveText = text;
        if (_headerDrive) RefreshDriveHeader();
    }

    private async Task<SkyAudioInput?> DriveDeviceAsync(SkydiveConfig config)
    {
        if (_external != null || !config.VoiceEnabled) return null;
        try
        {
            var devices = await SkydiveMicrophone.ListAsync();
            var selected = SkyAudioInput.Select(devices, config.MicrophoneId);
            if (selected == null) FailureLog.Write("sky.mic-selection", code: devices.Length == 0 ? 1 :
                devices.Count(d => d.Id == config.MicrophoneId) > 1 ? 2 : 3, level: FailureLog.Level.Info, localOnly: true);
            return selected;
        }
        catch (Exception error)
        {
            FailureLog.Write("sky.mic-enumeration", code: error.HResult, level: FailureLog.Level.Warning, localOnly: true);
            return null;
        }
    }

    private void ResetDriveSelection()
    {
        _driveHint = null;
        _driveTarget = null;
        _driveConfig = null;
        ++_pickerGeneration;
        DriveChoices.Children.Clear();
    }

    private SkyStopReason DriveInvalidReason() => _driveTarget is not { } w ? SkyStopReason.Target :
        VM.AllInputLocked(w.Target.Channel) ? SkyStopReason.TotalLock :
        !w.Controlled && VM.IsSurfaceInputLocked(w.Target.Channel) ? SkyStopReason.ProbeLock :
        !ReferenceEquals(_driveConfig, VM.Config.Skydive) || w.Controlled && !VM.Config.Skydive.ControlEnabled ? SkyStopReason.Configuration :
        !w.Target.Current ? SkyStopReason.Connection : SkyStopReason.Target;

    private bool DriveCurrent(CodexWindow window) => VM.Config.Skydive.Enabled && _headerDrive && ExternalCurrent && !DriveConflict && ReferenceEquals(_driveTarget, window) &&
        ReferenceEquals(_driveConfig, VM.Config.Skydive) && !SkyStopTrace.Blocked(window.Controlled,
            VM.IsSurfaceInputLocked(window.Target.Channel), VM.AllInputLocked(window.Target.Channel)) &&
        (!window.Controlled || VM.Config.Skydive.ControlEnabled) &&
        window.Target.Current && VM.CodexTargetFor(window.Target.Channel) == window.Target;

    private void RefreshDriveHeader()
    {
        if (!_headerDrive) return;
        bool waiting = _driveBusy || _driveStopping;
        var target = _driveTarget ?? Chosen;
        var control = _driveControl;
        bool running = control != null;
        bool paused = control?.Paused == true;
        bool live = control?.Connected == true;
        bool recording = live && control!.Voice.Enabled;
        UpdateTrayState();
        DriveTargetLabel.Text = target?.Target.Name ?? "选目标";
        DriveScopeLabel.Text = target == null ? "" : target.Scope == SkyScope.SessionDesktop ? "· 整屏" : "· 窗口";
        string scope = target == null ? "无就绪的本机副会话，请检查连接和普通目标设置。" :
            target.Monitor && _external == null ? $"{target.Target.Name} · 整屏 · 开始即共享并允许操作桌面和切换应用" :
            $"{target.Target.Name} · {target.Label} · 开始即共享画面并允许受限控制";
        if (_external != null) scope = "外部 Agent · " + scope + " · 确认开始前请核对指令。";
        ToolTipService.SetToolTip(DriveTargetButton, scope);
        AutomationProperties.SetName(DriveTargetButton, scope);
        DriveTargetButton.IsEnabled = !waiting && _external == null;
        DriveTargetButton.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        DriveStop.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        DriveStop.IsEnabled = !_driveStopping;
        DriveCommand.Visibility = Visibility.Visible;
        DriveCommand.IsReadOnly = _external != null || running && !control!.LocalConsole;
        ToolTipService.SetToolTip(DriveCommand, _external == null ? null : "外部 Agent · " + target?.Label + " · " + _externalText);
        DriveSend.Visibility = _external == null && (!running || control!.LocalConsole) ? Visibility.Visible : Visibility.Collapsed;
        DriveSend.IsEnabled = CanSendDrive;
        if (!waiting && !DriveSession.InputUncertain && _driveResult?.Contains(FreeRdpChannelInput.UncertainMessage, StringComparison.Ordinal) == true)
        {
            _driveHint = _driveResult = null;
            _driveText = "已核实原副会话注销，请重新选择目标。";
        }
        if (!waiting && DriveSession.Blocked)
        {
            _driveHint = "请重启 Yomori";
            _driveResult = "上一次采集或收发器清理未确认，请重启 Yomori。" +
                (DriveSession.InputUncertain ? FreeRdpChannelInput.UncertainMessage : "");
        }
        bool error = _driveResult?.StartsWith("[SKY-", StringComparison.Ordinal) == true;
        DriveProgress.Visibility = waiting || error || _driveHint != null || _external != null || target == null || Environment.TickCount64 < _notSentUntil ? Visibility.Visible : Visibility.Collapsed;
        DriveProgress.Text = _driveStopping ? "停止中" : LocalSharing && !_skyHotkeyReady ? "后台 F8 不可用" : paused ? "已暂停" : control?.WaitingForFrame == true ? (control.WaitingAfterRelease ? "已释放·等新帧" : "等待新帧") : control?.PreparingMic == true ? "开麦核验中" : recording ? control!.Voice.Status :
            control?.ClosingRound == true ? "收尾中" : live && control!.HasInstruction ? "等待视频" : live && control!.Sending ? "发送中" :
            Environment.TickCount64 < _notSentUntil ? "未发送" : live && Environment.TickCount64 < _sentNoticeUntil ? "已发送" :
            live && control!.CurrentMicNotice is { } micNotice ? micNotice :
            live ? control!.LiveHint is { } hint ? (hint.StartsWith("AI · ", StringComparison.Ordinal) ? "共享 · AI 提示" : "共享 · 受限") : control.Progress ?? (control.StaticSharing ? "静态共享" : _driveHint ?? (target?.Monitor == true ? "整屏共享" : "共享中")) : running ? "连接中" : waiting ? "核验中" :
            _external != null ? "Agent 请求" : _driveHint ?? (error ? _driveResult!.Split(']')[0].TrimStart('[') : "未就绪");
        ToolTipService.SetToolTip(DriveProgress, LocalSharing && !_skyHotkeyReady ? "后台 F8 不可用，请使用托盘或顶栏停止 Skydive。" : control?.WaitingForFrame == true ? (control.WaitingAfterRelease ? "输入已释放，等待原来源的新画面，不会重复操作。" : "等待画面更新，暂停操作；已开启的麦克风继续发送。") : control?.LiveHint is { } note ? note : recording ? $"开麦 · 音量 {control!.Voice.Level}% · {_driveText}" : _driveResult ?? _driveText);
        DriveCommand.PlaceholderText = paused ? "暂停中，草稿保留" : live ? "输入问题或指令，回车发送" :
            waiting ? "正在连接，可编辑草稿" : target == null ? "请连接副会话" : "开始即共享并控制";
        DriveMic.IsEnabled = _external == null && live && control!.VoiceAllowed &&
            !paused;
        DriveMicIcon.Glyph = recording ? "\uE720" : "\uEC54";
        DriveMicIcon.Foreground = new SolidColorBrush(recording ? Microsoft.UI.Colors.OrangeRed : Microsoft.UI.Colors.Gray);
        string mic = control?.PreparingMic == true ? "取消开麦" : recording ? "关闭麦克风，已接受的任务仍可继续；停止请按 F8" :
            !VM.Config.Skydive.VoiceEnabled ? "请在设置 → Skydive 启用麦克风" : !live ? "开始共享后可开麦" :
            !control!.VoiceAllowed ? "录音设备不可用，请在设置中重新选择" : "持续发送麦克风音频，切到后台或等待画面时仍会发送。再点关闭。";
        AutomationProperties.SetName(DriveMic, mic);
        ToolTipService.SetToolTip(DriveMic, mic);
        DrivePlayIcon.Glyph = running && !paused ? "\uE769" : "\uE768";
        string play = paused ? "继续 Skydive，保持静音" : running ? target?.Monitor == true && _external == null ? "暂停并撤销整屏控制，再次开始需重新授权" : "暂停 Skydive" : scope;
        AutomationProperties.SetName(DriveStart, play);
        ToolTipService.SetToolTip(DriveStart, play);
        DriveStart.IsEnabled = !_driveStopping && !DriveConflict &&
            (running ? live || control!.CanResume : !waiting && !DriveSession.Blocked && target != null && !DriveSession.Busy);
    }

    private async void CancelHeaderDrive(string reason, SkyStopReason cause = SkyStopReason.User)
    {
        if (_driveStopping || (!_headerDrive && !DriveSession.HeaderOwns && _external == null)) return;
        _external?.Update("stopping");
        ++_driveGeneration;
        _driveControl?.Disconnect();
        _driveControl = null;
        _driveStopping = true;
        UpdateTrayState();
        if (DriveTargetFlyout.IsOpen) DriveTargetFlyout.Hide();
        if (DriveSession.HeaderOwns)
        {
            DriveMessage("正在停止并核对输入…");
            RefreshDriveHeader();
            await DriveSession.StopAsync(cause);
            reason = DriveSession.StopTrace.Message ?? reason;
            DriveSession.HeaderOwns = false;
        }
        FinishExternal(_externalStop);
        _driveResult = _headerDrive ? DriveSession.InputUncertain ? FreeRdpChannelInput.UncertainMessage : reason : null;
        ResetDriveSelection();
        _driveStopping = _driveBusy = false;
        UpdateTrayState();
        if (_exitDriveAfterStop)
        {
            _exitDriveAfterStop = false;
            SetDriveHeader(false);
            SyncHeaderRunVisibility();
        }
        if (!_exiting)
        {
            if (_headerDrive) RefreshDriveHeader();
            else StartButton.IsEnabled = VM.CanStart && !LegacyStartBlocked;
        }
    }

    private static string? DriveRestriction(CodexWindow w, SkydiveProfile? profile, bool locked)
    {
        if (w.Controlled && !w.Foreground) return "请先将目标切到副会话前台";
        if (!w.Controlled && !w.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase)) return "请在设置中允许普通目标";
        if (SkyStopTrace.Blocked(w.Controlled, locked, false)) return "专用探针要求解除人工输入锁";
        return null;
    }

    private static IEnumerable<CodexWindow> DriveTargets(List<CodexWindow> rows, bool enabled)
    {
        foreach (var row in rows.OrderByDescending(w => w.Foreground))
        {
            if (!enabled || row.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase)) { yield return row; continue; }
            yield return row with { Scope = SkyScope.Window };
            if (row.Foreground) yield return row with { Scope = SkyScope.SessionDesktop, Label = $"整屏 · 仅控制 {row.Exe}" };
        }
    }

    private static async Task ForgetSelectionAsync(CodexWindow? old)
    {
        if (old?.Scope != SkyScope.Window || !old.Target.Current) return;
        try { await WindowGpuCapture.SelectLocalAsync(old, clear: true); }
        catch (Exception error) { FailureLog.Write("sky.selection-clear", code: error.HResult, localOnly: true); }
    }
    private async Task ListDriveWindowsAsync()
    {
        if (!VM.Config.Skydive.Enabled || _driveBusy || _driveStopping || _external != null) return;
        int generation = ++_pickerGeneration;
        DriveChoices.Children.Clear();
        bool Current() => generation == _pickerGeneration && _headerDrive && DriveTargetFlyout.IsOpen && !_driveBusy && _external == null;
        void Add(CodexWindow row)
        {
            string? reason = DriveRestriction(row, null, VM.IsSurfaceInputLocked(row.Target.Channel));
            var item = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                IsEnabled = reason == null, Content = new TextBlock { Text = row.Target.Name + " · " + row.Label, TextWrapping = TextWrapping.Wrap } };
            if (reason != null) ToolTipService.SetToolTip(item, reason);
            item.Click += async (_, _) =>
            {
                if (!Current() || VM.CodexTargetFor(row.Target.Channel) != row.Target) return;
                if (_selectingWindow) return;
                _selectingWindow = true;
                CodexWindow selected;
                try { selected = await WindowGpuCapture.SelectLocalAsync(row); }
                catch (Exception error)
                {
                    FailureLog.Write("sky.selection", code: error.HResult, localOnly: true);
                    if (Current()) DriveMessage("窗口已变化或代理不支持当前选窗，请更新代理并重新选择。");
                    return;
                }
                finally { _selectingWindow = false; }
                if (!Current() || VM.CodexTargetFor(row.Target.Channel) != row.Target)
                {
                    _ = ForgetSelectionAsync(selected);
                    return;
                }
                if (_explicitTarget) _ = ForgetSelectionAsync(_selection);
                _selection = selected;
                _explicitTarget = true;
                _driveHint = _driveResult = null;
                DriveTargetFlyout.Hide();
                RefreshDriveHeader();
            };
            DriveChoices.Children.Add(item);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var channel in VM.Config.Rdp.Channels.ToArray())
        {
            if (!Current()) return;
            if (channel == null || VM.CodexTargetFor(channel.Id) is not { } target) continue;
            bool enabled = VM.Config.Skydive.ControlEnabled;
            try
            {
                if (enabled && await Task.Run(() => WindowGpuCapture.MonitorAvailableAsync(target, timeout.Token), timeout.Token))
                {
                    if (!Current()) return;
                    Add(CodexWindow.Desktop(target));
                }
                var rows = await Task.Run(() => WindowGpuCapture.ListAsync(target, timeout.Token), timeout.Token);
                if (!Current()) return;
                foreach (var row in DriveTargets(rows, enabled).Where(w => w.Scope != SkyScope.SessionDesktop)) Add(row);
            }
            catch (Exception ex)
            {
                FailureLog.Write("sky.window-list", code: ex.HResult, level: FailureLog.Level.Warning, localOnly: true);
                if (timeout.IsCancellationRequested) break;
            }
        }
        if (Current() && DriveChoices.Children.Count == 0) DriveChoices.Children.Add(new TextBlock { Text = "无可用目标" });
    }

    private async Task StartDriveAsync(CodexWindow window)
    {
        if (!VM.Config.Skydive.Enabled || _selectingWindow || !_headerDrive || _driveBusy || _driveStopping || DriveConflict || DriveSession.Busy || DriveSession.Blocked ||
            !ReferenceEquals(window, Chosen)) return;
        var external = _external;
        var config = VM.Config.Skydive;
        bool console = external == null && window.Controlled;
        string instruction = DriveCommand.Text.Trim();
        if (external != null && (!ExternalCurrent || DriveCommand.Text != _externalText)) { CancelHeaderDrive("外部授权已变化。", SkyStopReason.External); return; }
        if (VM.CodexTargetFor(window.Target.Channel) != window.Target || window.Controlled && !config.ControlEnabled ||
            !console && !window.Monitor && window.ReferenceExpired)
        {
            _driveHint = "请重选目标";
            DriveMessage("目标已变化或引用过期，请重新选择。未切换其他通道。");
            return;
        }
        if (!console && OtherWork) return;
        if (console && !EnsureTray())
        {
            _driveHint = "托盘不可用";
            DriveMessage("无法创建后台停止入口，未开始共享。");
            return;
        }
        if (!DriveSession.RefreshRecovery())
        {
            _driveHint = "需核对上次输入";
            _driveResult = FreeRdpChannelInput.UncertainMessage;
            DriveMessage(_driveResult);
            FinishExternal("failed");
            return;
        }
        int generation = ++_driveGeneration;
        int initialDraft = _draftVersion;
        var page = ContentFrame.Content;
        _driveBusy = DriveSession.HeaderOwns = true;
        _driveTarget = window;
        _driveConfig = config;
        _driveHint = _driveResult = null;
        DriveTargetFlyout.Hide();
        bool succeeded = false;
        bool Current() => generation == _driveGeneration && _headerDrive && !_driveStopping && !_exiting &&
            (ReferenceEquals(ContentFrame.Content, page) || console && PersistentHeader);
        void Validate()
        {
            if (!Current() || !DriveCurrent(window) || !DriveSession.HeaderOwns || !ReferenceEquals(external, _external))
            {
                DriveSession.StopTrace.Mark(DriveInvalidReason());
                throw new CodexFailure("窗口、配置或原连接已变化，已停止共享。", CodexIssue.Target);
            }
        }
        void Report(string message) { if (Current()) DriveMessage(message); }
        Task Show(CodexFrame frame, CancellationToken token) { token.ThrowIfCancellationRequested(); Validate(); return Task.CompletedTask; }
        try
        {
            DriveMessage("正在检查本轮目标与登录…");
            if (console && !_skyHotkeyReady)
                VM.Notifications.Add("Skydive", "后台 F8 不可用，请使用托盘菜单或顶栏停止 Skydive。", AppNotificationKinds.Info);
            await DriveSession.ExecuteAsync(async ct =>
            {
                Validate();
                if (DriveRestriction(window, null, VM.IsSurfaceInputLocked(window.Target.Channel)) is string reason) throw new CodexFailure(reason, CodexIssue.Target);
                SkydiveEngine.Validate(config.RealtimeModel, config.ReasoningEffort);
                CodexAccount owner;
                using (var client = await CodexAppServerClient.StartAsync(ct))
                {
                    owner = await client.AccountAsync(ct) ?? throw new CodexFailure("请先在设置 → Skydive 登录。", CodexIssue.Account);
                    owner.RequireWorkspace();
                }
                Validate();
                var selected = await DriveDeviceAsync(config);
                Validate();
                await DriveSession.PreviewAsync(window, Validate, Show, ct, desktopControl: console && window.Monitor, localConsole: console);
                Validate();
                if (!DriveSession.CanDrive) throw new CodexFailure(DriveSession.InputUncertain ? FreeRdpChannelInput.UncertainMessage :
                    "请确认目标在前台且使用同构建代理。", CodexIssue.Target);
                var control = _driveControl = new SkyRunControl(selected?.Id) { LineInput = selected?.Line == true, LocalConsole = console };
                if (console)
                {
                    _driveSendId = null;
                    _sentNoticeUntil = 0;
                    control.QueuedDraftCurrent = () => Current() && ReferenceEquals(control, _driveControl) &&
                        _sentVersion == _draftVersion && !_composingDrive;
                    control.InitialDraftCurrent = () => Current() && ReferenceEquals(control, _driveControl) &&
                        initialDraft == _draftVersion && !_composingDrive && DriveCommand.Text.Trim() == instruction;
                    control.InstructionStatus = (id, state) =>
                    {
                        if (!Current() || !ReferenceEquals(_driveControl, control)) return;
                        if (state == "queued") { _driveSendId = id; _sentVersion = _draftVersion; _notSentUntil = 0; }
                        if (_driveSendId != id) return;
                        if (state == "sent")
                        {
                            if (_draftVersion == _sentVersion && !_composingDrive) DriveCommand.Text = "";
                            _sentNoticeUntil = Environment.TickCount64 + 1800;
                            DriveMessage("已写入实时通道，等待服务处理。");
                        }
                        if (state is "discarded" or "unknown")
                        {
                            _notSentUntil = state == "discarded" ? Environment.TickCount64 + 3000 : 0;
                            DriveMessage(state == "discarded" ? "未发送，已保留草稿。" : "发送结果未确认，不会自动重发。");
                        }
                        if (state is "sent" or "unknown" or "discarded") _driveSendId = null;
                        RefreshDriveHeader();
                    };
                }
                if (external != null)
                {
                    external.Update("connecting");
                    control.InstructionStatus = external.Instruction;
                    control.StepReleased = steps => external.Update("running", steps);
                }
                control.Changed = () =>
                {
                    if (!Current() || !ReferenceEquals(_driveControl, control)) return;
                    external?.Update(control.Paused ? "paused" : control.Connected ? "running" : "connecting");
                    RefreshDriveHeader();
                };
                Report("正在建立实时连接…");
                await DriveSession.DriveAsync(window, owner, new SkydiveEngine(owner.Workspace!, config.RealtimeModel, config.ReasoningEffort),
                    instruction, control, Validate, Show, Report, ct, window.Controlled ? DrivePolicy : null);
                Validate();
                succeeded = true;
            }, console: console);
        }
        catch (Exception error)
        {
            var issue = (error as CodexFailure)?.Issue ?? (error is OperationCanceledException ? CodexIssue.Cancelled : CodexIssue.LocalTest);
            FailureLog.Write("sky.header-drive", correlation: DriveSession.StopTrace.Id, code: (int)issue, level: FailureLog.Level.Warning);
            if (Current())
            {
                _driveResult = $"[SKY-{(int)issue}] " + (issue is CodexIssue.Cancelled or CodexIssue.Target && DriveSession.StopTrace.Message is { } message ? message :
                        error is CodexFailure known ? known.Message :
                        _driveControl?.VoiceFailure == true ? "麦克风不可用或权限被拒绝，请检查录音设备。" :
                        error is TimeoutException ? "暂停或等待已超时，请重新开始。" : "操作中止，请检查账号、窗口和连接。");
                if (DriveSession.InputUncertain && !_driveResult.Contains(FreeRdpChannelInput.UncertainMessage, StringComparison.Ordinal))
                    _driveResult += " " + FreeRdpChannelInput.UncertainMessage;
                Report(_driveResult);
            }
        }
        finally
        {
            if (generation == _driveGeneration)
            {
                _driveControl?.Disconnect();
                _driveControl = null;
                _driveBusy = DriveSession.HeaderOwns = false;
                ResetDriveSelection();
                FinishExternal(succeeded ? "ended_unverified" : "failed");
                RefreshDriveHeader();
            }
        }
    }
}
