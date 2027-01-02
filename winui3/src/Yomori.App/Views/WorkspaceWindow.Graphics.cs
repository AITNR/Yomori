using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly ToggleSwitch _manualAccess = new() { Header = "允许单路窗口手动输入" };
    private readonly ToggleSwitch _graphics = new() { Header = "允许工作区图形宿主" };
    private readonly ComboBox _displayChannel = new() { Header = "远程画面通道", Width = 250 };
    private readonly ComboBox _mode = new() { Header = "显示方式", Width = 240 };
    private readonly ToggleSwitch _observePicture = new() { Header = "后台画面静止提醒（FreeRDP AVC444）", IsEnabled = false };
    private bool _syncObservation;
    private SurfaceView? ObservationSurface => _view?.Surfaces?.FirstOrDefault(s => s.Mode == "embedded" &&
        s.Channel == _displayTargets.ElementAtOrDefault(_displayChannel.SelectedIndex)?.Id);
    private void SyncObservation()
    {
        var surface = ObservationSurface;
        _syncObservation = true;
        try
        {
            _observePicture.IsOn = surface?.BackgroundPicture == true;
            _observePicture.IsEnabled = _observePicture.IsOn || surface is { State: "connected" or "presenting", Error: null };
        }
        finally { _syncObservation = false; }
    }
    private async Task ChangeObservationAsync(bool enabled)
    {
        var surface = ObservationSurface ?? throw new InvalidOperationException("请先选择已连接的 FreeRDP AVC444 通道。");
        var epoch = View.Position.Epoch;
        var version = View.Profile?.Version;
        if (enabled && !await ConfirmGraphicsAsync("允许后台继续解码并检查画面？",
            $"通道 {surface.Channel}。隐藏画面或仅退出界面后仍会采样，增加 GPU 和网络占用。关闭开关或断开连接后结束。")) return;
        if (epoch != View.Position.Epoch || ObservationSurface?.Instance != surface.Instance)
            throw new InvalidOperationException("后台或所选通道已改变，请重新核对。");
        await SendAsync(new("surface-observe", Channel: surface.Channel, Instance: surface.Instance, Version: version, Enabled: enabled));
    }
    private readonly TextBlock _displayState = Text(14);
    private readonly Dictionary<Guid, WorkspaceDisplay> _displays = new();
    private WorkspaceDisplay? _board;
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
        _online.Children.Add(Row(ButtonFor("加入多画面", JoinBoardAsync), ButtonFor("弹出单路", PopOutAsync),
            ButtonFor("核对外部连接", () => ConnectGraphicsAsync(true))));
        _online.Children.Add(Text(13, "多画面最多四路，点击小画面切换主画面。ActiveX 纹理和 FreeRDP 可同时在多画面和单路显示。显存直传切换前会先释放原显示。"));
        _displayChannel.SelectionChanged += (_, _) => SyncObservation();
        _observePicture.Toggled += async (_, _) =>
        {
            if (_syncObservation || _rendering) return;
            var enabled = _observePicture.IsOn;
            try { await GuardAsync(() => ChangeObservationAsync(enabled)); }
            finally { SyncObservation(); }
        };
        _online.Children.Add(_observePicture);
        _online.Children.Add(Text(13, "仅限当前连接。关闭界面后继续解码，每 5 秒检查局部亮度。连续 60 秒基本不变时提示，不保存截图、不停止任务。"));
        _online.Children.Add(_displayState);
    }
    private void RenderGraphics(Snapshot view)
    {
        var old = _displayTargets.ElementAtOrDefault(_displayChannel.SelectedIndex)?.Id;
        _displayTargets = (view.Profile?.Channels ?? []).Where(c => c.Enabled).ToArray();
        _displayChannel.ItemsSource = _displayTargets.Select(c => c.Name + " · " + c.Id).ToArray();
        _displayChannel.SelectedIndex = Array.FindIndex(_displayTargets, c => c.Id == old);
        SyncObservation();
        var surfaces = view.Surfaces ?? [];
        if (_board is { } board)
        {
            if (board.Epoch == view.Position.Epoch) board.Reconcile(surfaces); else board.Close();
        }
        foreach (var (id, display) in _displays.ToArray())
            if (surfaces.All(s => s.Instance != id) || display.Epoch != view.Position.Epoch) display.Close();
        _displayState.Text = !view.AllowGraphics ? "图形宿主未授权" : surfaces.Length == 0 ? "暂无图形连接" :
            string.Join(Environment.NewLine, surfaces.Select(s => $"{s.Channel} · PID {s.Pid} · {s.Viewers} 个视图 · {SurfaceLabel(s)}{(s.BackgroundPicture ? s.PictureFresh ? " · 后台监测中" : " · 后台等待有效样本" : "")}{(s.PictureQuiet ? " · 画面至少 60 秒基本未变，请核对任务" : "")}"));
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
        _board?.Close();
        foreach (var display in _displays.Values.ToArray()) display.Close();
    }
    private async Task<bool> ConfirmGraphicsAsync(string title, string content)
    {
        var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = title, Content = content,
            PrimaryButtonText = "确认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
    private Task ConnectGraphicsAsync() => ConnectGraphicsAsync(false);
    private async Task ConnectGraphicsAsync(bool external)
    {
        if (!View.AllowGraphics) throw new InvalidOperationException("请在后端启动时允许工作区图形宿主。");
        var target = DisplayTarget;
        var mode = _mode.SelectedIndex switch { 0 => "mstscax", 1 => "mstscax_capture", 2 => "embedded", 3 => "direct_gpu", _ => throw new InvalidOperationException("请选择画面模式。") };
        var epoch = View.Position.Epoch;
        var version = View.Profile!.Version;
        var current = View.Surfaces?.SingleOrDefault(s => s.Channel == target.Id);
        if (current != null && ((!external && current.State != "ready") || current.Mode != mode))
            throw new InvalidOperationException("已有连接，请接回原画面或先断开。");
        var note = mode == "direct_gpu" ? " 仅限配置匹配的本机通道，需要可信证书和配套独立代理。接回画面时将启动该会话的桌面采集。" : mode == "embedded" ? " FreeRDP 需要受信任的服务器证书和 AVC444 GPU 直显支持。" : "";
        var instance = current?.Instance ?? Guid.NewGuid();
        var revision = View.Revision;
        string? invite = null;
        string notice = "";
        try
        {
            if (external)
            {
                var claim = await ReadAsync(new("surface-invite", Revision: revision, Instance: instance,
                    Channel: target.Id, Name: mode, Version: version), epoch);
                var parts = claim.ObjectId?.Split(':');
                if (parts is not ["connect" or "disconnect", var code] || !Guid.TryParseExact(code, "N", out var key) || key == Guid.Empty)
                    throw new InvalidOperationException("未收到有效的外部申请，请重新核对。");
                invite = code;
                notice = $"外部确认码 {code}\n请与发起人核对完整确认码。对方只能查询请求是否已受理。\n";
                if (parts[0] == "disconnect")
                {
                    if (current == null) throw new InvalidOperationException("原连接不存在。");
                    if (await ConfirmGraphicsAsync("同意外部断开申请？", notice + $"{target.Host} · {target.Account} · {target.Id}\n将关闭当前画面，不注销远程账户。"))
                    {
                        if (View.Position.Epoch != epoch) throw new InvalidOperationException("后台已重启，请重新核对。");
                        await SendAsync(new("surface-close", Revision: revision, Target: invite, Name: mode, Instance: instance,
                            Channel: target.Id, Version: version, Enabled: true));
                    }
                    return;
                }
            }
            var prompt = await ReadAsync(new("surface-prompt", Revision: revision, Target: invite, Instance: instance, Channel: target.Id,
                Name: mode, Version: version), epoch);
            if (!Guid.TryParseExact(prompt.ObjectId, "N", out var operation) || operation == Guid.Empty)
                throw new InvalidOperationException("未收到画面确认编号，请重新接入。");
            var dialog = new ContentDialog { XamlRoot = Content.XamlRoot, Title = external ? "同意外部连接申请？" : "连接到所选工作区通道？",
                Content = notice + $"{target.Host} · {target.Account} · {target.Width} × {target.Height}\n{_mode.SelectedItem}。请在申请发起后 60 秒内确认。连接可能切换现有会话。{note}",
                PrimaryButtonText = "确认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (!await ConfirmConnectionAsync(dialog, operation, epoch)) return;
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
            await SendAsync(new("surface-connect", operation, revision, Name: mode, Channel: target.Id,
                Version: version, Instance: instance, Enabled: true));
            ShowDisplay(ready);
        }
        finally
        {
            if (invite != null && !_closed.IsCancellationRequested && View.Position.Epoch == epoch)
            {
                try { await ReadAsync(new("decline-invite", Target: invite), epoch); }
                catch (Exception error) { FailureLog.Write("workspace.dismiss-invite", code: error.HResult, localOnly: true); }
            }
        }
    }
    private SurfaceView ExistingSurface()
    {
        var target = DisplayTarget;
        return View.Surfaces?.SingleOrDefault(s => s.Channel == target.Id) ?? throw new InvalidOperationException("此通道没有图形进程。");
    }
    private Task ReattachAsync() { ShowDisplay(ExistingSurface()); return Task.CompletedTask; }
    private async Task HideGraphicsAsync()
    {
        var id = ExistingSurface().Instance;
        if (_board?.Has(id) == true) await _board.RemoveAsync(id);
        if (_displays.TryGetValue(id, out var display)) await display.RemoveAsync(id);
    }
    private async Task<SurfaceView> TransferAsync(SurfaceView target, WorkspaceDisplay from)
    {
        var epoch = View.Position.Epoch;
        await from.RemoveAsync(target.Instance);
        await RefreshAsync();
        var current = View.Surfaces?.SingleOrDefault(s => s.Instance == target.Instance);
        if (View.Position.Epoch != epoch || current == null || current.Pid != target.Pid || current.Channel != target.Channel ||
            current.Mounted || current.State is "closing" or "disconnected" or "failed")
            throw new InvalidOperationException("原画面尚未释放或连接已改变，请核对后重新接回。");
        return current;
    }
    private async Task JoinBoardAsync()
    {
        var target = ExistingSurface();
        if (target.Mode is not ("mstscax_capture" or "embedded" or "direct_gpu"))
            throw new InvalidOperationException("此模式使用原生窗口，无法加入只读多画面。");
        if (_board?.Has(target.Instance) == true) { _board.Activate(); return; }
        if (_board?.Count >= 4) throw new InvalidOperationException("多画面已有四路，请先隐藏或弹出一路。");
        if (_displays.TryGetValue(target.Instance, out var popup))
        {
            if (target.Mode == "direct_gpu") target = await TransferAsync(target, popup);
        }
        else if (target.Mounted) throw new InvalidOperationException("此画面已在其他窗口中打开。");
        if (_board == null)
        {
            var board = new WorkspaceDisplay(_client, View.Position.Epoch, target, multi: true);
            _board = board;
            board.Closed += (_, _) => { if (_board == board) _board = null; };
        }
        else _board.Add(target);
        _board.Activate();
    }
    private async Task PopOutAsync()
    {
        var target = ExistingSurface();
        if (target.Mode == "direct_gpu" && _board?.Has(target.Instance) == true) target = await TransferAsync(target, _board);
        ShowDisplay(target);
    }
    private async Task DisconnectGraphicsAsync()
    {
        var surface = ExistingSurface();
        if (await ConfirmGraphicsAsync("断开此通道？", $"{surface.Channel} · 将关闭图形进程，不注销远程账户。"))
            await SendAsync(new("surface-close", Instance: surface.Instance, Channel: surface.Channel, Enabled: true));
    }
    private void ShowDisplay(SurfaceView surface)
    {
        if (surface.Mode == "direct_gpu" && _board?.Has(surface.Instance) == true) { _board.Activate(); return; }
        if (!_displays.TryGetValue(surface.Instance, out var window))
        {
            window = new WorkspaceDisplay(_client, View.Position.Epoch, surface, workspace: _id, allowInput: View.AllowInput &&
                View.Profile?.Channels.SingleOrDefault(c => c.Id == surface.Channel)?.InputLocked == false);
            _displays.Add(surface.Instance, window);
            window.Closed += (_, _) =>
            {
                if (_displays.GetValueOrDefault(surface.Instance) == window) _displays.Remove(surface.Instance);
            };
        }
        window.Activate();
    }
}
