using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    internal const string SkydiveRoute = "settings:skydive:";
    private const string LegacySkydiveRoute = "settings:skydrive:";

    internal static string? SkydiveChannelFromRoute(string tag) =>
        tag.StartsWith(SkydiveRoute, StringComparison.Ordinal) ? tag[SkydiveRoute.Length..] :
        tag.StartsWith(LegacySkydiveRoute, StringComparison.Ordinal) ? tag[LegacySkydiveRoute.Length..] : null;

    private string? _skyHint;
    private CodexAccount? _skyAccount;
    private RdpChannel[] _skyChannels = [];
    private SkydiveProfile? _skyProfile;
    private bool _skySync, _skyActive, _skyStopping;
    private int _skyEpoch;
    private readonly DispatcherTimer _skyTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private CodexSessionCoordinator SkySession => VM.CodexSessions;
    private SkydiveConfig SkyConfig => VM.Config.Skydive;
    private bool SkyIdle => SkyConfig.Enabled && _skyActive && !_skyStopping && !SkySession.Busy && !SkySession.HeaderOwns && !SkySession.Blocked;
    private RdpChannel? SkySelectedChannel => SkyChannel.SelectedItem as RdpChannel;
    private string SkyEffortId => (SkyEffort.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not string { Length: > 0 } channel) return;
        _skyHint = SkyConfig.Enabled ? channel : null;
        ShowSection("skydive", animate: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        LeaveSkydive();
        base.OnNavigatedFrom(e);
    }

    private void SyncSkydiveNav()
    {
        if (FindName("SkydiveNav") is ListViewItem item)
            item.Visibility = SkyConfig.Enabled ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSkydiveEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (_syncing || _unloaded || sender is not ToggleSwitch toggle || toggle.IsOn == SkyConfig.Enabled) return;
        var previous = SkyConfig;
        var next = previous.Copy();
        next.Enabled = toggle.IsOn;
        if (!next.Enabled)
        {
            _skyHint = null;
            LeaveSkydive();
            App.MainWindow?.RevokeSkydive();
        }
        if (!TrySaveToggle(toggle, "settings.skydive-enabled", previous.Enabled,
            value => VM.Config.Skydive = value == next.Enabled ? next : previous)) return;
        SyncSkydiveNav();
        App.MainWindow?.RefreshSkydiveAccess();
    }

    private void InitializeSkydive()
    {
        SkyChannel.DisplayMemberPath = nameof(RdpChannel.DisplayName);
        void SaveControl(bool external)
        {
            if (_skySync) return;
            var next = SkyConfig.Copy();
            if (external) next.ExternalEnabled = next.ControlEnabled && SkyExternalEnabled.IsOn;
            else
            {
                next.ControlEnabled = SkyControlEnabled.IsOn;
                if (!next.ControlEnabled) next.ExternalEnabled = false;
            }
            if (SkyIdle && SkySession.Preview == null) SaveSkyConfig(next);
            SkySync(() => { SkyControlEnabled.IsOn = SkyConfig.ControlEnabled; SkyExternalEnabled.IsOn = SkyConfig.ExternalEnabled; });
            UpdateSky();
        }
        SkyControlEnabled.Toggled += (_, _) => SaveControl(false);
        SkyExternalEnabled.Toggled += (_, _) => SaveControl(true);
        SkyVoiceEnabled.Toggled += async (_, _) =>
        {
            if (_skySync || !_skyActive) return;
            var next = SkyConfig.Copy();
            next.VoiceEnabled = SkyVoiceEnabled.IsOn;
            if (!SkyIdle || SkySession.Preview != null || !SaveSkyConfig(next))
            {
                SkySync(() => SkyVoiceEnabled.IsOn = SkyConfig.VoiceEnabled);
                return;
            }
            await RefreshVoiceDevicesAsync();
        };
        SkyRefreshInputs.Click += async (_, _) =>
        {
            if (SkyIdle && SkySession.Preview == null) await RefreshVoiceDevicesAsync();
        };
        SkyMicrophone.SelectionChanged += (_, _) =>
        {
            if (_skySync || !SkyIdle || !SkyConfig.VoiceEnabled || SkyMicrophone.SelectedItem is not SkyAudioInput device) return;
            var next = SkyConfig.Copy();
            next.MicrophoneId = device.Id;
            if (!SaveSkyConfig(next))
            {
                SkySync(() => SkyMicrophone.SelectedItem = (SkyMicrophone.ItemsSource as SkyAudioInput[])?.FirstOrDefault(x => x.Id == SkyConfig.MicrophoneId));
                return;
            }
            SkyVoiceStatus.Text = device.Line ? "已选择声卡线路输入，可能包含硬件混音。请确认接线与声卡路由。当前未采集。" :
                "已记住设备。当前没有采集声音。";
        };
        SkySaveEngine.Click += (_, _) =>
        {
            if (!SkyIdle || SkySession.Preview != null) return;
            var next = SkyConfig.Copy();
            next.RealtimeModel = SkyRealtimeModel.Text.Trim();
            next.ReasoningEffort = SkyEffortId;
            try { SkydiveEngine.Validate(next.RealtimeModel, next.ReasoningEffort); }
            catch (CodexFailure ex)
            {
                FailureLog.Write("sky.settings-invalid", code: (int)CodexIssue.EngineModel, level: FailureLog.Level.Warning);
                SkyEngineStatus.Text = ex.Message;
                return;
            }
            SkyEngineStatus.Text = SaveSkyConfig(next) ? "连接设置已保存。" : "保存失败，仍使用原设置。";
        };
        SkyLogin.Click += (_, _) => SkyAccountAction(SkyAction.Login);
        SkyLogout.Click += (_, _) => SkyAccountAction(SkyAction.Logout);
        SkyCheck.Click += (_, _) => SkyAccountAction(SkyAction.Check);
        SkyProfiles.SelectionChanged += (_, _) =>
        {
            if (_skySync || !_skyActive || SkyProfiles.SelectedItem is not SkydiveProfile next || next.Id == _skyProfile?.Id) return;
            SkySync(() => SkyProfiles.SelectedItem = _skyProfile);
            RequestSkySwitch(next.Name, () => LoadSkyProfile(next));
        };
        SkyNew.Click += (_, _) => RequestSkySwitch("新配置", () => LoadSkyProfile(null, SkySelectedChannel?.Id));
        SkyDelete.Click += (_, _) =>
        {
            if (_skyProfile is not { } profile || !SkyIdle) return;
            ConfirmSkyChange($"删除配置「{profile.Name}」及其常用指令？", "删除", () =>
            {
                var next = SkyConfig.Copy();
                next.Profiles.RemoveAll(p => p.Id == profile.Id);
                if (next.DriveProfileId == profile.Id) next.DriveProfileId = "";
                if (SaveSkyConfig(next)) LoadSkyProfile(null, profile.ChannelId);
            });
        };
        SkyChannel.SelectionChanged += (_, _) =>
        {
            if (_skySync || !SkyIdle) return;
            ClearSkyPreview(clearList: true);
            SkyTask.Text = "";
            SkyEditStatus.Text = "请核对目标通道，保存配置后可重复使用。";
            UpdateSky();
        };
        SkySave.Click += (_, _) => SaveSkyProfile(SkyTask.Text.Trim());
        SkyUseExe.Click += (_, _) => { if (_skyWindow != null) SkyExe.Text = _skyWindow.Exe; };
        SkyForget.Click += (_, _) => SaveSkyProfile("");
        SkyRefresh.Click += (_, _) => BeginSky(SkyAction.List);
        SkyWindows.SelectionChanged += (_, _) => SelectSkyWindow();
        SkyPreview.Click += (_, _) => BeginSky(SkyAction.Preview);
        SkyTask.TextChanged += (_, _) => { if (!_skySync && _skyActive) UpdateSky(); };
        SkyTestEnabled.Toggled += (_, _) =>
        {
            if (!_skyActive) return;
            if (SkyTestEnabled.IsOn && (!SkyIdle || !SkySession.CanTest || VM.IsSurfaceInputLocked(SkySelectedChannel?.Id)))
            {
                SkyTestEnabled.IsOn = false;
                SkyResult.Text = "请解除本通道手动输入锁，并重新预览同次构建的专用测试窗口。";
            }
            UpdateSky();
        };
        SkyTestStart.Click += (_, _) => { if (SkyTestEnabled.IsOn && SkyTestStart.IsEnabled) BeginSky(SkyAction.Test); };
        SkyStop.Click += (_, _) => StopSky("已停止。请重新预览后再开始。");
        SkyCancelChange.Click += (_, _) => HideSkyChange();
        SkyConfirmChange.Click += (_, _) =>
        {
            var change = _skyChange;
            HideSkyChange();
            if (change != null) StopSky("", change);
        };
        _skyTimer.Tick += (_, _) => WatchSkyTarget();
    }

    private int _voiceDeviceList;
    private async Task RefreshVoiceDevicesAsync()
    {
        int request = ++_voiceDeviceList;
        SkyRefreshInputs.Visibility = SkyMicrophone.Visibility = SkyConfig.VoiceEnabled ? Visibility.Visible : Visibility.Collapsed;
        SkySync(() => SkyMicrophone.ItemsSource = null);
        SkyVoiceStatus.Text = SkyConfig.VoiceEnabled ? "正在列出主控录音设备…" : "语音已关闭，开启后可在连接中点麦克风。";
        if (!SkyConfig.VoiceEnabled) return;
        try
        {
            var items = await SkydiveMicrophone.ListAsync();
            if (!_skyActive || request != _voiceDeviceList || !SkyConfig.VoiceEnabled) return;
            var chosen = items.FirstOrDefault(x => x.Id == SkyConfig.MicrophoneId);
            SkySync(() => { SkyMicrophone.ItemsSource = items; SkyMicrophone.SelectedItem = chosen; });
            SkyVoiceStatus.Text = items.Length == 0 ? "没有可用的录音输入，请检查设备后刷新。文字模式仍可使用。" :
                chosen?.Line == true ? "已选择声卡线路输入，可能包含硬件混音。请确认接线和声卡路由。" :
                chosen != null ? "只有本轮授权并点亮麦克风才会发送声音。" :
                SkyConfig.MicrophoneId.Length != 0 ? "上次设备不可用，请重新选择。不会自动改用其他设备。" :
                items.Any(x => x.Line && (x.SystemDefault || x.Communications)) ? "默认设备包含声卡线路输入，可能含硬件混音。请在上方手动选择。" :
                "请选择录音设备。未指定时只会尝试通讯默认麦克风。";
        }
        catch (Exception)
        {
            FailureLog.Write("sky.mic-list", code: 1, level: FailureLog.Level.Warning, localOnly: true);
            if (_skyActive && request == _voiceDeviceList) SkyVoiceStatus.Text = "无法读取麦克风列表，请检查系统权限和同版本组件。";
        }
    }

    private void SkySync(Action set)
    {
        var previous = _skySync;
        _skySync = true;
        try { set(); } finally { _skySync = previous; }
    }

    private async void EnterSkydive()
    {
        if (!SkyConfig.Enabled || _skyActive || _unloaded) return;
        _skyActive = true;
        int epoch = ++_skyEpoch;
        _skyStopping = true;
        UpdateSky();
        await SkySession.Settled;
        if (!SkyConfig.Enabled || !_skyActive || epoch != _skyEpoch) return;
        _skyChannels = VM.Config.Rdp.Channels.Where(c => c != null && RdpTargets.IsLocal(c.Host)).ToArray();
        SkySync(() => { SkyControlEnabled.IsOn = SkyConfig.ControlEnabled; SkyExternalEnabled.IsOn = SkyConfig.ExternalEnabled; });
        SkySync(() => SkyVoiceEnabled.IsOn = SkyConfig.VoiceEnabled);
        _ = RefreshVoiceDevicesAsync();
        SkyRealtimeModel.Text = SkyConfig.RealtimeModel;
        SkyEffort.SelectedItem = SkyEffort.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag as string == SkyConfig.ReasoningEffort);
        SkyEngineStatus.Text = "顶部启动使用已保存的模型和推理强度。";
        SkySync(() => SkyChannel.ItemsSource = _skyChannels);
        _skyStopping = false;
        var hint = _skyHint;
        _skyHint = null;
        var matches = SkyConfig.Profiles.Where(p => hint == null || SameSkyChannel(p.ChannelId, hint)).ToArray();
        LoadSkyProfile(matches.FirstOrDefault(p => p.Id == SkyConfig.DriveProfileId) ?? (matches.Length == 1 ? matches[0] : null), hint);
        if (matches.Length > 1 && _skyProfile == null) SkyEditStatus.Text = "有多份窗口配置，请从上方列表选择，或填写新配置。";
        _skyTimer.Start();
        SkyAccountAction(SkyAction.Restore);
    }

    private void LeaveSkydive()
    {
        if (!_skyActive) return;
        _skyActive = false;
        ++_voiceDeviceList;
        ++_skyEpoch;
        _skyTimer.Stop();
        if (!SkySession.HeaderOwns) _ = SkySession.StopAsync();
        _skyAccount = null;
        _skyAction = SkyAction.None;
        HideSkyChange();
        SkyLiveBar.Visibility = Visibility.Collapsed;
        SkyTask.Text = SkyAccount.Text = "";
        ResetSkyVisuals(clearList: true);
    }

    private string SkyCurrentTemplate => _skyProfile?.TemplateFor(SkySelectedChannel?.Id) ?? "";

    private static bool SameSkyChannel(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void LoadSkyProfile(SkydiveProfile? profile, string? hint = null)
    {
        ClearSkyPreview(clearList: true);
        _skyProfile = profile;
        SkySync(() =>
        {
            SkyProfiles.ItemsSource = SkyConfig.Profiles.OrderByDescending(p => hint != null && SameSkyChannel(p.ChannelId, hint)).ToArray();
            SkyProfiles.SelectedItem = profile;
            SkyName.Text = profile?.Name ?? "";
            SkyExe.Text = profile?.ProcessExe ?? "";
            SkyStrategy.SelectedItem = SkyStrategy.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag as string == (profile?.Strategy ?? "auto"));
            SkyHorizontal.Value = profile?.Horizontal ?? 100;
            SkyVertical.Value = profile?.Vertical ?? 100;
            SkyInvert.IsOn = profile?.Invert == true;
            string channel = profile?.ChannelId ?? hint ?? "";
            SkyChannel.SelectedItem = _skyChannels.FirstOrDefault(c => SameSkyChannel(c.Id, channel));
            SkyTask.Text = SkyCurrentTemplate;
        });
        SkyEditStatus.Text = profile != null && SkySelectedChannel == null ? "原通道已不存在或不是本机通道，请重新选择。" :
            profile != null && profile.Id == SkyConfig.DriveProfileId ? "悬浮岛正在使用此配置。" : "选择配置后，点击保存才会用于悬浮岛。";
        UpdateSky();
    }

    private bool SaveSkyConfig(SkydiveConfig next)
    {
        if (!SkyConfig.Enabled || !_skyActive || !next.Enabled) return false;
        var previous = SkyConfig;
        var id = Guid.NewGuid().ToString("N")[..12];
        bool saved = VM.TrySaveEdit("settings.skydive", id, () => VM.Config.Skydive = next,
            () => VM.Config.Skydive = previous, syncStartup: false);
        ShowSaveStatus(saved, id);
        if (!saved) SkyEditStatus.Text = "保存失败，原配置已恢复。请重试。";
        return saved;
    }

    private void SaveSkyProfile(string template)
    {
        if (!SkyIdle || SkySession.Preview != null) return;
        if (template.Length > 800) { SkyEditStatus.Text = "实时任务最多 800 字，请缩短指令。"; return; }
        var name = SkyName.Text.Trim();
        var exe = SkyExe.Text.Trim();
        if (SkySelectedChannel is not { } channel) { SkyEditStatus.Text = "请先选择所属通道。"; return; }
        if (name.Length == 0 || SkyConfig.Profiles.Any(p => p.Id != _skyProfile?.Id && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        { SkyEditStatus.Text = "请填写未使用的配置名称。"; return; }
        if (exe.Length != 0 && !SkydiveConfig.ValidExe(exe)) { SkyEditStatus.Text = "请填写进程名（如 game.exe），不要填写路径。"; return; }
        if (SkyHorizontal.Value is not (>= 10 and <= 200) || SkyVertical.Value is not (>= 10 and <= 200))
        { SkyEditStatus.Text = "灵敏度范围为 10% 至 200%。"; return; }
        if (exe.Length == 0 && (SkyHorizontal.Value != 100 || SkyVertical.Value != 100 || SkyInvert.IsOn))
        { SkyEditStatus.Text = "请为视角灵敏度指定应用进程。"; return; }
        var profile = (_skyProfile ?? new SkydiveProfile()) with
        {
            Name = name, ChannelId = channel.Id, ProcessExe = exe,
            Strategy = (SkyStrategy.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto",
            Horizontal = (int)SkyHorizontal.Value, Vertical = (int)SkyVertical.Value, Invert = SkyInvert.IsOn,
            InstructionTemplate = template
        };
        var next = SkyConfig.Copy();
        if (template.Length > 0) next.DriveProfileId = profile.Id;
        else if (next.DriveProfileId == profile.Id) next.DriveProfileId = "";
        int index = next.Profiles.FindIndex(p => p.Id == profile.Id);
        if (index < 0) next.Profiles.Add(profile); else next.Profiles[index] = profile;
        if (!SaveSkyConfig(next)) return;
        _skyProfile = next.Profiles.First(p => p.Id == profile.Id);
        SkySync(() =>
        {
            SkyProfiles.ItemsSource = next.Profiles.ToArray();
            SkyProfiles.SelectedItem = _skyProfile;
            SkyName.Text = name;
            SkyExe.Text = exe;
            if (template == "") SkyTask.Text = "";
        });
        SkyEditStatus.Text = template.Length > 0 ? "已保存，顶部 Skydive 将使用此任务。" : "此配置没有指令，不会用于启动。";
        UpdateSky();
    }

    internal static string MaskSkyAccount(CodexAccount account)
    {
        var id = account.Identity;
        return id.Length < 5 ? "***" : $"{id[0]}***{id[^2..]}";
    }

    private void SkyAccountAction(SkyAction action)
    {
        if (action == SkyAction.Logout && SkySession.Preview != null)
            ConfirmSkyChange("停止当前窗口并注销所有窗口共用的账号？", "停止并注销", () => BeginSky(action));
        else BeginSky(action);
    }

    private async Task ReadSkyAccountAsync(SkyAction action, CancellationToken ct)
    {
        var previous = _skyAccount;
        if (action == SkyAction.Logout) SkyTask.Text = "";
        _skyAccount = null;
        SkyAccount.Text = action switch
        {
            SkyAction.Login => "正在登录，请在浏览器中完成授权。",
            SkyAction.Logout => "正在注销 Yomori 专用账号…",
            _ => "正在检查已保存的登录状态…"
        };
        using var client = await CodexAppServerClient.StartAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (action == SkyAction.Logout)
        {
            if (previous == null) throw new CodexFailure("请先确认要注销的账号。", CodexIssue.Account);
            await client.LogoutAsync(previous, ct);
            ct.ThrowIfCancellationRequested();
            SkyAccount.Text = "已注销 Yomori 专用账号。";
            return;
        }
        var account = action == SkyAction.Login
            ? await client.LoginAsync(uri => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }), ct)
            : await client.AccountAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (account == null)
        {
            SkyAccount.Text = $"[SKY-{(int)CodexIssue.Account}] " + (previous == null ? "尚未登录。登录一次即可在多个窗口间切换。" : "登录已失效，请重新登录。");
            return;
        }
        if (previous != null && previous.Identity != account.Identity)
            throw new CodexFailure("账号已变化，请重新核对专用登录。", CodexIssue.AccountChanged);
        if (previous != null && previous.Workspace != account.Workspace)
            throw new CodexFailure("登录工作区已变化，请重新核对专用登录。", CodexIssue.Workspace);
        _skyAccount = account;
        SkyAccount.Text = $"已登录 ChatGPT · {MaskSkyAccount(account)}";
        if (action != SkyAction.Check) return;
        account.RequireWorkspace();
        var engine = new SkydiveEngine(account.Workspace!, SkyRealtimeModel.Text.Trim(), SkyEffortId);
        SkydiveEngine.Validate(engine.Model, engine.Effort);
        void Check()
        {
            ct.ThrowIfCancellationRequested();
            if (!_skyActive || _skyAccount != account || SkySession.HeaderOwns || _skyAction != SkyAction.Check ||
                engine.Model != SkyRealtimeModel.Text.Trim() || engine.Effort != SkyEffortId) throw SkyReceipt.Invalid();
        }
        using var backend = await SkydiveBackend.OpenAsync(client, account, ct);
        await SkydiveLive.RunAsync(null, backend, engine, Check, token => client.RequireAccountAsync(account, token),
            text => { Check(); SkyAccount.Text = text; }, ct);
    }
}
