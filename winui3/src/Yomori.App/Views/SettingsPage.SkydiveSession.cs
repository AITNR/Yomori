using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Services;
using Yomori.ViewModels;

namespace Yomori.Views;

public sealed partial class SettingsPage
{
    private void UpdateSky()
    {
        if (!_skyActive || _unloaded) return;
        bool idle = SkyIdle;
        SkyLogin.IsEnabled = idle && _skyAccount == null;
        SkyLogout.IsEnabled = idle && _skyAccount != null;
        SkyCheck.Content = _skyAccount == null ? "查询账号" : "测试实时连接";
        SkyCheck.IsEnabled = idle && !_skyEngineDirty;
        SkyControlEnabled.IsEnabled = SkyVoiceEnabled.IsEnabled = SkySaveEngine.IsEnabled = idle;
        SkyExternalEnabled.IsEnabled = idle && SkyConfig.ControlEnabled;
        SkyMicrophone.IsEnabled = SkyRefreshInputs.IsEnabled = idle && SkyConfig.VoiceEnabled;
        SkyRealtimeModel.IsEnabled = SkyEffort.IsEnabled = idle;
        SkyProfiles.IsEnabled = idle && _skyProfiles.Profiles.Count > 0;
        SkyDelete.IsEnabled = idle && _skyProfile != null;
        SkyName.IsEnabled = SkyChannel.IsEnabled = SkyExe.IsEnabled = SkyNew.IsEnabled = idle;
        SkyStrategy.IsEnabled = SkyHorizontal.IsEnabled = SkyVertical.IsEnabled = SkyInvert.IsEnabled = idle;
        SkyTask.IsEnabled = SkySave.IsEnabled = idle;
        SkyForget.IsEnabled = idle && SkyCurrentTemplate.Length > 0;
        SkyReload.IsEnabled = !_skySaving && _skyOperation == null && SkyPage.SkyBasis != null;
        SkyOpenSurface.IsEnabled = idle && SkySelectedChannel != null;
        UpdateLocalSky(idle);
        bool busy = _skyOperation != null || SkyPage.SkyBusy || _skyLocal != null;
        SkyLiveBar.Visibility = busy || _skySaving ? Visibility.Visible : Visibility.Collapsed;
        SkyLiveText.Text = _skySaving ? "正在等候后台保存回执…" : SkyPage.SkyBusy ? "正在共享，点击立即停止可撤销本轮授权。" :
            _skyLocal is { } local ? local.Status : "正在核对配置和账号…";
        SkyStop.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task<bool> SaveSkyAsync(string key, bool? enabled = null, string? name = null, string? select = null)
    {
        if (_skySaving || SkyPage.SkyBasis is not { } basis || (key != "sky-enabled" && !SkyIdle))
        {
            SyncSkydiveNav();
            if (_skyActive) SyncSkySwitches();
            return false;
        }
        int generation = _skyGeneration;
        EndLocalSky();
        _skySaving = true;
        SyncSkydiveNav();
        UpdateSky();
        try
        {
            await SkyPage.SaveSkyAsync(basis, key, enabled, name);
            if (_unloaded || generation != _skyGeneration || SkyPage.SkyBasis is not { } updated || updated.Epoch != basis.Epoch) return false;
            if (key == "sky-enabled")
            {
                if (!SkyConfig.Enabled) { _skyHint = null; LeaveSkydive(); }
            }
            else if (key == "sky-profile")
            {
                // A successful write only confirms the command. Re-read the editor from the same Host.
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                var saved = await SkyPage.ReadSkyProfilesAsync(updated, cancel.Token);
                if (!_skyActive || generation != _skyGeneration) return false;
                _skyProfiles = saved;
                _skyEditor = updated;
                var channel = SkySelectedChannel?.Id;
                SkySync(() => SkyChannel.ItemsSource = SkyPage.SkyChannels);
                LoadSkyProfile(saved.Profiles.SingleOrDefault(p => p.Id == select), channel);
                SkyEditStatus.Text = select == null ? "已删除窗口配置。" : "后台已保存。共享前仍需核对目标、指令和权限。";
            }
            else
            {
                _skyEditor = updated;
                if (key == "sky-engine") SyncSkyEngine();
            }
            ShowSaveStatus();
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write("sky.settings-save", code: error.HResult, localOnly: true);
            if (!_unloaded && generation == _skyGeneration)
            {
                ShowSaveStatus(false);
                if (_skyActive) SkyResult.Text = "未确认设置保存结果，请先重新读取配置再决定是否重试。";
            }
            return false;
        }
        finally
        {
            _skySaving = false;
            if (!_unloaded && generation == _skyGeneration)
            {
                SyncSkydiveNav();
                if (_skyActive)
                {
                    SyncSkySwitches();
                    if (key is "sky-device" or "sky-voice") _ = RefreshVoiceDevicesAsync();
                    UpdateSky();
                }
            }
        }
    }

    private async Task SkyAccountOperationAsync(SkyAccountAction action)
    {
        if (!SkyIdle || SkyPage.SkyBasis is not { } basis) return;
        var previous = _skyAccount;
        if (action == SkyAccountAction.Logout && (previous == null ||
            !await SkyConfirmAsync($"注销 {MaskSkyAccount(previous)}？此登录由当前后台的界面共用。", "注销"))) return;
        if (!SkyIdle || previous != _skyAccount || basis != SkyPage.SkyBasis) return;
        EndLocalSky();
        int generation = _skyGeneration;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(action == SkyAccountAction.Login ? 180 :
            action == SkyAccountAction.Check ? 110 : 25));
        _skyOperation = cancel;
        _skyAccount = null;
        bool Current() => _skyActive && !_unloaded && generation == _skyGeneration && ReferenceEquals(_skyOperation, cancel);
        UpdateSky();
        SkyAccount.Text = action switch
        {
            SkyAccountAction.Login => "请在浏览器中完成登录。",
            SkyAccountAction.Logout => "正在注销…",
            SkyAccountAction.Check => "正在使用已保存的模型测试连接，不发送画面和音频…",
            _ => "正在核对登录状态…"
        };
        try
        {
            var account = await SkyPage.SkyAccountAsync(basis, action, previous,
                text => { if (Current() && !cancel.IsCancellationRequested) SkyAccount.Text = text; }, cancel.Token);
            cancel.Token.ThrowIfCancellationRequested();
            if (!Current()) return;
            _skyAccount = account;
            SkyAccount.Text = account == null ? action == SkyAccountAction.Logout ? "已注销。" : "尚未登录。" :
                "已登录 ChatGPT · " + MaskSkyAccount(account) + (action == SkyAccountAction.Check ? " · " + SkyAccount.Text : "");
        }
        catch (Exception error)
        {
            FailureLog.Write("sky.settings-account", code: error.HResult, localOnly: true);
            if (Current()) SkyAccount.Text = error switch
            {
                CodexFailure known => known.Message,
                OperationCanceledException => "已取消、超时或后台已变化，请重新查询账号。",
                _ => "无法确认登录或连接状态，请检查后台、专用实时组件和网络后重新查询。"
            };
        }
        finally { if (Current()) { _skyOperation = null; UpdateSky(); } }
    }

