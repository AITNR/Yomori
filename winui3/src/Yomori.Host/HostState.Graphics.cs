using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private readonly bool _allowGraphics;
    private readonly Dictionary<Guid, GraphicsSession> _surfaces = new();
    private readonly Dictionary<Guid, SurfaceView> _seen = new();
    private readonly Dictionary<Guid, int> _viewers = new();
    private readonly Dictionary<string, WorkspaceGpu> _gpu = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Yomori.Services.WorkspacePictureProgress> _pictures = new();
    private SurfaceView PictureView(GraphicsSession session) => session.Target.Mode == "embedded"
        ? session.WithObservation(session.View) : session.View with
    {
        PictureQuiet = _pictures.TryGetValue(session.Instance, out var progress) && progress.Quiet && progress.Current(Environment.TickCount64)
    };
    private void RetireGpu(GraphicsSession session)
    {
        RetireWebObservation(session.Instance);
        _pictures.Remove(session.Instance);
        if (session.Target.Mode == "direct_gpu" && _gpu.TryGetValue(session.Target.Channel, out var current)) current.Retire();
    }
    private void CollectGpu()
    {
        foreach (var (channel, subscription) in _gpu.ToArray())
        {
            if (!subscription.Done) continue;
            if (!subscription.Confirmed)
            {
                if (_unconfirmed.Add(channel)) Warn(channel + " · 未确认上次显存发布器退出，已限制重新订阅。请核实代理和原会话。");
                continue;
            }
            subscription.Dispose();
            _gpu.Remove(channel);
        }
    }
    private readonly HashSet<string> _unconfirmed = new(StringComparer.Ordinal);
    private GpuView? GpuForViewer(GraphicsSession session, Command command)
    {
        var target = session.Target;
        if (target.Mode != "direct_gpu" || session.View.State != "connected") return null;
        if (_maintenance || _blocked || _config.Target(target.Channel, target.Mode) != target)
            throw new InvalidOperationException("通道配置或后台状态已改变，已停止订阅。");
        CollectGpu();
        if (!_gpu.TryGetValue(target.Channel, out var subscription))
        {
            if (command.Adapter != 0 || command.Binding != Guid.Empty || _agent == null)
                throw new InvalidOperationException("直传请求已失效。");
            subscription = _agent.Require(target.Channel).OpenGpu(target, command.Lease);
            _gpu.Add(target.Channel, subscription);
        }
        if (subscription.Lease != command.Lease || subscription.Retiring)
            throw new InvalidOperationException("原订阅尚未完成释放，请核对原会话。");
        if (command.Adapter != 0 || command.Binding != Guid.Empty) subscription.Bind(command.Binding, command.Adapter);
        return subscription.View;
    }

    private string StartSurface(Command command)
    {
        var target = _config.Target(command.Channel, command.Name);
        if (command.Method == "surface-prepare")
        {
            if (_surfaces.Count >= 16 || _surfaces.Values.Any(s => s.Target.Channel == target.Channel ||
                (s.Target.Host == target.Host && string.Equals(s.Target.User, target.User, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("目标已有图形宿主或已达数量上限，请接回原画面。");
            var session = new GraphicsSession(command.Operation, target, _config.WorkingSetTrimCancellation);
            _surfaces.Add(session.Instance, session);
            return session.Instance.ToString("N");
        }
        if (!_surfaces.TryGetValue(command.Instance, out var previous) || previous.Target != target)
            throw new InvalidOperationException("目标或图形进程已改变，未连接。");
        previous.Confirm();
        return previous.Instance.ToString("N");
    }
    private Reply SurfaceControl(Guid id, Command c, int peer)
    {
        if (c.Method == "surface-released")
        {
            CollectGpu();
            if (c.Binding == Guid.Empty || c.Channel == null || c.Lease == Guid.Empty) return Busy(id);
            if (_gpu.TryGetValue(c.Channel, out var pending) && pending.View.Binding == c.Binding)
            {
                if (pending.Lease != c.Lease || !pending.Retiring) return Busy(id);
                return new(id, Position, ObjectId: pending.Done ? "unknown" : "retiring");
            }
            return new(id, Position, ObjectId: "released");
        }
        if (!_surfaces.TryGetValue(c.Instance, out var session) || session.Target.Channel != c.Channel)
            return Failure(id, "stale", "graphics", "原图形进程已退出或通道已改变。", "请刷新。");
        try
        {
            session.Expire();
            var direct = session.Target.Mode == "direct_gpu";
            if (!session.View.Mounted) RetireGpu(session);
            if (!direct && (c.Adapter != 0 || c.Binding != Guid.Empty))
                throw new InvalidOperationException("当前画面不接受直传绑定。");
            if (c.Method == "surface-mute")
            {
                if (peer <= 0 || !_allowGraphics || _maintenance || _blocked || ShuttingDown ||
                    c.Enabled is not bool muted || c.Operation != Guid.Empty || c.Version != _config.Version ||
                    c.Name != session.Target.Mode || session.View.State is not ("connected" or "presenting")) return Busy(id);
                session.SetMuted(muted);
            }
            else if (c.Method == "surface-observe")
            {
                if (c.Enabled == null || c.Operation != Guid.Empty || session.Target.Mode != "embedded" || peer <= 0)
                    throw new InvalidOperationException("请在已连接的 FreeRDP AVC444 通道上设置后台提醒。");
                if (c.Enabled == true)
                {
                    if (_maintenance || _blocked || ShuttingDown || !_allowGraphics || _config.WizardPending) return Busy(id);
                    _config.CheckCurrent();
                    if (c.Version != _config.Version || session.Target.Version != c.Version ||
                        session.View.State is not ("connected" or "presenting") || session.View.Error != null)
                        throw new InvalidOperationException("目标或连接已变化，未开启后台提醒。");
                }
                session.Observe(c.Enabled.Value);
            }
            else if (c.Method == "surface-close")
            {
                if (c.Enabled != true || _active.HasValue) return Busy(id);
                if (c.Target != null)
                {
                    if (!InviteMatches(c, peer, true)) return Failure(id, "stale", "graphics", "断开申请已失效。", "请核对原画面。");
                    _config.CheckCurrent();
                    if (_config.Target(c.Channel, c.Name) != session.Target) return Busy(id);
                }
                RetireGpu(session);
                session.Close();
                if (c.Target != null) FinishConnectionRequest("disconnect_requested");
            }
            else if (c.Method == "surface-mount")
            {
                if (_maintenance || _blocked) return Busy(id);
                CollectGpu();
                if (direct && (_gpu.ContainsKey(session.Target.Channel) || c.Adapter != 0 || c.Binding != Guid.Empty))
                    throw new InvalidOperationException("上次直传尚未释放或绑定已过期。");
                if (session.View.Mounted && _viewers.GetValueOrDefault(c.Instance) != peer)
                    throw new InvalidOperationException("此画面已在其他客户端中打开。");
                if (c.Name is not (null or "observer")) throw new InvalidOperationException("查看方式无效。");
                session.Mount(c.Lease, false, c.Name == "observer");
                _viewers[c.Instance] = peer;
            }
            else
            {
                if (_viewers.GetValueOrDefault(c.Instance) != peer) throw new InvalidOperationException("此窗口不再拥有画面。");
                if (c.Method == "surface-renew") session.Mount(c.Lease, true);
                else
                {
                    session.Unmount(c.Lease);
                    if (!session.View.Mounted) { RetireGpu(session); _viewers.Remove(c.Instance); }
                }
            }
            if (c.Method != "surface-renew") Changed(c.Method, c.Channel);
            GpuView? gpu = null;
            if (direct && c.Method is "surface-mount" or "surface-renew")
            {
                try { gpu = GpuForViewer(session, c); }
                catch
                {
                    RetireGpu(session);
                    session.Unmount(c.Lease);
                    _viewers.Remove(c.Instance);
                    throw;
                }
            }
            if (direct && c.Method == "surface-unmount" && _gpu.TryGetValue(session.Target.Channel, out var ending))
                gpu = ending.View with { Phase = "retiring" };
            if (direct && c.Method == "surface-renew")
            {
                if (gpu is { Phase: "stream" } stream && stream.Binding == c.Binding && c.Picture is { } sample && session.Owns(c.Lease))
                {
                    if (!_pictures.TryGetValue(c.Instance, out var progress)) _pictures[c.Instance] = progress = new();
                    progress.Observe(Environment.TickCount64, stream.Sequence, sample.Sequence, sample.SampleMs, sample.ObservedMs, sample.StableTiles);
                }
                else _pictures.Remove(c.Instance);
            }
            return new(id, Position, Surface: PictureView(session), Gpu: gpu);
        }
        catch (InvalidOperationException ex)
        { return Failure(id, "stale", "graphics", ex.Message, "请核对显示窗口和通道后重新接入。"); }
    }
    private GraphicsSession? StallSession(string channel)
    {
        if (_manualGrant != null || _inputOperation.HasValue || _maintenance || _blocked || ShuttingDown || McpMode == "write") return null;
        var views = _surfaces.Values.Where(s => s.Target.Channel == channel && s.Target.Mode == "embedded" &&
            s.Target.Version == _config.Version && s.Observing).ToArray();
        return views is [var view] && view.LiveObservation(view.Observation) ? view : null;
    }
    private bool PictureAvailable(string channel) => _surfaces.Values.Any(s => s.Target.Channel == channel &&
        s.Target.Mode == "embedded" && s.Target.Version == _config.Version && s.Observing &&
        s.View is { State: "connected" or "presenting", Error: null });
    private readonly HashSet<(string Channel, int Index)> _pictureNotices = [];
    private string? _pictureBatch;
    private void TickSurfaces()
    {
        CollectGpu();
        if (_agent != null)
            foreach (var endpoint in _agent.All)
                if (endpoint.TakeStallWarning()) Warn("静止强停回执不明，未自动重发。请核对通道任务和代理日志。");
        if (_pictureBatch != _owner.ActiveBatch)
        {
            _pictureNotices.Clear();
            _pictureBatch = _owner.ActiveBatch;
        }
        bool? configurationCurrent = null;
        foreach (var (id, session) in _surfaces.ToArray())
        {
            session.Expire();
            var current = session.View;
            if (session.Observing)
            {
                bool allowed = !_maintenance && !_blocked && !ShuttingDown && _config.Version == session.Target.Version &&
                    current.Error == null && current.State is "connected" or "presenting" or "waiting-frame";
                if (allowed && configurationCurrent == null)
                {
                    try { _config.CheckCurrent(); configurationCurrent = true; }
                    catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
                    { configurationCurrent = false; }
                }
                var agent = _agent?.All.FirstOrDefault(a => a.Channel == current.Channel);
                var task = _pictureBatch == null ? null : agent?.CurrentPictureTask(_pictureBatch);
                if (task is { ForceRequested: true } && (_manualGrant != null || _inputOperation.HasValue || McpMode == "write")) allowed = false;
                session.RenewObservation(allowed && configurationCurrent == true, task);
                if (session.Observing && task is { ForceRequested: true }) agent!.CheckStall(task, session);
                if (task != null && session.TaskQuiet(task.Token) && _pictureNotices.Add((current.Channel, task.Index)))
                {
                    try
                    {
                        _inbox.PictureReminder(current.Channel, task);
                        Changed("picture-reminder", task.Batch);
                    }
                    catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        Yomori.Services.FailureLog.Write("workspace.picture-notice", error, task.Batch, localOnly: true);
                        Warn("未能保存画面静止提醒，请核对通道画面和通知记录。");
                    }
                }
            }
            if (!current.Mounted) _viewers.Remove(id);
            if (!current.Mounted || current.State != "connected" || _maintenance || _blocked) RetireGpu(session);
            if (_pictures.TryGetValue(id, out var picture) && (!picture.Current(Environment.TickCount64) ||
                !_gpu.TryGetValue(current.Channel, out var subscription) || subscription.Retiring || subscription.View.Phase != "stream"))
                _pictures.Remove(id);
            current = PictureView(session);
            if (session.Ended)
            {
                _surfaces.Remove(id);
                _seen.Remove(id);
                _viewers.Remove(id);
                if (current.Error != null) Warn(current.Channel + " · " + current.Error);
                session.Dispose();
                Changed("surface-ended", current.Channel);
            }
            else if (_seen.GetValueOrDefault(id) != current)
            {
                _seen[id] = current;
                Changed("surface", current.Channel);
            }
        }
    }
    public void Dispose()
    {
        _planAgents?.Dispose();
        _findings.Dispose();
        _packages.Dispose();
        StopScriptAdaptations();
        foreach (var gpu in _gpu.Values) gpu.Retire();
        foreach (var gpu in _gpu.Values) gpu.Dispose();
        foreach (var session in _surfaces.Values) session.Close();
        foreach (var session in _surfaces.Values) session.Dispose();
    }
}
