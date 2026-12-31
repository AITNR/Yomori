using Yomori.Backend.Windows;
using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    internal bool AllowInput { get; set; }
    private Guid? _inputOperation;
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
                session.Target.Version != _config.Version || !ManualInput.Current(gesture, peer))
                return Failure(id, "denied", "input", "当前窗口、授权或目标已经变化。", "请重新核对画面。");
            if (ShuttingDown || _blocked || _maintenance || _inputOperation.HasValue || _active.HasValue || _packages.Busy) return Busy(id);
            if (_entries.ContainsKey(c.Operation)) return Failure(id, "conflict", "input", "已处理过此输入。", "请查询原操作。");
            var view = session.View;
            bool ready = view.Mode switch
            {
                "mstscax_capture" => view.LoggedIn && view.State == "connected" && view.Capture is > 0,
                "embedded" => view.State == "presenting" && view.Capture is > 0,
                "direct_gpu" => view.State == "connected" && _gpu.TryGetValue(view.Channel, out var gpu) &&
                    gpu.Lease == c.Lease && !gpu.Retiring && gpu.View is { Phase: "stream", Sequence: > 0 } frame && frame.Binding == c.Binding,
                _ => false
            };
            if (!ready || view.Error != null) return Failure(id, "stale", "input", "没有可操作的画面。", "请确认当前连接和首帧。");
            // Never persist a key, coordinates, window title or the original payload.
            entry = new Entry(new Command("manual-input", c.Operation, Channel: c.Channel, Instance: c.Instance), "pending");
            try
            {
                _config.CheckCurrent();
                Save(entry);
                receipt = session.DispatchGesture(c.Operation, c.Lease, peer, gesture);
                _inputOperation = c.Operation;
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
        try { delivery = await receipt.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { delivery = "unknown"; }
        await _gate.WaitAsync();
        try
        {
            _inputOperation = null;
            var result = delivery switch
            {
                "queued" => entry with { State = "queued" },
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
