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
    private string[] _skyModels = [];
    private SkydiveEngine[] _skyEngines = [];
    private string _skyMode = SkydiveConfig.Subscription;
    private bool _skyNative => _skyMode == SkydiveConfig.Native;
    private bool SkyModeValid => _skyNative || _skyMode == SkydiveConfig.Subscription;
    private bool SkyLocalVideo => _skyMode == SkydiveConfig.Subscription && SkyContinuous.IsOn;
    private RdpChannel[] _skyChannels = [];
    private SkydiveProfile? _skyProfile;
    private bool _skySync, _skyActive, _skyStopping;
    private int _skyEpoch;
    private readonly DispatcherTimer _skyTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private CodexSessionCoordinator SkySession => VM.CodexSessions;
    private SkydiveConfig SkyConfig => VM.Config.Skydive;
    private bool SkyIdle => _skyActive && !_skyStopping && !SkySession.Busy && !SkySession.HeaderOwns && !SkySession.Blocked;
    private RdpChannel? SkySelectedChannel => SkyChannel.SelectedItem as RdpChannel;
    private string SkyOverride => (SkyModel.SelectedItem as SkyChoice)?.Id ?? "";
    private string SkyDefaultId => _skyNative ? SkyConfig.DefaultEngine : SkyConfig.DefaultModel;
    private string SavedSkyOverride => (_skyNative ? _skyProfile?.EngineOverride : _skyProfile?.ModelOverride) ?? "";
    private string SkyQueryLabel => !SkyModeValid ? "选择连接模式" : _skyNative ? "查询 Skydive 引擎" : "刷新账号和视觉模型";
    private bool SkyHasCatalog => _skyNative ? _skyEngines.Length > 0 : _skyModels.Length > 0;
    private string? SkyEffectiveModel => _skyNative ? null : SkyConfig.ResolveModel(SkyOverride, _skyModels);
    private SkydiveEngine? SkyEffectiveEngine
    {
        get
        {
            if (!_skyNative || _skyEngines.Length == 0) return null;
            string? id = SkyConfig.ResolveEngine(SkyOverride, _skyEngines.Select(e => e.Preference).ToArray());
            return _skyEngines.FirstOrDefault(e => e.Preference == id);
        }
    }
    private sealed record SkyChoice(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not string { Length: > 0 } channel) return;
        _skyHint = channel;
        ShowSection("skydive", animate: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        LeaveSkydive();
        base.OnNavigatedFrom(e);
    }

    private void InitializeSkydive()
    {
        SkyChannel.DisplayMemberPath = nameof(RdpChannel.DisplayName);
        SkyMode.SelectionChanged += (_, _) =>
        {
            if (_skySync || !_skyActive || SkyMode.SelectedItem == null) return;
            var mode = SkyMode.SelectedItem == SkyNativeMode ? SkydiveConfig.Native : SkydiveConfig.Subscription;
            if (mode == _skyMode) return;
            SyncSkyMode();
            RequestSkySwitch(mode == SkydiveConfig.Native ? "原生 Skydive 实时观察" : "ChatGPT 订阅图片观察", () =>
            {
                var next = SkyConfig.Copy();
                next.PreferredMode = mode;
                if (SaveSkyConfig(next)) SelectSkyMode(mode);
                else SyncSkyMode();
            });
        };
        SkyContinuous.Toggled += (_, _) =>
        {
            if (_skySync || !_skyActive) return;
            if (SkySession.Preview != null || !SkyIdle)
            {
                bool requested = SkyContinuous.IsOn;
                StopSky("已停止本地采集，请重新选窗。", () =>
                {
                    ResetSkyVisuals(clearList: true);
                    SkySync(() => SkyContinuous.IsOn = requested);
                });
                return;
            }
            ResetSkyVisuals(clearList: true);
            UpdateSky();
        };
        SkyImageArea.SizeChanged += (_, _) => PositionSkyMarker();
        SkyLogin.Click += (_, _) => SkyAccountAction(SkyAction.Login);
        SkyLogout.Click += (_, _) => SkyAccountAction(SkyAction.Logout);
        SkyCheck.Click += (_, _) => SkyAccountAction(SkyAction.Check);
        SkyDefault.SelectionChanged += (_, _) => ChangeSkyDefault();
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
        SkyModel.SelectionChanged += (_, _) =>
        {
            if (_skySync || !SkyIdle) return;
            ClearSkyPreview();
            SkyEditStatus.Text = "仅覆盖本窗口的选择。点击「保存配置」记住偏好。";
            UpdateSky();
        };
        SkySave.Click += (_, _) => SaveSkyProfile();
        SkyUseExe.Click += (_, _) => { if (_skyWindow != null) SkyExe.Text = _skyWindow.Exe; };
        SkyTemplate.Click += (_, _) => SaveSkyProfile(SkyTask.Text.Trim());
        SkyForget.Click += (_, _) => SaveSkyProfile("");
        SkyRefresh.Click += (_, _) => BeginSky(SkyAction.List);
        SkyWindows.SelectionChanged += (_, _) => SelectSkyWindow();
        SkyPreview.Click += (_, _) => BeginSky(SkyAction.Preview);
        SkyTask.TextChanged += (_, _) => { if (!_skySync && _skyActive) UpdateSky(); };
        SkyStart.Click += (_, _) => BeginSky(SkyAction.Run);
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

    private void SkySync(Action set)
    {
        var previous = _skySync;
        _skySync = true;
        try { set(); } finally { _skySync = previous; }
    }

    private async void EnterSkydive()
    {
        if (_skyActive || _unloaded) return;
        _skyActive = true;
        int epoch = ++_skyEpoch;
        _skyStopping = true;
        UpdateSky();
        await SkySession.Settled;
        if (!_skyActive || epoch != _skyEpoch) return;
        _skyChannels = VM.Config.Rdp.Channels.Where(c => c != null && RdpTargets.IsLocal(c.Host)).ToArray();
        SelectSkyMode(SkyConfig.PreferredMode);
        SkySync(() => SkyChannel.ItemsSource = _skyChannels);
        _skyStopping = false;
        var hint = _skyHint;
        _skyHint = null;
        var matches = SkyConfig.Profiles.Where(p => hint == null || SameSkyChannel(p.ChannelId, hint)).ToArray();
        LoadSkyProfile(matches.Length == 1 ? matches[0] : null, hint);
        if (matches.Length > 1) SkyEditStatus.Text = "有多份窗口配置，请从上方列表选择，或填写新配置。";
        _skyTimer.Start();
        SkyAccountAction(SkyAction.Restore);
    }

    private void LeaveSkydive()
    {
        if (!_skyActive) return;
        _skyActive = false;
        ++_skyEpoch;
        _skyTimer.Stop();
        if (!SkySession.HeaderOwns) _ = SkySession.StopAsync();
        _skyAccount = null;
        _skyModels = [];
        _skyEngines = [];
        _skyAction = SkyAction.None;
        HideSkyChange();
        SkyLiveBar.Visibility = Visibility.Collapsed;
        SkyTask.Text = SkyAccount.Text = SkyConsent.Text = "";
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
            string channel = profile?.ChannelId ?? hint ?? "";
            SkyChannel.SelectedItem = _skyChannels.FirstOrDefault(c => SameSkyChannel(c.Id, channel));
            SkyTask.Text = SkyCurrentTemplate;
            BindSkyChoices(SavedSkyOverride);
        });
        SkyEditStatus.Text = profile != null && SkySelectedChannel == null ? "原通道已不存在或不是本机通道，请重新选择。" :
            "配置只记住偏好，不会自动选择或共享游戏窗口。";
        UpdateSky();
    }

    private void SyncSkyMode() => SkySync(() => SkyMode.SelectedItem = !SkyModeValid ? null :
        _skyNative ? SkyNativeMode : SkySubscriptionMode);

    private void SelectSkyMode(string mode)
    {
        _skyMode = mode;
        bool native = _skyNative;
        SyncSkyMode();
        SkySync(() => SkyContinuous.IsOn = false);
        SkyContinuousArea.Visibility = mode == SkydiveConfig.Subscription ? Visibility.Visible : Visibility.Collapsed;
        ResetSkyVisuals(clearList: true);
        SkyTask.Text = SkyEditStatus.Text = "";
        ClearSkyCatalog(SavedSkyOverride);
        SkyCheck.Content = SkyQueryLabel;
        SkyDefault.Header = native ? "默认 Skydive 引擎" : "默认视觉模型 · ChatGPT 订阅（Codex）";
        SkyModel.Header = native ? "本窗口的 Skydive 引擎" : "本窗口的视觉模型";
        SkyAccount.Text = _skyAccount == null ? "请登录 ChatGPT。" : $"已登录 · {MaskSkyAccount(_skyAccount)}，请点击「{SkyQueryLabel}」。";
        SkyWindowHeading.Text = native ? "所选窗口 · 实时观察" : "所选窗口 · 图片观察与动作建议";
        SkySharingNotice.Text = (native
            ? "本轮向 Skydive 发送任务并连续共享所选窗口客户区视频，最长 5 分钟。收到操作请求即停止并交还给你。"
            : "本轮通过 ChatGPT 订阅发送任务和指定窗口的客户区图片。模型可在 90 秒内按需观察变化；不传连续视频。") +
            "可能消耗订阅额度。不使用麦克风，不执行模型键鼠。请避开敏感画面。切换或离页即停止，已发送的内容无法撤回。";
        SkyStart.Content = native ? "同意发送本轮任务并连续共享窗口视频" : "同意发送本轮任务和窗口图片";
        UpdateSky();
    }

    private void ClearSkyCatalog(string selected)
    {
        _skyModels = [];
        _skyEngines = [];
        BindSkyChoices(selected);
    }

    private void BindSkyChoices(string selected)
    {
        var available = _skyNative ? _skyEngines.Select(e => new SkyChoice(e.Preference, e.ToString())).ToArray()
            : _skyModels.Select(m => new SkyChoice(m, m)).ToArray();
        void Bind(ComboBox box, string first, string id)
        {
            var choices = new List<SkyChoice> { new("", first) };
            choices.AddRange(available);
            if (id.Length > 0 && !choices.Any(c => c.Id == id)) choices.Add(new(id, $"{id} · 待核实或不可用"));
            box.ItemsSource = choices;
            box.SelectedIndex = choices.FindIndex(item => item.Id == id);
        }
        SkySync(() =>
        {
            Bind(SkyDefault, available.Length == 0 ? $"请先{SkyQueryLabel}" : $"自动 · {available[0].Label}", SkyDefaultId);
            Bind(SkyModel, "跟随默认", selected);
        });
    }

    private void ChangeSkyDefault()
    {
        if (_skySync || !SkyIdle || SkyDefault.SelectedItem is not SkyChoice choice || choice.Id == SkyDefaultId) return;
        ClearSkyPreview();
        var next = SkyConfig.Copy();
        if (_skyNative) next.DefaultEngine = choice.Id; else next.DefaultModel = choice.Id;
        if (!SaveSkyConfig(next)) BindSkyChoices(SkyOverride);
        UpdateSky();
    }

    private bool SaveSkyConfig(SkydiveConfig next)
    {
        var previous = SkyConfig;
        var id = Guid.NewGuid().ToString("N")[..12];
        bool saved = VM.TrySaveEdit("settings.skydive", id, () => VM.Config.Skydive = next,
            () => VM.Config.Skydive = previous, syncStartup: false);
        ShowSaveStatus(saved, id);
        if (!saved) SkyEditStatus.Text = "保存失败，原配置已恢复。请重试。";
        return saved;
    }

    private void SaveSkyProfile(string? template = null)
    {
        if (!SkyIdle || !SkyModeValid) return;
        var name = SkyName.Text.Trim();
        var exe = SkyExe.Text.Trim();
        if (SkySelectedChannel is not { } channel) { SkyEditStatus.Text = "请先选择所属通道。"; return; }
        if (name.Length == 0 || SkyConfig.Profiles.Any(p => p.Id != _skyProfile?.Id && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        { SkyEditStatus.Text = "请填写未使用的配置名称。"; return; }
        if (exe.Length != 0 && !SkydiveConfig.ValidExe(exe)) { SkyEditStatus.Text = "请填写进程名（如 game.exe），不要填写路径。"; return; }
        var profile = (_skyProfile ?? new SkydiveProfile()) with
        {
            Name = name, ChannelId = channel.Id, ProcessExe = exe,
            ModelOverride = _skyNative ? _skyProfile?.ModelOverride ?? "" : SkyOverride,
            EngineOverride = _skyNative ? SkyOverride : _skyProfile?.EngineOverride ?? "",
            InstructionTemplate = template ?? SkyCurrentTemplate
        };
        var next = SkyConfig.Copy();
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
        SkyEditStatus.Text = template switch { null => "已保存配置，未改动常用指令。", "" => "已清除常用指令。", _ => "已保存配置和常用指令。" };
        UpdateSky();
    }

    internal static string MaskSkyAccount(CodexAccount account)
    {
        var id = account.Identity;
        return id.Length < 5 ? "***" : $"{id[0]}***{id[^2..]}";
    }

    private void SkyAccountAction(SkyAction action)
    {
        if (action == SkyAction.Logout && (_skyAction == SkyAction.Run || SkySession.Preview != null))
            ConfirmSkyChange("停止当前窗口并注销所有窗口共用的账号？", "停止并注销", () => BeginSky(action));
        else BeginSky(action);
    }

    private async Task ReadSkyAccountAsync(SkyAction action, CancellationToken ct)
    {
        if (action == SkyAction.Check && !SkyModeValid) throw new CodexFailure("请先选择连接模式。");
        var previous = _skyAccount;
        var selected = SkyOverride;
        // Quarantine an account-bound draft until the same identity is confirmed, even if cancelled.
        var draft = previous != null && action == SkyAction.Check ? SkyTask.Text : null;
        if (action == SkyAction.Logout || previous != null) SkyTask.Text = "";
        _skyAccount = null;
        ClearSkyCatalog(selected);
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
        var label = $"已登录 ChatGPT · {MaskSkyAccount(account)}";
        SkyAccount.Text = $"{label} · 请点击「{SkyQueryLabel}」。尚未共享画面。";
        if (action != SkyAction.Check) return;
        if (_skyNative)
        {
            SkyAccount.Text = label + " · 正在本地核对授权和工作区…";
            using var backend = await SkydiveBackend.OpenAsync(client, account, ct);
            var engines = await backend.DiscoverAsync(ct, () =>
            {
                ct.ThrowIfCancellationRequested();
                SkyAccount.Text = $"[SKY-{(int)CodexIssue.Sending}] 正在尝试查询引擎，尚未收到响应。";
            });
            await client.RequireAccountAsync(account, ct);
            ct.ThrowIfCancellationRequested();
            _skyEngines = engines;
            BindSkyChoices(selected);
            if (draft != null) SkyTask.Text = draft;
            SkyAccount.Text = $"{label} · [SKY-{(int)CodexIssue.EnginesReady}] 已取得引擎列表，未建立实时会话。";
            return;
        }
        SkyAccount.Text = label + " · 正在读取视觉模型…";
        var models = await client.ReadCatalogAsync(account, ct);
        ct.ThrowIfCancellationRequested();
        if (draft != null && previous == account) SkyTask.Text = draft;
        _skyModels = models;
        BindSkyChoices(selected);
        SkyAccount.Text = models.Length == 0
            ? $"{label} · [SKY-{(int)CodexIssue.NoVision}] 没有可用的视觉模型，请检查订阅权限。"
            : $"{label} · {models.Length} 个视觉模型。尚未共享画面。";
    }
}
