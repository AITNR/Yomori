using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    internal const string SkydiveRoute = "settings:skydive:";
    private const string LegacySkydiveRoute = "settings:skydrive:";

    internal static string? SkydiveChannelFromRoute(string tag) =>
        tag.StartsWith(SkydiveRoute, StringComparison.Ordinal) ? tag[SkydiveRoute.Length..] :
        tag.StartsWith(LegacySkydiveRoute, StringComparison.Ordinal) ? tag[LegacySkydiveRoute.Length..] : null;

    private ISkydivePage SkyPage => VM;
    private SkydiveConfig SkyConfig => SkyPage.SkySettings;
    private RdpChannel? SkySelectedChannel => SkyChannel.SelectedItem as RdpChannel;
    private string SkyEffortId => (SkyEffort.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
    private bool SkyIdle => _skyActive && !_unloaded && !_skySaving && _skyOperation == null && !SkyPage.SkyBusy &&
        _skyEditor != null && SkyPage.SkyBasis is { } basis && _skyEditor.Epoch == basis.Epoch && _skyEditor.Version == basis.Version;
    private SkyEditorBasis? _skyEditor;
    private SkydiveConfig _skyProfiles = new();
    private SkydiveProfile? _skyProfile;
    private CodexAccount? _skyAccount;
    private string? _skyHint;
    private bool _skySync, _skyActive, _skySaving, _skyDirty, _skyEngineDirty;
    private CancellationTokenSource? _skyOperation;
    private int _skyGeneration;
    private int _voiceDeviceList;
    private ToggleSwitch? _skySwitch;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not string { Length: > 0 } channel) return;
        _skyHint = SkyConfig.Enabled ? channel : null;
        ShowSection("skydive", animate: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        App.Session.CancelPermissionReview();
        LeaveSkydive();
        base.OnNavigatedFrom(e);
    }

    private void SyncSkydiveNav()
    {
        if (FindName("SkydiveNav") is ListViewItem item)
            item.Visibility = SkyConfig.Enabled ? Visibility.Visible : Visibility.Collapsed;
        if (_skySwitch != null) SkySync(() =>
        {
            _skySwitch.IsEnabled = !_skySaving && SkyPage.SkyBasis != null;
            _skySwitch.IsOn = SkyConfig.Enabled;
        });
    }

    private async void OnSkydiveEnabledToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle) return;
        _skySwitch = toggle;
        if (_skySync || _syncing || _unloaded || !IsLoaded || toggle.IsOn == SkyConfig.Enabled) return;
        await SaveSkyAsync("sky-enabled", toggle.IsOn);
    }

    private void InitializeSkydive()
    {
        _skySwitch = FindName("SkyEnabledSwitch") as ToggleSwitch ?? _skySwitch;
        Loaded += (_, _) =>
        {
            VM.PropertyChanged -= SkyChanged;
            VM.PropertyChanged += SkyChanged;
            SyncSkydiveNav();
            if (_currentSection == "skydive") EnterSkydive();
        };
        Unloaded += (_, _) => VM.PropertyChanged -= SkyChanged;
        SkyChannel.DisplayMemberPath = nameof(RdpChannel.DisplayName);
        SkyControlEnabled.Toggled += async (_, _) => await ToggleSkyAsync("sky-control", SkyControlEnabled);
        SkyExternalEnabled.Toggled += async (_, _) => await ToggleSkyAsync("sky-external", SkyExternalEnabled);
        SkyVoiceEnabled.Toggled += async (_, _) => await ToggleSkyAsync("sky-voice", SkyVoiceEnabled);
        SkyRefreshInputs.Click += async (_, _) => await RefreshVoiceDevicesAsync();
        SkyMicrophone.SelectionChanged += async (_, _) =>
        {
            if (_skySync || !SkyIdle || !SkyConfig.VoiceEnabled || SkyMicrophone.SelectedItem is not SkyAudioInput device) return;
            await SaveSkyAsync("sky-device", name: device.Id);
        };
        SkySaveEngine.Click += async (_, _) =>
        {
            if (!SkyIdle) return;
            var model = SkyRealtimeModel.Text.Trim();
            try { SkydiveEngine.Validate(model, SkyEffortId); }
            catch (CodexFailure ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.sky.settings-engine-validation.a5becab7", handledRoute: true);
                SkyEngineStatus.Text = ex.Message;
                return;
            }
            if (await SaveSkyAsync("sky-engine", name: model + ":" + SkyEffortId))
                SkyEngineStatus.Text = "连接设置已保存。";
        };
        SkyLogin.Click += async (_, _) => await SkyAccountOperationAsync(SkyAccountAction.Login);
        SkyLogout.Click += async (_, _) => await SkyAccountOperationAsync(SkyAccountAction.Logout);
        SkyCheck.Click += async (_, _) => await SkyAccountOperationAsync(_skyAccount == null ? SkyAccountAction.Query : SkyAccountAction.Check);
        SkyProfiles.SelectionChanged += async (_, _) =>
        {
            if (_skySync || !SkyIdle || SkyProfiles.SelectedItem is not SkydiveProfile next || next.Id == _skyProfile?.Id) return;
            SkySync(() => SkyProfiles.SelectedItem = _skyProfile);
            if (await SkyDiscardAsync()) LoadSkyProfile(next);
        };
        SkyNew.Click += async (_, _) => { if (SkyIdle && await SkyDiscardAsync()) LoadSkyProfile(null, SkySelectedChannel?.Id); };
        SkyDelete.Click += async (_, _) =>
        {
            if (!SkyIdle || _skyProfile is not { } item || !await SkyConfirmAsync($"删除「{item.Name}」及其常用指令？", "删除")) return;
            await SaveSkyAsync("sky-profile", name: JsonSerializer.Serialize(new SkyProfileEdit(item.Id, null)));
        };
        SkyChannel.SelectionChanged += (_, _) =>
        {
            if (!_skySync) EndLocalSky();
            if (_skySync || !SkyIdle) return;
            SkyTask.Text = "";
            SkyEditStatus.Text = "请核对目标通道并重新填写指令。";
            SkyEditChanged();
        };
        SkySave.Click += async (_, _) => await SaveSkyProfileAsync(SkyTask.Text.Trim());
        SkyForget.Click += async (_, _) => await SaveSkyProfileAsync("");
        SkyName.TextChanged += (_, _) => SkyEditChanged();
        SkyExe.TextChanged += (_, _) => SkyEditChanged();
        SkyTask.TextChanged += (_, _) => SkyEditChanged();
        SkyStrategy.SelectionChanged += (_, _) => SkyEditChanged();
        SkyHorizontal.ValueChanged += (_, _) => SkyEditChanged();
        SkyVertical.ValueChanged += (_, _) => SkyEditChanged();
        SkyInvert.Toggled += (_, _) => SkyEditChanged();
        SkyRealtimeModel.TextChanged += (_, _) => SkyEditChanged(true);
        SkyEffort.SelectionChanged += (_, _) => SkyEditChanged(true);
        WireLocalSky();
        SkyStop.Click += (_, _) => { EndLocalSky(); _skyOperation?.Cancel(); SkyPage.StopSky(); };
        SkyReload.Click += async (_, _) =>
        {
            if ((_skyDirty || _skyEngineDirty) && !await SkyConfirmAsync("重新读取将丢弃未保存的窗口和模型设置。", "重新读取")) return;
            await ReloadSkyAsync();
        };
        SkyOpenSurface.Click += async (_, _) =>
        {
            if (!SkyIdle || SkySelectedChannel is not { } channel) return;
            if (_skyDirty || _skyEngineDirty) { SkyResult.Text = "请先保存修改，或重新读取配置。"; return; }
            EndLocalSky();
            int generation = _skyGeneration;
            try { await SkyPage.OpenSkyGraphicsAsync(channel.Id); }
            catch (Exception error)
            {
                if (_skyActive && generation == _skyGeneration)
                {
                    FailureLog.Write("sky.settings-open-graphics", code: error.HResult, localOnly: true, coalesce: true);
                    SkyResult.Text = "无法打开画面，请检查通道和后台图形授权。";
                }
            }
        };
    }

    private void SkyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_unloaded || e.PropertyName is not (nameof(ISkydivePage.SkyBasis) or nameof(ISkydivePage.SkyBusy))) return;
        SyncSkydiveNav();
        if (!_skyActive) return;
        if (_skyLocal != null && !LocalSkyCurrent(_skyLocal)) EndLocalSky();
        if (!_skySaving && !SkyIdle && _skyEditor != null &&
            (SkyPage.SkyBasis?.Epoch != _skyEditor.Epoch || SkyPage.SkyBasis?.Version != _skyEditor.Version))
        {
            _skyOperation?.Cancel();
            _skyAccount = null;
            SkyAccount.Text = "后台或配置已变化，请重新读取后核对。";
            SkyResult.Text = "已保留当前草稿，暂停提交。";
        }
        UpdateSky();
    }

    private void SkyEditChanged(bool engine = false)
    {
        if (_skySync || !_skyActive || _unloaded) return;
        if (engine) _skyEngineDirty = true; else _skyDirty = true;
        SkyPage.SkyDraft(_skyDirty || _skyEngineDirty);
        UpdateSky();
    }

    private async Task<bool> SkyConfirmAsync(string text, string button)
    {
        int generation = _skyGeneration;
        var basis = SkyPage.SkyBasis;
        try
        {
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "Skydive", Content = text,
                PrimaryButtonText = button, CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            return await dialog.ShowAsync() == ContentDialogResult.Primary && _skyActive && !_unloaded &&
                generation == _skyGeneration && basis != null && basis == SkyPage.SkyBasis;
        }
        catch (Exception error)
        {
            if (_skyActive && !_unloaded && generation == _skyGeneration && error is not OperationCanceledException)
                FailureLog.Write("sky.settings-confirm-dialog", code: error.HResult, localOnly: true, coalesce: true);
            return false;
        }
    }

    private Task<bool> SkyDiscardAsync() => _skyDirty ? SkyConfirmAsync("切换配置将丢弃当前窗口草稿。", "切换") : Task.FromResult(true);

    private async Task ToggleSkyAsync(string key, ToggleSwitch toggle)
    {
        if (_skySync || !_skyActive) return;
        if (SkyIdle) await SaveSkyAsync(key, toggle.IsOn);
        else SyncSkySwitches();
    }

    private void SyncSkySwitches() => SkySync(() =>
    {
        SkyControlEnabled.IsOn = SkyConfig.ControlEnabled;
        SkyExternalEnabled.IsOn = SkyConfig.ExternalEnabled;
        SkyVoiceEnabled.IsOn = SkyConfig.VoiceEnabled;
    });

    private void SkySync(Action set)
    {
        var previous = _skySync;
        _skySync = true;
        try { set(); } finally { _skySync = previous; }
    }

    private void EnterSkydive()
    {
        if (_skyActive || _unloaded || !SkyConfig.Enabled) return;
        _skyActive = true;
        _ = ReloadSkyAsync();
    }

    private void LeaveSkydive()
    {
        if (!_skyActive) return;
        _skyActive = false;
        EndLocalSky();
        ++_skyGeneration;
        ++_voiceDeviceList;
        _skyOperation?.Cancel();
        _skyOperation = null;
        _skyAccount = null;
        _skyEditor = null;
        _skyProfiles = new();
        _skyProfile = null;
        SkyPage.SkyDraft(false);
        _skyEngineDirty = _skyDirty = false;
        SkyLiveBar.Visibility = Visibility.Collapsed;
        SkyTask.Text = SkyAccount.Text = "";
        SkyProfiles.ItemsSource = SkyChannel.ItemsSource = null;
    }

    private async Task ReloadSkyAsync()
    {
        if (!_skyActive || _skyOperation != null || _skySaving || SkyPage.SkyBasis is not { } basis) return;
        EndLocalSky();
        int generation = ++_skyGeneration;
        var timeout = TimeSpan.FromSeconds(25);
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        using var cancel = new CancellationTokenSource(timeout);
        _skyOperation = cancel;
        _skyAccount = null;
        UpdateSky();
        try
        {
            var profiles = await SkyPage.ReadSkyProfilesAsync(basis, cancel.Token);
            if (!_skyActive || generation != _skyGeneration || cancel.IsCancellationRequested) return;
            _skyEditor = basis;
            _skyProfiles = profiles;
            SyncSkySwitches();
            SyncSkyEngine();
            SkySync(() => SkyChannel.ItemsSource = SkyPage.SkyChannels);
            var hint = _skyHint;
            _skyHint = null;
            var matches = profiles.Profiles.Where(p => hint == null || SameSkyChannel(p.ChannelId, hint)).ToArray();
            LoadSkyProfile(matches.FirstOrDefault(p => p.Id == profiles.DriveProfileId) ?? (matches.Length == 1 ? matches[0] : null), hint);
            SkyResult.Text = "";
            _ = RefreshVoiceDevicesAsync();
        }
        catch (Exception error)
        {
            if (generation == _skyGeneration)
            {
                // Stop and the read deadline share this source. Suppress early, locally requested cancellation.
                if (error is not OperationCanceledException || !cancel.IsCancellationRequested || Environment.TickCount64 >= deadline)
                    FailureLog.Write("sky.settings-reload", code: error.HResult, localOnly: true, coalesce: true);
                SkyResult.Text = "未能完整读取窗口配置，请检查后台并重新读取。";
            }
            return;
        }
        finally
        {
            if (generation == _skyGeneration) { _skyOperation = null; UpdateSky(); }
        }
        if (_skyActive && generation == _skyGeneration) await SkyAccountOperationAsync(SkyAccountAction.Query);
    }

    private void SyncSkyEngine()
    {
        SkySync(() =>
        {
            SkyRealtimeModel.Text = SkyConfig.RealtimeModel;
            SkyEffort.SelectedItem = SkyEffort.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag as string == SkyConfig.ReasoningEffort);
        });
        _skyEngineDirty = false;
        SkyPage.SkyDraft(_skyDirty);
    }

    private string SkyCurrentTemplate => _skyProfile?.TemplateFor(SkySelectedChannel?.Id) ?? "";

    private static bool SameSkyChannel(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void LoadSkyProfile(SkydiveProfile? profile, string? hint = null)
    {
        EndLocalSky();
        _skyDirty = false;
        SkyPage.SkyDraft(_skyEngineDirty);
        _skyProfile = profile;
        SkySync(() =>
        {
            SkyProfiles.ItemsSource = _skyProfiles.Profiles.OrderByDescending(p => hint != null && SameSkyChannel(p.ChannelId, hint)).ToArray();
            SkyProfiles.SelectedItem = profile;
            SkyName.Text = profile?.Name ?? "";
            SkyExe.Text = profile?.ProcessExe ?? "";
            SkyStrategy.SelectedItem = SkyStrategy.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag as string == (profile?.Strategy ?? "auto"));
            SkyHorizontal.Value = profile?.Horizontal ?? 100;
            SkyVertical.Value = profile?.Vertical ?? 100;
            SkyInvert.IsOn = profile?.Invert == true;
            string channel = profile?.ChannelId ?? hint ?? "";
            SkyChannel.SelectedItem = SkyPage.SkyChannels.FirstOrDefault(c => SameSkyChannel(c.Id, channel));
            SkyTask.Text = SkyCurrentTemplate;
        });
        SkyEditStatus.Text = profile != null && SkySelectedChannel == null ? "原通道已不存在或不是本机通道，请重新选择。" :
            profile != null && profile.Id == _skyProfiles.DriveProfileId ? "共享前需要再次确认本次指令和权限。" : "保存后可在开始共享前选择是否使用本次指令。";
        UpdateSky();
    }


    private async Task SaveSkyProfileAsync(string template)
    {
        if (!SkyIdle) return;
        if (template.Length > 800 || template.Any(char.IsControl)) { SkyEditStatus.Text = "实时任务最多 800 字，请移除换行等控制字符。"; return; }
        var name = SkyName.Text.Trim();
        var exe = SkyExe.Text.Trim();
        if (SkySelectedChannel is not { } channel) { SkyEditStatus.Text = "请先选择所属通道。"; return; }
        if (name.Length == 0 || _skyProfiles.Profiles.Any(p => p.Id != _skyProfile?.Id && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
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
        var value = new SkyWindowProfile(profile.Id, profile.Name, profile.ChannelId, profile.ProcessExe, profile.Strategy,
            profile.Horizontal, profile.Vertical, profile.Invert, profile.InstructionTemplate);
        await SaveSkyAsync("sky-profile", name: JsonSerializer.Serialize(new SkyProfileEdit(profile.Id, value)), select: profile.Id);
    }

    internal static string MaskSkyAccount(CodexAccount account)
    {
        var id = account.Identity;
        return id.Length < 5 ? "***" : $"{id[0]}***{id[^2..]}";
    }

}
