using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    internal bool AllowInput { get; set; }
    private Guid? _inputOperation;
    private ManualGrant? _manualGrant;
    private bool InputSurfaceReady(GraphicsSession session, Guid lease, Guid binding)
    {
        var view = session.View;
        if (view.Error != null || session.Target.InputLocked || !session.Owns(lease)) return false;
        return view.Mode switch
        {
            "mstscax_capture" => view.LoggedIn && view.State == "connected" && view.Capture is > 0,
            "embedded" => view.State == "presenting" && view.Capture is > 0,
            "direct_gpu" => view.State == "connected" && _gpu.TryGetValue(view.Channel, out var gpu) &&
                gpu.Lease == lease && !gpu.Retiring && gpu.View is { Phase: "stream", Sequence: > 0, Error: null } frame &&
                binding != Guid.Empty && frame.Binding == binding,
            _ => false
        };
    }
    private void ExpireManualGrant()
    {
        if (_manualGrant is not { } grant) return;
        if (!AllowInput || _active.HasValue || _maintenance || _blocked || ShuttingDown ||
            !grant.Current(Environment.TickCount64) || !ManualInput.Focused(grant.Window, grant.Peer) ||
            !_surfaces.TryGetValue(grant.Instance, out var surface) || !InputSurfaceReady(surface, grant.Lease, grant.Binding) ||
            surface.Target.Version != _config.Version || _viewers.GetValueOrDefault(grant.Instance) != grant.Peer ||
            grant.MotionGeneration is { } generation &&
                _agent?.All.FirstOrDefault(a => a.Channel == surface.Target.Channel)?.MotionGeneration(surface.Target) != generation)
            _manualGrant = null;
    }
    private (Guid Lease, Guid Instance, Guid Binding, long Window, int Sequence)? _pointer;
    private async Task<Reply> ManualAsync(Request request, int peer, CancellationToken wait)
    {
        var c = request.Command;
        var id = request.Id;
        Task<string> receipt;
        Entry entry;
        await _gate.WaitAsync(wait);
        try
        {
            if (id == Guid.Empty || request.Epoch != Epoch || c.Operation == Guid.Empty || c.Gesture is not { } gesture ||
                !AllowInput || c.Enabled != true || _viewers.GetValueOrDefault(c.Instance) != peer ||
                !_surfaces.TryGetValue(c.Instance, out var session) || !session.Owns(c.Lease) || session.Target.Channel != c.Channel ||
                session.Target.InputLocked || session.Target.Version != _config.Version || !ManualInput.Current(gesture, peer))
                return Failure(id, "denied", "input", "当前窗口、授权或目标已经变化。", "请重新核对画面。");
            bool follow = gesture.Kind is "track" or "release";
            if (WebInputFrozen && _webInput?.Occupied != true) return Busy(id);
            if (gesture.Kind is "claim" or "claim-relative" && _webInput?.Occupied == true)
            {
                if (_entries.ContainsKey(c.Operation) || _webInputOperations.Contains(c.Operation) ||
                    !InputSurfaceReady(session, c.Lease, c.Binding) ||
                    !await _webInput.TakeOverLockedAsync() || wait.IsCancellationRequested ||
                    _viewers.GetValueOrDefault(c.Instance) != peer || _surfaces.GetValueOrDefault(c.Instance) != session ||
                    session.Target.Version != _config.Version || !ManualInput.Current(gesture, peer)) return Busy(id);
            }
            if (ShuttingDown || _blocked || _maintenance || _repairOperation.HasValue || (!follow && _inputOperation.HasValue) || _active.HasValue || _packages.Busy) return Busy(id);
            if (!follow && _entries.ContainsKey(c.Operation)) return Failure(id, "conflict", "input", "已处理过此输入。", "请查询原操作。");
            ExpireManualGrant();
            if (!InputSurfaceReady(session, c.Lease, c.Binding))
                return Failure(id, "stale", "input", "没有可操作的画面。", "请确认当前连接和首帧后重新授权。");
            if (gesture.Kind is "claim" or "claim-relative")
            {
                if (_manualGrant != null) return Failure(id, "busy", "input", "已有窗口持有手动输入授权。", "请先在原窗口关闭输入或等待授权到期。");
                try { _config.CheckCurrent(); }
                catch (InvalidOperationException) { return Failure(id, "stale", "input", "通道配置已变化。", "请重新核对通道。"); }
                string? motion = null;
                if (gesture.Kind == "claim-relative")
                {
                    var agent = _agent?.All.FirstOrDefault(a => a.Channel == c.Channel);
                    if (agent == null || _config.AgentReadiness(agent) != "ready" ||
                        (motion = agent.MotionGeneration(session.Target)) == null)
                        return Failure(id, "denied", "input", "相对移动需要本机目标会话的空闲 Rust 代理。", "请核对账户、端口、会话、版本及代理授权。");
                }
                var token = Guid.NewGuid();
                EndSkyReview("handed_off");
                _manualGrant = new(token, peer, gesture.Window, c.Instance, c.Lease, c.Binding, Environment.TickCount64, motion);
                return new(id, Position, ObjectId: token.ToString("N"));
            }
            if (_manualGrant?.Matches(c.Target, peer, gesture.Window, c.Instance, c.Lease, c.Binding, Environment.TickCount64) != true)
                return Failure(id, "denied", "input", "手动输入授权已过期或已移交。", "请重新核对画面并开启输入。");
            if (gesture.Kind == "relative" || _manualGrant.MotionGeneration != null)
            {
                var grant = _manualGrant;
                if (gesture.Kind != "relative" || !grant.AcceptMotion(c.Index, gesture.X, gesture.Y))
                    return Failure(id, "stale", "input", "移动序号或控制方式已变化。", "请重新开启输入。");
                _manualGrant = null;
                try { _config.CheckCurrent(); }
                catch (InvalidOperationException) { return Failure(id, "stale", "input", "通道配置已变化。", "请重新核对通道。"); }
                var agent = _agent?.All.FirstOrDefault(a => a.Channel == c.Channel);
                if (agent == null || !ManualInput.Current(gesture, peer) || !agent.MoveRelative(session.Target,
                    grant.MotionGeneration!, (int)gesture.X, (int)gesture.Y))
                    return Failure(id, "stale", "input", "无法确认相对移动投递，已停止授权。", "请核对代理会话，勿重复发送。");
                _manualGrant = grant with { Sequence = grant.Sequence + 1 };
                return new(id, Position);
            }
            if (follow)
            {
                if (_inputOperation != c.Operation || _pointer is not { } pointer || pointer.Window != gesture.Window ||
                    pointer.Lease != c.Lease || pointer.Instance != c.Instance || pointer.Binding != c.Binding ||
                    c.Index != pointer.Sequence + 1 || !session.TrackGesture(c.Operation, c.Lease, peer, gesture))
                    return Failure(id, "stale", "input", "长按已经结束或序号失效。", "请松开按键后核对画面。");
                _pointer = gesture.Kind == "release" ? null : (c.Lease, c.Instance, c.Binding, gesture.Window, pointer.Sequence + 1);
                return new(id, Position);
            }
            // Never persist a key, coordinates, window title or the original payload.
            entry = new Entry(new Command("manual-input", c.Operation, Channel: c.Channel, Instance: c.Instance), "pending");
            try
            {
                _config.CheckCurrent();
                Save(entry);
                receipt = session.DispatchGesture(c.Operation, c.Lease, peer, gesture);
                _inputOperation = c.Operation;
                if (gesture.Kind is "hold-left" or "hold-right" or "hold-key") _pointer = (c.Lease, c.Instance, c.Binding, gesture.Window, 0);
            }
            catch (InvalidOperationException)
            {
                if (_entries.ContainsKey(c.Operation)) Save(entry with { State = "rejected" });
                return Failure(id, "stale", "input", "未投递输入。", "请重新核对配置和查看租约。");
            }
        }
        finally { _gate.Release(); }
        // A disconnected caller cannot cancel recording the outcome or start a second gesture.
        string delivery;
        try { delivery = await receipt.WaitAsync(TimeSpan.FromSeconds(c.Gesture?.Kind is "hold-left" or "hold-right" or "hold-key" ? 8 : 2)); }
        catch (TimeoutException) { delivery = "unknown"; }
        await _gate.WaitAsync();
        try
        {
            if (_webInput?.Occupied != true && _inputOperation == c.Operation)
            {
                _inputOperation = null;
                _pointer = null;
            }
            var result = delivery switch
            {
                "queued" => entry with { State = "queued" },
                "cancelled" => entry with { State = "cancelled", Error = new Fault("cancelled", "input", "已中止长按并投递松开操作。", "请核对远程画面。") },
                "rejected" => entry with { State = "rejected", Error = new Fault("stale", "input", "焦点或画面已变化。", "请核对原窗口。") },
                _ => entry with { State = "uncertain" }
            };
            try { Save(result); }
            catch { Block(); throw; }
            if (result.State == "uncertain") Block();
            Changed("manual-input", c.Operation.ToString("N"));
            return Describe(id, result);
        }
        finally { _gate.Release(); }
    }
}
