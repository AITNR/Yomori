using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Models;
using Yomori.Services;
using Yomori.Views;

namespace Yomori.ViewModels;

internal sealed partial class HostPageModels : ICaptureView, ISurfaceCell, IRdpChannelPage, IMultiViewPage
{
    private event Action? GraphicsChanged;
    private bool _graphicsHidden;
    private bool _graphicsPopupOnly;
    private bool _graphicsClosing;
    private readonly Dictionary<string, (MstscaxCaptureView Owner, WorkspaceTile Tile)> _graphicsOwners = new();
    private readonly Dictionary<string, Task> _graphicsRetiring = new();
    private readonly HashSet<SurfaceIdentityKey> _graphicsPaused = new();
    private readonly Dictionary<SurfaceIdentityKey, Command?> _graphicsUnconfirmed = new();
    private readonly HashSet<SurfaceIdentityKey> _graphicsRechecking = new();
    private Snapshot? GraphicsSnapshot => _session.Connected ? Current : null;
    private SurfaceView? GraphicsSurface(string? id) => GraphicsSnapshot?.Surfaces?.SingleOrDefault(v => v.Channel == id);
    private ProfileChannel? GraphicsChannel(string? id) => GraphicsSnapshot?.Profile?.Channels.FirstOrDefault(c => c.Id == id);
    private SurfaceIdentityKey? GraphicsKey(string id) => GraphicsSurface(id) is { } v && GraphicsSnapshot is { } s
        ? SurfaceIdentityKey.Of(s.Position.Epoch, v) : null;
    private string GraphicsName(string? id) => GraphicsChannel(id)?.Name ?? id ?? "未选择通道";
    private bool GraphicsLocked(string? id) => GraphicsSnapshot is not { AllowInput: true, Active: null, Maintenance: false }
        || GraphicsChannel(id) is not { Enabled: true, InputLocked: false } || _session.HasPending;
    private static bool GraphicsLive(SurfaceView? v) => v is { Error: null, State: "connecting" or "connected" or "waiting-frame" or "presenting" or "authorizing" };
    private bool GraphicsCurrent(SurfaceIdentityKey key) => GraphicsKey(key.Channel) == key && GraphicsLive(GraphicsSurface(key.Channel));
    private IReadOnlyList<string> GraphicsIds => ((GraphicsSnapshot?.Profile?.Channels ?? []).Where(c => c.Enabled).Select(c => c.Id))
        .Concat((GraphicsSnapshot?.Surfaces ?? []).Select(v => v.Channel))
        .Concat((GraphicsSnapshot?.Active?.Channels ?? []).Select(c => c.Channel)).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray();

    partial void RefreshGraphics()
    {
        _desktopPreview?.Reconcile();
        _graphicsPaused.RemoveWhere(key => GraphicsSnapshot is not null && GraphicsKey(key.Channel) != key);
        foreach (var (key, command) in _graphicsUnconfirmed.ToArray())
        {
            if (GraphicsSnapshot == null || _graphicsClosing) continue;
            if (GraphicsKey(key.Channel) != key) _graphicsUnconfirmed.Remove(key);
            else if (command != null && GraphicsSurface(key.Channel)?.Mounted == false && _graphicsRechecking.Add(key))
                _ = RecheckGraphicsReleaseAsync(key, command);
        }
        foreach (var (owner, tile) in _graphicsOwners.Values.ToArray())
        {
            if (!GraphicsCanDisplay(owner, SurfaceIdentityKey.Of(tile.Epoch, tile.Target))) owner.Detach();
            else if (GraphicsLocked(tile.Target.Channel)) owner.Revoke();
        }
        MstscaxCaptureWindow.Reconcile(GraphicsCurrent);
        GraphicsChanged?.Invoke();
    }

