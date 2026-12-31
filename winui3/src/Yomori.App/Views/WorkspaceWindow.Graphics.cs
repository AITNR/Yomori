using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly ToggleSwitch _graphics = new() { Header = "允许工作区图形宿主" };
    private readonly ComboBox _displayChannel = new() { Header = "远程画面通道", Width = 250 };
    private readonly ComboBox _mode = new() { Header = "显示方式", Width = 240 };
    private readonly TextBlock _displayState = Text(14);
    private readonly Dictionary<Guid, WorkspaceDisplay> _displays = new();
    private ProfileChannel[] _displayTargets = [];
    private ProfileChannel DisplayTarget => _displayTargets.ElementAtOrDefault(_displayChannel.SelectedIndex)
        ?? throw new InvalidOperationException("请从工作区配置中选择已启用的通道。");
    private void AddGraphicsControls()
    {
        _mode.ItemsSource = new[] { "ActiveX 原生窗口", "ActiveX 纹理只读预览", "FreeRDP AVC444 只读预览", "显存直传只读预览" };
        _mode.SelectedIndex = 1;
        _online.Children.Add(Row(_displayChannel, _mode));
        _online.Children.Add(Row(ButtonFor("连接画面", ConnectGraphicsAsync), ButtonFor("接回画面", ReattachAsync),
            ButtonFor("隐藏画面", HideGraphicsAsync), ButtonFor("断开连接", DisconnectGraphicsAsync)));
        _online.Children.Add(_displayState);
    }
    private void RenderGraphics(Snapshot view)
    {
        var old = _displayTargets.ElementAtOrDefault(_displayChannel.SelectedIndex)?.Id;
        _displayTargets = (view.Profile?.Channels ?? []).Where(c => c.Enabled).ToArray();
        _displayChannel.ItemsSource = _displayTargets.Select(c => c.Name + " · " + c.Id).ToArray();
        _displayChannel.SelectedIndex = Array.FindIndex(_displayTargets, c => c.Id == old);
        var surfaces = view.Surfaces ?? [];
        foreach (var (id, display) in _displays.ToArray())
            if (surfaces.All(s => s.Instance != id) || display.Epoch != view.Position.Epoch) display.Close();
        _displayState.Text = !view.AllowGraphics ? "图形宿主未授权" : surfaces.Length == 0 ? "暂无图形连接" :
            string.Join(Environment.NewLine, surfaces.Select(s => $"{s.Channel} · PID {s.Pid} · {SurfaceLabel(s)}"));
    }
    internal static string SurfaceLabel(SurfaceView surface) => surface.Error ?? (surface.State switch
    {
        "starting" => "正在启动", "ready" => "已准备，尚未连接", "authorizing" => "正在核对凭据",
        "waiting-frame" => "等待 AVC444 直显首帧", "presenting" => "AVC444 GPU 已呈现",
        "connecting" => "正在连接", "connected" when surface.Mode == "direct_gpu" => "基础连接已建立，直传状态请查看画面窗口",
        "connected" when surface.Mode == "embedded" => "已连接，等待查看",
        "connected" => surface.LoggedIn ? "已登录" : "已连接，等待登录确认",
        "closing" => "正在断开", "disconnected" => "已断开", _ => "连接状态待核实"
    });
    private void ReleaseDisplays()
    {
        foreach (var display in _displays.Values.ToArray()) display.Close();
    }
    private async Task<bool> ConfirmGraphicsAsync(string title, string content)
    {
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = title, Content = content,
            PrimaryButtonText = "确认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
    private async Task ConnectGraphicsAsync()
    {
        if (!View.AllowGraphics) throw new InvalidOperationException("请在后端启动时允许工作区图形宿主。");
        var target = DisplayTarget;
        var mode = _mode.SelectedIndex switch { 0 => "mstscax", 1 => "mstscax_capture", 2 => "embedded", 3 => "direct_gpu", _ => throw new InvalidOperationException("请选择画面模式。") };
        var epoch = View.Position.Epoch;
        var version = View.Profile!.Version;
        var current = View.Surfaces?.SingleOrDefault(s => s.Channel == target.Id);
        if (current != null && (current.State != "ready" || current.Mode != mode))
            throw new InvalidOperationException("已有连接，请接回原画面或先断开。");
        var note = mode == "direct_gpu" ? " 仅限配置匹配的本机通道，需要可信证书和配套独立代理。接回画面时将启动该会话的桌面采集。" : mode == "embedded" ? " FreeRDP 需要受信任的服务器证书和 AVC444 GPU 直显支持。" : "";
        if (!await ConfirmGraphicsAsync("连接到所选工作区通道？", $"{target.Host} · {target.Account} · {target.Width} × {target.Height}\n{_mode.SelectedItem}。连接可能切换现有会话。{note}")) return;
        var instance = current?.Instance ?? Guid.NewGuid();
        if (current == null)
            await SendAsync(new("surface-prepare", instance, View.Revision, Name: mode, Channel: target.Id, Version: version, Enabled: true));
        for (int i = 0; i < 25; i++)
        {
            if (View.Position.Epoch != epoch || View.Profile?.Version != version) throw new InvalidOperationException("后台或配置已改变，请重新核对目标。");
            var prepared = View.Surfaces?.SingleOrDefault(s => s.Instance == instance);
            if (prepared is not { State: "starting" }) break;
            await Task.Delay(250, _closed.Token);
            await RefreshAsync();
        }
        var ready = View.Surfaces?.SingleOrDefault(s => s.Instance == instance && s.State == "ready");
        if (ready == null || View.Position.Epoch != epoch) throw new InvalidOperationException("图形进程尚未就绪，请查看工作区状态。");
        await SendAsync(new("surface-connect", Guid.NewGuid(), View.Revision, Name: mode, Channel: target.Id,
            Version: version, Instance: instance, Enabled: true));
        ShowDisplay(ready);
    }
    private SurfaceView ExistingSurface()
    {
        var target = DisplayTarget;
        return View.Surfaces?.SingleOrDefault(s => s.Channel == target.Id) ?? throw new InvalidOperationException("此通道没有图形进程。");
    }
    private Task ReattachAsync() { ShowDisplay(ExistingSurface()); return Task.CompletedTask; }
    private Task HideGraphicsAsync()
    {
        if (_displays.TryGetValue(ExistingSurface().Instance, out var display)) display.Close();
        return Task.CompletedTask;
    }
    private async Task DisconnectGraphicsAsync()
    {
        var surface = ExistingSurface();
        if (await ConfirmGraphicsAsync("断开此通道？", $"{surface.Channel} · 将关闭图形进程，不注销远程账户。"))
            await SendAsync(new("surface-close", Instance: surface.Instance, Channel: surface.Channel, Enabled: true));
    }
    private void ShowDisplay(SurfaceView surface)
    {
        if (!_displays.TryGetValue(surface.Instance, out var window))
        {
            window = new WorkspaceDisplay(_client, View.Position.Epoch, surface);
            _displays.Add(surface.Instance, window);
            window.Closed += (_, _) => _displays.Remove(surface.Instance);
        }
        window.Activate();
    }
}
