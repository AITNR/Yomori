using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    internal const string SkyDriveRoute = "settings:skydrive:";
    private string? _skyHint, _skyAccount;
    private SkydiveEngine[] _skyEngines = [];
    private RdpChannel[] _skyChannels = [];
    private SkyDriveProfile? _skyProfile;
    private bool _skySync, _skyActive, _skyStopping;
    private int _skyEpoch;
    private readonly DispatcherTimer _skyTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private CodexSessionCoordinator SkySession => VM.CodexSessions;
    private SkyDriveConfig SkyConfig => VM.Config.SkyDrive;
    private bool SkyIdle => _skyActive && !_skyStopping && !SkySession.Busy && !SkySession.Blocked;
    private RdpChannel? SkySelectedChannel => SkyChannel.SelectedItem as RdpChannel;
    private string SkyOverride => (SkyModel.SelectedItem as SkyChoice)?.Id ?? "";
    private SkydiveEngine? SkyEffectiveEngine
    {
        get
        {
            var id = SkyOverride.Length == 0 ? SkyConfig.DefaultEngine : SkyOverride;
            return id.Length == 0 ? _skyEngines.FirstOrDefault() : _skyEngines.FirstOrDefault(e => e.Preference == id);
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
        ShowSection("skydrive", animate: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        LeaveSkyDrive();
        base.OnNavigatedFrom(e);
    }

    private void InitializeSkyDrive()
    {
        SkyChannel.DisplayMemberPath = nameof(RdpChannel.DisplayName);
        SkyLogin.Click += (_, _) => SkyAccountAction(SkyAction.Login);
        SkyLogout.Click += (_, _) => SkyAccountAction(SkyAction.Logout);
        SkyCheck.Click += (_, _) => SkyAccountAction(SkyAction.Check);
        SkyDefault.SelectionChanged += (_, _) => ChangeSkyDefault();
        SkyProfiles.SelectionChanged += (_, _) =>
        {
            if (_skySync || !_skyActive || SkyProfiles.SelectedItem is not SkyDriveProfile next || next.Id == _skyProfile?.Id) return;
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
            SkyEditStatus.Text = "引擎和速度仅用于当前配置，点击「保存配置」记住选择。";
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

    private async void EnterSkyDrive()
    {
        if (_skyActive || _unloaded) return;
        _skyActive = true;
        int epoch = ++_skyEpoch;
        _skyStopping = true;
        UpdateSky();
        await SkySession.Settled;
        if (!_skyActive || epoch != _skyEpoch) return;
        _skyChannels = VM.Config.Rdp.Channels.Where(c => c != null && RdpTargets.IsLocal(c.Host)).ToArray();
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

    private void LeaveSkyDrive()
    {
        if (!_skyActive) return;
        _skyActive = false;
        ++_skyEpoch;
        _skyTimer.Stop();
        _ = SkySession.StopAsync();
        _skyAccount = null;
        _skyEngines = [];
        _skyAction = SkyAction.None;
        HideSkyChange();
        SkyLiveBar.Visibility = Visibility.Collapsed;
        SkyTask.Text = SkyAccount.Text = SkyConsent.Text = "";
        ResetSkyVisuals(clearList: true);
    }

    private string SkyCurrentTemplate => _skyProfile?.TemplateFor(SkySelectedChannel?.Id) ?? "";

    private static bool SameSkyChannel(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void LoadSkyProfile(SkyDriveProfile? profile, string? hint = null)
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
            BindSkyEngines(profile?.EngineOverride ?? "");
        });
        SkyEditStatus.Text = profile != null && SkySelectedChannel == null ? "原通道已不存在或不是本机通道，请重新选择。" :
            "配置只记住偏好，不会自动选择或共享游戏窗口。";
        UpdateSky();
    }

    private void BindSkyEngines(string selected)
    {
        void Bind(ComboBox box, string first, string id)
        {
            var choices = new List<SkyChoice> { new("", first) };
            choices.AddRange(_skyEngines.Select(e => new SkyChoice(e.Preference, e.ToString())));
            if (id.Length > 0 && !choices.Any(c => c.Id == id)) choices.Add(new(id, "已保存的引擎待核实或不可用"));
            box.ItemsSource = choices;
            box.SelectedIndex = choices.FindIndex(item => item.Id == id);
        }
        SkySync(() =>
        {
            Bind(SkyDefault, _skyEngines.Length == 0 ? "请先查询 Skydive 引擎" : $"跟随服务 · {_skyEngines[0]}", SkyConfig.DefaultEngine);
            Bind(SkyModel, "跟随默认", selected);
        });
    }

    private void ChangeSkyDefault()
    {
        if (_skySync || !SkyIdle || SkyDefault.SelectedItem is not SkyChoice choice || choice.Id == SkyConfig.DefaultEngine) return;
        ClearSkyPreview();
        var next = SkyConfig.Copy();
        next.DefaultEngine = choice.Id;
        if (!SaveSkyConfig(next)) BindSkyEngines(SkyOverride);
        UpdateSky();
    }

    private bool SaveSkyConfig(SkyDriveConfig next)
    {
        var previous = SkyConfig;
        var id = Guid.NewGuid().ToString("N")[..12];
        bool saved = VM.TrySaveEdit("settings.skydrive", id, () => VM.Config.SkyDrive = next,
            () => VM.Config.SkyDrive = previous, syncStartup: false);
        ShowSaveStatus(saved, id);
        if (!saved) SkyEditStatus.Text = "保存失败，原配置已恢复。请重试。";
        return saved;
    }

    private void SaveSkyProfile(string? template = null)
    {
        if (!SkyIdle) return;
        var name = SkyName.Text.Trim();
        var exe = SkyExe.Text.Trim();
        if (SkySelectedChannel is not { } channel) { SkyEditStatus.Text = "请先选择所属通道。"; return; }
        if (name.Length == 0 || SkyConfig.Profiles.Any(p => p.Id != _skyProfile?.Id && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        { SkyEditStatus.Text = "请填写未使用的配置名称。"; return; }
        if (exe.Length != 0 && !SkyDriveConfig.ValidExe(exe)) { SkyEditStatus.Text = "请填写进程名（如 game.exe），不要填写路径。"; return; }
        var profile = (_skyProfile ?? new SkyDriveProfile()) with
        {
            Name = name, ChannelId = channel.Id, ProcessExe = exe, EngineOverride = SkyOverride,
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

    private static string MaskSkyAccount(string account) => account.Length < 5 ? "***" : $"{account[0]}***{account[^2..]}";

    private void SkyAccountAction(SkyAction action)
    {
        if (action == SkyAction.Logout && (_skyAction == SkyAction.Run || SkySession.Preview != null))
            ConfirmSkyChange("停止当前窗口并注销所有窗口共用的账号？", "停止并注销", () => BeginSky(action));
        else BeginSky(action);
    }

    private async Task ReadSkyAccountAsync(SkyAction action, CancellationToken ct)
    {
        var previous = _skyAccount;
        var model = SkyOverride;
        // Quarantine an account-bound draft until the same identity is confirmed, even if cancelled.
        var draft = previous != null && action == SkyAction.Check ? SkyTask.Text : null;
        if (action == SkyAction.Logout || previous != null) SkyTask.Text = "";
        _skyAccount = null;
        _skyEngines = [];
        BindSkyEngines(model);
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
            await client.LogoutAsync(ct);
            ct.ThrowIfCancellationRequested();
            SkyAccount.Text = "已注销 Yomori 专用账号。";
            return;
        }
        var account = action == SkyAction.Login
            ? await client.LoginAsync(uri => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }), ct)
            : await client.AccountAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (draft != null && previous == account) SkyTask.Text = draft;
        if (account == null)
        {
            SkyAccount.Text = previous == null ? "尚未登录。登录一次即可在多个窗口间切换。" : "登录已失效，请重新登录。";
            return;
        }
        _skyAccount = account;
        var label = $"已登录 ChatGPT · {MaskSkyAccount(account)}";
        SkyAccount.Text = label + "。查询 Skydive 引擎不会共享画面。";
        if (action != SkyAction.Check) return;
        SkyAccount.Text = label + "，正在核对 Skydive 权限…";
        using var backend = await SkydiveBackend.OpenAsync(client, account, ct);
        var engines = await backend.DiscoverAsync(ct);
        ct.ThrowIfCancellationRequested();
        _skyEngines = engines;
        BindSkyEngines(model);
        SkyAccount.Text = label + " · 已取得引擎列表，尚未建立实时会话。";
    }
}
