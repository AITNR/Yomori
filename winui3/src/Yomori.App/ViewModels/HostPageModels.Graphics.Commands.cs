using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Yomori.Contracts;
using Yomori.Services;
using Yomori.Models;
using Yomori.Views;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels
{
    private static readonly (string Mode, string Label)[] GraphicsModes =
    [
        ("mstscax_capture", "ActiveX 纹理画面"), ("mstscax", "ActiveX 原生窗口"),
        ("embedded", "FreeRDP AVC444"), ("direct_gpu", "显存直传"), ("mstsc", "系统远程桌面")
    ];
    private bool _graphicsPrompting;
    private MstscPreviewWindow? _desktopPreview;

    private void PreviewDesktop(string id, Snapshot basis)
    {
        var workspace = _session.WorkspaceId;
        var epoch = basis.Position.Epoch;
        var desktop = basis.Desktop;
        var version = basis.Profile?.Version;
        if (workspace == Guid.Empty || epoch == Guid.Empty ||
            basis.Profile?.Policy is not { DesktopEnabled: true, HostPid: > 0 } policy ||
            desktop is not { Pid: int pid, Created: long created } || pid <= 0 || created <= 0)
            throw new InvalidOperationException("无法核实系统窗口或后台授权，请刷新后重试。");

        bool IsCurrent() => !_detached && !_graphicsClosing && !_graphicsHidden &&
            _session.WorkspaceId == workspace && GraphicsSnapshot is { } now && now.Position.Epoch == epoch &&
            now.Profile?.Policy is { DesktopEnabled: true } active && active.HostPid == policy.HostPid &&
            now.Profile.Version == version && now.Desktop == desktop && GraphicsDesktopMatches(id) &&
            GraphicsChannel(id) is { Enabled: true } && GraphicsSurface(id) == null;

        if (!IsCurrent()) throw new InvalidOperationException("系统窗口或授权已变化，请重新核对通道。");
        if (_desktopPreview is { } previous && previous.Reconcile())
        {
            if (previous.Channel == id) { previous.Activate(); return; }
            previous.Close();
        }
        var preview = new MstscPreviewWindow(id, new(pid, created), IsCurrent);
        _desktopPreview = preview;
        preview.Closed += (_, _) => { if (ReferenceEquals(_desktopPreview, preview)) _desktopPreview = null; };
        try { if (preview.Reconcile()) preview.Activate(); }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.graphics.preview.f9eef124", handledRoute: true);
            preview.Close(); throw;
        }
    }

    private bool GraphicsDesktopMatches(string id)
    {
        if (GraphicsSnapshot?.Desktop is not { } desktop || GraphicsChannel(id) is not { Host: { } endpoint } channel) return false;
        var parts = endpoint.Split(':');
        var port = 3389;
        if (parts.Length > 2 || parts.Length == 2 && !int.TryParse(parts[1], out port)) return false;
        return desktop.Port == port && string.Equals(RdpTargets.ForMstscClient(parts[0]), desktop.Host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(channel.Account, desktop.User, StringComparison.OrdinalIgnoreCase) &&
            channel.Width == desktop.Width && channel.Height == desktop.Height;
    }
    private static XamlRoot GraphicsRoot => App.MainWindow?.Content?.XamlRoot ?? throw new InvalidOperationException("窗口已关闭。");
    private static async Task<bool> GraphicsConfirmAsync(XamlRoot root, string title, object content)
    {
        var dialog = new ContentDialog { XamlRoot = root, Title = title, Content = content,
            PrimaryButtonText = "确认", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
    private async Task GuardGraphicsAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex)
        {
            FailureLog.Write("graphics.action", ex, localOnly: true);
            Report(ex is InvalidOperationException or InvalidDataException ? ex.Message : "未确认画面操作结果，请查看后台状态，勿重复操作。");
        }
    }
    private async Task<Reply> GraphicsSendAsync(Command command, Guid epoch, CancellationToken ct = default)
    {
        if (GraphicsSnapshot?.Position.Epoch != epoch) throw new InvalidOperationException("后台已变化，请重新确认。");
        var reply = await _session.SendForEpochAsync(command, epoch, ct);
        if (reply.Error is { } error) throw new InvalidOperationException(error.Message + " " + error.Action);
        if (reply.Position.Epoch != epoch || GraphicsSnapshot?.Position.Epoch != epoch)
            throw new InvalidOperationException("后台已变化，已丢弃过期回复。");
        return reply;
    }
    internal Task ConnectGraphicsAsync(string channelId, string? mode = null) =>
        RequestGraphicsAsync(channelId, mode, navigate: true);
    private Task RequestGraphicsAsync(string channelId, string? mode, bool navigate) => GuardGraphicsAsync(async () =>
    {
        if (_graphicsPrompting) throw new InvalidOperationException("请先完成正在进行的画面确认。");
        _graphicsPrompting = true;
        try { await ConnectGraphicsCoreAsync(channelId, mode, navigate); }
        finally { _graphicsPrompting = false; }
    });
    private async Task ConnectGraphicsCoreAsync(string id, string? mode, bool navigate)
    {
        if (GraphicsSnapshot is not { Profile: { } profile } snapshot || GraphicsChannel(id) is not { Enabled: true } target)
            throw new InvalidOperationException("请先接入后台并选择已启用的通道。");
        var epoch = snapshot.Position.Epoch;
        var current = GraphicsSurface(id);
        if (current != null && mode != null && current.Mode != mode) throw new InvalidOperationException("已有其他模式的连接，请先核对原画面。");
        if (current != null && current.State != "ready")
        {
            if (!GraphicsLive(current)) throw new InvalidOperationException(WorkspaceTile.SurfaceLabel(current));
            _graphicsPaused.Remove(SurfaceIdentityKey.Of(epoch, current));
            if (_graphicsOwners.TryGetValue(id, out var owner) && owner.Tile.Failed) owner.Owner.Detach();
            if (MstscaxCaptureWindow.Contains(id)) MstscaxCaptureWindow.Activate(id);
            else if (navigate) Navigate("ch:" + id);
            GraphicsChanged?.Invoke();
            return;
        }
        mode ??= current?.Mode;
        if (mode == null)
        {
            var canPreview = snapshot.Desktop?.Pid != null && profile.Policy?.DesktopEnabled == true && GraphicsDesktopMatches(id);
            var picker = new ComboBox
            {
                ItemsSource = GraphicsModes.Select(m => m.Mode == "mstsc" && canPreview ? "系统远程桌面（只读预览）" : m.Label).ToArray(),
                SelectedIndex = Math.Max(0, Array.FindIndex(GraphicsModes, m => m.Mode == profile.Preferences?.ClientMode)),
                MinWidth = 280
            };
            if (!await GraphicsConfirmAsync(GraphicsRoot, $"选择{target.Name}的显示方式", picker)) return;
            mode = GraphicsModes.ElementAtOrDefault(picker.SelectedIndex).Mode;
        }
        var label = GraphicsModes.SingleOrDefault(m => m.Mode == mode).Label ?? throw new InvalidOperationException("未知画面模式。");
        void CheckTarget()
        {
            if (_graphicsClosing || _graphicsHidden || GraphicsSnapshot is not { } s || s.Position.Epoch != epoch ||
                s.Profile?.Version != profile.Version || s.Revision != snapshot.Revision || GraphicsChannel(id) != target)
                throw new InvalidOperationException("后台、通道或配置已变化，请重新核对目标。");
        }
        CheckTarget();
        var desktop = mode == "mstsc";
        if (desktop && snapshot.Desktop?.Pid != null && current == null)
        {
            PreviewDesktop(id, snapshot);
            return;
        }
        if (desktop && (!GraphicsDesktopMatches(id) || snapshot.Desktop?.Pid != null || current != null))
            throw new InvalidOperationException("系统远程桌面目标与本通道不匹配，或已存在窗口。请核对后台授权、账户和尺寸。");
        if (!desktop && !snapshot.AllowGraphics) throw new InvalidOperationException("本次后台未授权图形连接，请在设置中授权后重新接入。");
        var instance = current?.Instance ?? Guid.NewGuid();
        var prompt = await GraphicsSendAsync(desktop ? new("desktop-prompt", Revision: snapshot.Revision) :
            new("surface-prompt", Revision: snapshot.Revision, Instance: instance, Channel: id, Name: mode, Version: profile.Version), epoch);
        if (!Guid.TryParseExact(prompt.ObjectId, "N", out var operation) || operation == Guid.Empty)
            throw new InvalidOperationException("未取得有效的确认编号。");
        bool submitted = false;
        try
        {
            var note = mode switch
            {
                "direct_gpu" => "需要可信证书及同一目标的独立代理，挂接将采集该桌面。",
                "embedded" => "需要可信证书及 AVC444 GPU 直显支持。",
                "mstsc" => $"系统远程桌面端口 {snapshot.Desktop!.Port}。",
                "mstscax" => "请在独立原生窗口中查看。",
                _ => "通过窗口捕获显示。"
            };
            if (!await GraphicsConfirmAsync(GraphicsRoot, "确认连接通道？",
                $"{target.Name} · {target.Host} · {target.Account} · {target.Width} × {target.Height} · {label}。{note}连接可能切换已有会话，请在 60 秒内确认。")) return;
            CheckTarget();
            if (desktop)
            {
                if (snapshot.Desktop != GraphicsSnapshot?.Desktop) throw new InvalidOperationException("系统窗口目标已改变。");
                submitted = true;
                await GraphicsSendAsync(new("open-desktop", operation, snapshot.Revision, Enabled: true), epoch);
                return;
            }
            if (current == null)
                await GraphicsSendAsync(new("surface-prepare", instance, snapshot.Revision, Name: mode, Channel: id, Version: profile.Version, Enabled: true), epoch);
            for (int i = 0; i < 25; i++)
            {
                CheckTarget();
                var prepared = GraphicsSurface(id);
                if (prepared is { State: "ready" } && prepared.Mode == mode && prepared.Instance == instance && prepared.Pid > 0)
                {
                    submitted = true;
                    await GraphicsSendAsync(new("surface-connect", operation, snapshot.Revision, Name: mode, Channel: id,
                        Version: profile.Version, Instance: instance, Enabled: true), epoch);
                    if (GraphicsSurface(id) is not { } connected || connected.Instance != instance || connected.Mode != mode ||
                        connected.State is "closing" or "failed" or "disconnected" || connected.Error != null)
                        throw new InvalidOperationException("未核实原画面，未切换通道，请核对连接状态。");
                    if (navigate) Navigate("ch:" + id);
                    return;
                }
                if (prepared != null && (prepared.Instance != instance || prepared.State != "starting")) break;
                await Task.Delay(250);
                await _session.RefreshAsync();
            }
            await GraphicsSendAsync(new("operation", instance), epoch);
            throw new InvalidOperationException("已核实原操作记录，图形进程尚未就绪，未重发连接。");
        }
        finally
        {
            if (!submitted && GraphicsSnapshot?.Position.Epoch == epoch)
                await GraphicsSendAsync(new("dismiss-desktop", Instance: operation), epoch);
        }
    }
    Task ISurfacePage.DisconnectAsync(string id, XamlRoot root) => GuardGraphicsAsync(async () =>
    {
        if (GraphicsKey(id) is not { } key) throw new InvalidOperationException("连接已失效。");
        if (!await GraphicsConfirmAsync(root, "断开此通道？", $"将关闭 {GraphicsName(id)} 的图形连接，远程账户保持登录。")) return;
        if (GraphicsKey(id) != key) throw new InvalidOperationException("原画面已变化，未断开。");
        if (_graphicsOwners.TryGetValue(id, out var owner)) owner.Owner.Revoke();
        await GraphicsSendAsync(new("surface-close", Instance: key.Instance, Channel: id, Enabled: true), key.Epoch);
    });
    Task ISurfaceCell.ToggleMuteAsync(SurfaceIdentityKey key) => GuardGraphicsAsync(async () =>
    {
        if (!GraphicsCurrent(key) || GraphicsSurface(key.Channel) is not { } view) throw new InvalidOperationException("原画面已变化。");
        var reply = await GraphicsSendAsync(new("surface-mute", Name: key.Mode, Channel: key.Channel, Instance: key.Instance,
            Version: GraphicsSnapshot?.Profile?.Version, Enabled: !view.Muted), key.Epoch);
        if (reply.Surface is not { } updated || !key.Matches(reply.Position.Epoch, updated) || updated.Muted == view.Muted)
            throw new InvalidOperationException("静音状态未确认。");
    });
    Task ISurfaceCell.ToggleObservationAsync(SurfaceIdentityKey key) => GuardGraphicsAsync(async () =>
    {
        if (!GraphicsCurrent(key) || GraphicsSurface(key.Channel) is not { Mode: "embedded" } view) throw new InvalidOperationException("请选择已连接的 FreeRDP 通道。");
        var version = GraphicsSnapshot?.Profile?.Version;
        if (!view.BackgroundPicture && !await GraphicsConfirmAsync(GraphicsRoot, "允许后台继续检查画面？",
            $"{GraphicsName(key.Channel)} 在隐藏或仅退出界面后仍将解码并采样画面，增加 GPU 和网络占用。关闭提醒或断开后结束。")) return;
        if (!GraphicsCurrent(key) || GraphicsSurface(key.Channel)?.BackgroundPicture != view.BackgroundPicture) throw new InvalidOperationException("画面状态已变化。");
        await GraphicsSendAsync(new("surface-observe", Channel: key.Channel, Instance: key.Instance, Version: version, Enabled: !view.BackgroundPicture), key.Epoch);
    });
    async Task<(ActivityInfo[] Events, ScriptLine[] Lines)> IRdpChannelPage.ReadChannelHistoryAsync(string batch, string id, CancellationToken ct)
    {
        if (GraphicsSnapshot is not { } snapshot) return ([], []);
        var reader = new HistoryReader(snapshot.Position.Epoch, _session.QueryAsync);
        var events = await reader.RowsAsync(new("activity", Target: batch), reply => reply.Activity, ct);
        var lines = await reader.RowsAsync(new("script-lines", Target: batch), reply => reply.Lines, ct);
        return (events.Where(row => row.Channel == id).ToArray(), lines.Where(line => line.Channel == id).ToArray());
    }
    Task IRdpChannelPage.ShowShotsAsync(string id, XamlRoot root) => ((IRdpChannelPage)this).Run(id) is { } run
        ? ShowGraphicsShotsAsync(run.Batch, root, id) : GuardGraphicsAsync(() => throw new InvalidOperationException("此通道暂无批次。"));
    internal Task ShowGraphicsShotsAsync(string batch, XamlRoot root, string? channelId = null) => GuardGraphicsAsync(async () =>
    {
        var epoch = GraphicsSnapshot?.Position.Epoch ?? throw new InvalidOperationException("后台已断开。");
        var items = ((await GraphicsSendAsync(new("shots", Target: batch), epoch)).Shots ?? []).Where(item => channelId == null || item.Channel == channelId).ToArray();
        if (items.Length == 0) throw new InvalidOperationException("此批次没有相应的归档截图，请核对截图授权。");
        string Caption(ShotInfo shot) => GraphicsName(shot.Channel) + " · " + (shot.Stage switch
        {
            "before_kill" => "超时处理前", "after_kill" => "超时处理后", _ => "日志异常"
        });
        var picker = new ComboBox { ItemsSource = items.Select(Caption).ToArray(), SelectedIndex = 0, MinWidth = 280 };
        if (!await GraphicsConfirmAsync(root, "查看归档截图", picker)) return;
        var shot = items.ElementAtOrDefault(picker.SelectedIndex) ?? throw new InvalidOperationException("请重新选择截图。");
        if (shot.Size is < 45 or > 9 * 1024 * 1024) throw new InvalidDataException("截图大小超出限制。");
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            int offset = 0;
            while (offset < shot.Size)
            {
                var part = (await GraphicsSendAsync(new("shot-part", Target: batch, Channel: shot.Channel, Name: shot.Stage, Offset: offset), epoch)).ImageChunk;
                if (part == null || part.Length == 0 || part.Length > shot.Size - offset) throw new InvalidDataException("截图数据不完整。");
                writer.WriteBytes(part);
                offset += part.Length;
            }
            if (await writer.StoreAsync() != shot.Size || !await writer.FlushAsync()) throw new IOException("无法载入截图。");
            writer.DetachStream();
        }
        stream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = 1280 };
        await bitmap.SetSourceAsync(stream);
        if (_graphicsClosing || GraphicsSnapshot?.Position.Epoch != epoch) return;
        await new ContentDialog { XamlRoot = root, Title = Caption(shot), Content = new Image { Source = bitmap,
            MaxHeight = 540, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform }, CloseButtonText = "关闭" }.ShowAsync();
    });
}
