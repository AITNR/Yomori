using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly ToggleSwitch _skyEnabled = new() { Header = "启用 Skydive" };
    private readonly ToggleSwitch _skyControl = new() { Header = "允许申请控制" };
    private readonly ToggleSwitch _skyExternal = new() { Header = "允许外部 MCP 客户端申请" };
    private readonly ToggleSwitch _skyVoice = new() { Header = "允许本机语音" };
    private readonly TextBlock _skyDevice = Text(13);

    private void AddSkyPreferences(StackPanel panel)
    {
        void Add(ToggleSwitch toggle, string key, string hint)
        {
            panel.Children.Add(toggle);
            panel.Children.Add(Text(13, hint));
            toggle.Toggled += async (_, _) =>
            {
                if (!_rendering) await GuardAsync(() => SavePreferenceAsync(key, toggle.IsOn));
            };
        }
        Add(_skyEnabled, "sky-enabled", "关闭时同时关闭控制、外部申请和语音。重新开启后需分别授权。");
        Add(_skyControl, "sky-control", "关闭时撤销外部申请。开启后仍需核对窗口和具体操作。");
        Add(_skyExternal, "sky-external", "授权客户端可申请连接、画面或输入。需要后台已启用相应能力，不能直接控制窗口。");
        Add(_skyVoice, "sky-voice", "只保存本机语音偏好，不开始录音。外部请求不能打开麦克风。");
        panel.Children.Add(ButtonFor("选择录音设备", SelectSkyDeviceAsync));
        panel.Children.Add(_skyDevice);
        panel.Children.Add(Text(16, "实时服务"));
        panel.Children.Add(_skyEngine);
        panel.Children.Add(Row(ButtonFor("选择模型", EditSkyEngineAsync),
            ButtonFor("查询账号", () => SkyAccountAsync(SkyAction.Query)),
            ButtonFor("登录", () => SkyAccountAsync(SkyAction.Login))));
        panel.Children.Add(Row(ButtonFor("测试实时连接", () => SkyAccountAsync(SkyAction.Check)),
            ButtonFor("注销", () => SkyAccountAsync(SkyAction.Logout))));
        panel.Children.Add(Text(13, "登录仅用于当前工作区。测试连接会访问实时服务，不发送窗口、指令或麦克风音频。"));
        panel.Children.Add(_skyLoginStatus);
    }

    private void RenderSkyPreferences(SkyPreferences? sky)
    {
        _skyEngine.Text = sky == null ? "" : $"{sky.Model} · 推理强度 {EffortLabel(sky.Effort)}";
        _skyEnabled.IsOn = sky?.Enabled == true;
        _skyControl.IsEnabled = _skyVoice.IsEnabled = _skyEnabled.IsOn;
        _skyControl.IsOn = sky?.Control == true;
        _skyExternal.IsEnabled = _skyEnabled.IsOn && _skyControl.IsOn;
        _skyExternal.IsOn = sky?.External == true;
        _skyVoice.IsOn = sky?.Voice == true;
        _skyDevice.Text = sky?.DeviceHash.Length > 0 ? "已指定设备。不可用时不会改用其他输入。" : "使用通讯默认麦克风，排除声卡线路输入。";
    }

    private async Task SelectSkyDeviceAsync()
    {
        var version = View.Profile!.Version;
        var current = View.Profile.Sky!.DeviceHash;
        SkyAudioInput[] devices;
        try { devices = await SkydiveMicrophone.ListAsync(); }
        catch (Exception error)
        {
            throw new InvalidOperationException("无法列出录音设备，请检查系统权限及同版本的 Skydive 组件。", error);
        }
        if (_closed.IsCancellationRequested) return;
        static string Hash(string id) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)));
        var choices = new ComboBox { Header = "主控录音设备", MaxWidth = 420 };
        choices.Items.Add("通讯默认麦克风");
        foreach (var device in devices) choices.Items.Add(device);
        int selected = Array.FindIndex(devices, d => Hash(d.Id) == current);
        choices.SelectedIndex = current.Length == 0 ? 0 : selected >= 0 ? selected + 1 : -1;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(choices);
        panel.Children.Add(Text(13, choices.SelectedIndex < 0 ? "原设备不可用。取消可保留原选择。" : "声卡线路输入可能包含系统声音。仅在明确需要时选择。"));
        var dialog = new ContentDialog { XamlRoot = _skyDevice.XamlRoot, Title = "选择录音设备", Content = panel,
            PrimaryButtonText = "保存", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || _closed.IsCancellationRequested) return;
        if (View.Profile?.Version != version || choices.SelectedIndex < 0) throw new InvalidOperationException("请刷新后重新选择录音设备。");
        var id = (choices.SelectedItem as SkyAudioInput)?.Id ?? "";
        if (id.Length > 0 && SkyAudioInput.Select(devices, id) == null) throw new InvalidOperationException("设备标识重复，请重新选择。");
        await SavePreferenceAsync("sky-device", name: id);
    }
}