    private async Task RefreshVoiceDevicesAsync()
    {
        if (!_skyActive || SkyPage.SkyBasis is not { } basis) return;
        int request = ++_voiceDeviceList;
        SkyRefreshInputs.Visibility = SkyMicrophone.Visibility = SkyConfig.VoiceEnabled ? Visibility.Visible : Visibility.Collapsed;
        SkySync(() => SkyMicrophone.ItemsSource = null);
        SkyVoiceStatus.Text = SkyConfig.VoiceEnabled ? "正在读取录音设备…" : "语音已关闭。";
        if (!SkyConfig.VoiceEnabled) return;
        try
        {
            var devices = await SkydiveMicrophone.ListAsync();
            if (!_skyActive || request != _voiceDeviceList || SkyPage.SkyBasis?.Settings != basis.Settings) return;
            var hash = basis.Settings.DeviceHash;
            var selected = devices.SingleOrDefault(d => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(d.Id))) == hash);
            SkySync(() =>
            {
                SkyMicrophone.ItemsSource = new SkyAudioInput[] { new("", "通讯默认麦克风", 0) }.Concat(devices).ToArray();
                if (hash.Length == 0) SkyMicrophone.SelectedIndex = 0;
                else SkyMicrophone.SelectedItem = selected;
            });
            SkyVoiceStatus.Text = selected?.Line == true ? "当前是声卡线路输入，可能包含系统声音。共享时需另行开麦。" :
                hash.Length != 0 && selected == null ? "指定设备不可用，本轮不会改用其他输入。" :
                "当前未采集声音。共享后需手动开麦，外部委派和连接测试均禁用麦克风。";
        }
        catch (Exception error)
        {
            if (_skyActive && request == _voiceDeviceList)
            {
                FailureLog.Write("sky.settings-voice-devices", code: error.HResult, localOnly: true, coalesce: true);
                SkyVoiceStatus.Text = "设备不可用或标识重复，请重新检查录音设备。";
            }
        }
    }
}