    private async Task RecheckGraphicsReleaseAsync(SurfaceIdentityKey key, Command check)
    {
        // Never revive a client, texture or input token. Query only the retired identity,
        // after a fresh snapshot confirms the old viewer has expired on this same Host.
        try
        {
            await Task.Yield();
            if (GraphicsSnapshot?.Position.Epoch != key.Epoch) return;
            await _session.RefreshAsync();
            if (GraphicsKey(key.Channel) != key || GraphicsSurface(key.Channel)?.Mounted != false) return;
            if (key.Mode == "direct_gpu" && check.Binding != Guid.Empty)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (true)
                {
                    var reply = await GraphicsSendAsync(check, key.Epoch, timeout.Token);
                    if (reply.ObjectId == "released") break;
                    if (reply.ObjectId != "retiring") return;
                    await Task.Delay(200, timeout.Token);
                }
            }
            if (GraphicsKey(key.Channel) == key && _graphicsUnconfirmed.Remove(key)) GraphicsChanged?.Invoke();
        }
        catch (Exception error) { FailureLog.Write("graphics.recheck", error, localOnly: true, coalesce: true); }
        finally { _graphicsRechecking.Remove(key); }
    }

    internal void SuspendGraphics()
    {
        _graphicsHidden = true;
        _graphicsPopupOnly = false;
        RefreshGraphics();
    }
    internal void SuspendMainGraphics()
    {
        _graphicsHidden = true;
        _graphicsPopupOnly = true;
        // Window activation can arrive before or after the main window loses focus.
        foreach (var (owner, _) in _graphicsOwners.Values.ToArray()) owner.Revoke();
        RefreshGraphics();
    }
    internal void ResumeGraphics()
    {
        _graphicsHidden = false;
        _graphicsPopupOnly = false;
        RefreshGraphics();
    }
    // Persistent lock changes require retiring the worker pinned to the old policy.
    internal async Task<bool> ReleaseChannelGraphicsAsync(string channelId)
    {
        if (GraphicsSnapshot is not { } snapshot) return false;
        if (GraphicsKey(channelId) is not { } key) return true;
        var version = snapshot.Profile?.Version;
        if (!await GraphicsConfirmAsync(GraphicsRoot, "调整输入锁前断开当前通道？",
            $"将断开 {GraphicsName(channelId)} 的图形连接，远程账户保持登录。断开后再确认修改输入锁。")) return false;
        if (GraphicsKey(channelId) != key || GraphicsSnapshot?.Profile?.Version != version) return false;
        _graphicsPaused.Add(key);
        try
        {
            MstscaxCaptureWindow.Close(channelId);
            if (_graphicsOwners.TryGetValue(channelId, out var mount)) mount.Owner.Detach();
            if (_graphicsRetiring.TryGetValue(channelId, out var retiring)) await retiring;
            if (_graphicsUnconfirmed.ContainsKey(key) || GraphicsKey(channelId) != key || GraphicsSnapshot?.Profile?.Version != version) return false;
            await GraphicsSendAsync(new("surface-close", Instance: key.Instance, Channel: channelId, Enabled: true), key.Epoch);
            for (var count = 0; count < 24; count++)
            {
                if (GraphicsSnapshot?.Position.Epoch != key.Epoch || GraphicsSnapshot?.Profile?.Version != version) return false;
                if (GraphicsKey(channelId) is not { } current) return true;
                if (current != key) return false;
                await Task.Delay(250);
                await _session.RefreshAsync();
            }
            Report("尚未确认原画面进程退出，输入锁保持不变。");
            return false;
        }
        finally { _graphicsPaused.Remove(key); }
    }
    internal async Task ReleaseGraphicsAsync()
    {
        _graphicsClosing = true;
        MstscaxCaptureWindow.CloseAll();
        RefreshGraphics();
        try { await Task.WhenAll(_graphicsRetiring.Values.ToArray()).WaitAsync(TimeSpan.FromSeconds(12)); }
        catch (TimeoutException)
        {
            FailureLog.Write("graphics.release-timeout", level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            Report("画面解绑尚未确认，请等待后台回收原租约。");
        }
    }

    internal (WorkspaceTile Tile, Window Window, XamlRoot Root, Grid Overlay)? GraphicsControl(string channelId)
    {
        if (!_graphicsOwners.TryGetValue(channelId, out var current) || current.Owner.Observer ||
            current.Owner.Active || !current.Owner.Releasing.IsCompleted || current.Tile.LiveBinding == Guid.Empty || current.Owner.HostingWindow is not { } window ||
            current.Owner.XamlRoot is not { } root || !GraphicsOwns(current.Owner, current.Tile)) return null;
        return (current.Tile, window, root, current.Owner.ConsoleOverlay);
    }
    private bool GraphicsCanDisplay(MstscaxCaptureView owner, SurfaceIdentityKey key)
    {
        if (_detached || _graphicsClosing || !GraphicsCurrent(key) || App.MainWindow is not { GraphicsHardPaused: false } main)
            return false;
        if (owner.IsPopup)
            return (!_graphicsHidden || _graphicsPopupOnly) && MstscaxCaptureWindow.IsForeground(key, owner);
        return !_graphicsHidden && MstscaxCaptureView.IsForeground(main);
    }
    private bool GraphicsOwns(MstscaxCaptureView owner, WorkspaceTile tile) =>
        _graphicsOwners.TryGetValue(tile.Target.Channel, out var mount) && mount.Owner == owner && mount.Tile == tile &&
        GraphicsCanDisplay(owner, SurfaceIdentityKey.Of(tile.Epoch, tile.Target));
    bool ICaptureView.Owns(MstscaxCaptureView owner, WorkspaceTile tile) => GraphicsOwns(owner, tile);
    bool ICaptureView.CanClaim(MstscaxCaptureView owner, WorkspaceTile tile) => !owner.Observer && GraphicsOwns(owner, tile) &&
        !GraphicsLocked(tile.Target.Channel) && !((ISkydivePage)this).SkyBusy && tile.CanInput;
    void ICaptureView.ReportDisplay(string message) => Report(message);
    WorkspaceTile? ICaptureView.Attach(MstscaxCaptureView owner, SurfaceIdentityKey key, bool observer)
    {
        if (!GraphicsCanDisplay(owner, key) || _graphicsRetiring.ContainsKey(key.Channel) ||
            _graphicsOwners.ContainsKey(key.Channel) || _graphicsPaused.Contains(key) || _graphicsUnconfirmed.ContainsKey(key) ||
            GraphicsSurface(key.Channel) is not { } surface || MstscaxCaptureWindow.Contains(key.Channel) != owner.IsPopup) return null;
        var tile = new WorkspaceTile(_session.GraphicsClient, key.Epoch, surface, observer,
            () => _session.Connected && Current?.Position.Epoch == key.Epoch);
        _graphicsOwners.Add(key.Channel, (owner, tile));
        return tile;
    }
    Task ICaptureView.DetachAsync(MstscaxCaptureView owner, WorkspaceTile tile)
    {
        var id = tile.Target.Channel;
        if (!_graphicsOwners.TryGetValue(id, out var pair) || pair != (owner, tile)) return Task.CompletedTask;
        _graphicsOwners.Remove(id);
        var inputRelease = owner.Releasing;
        var retiring = RetireAsync();
        _graphicsRetiring[id] = retiring;
        return retiring;
        async Task RetireAsync()
        {
            // Publish the retirement fence before any synchronous completion can wake another window.
            await Task.Yield();
            try
            {
                await Task.WhenAll(inputRelease, tile.DetachAsync());
                if (!tile.Released) throw new InvalidOperationException("未确认原租约或纹理释放。");
            }
            catch (Exception error)
            {
                FailureLog.Write("graphics.detach", error, localOnly: true);
                _graphicsUnconfirmed[SurfaceIdentityKey.Of(tile.Epoch, tile.Target)] = tile.RendererReleased ? tile.ReleaseCheck : null;
                Report("原画面释放未确认，已停止使用旧绑定。请核对后台连接。");
            }
            finally
            {
                _graphicsRetiring.Remove(id);
                if (!_graphicsClosing) RefreshGraphics();
            }
        }
    }
    event Action? IRenderView.SurfaceRefreshRequested { add => GraphicsChanged += value; remove => GraphicsChanged -= value; }
    bool IRenderView.RdpSurfaceSoftwareOnly => RenderBackends.Normalize(GraphicsSnapshot?.Profile?.Preferences?.RenderBackend) == RenderBackends.Software;
    bool IRenderView.EmbeddedRdpFpsEnabled => GraphicsSnapshot?.Profile?.Preferences?.ShowEmbeddedRdpFps == true;
    bool IRenderView.IsSurfaceInputLocked(string? channelId) => GraphicsLocked(channelId) || channelId == null ||
        !_graphicsOwners.TryGetValue(channelId, out var mount) || !mount.Owner.Active || !GraphicsOwns(mount.Owner, mount.Tile);
    bool ISurfaceCell.IsSurfacePoppedOut(string id) => MstscaxCaptureWindow.Contains(id);
    SurfaceIdentityKey? ISurfaceCell.Identity(string id) => GraphicsKey(id);
    SurfaceView? ISurfaceCell.Surface(string id) => GraphicsSurface(id);
    Func<bool> ISurfaceCell.CaptureSkydiveAccess()
    {
        var epoch = GraphicsSnapshot?.Position.Epoch;
        return () => GraphicsSnapshot is { Profile.Sky.Enabled: true } s && s.Position.Epoch == epoch;
    }
    string ISurfaceCell.StateText(string id) => GraphicsSnapshot == null ? "后台已断开" :
        GraphicsKey(id) is { } key && _graphicsUnconfirmed.ContainsKey(key) ? "原租约释放未确认" :
        GraphicsKey(id) is { } held && _graphicsPaused.Contains(held) ? "画面已隐藏" :
        MstscaxCaptureWindow.Contains(id) ? "已弹出" : GraphicsSurface(id) is { } s ? WorkspaceTile.SurfaceLabel(s) :
        GraphicsDesktopMatches(id) && GraphicsSnapshot.Desktop?.Pid != null ? "系统窗口已打开" : "尚未连接";
    Task<bool> ISurfaceCell.SetInputLockAsync(string id, bool locked)
    {
        if (_graphicsOwners.TryGetValue(id, out var owner)) owner.Owner.Revoke();
        return SetChannelInputLockAsync(id, locked);
    }
    void ISurfacePage.AppendLog(string message) => Report(message);
    string ISurfacePage.ChannelDisplayName(string? id) => GraphicsName(id);
    bool ISurfacePage.IsSurfacePoppedOut(string id) => MstscaxCaptureWindow.Contains(id);
    Task ISurfacePage.ConnectChannelSurfaceAsync(string id) => RequestGraphicsAsync(id, null, navigate: false);
    void ISurfacePage.OpenWindow(string id, bool fullScreen, object? fullScreenOwner)
    {
        if (GraphicsKey(id) is not { } key) { Report("画面尚未就绪。"); return; }
        bool CanOpen()
        {
            if (_graphicsHidden || _graphicsClosing || !GraphicsCurrent(key) || _detached ||
                _graphicsPaused.Contains(key) || _graphicsUnconfirmed.ContainsKey(key) ||
                App.MainWindow is not { GraphicsHardPaused: false } main || !MstscaxCaptureView.IsForeground(main)) return false;
            return SurfaceIdentityKey.CanPopOut(GraphicsSurface(id));
        }
        if (!CanOpen()) { Report("请在当前画面就绪后再弹出或全屏。"); return; }
        // Keep the current lease until the window actually opens. Focus loss and refresh
        // retire the old owner before Attach can acquire a fresh display lease.
        MstscaxCaptureWindow.Open(key, GraphicsName(id), fullScreen, fullScreenOwner, CanOpen, () => GraphicsChanged?.Invoke());
    }
    Task IRdpChannelPage.OpenBridgeAsync(string id) => OpenChannelBridgeAsync(id);
    ProfileChannel? IRdpChannelPage.Channel(string id) => GraphicsChannel(id);
    RunInfo? IRdpChannelPage.Run(string id) => new[] { GraphicsSnapshot?.Active, GraphicsSnapshot?.Latest }
        .FirstOrDefault(run => run != null && (run.Channel == id || run.Channels?.Any(c => c.Channel == id) == true));
    bool IMultiViewPage.SkydiveEnabled => GraphicsSnapshot?.Profile?.Sky?.Enabled == true;
    IReadOnlyList<string> IMultiViewPage.SurfaceGridChannelIds => GraphicsIds;
    bool IMultiViewPage.HasSurface(string? id) => GraphicsSurface(id) != null || id != null && GraphicsDesktopMatches(id) && GraphicsSnapshot?.Desktop?.Pid != null;
    void IMultiViewPage.Navigate(string target) => Navigate(target);
    ProfileChannel? IMultiViewPage.ConnectedTarget(string id) => GraphicsSurface(id) is { State: "connected" or "presenting" } &&
        GraphicsSnapshot?.Agents?.Any(a => a.Channel == id && a.Online && a.FinishGeneration != null) == true ? GraphicsChannel(id) : null;
    async Task IMultiViewPage.LogoffAsync(IReadOnlyList<(string Id, ProfileChannel Target)> targets)
    {
        var snapshot = GraphicsSnapshot;
        foreach (var (id, target) in targets)
        {
            if (snapshot == null || snapshot.Position.Epoch != GraphicsSnapshot?.Position.Epoch ||
                snapshot.Surfaces?.SingleOrDefault(v => v.Channel == id)?.Instance != GraphicsSurface(id)?.Instance ||
                snapshot.Agents?.SingleOrDefault(a => a.Channel == id)?.FinishGeneration != GraphicsSnapshot?.Agents?.SingleOrDefault(a => a.Channel == id)?.FinishGeneration ||
                ((IMultiViewPage)this).ConnectedTarget(id) != target) { Report("通道已变化，请重新核对注销目标。"); return; }
            await LogoffChannelAsync(id);
        }
    }
}
