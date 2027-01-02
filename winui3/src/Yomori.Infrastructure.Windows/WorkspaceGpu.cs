using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// Created by the serialized host. Only the monitor task touches the control block after Bind.
// No resource names, RPCs or account identifiers are accepted from the display client.
public sealed class WorkspaceGpu : IDisposable
{
    private readonly AgentSessionServer _server;
    private readonly string _generation;
    private readonly Func<bool> _current;
    private readonly string _request = Guid.NewGuid().ToString("N")[..12];
    private readonly CancellationTokenSource _stop = new();
    private volatile GpuView _view;
    private long _adapter;
    public long ActiveAdapter => !Retiring && View.Phase == "stream" ? _adapter : 0;
    public bool OwnsGeneration(string generation) => !Retiring && _generation == generation && _current();
    private Task? _monitor;
    public Guid Lease { get; }
    public string Channel { get; }
    public bool Retiring => _stop.IsCancellationRequested;
    public bool Done => Retiring && (_monitor == null || _monitor.IsCompleted);
    public bool Confirmed { get; private set; } = true;
    public GpuView View => _view;
    internal WorkspaceGpu(AgentSessionServer server, string generation, GraphicsTarget target, Guid lease, Func<bool> current)
    {
        _server = server;
        _generation = generation;
        _current = current;
        Lease = lease;
        Channel = target.Channel;
        var sid = DirectGpuControlBlock.TryResolveUserSid(target.User, Channel)
            ?? throw new InvalidOperationException("无法核实直传目标的本机账户 SID。");
        uint width = checked((uint)target.Width), height = checked((uint)target.Height);
        var id = Guid.NewGuid();
        var texture = DirectGpuControlBlock.BuildGpuSharedName(id.ToString("N"), width, height);
        _view = new(id, texture, sid, width, height, "offer");
    }
    public void Bind(Guid binding, long adapter)
    {
        if (Retiring || binding != _view.Binding || adapter == 0 || !_current() || (_adapter != 0 && _adapter != adapter))
            throw new InvalidOperationException("直传绑定、显卡或代理连接已改变。");
        if (_monitor != null) return;
        _adapter = adapter;
        _view = _view with { Phase = "starting" };
        _monitor = Task.Run(MonitorAsync);
    }
    private async Task MonitorAsync()
    {
        var token = _stop.Token;
        var offer = _view;
        DirectGpuControlBlock? control = null;
        bool Valid() => !token.IsCancellationRequested && _current();
        try
        {
            var name = DirectGpuControlBlock.BuildName(offer.Binding.ToString("N"), offer.Width, offer.Height);
            control = DirectGpuControlBlock.Create(name, offer.Width, offer.Height, offer.Sid, Channel);
            control.SetConsumerControl(true, 60);
            var texture = FormattableString.Invariant($"present:{_adapter}:{offer.Texture}");
            var started = Environment.TickCount64;
            var probe = new DirectGpuReadiness(_server, _generation, texture, _adapter, started);
            var acquire = new McpCallFrame { Id = _request, Op = "gpu_direct_acquire", Text = name + "|" + texture,
                Width = (int)offer.Width, Height = (int)offer.Height, HoldMs = 60 };
            token.ThrowIfCancellationRequested();
            Confirmed = false;
            var reply = await _server.CallMcpAsync(_generation, acquire, TimeSpan.FromSeconds(5), CancellationToken.None, Valid);
            if (!reply.Ok || reply.DeliveryUncertain)
                throw new InvalidOperationException("无法独占显存发布器，请核对代理版本和现有订阅。");
            ulong baseline = 0;
            long lastProbe = 0;
            bool verified = false;
            while (Valid())
            {
                long now = Environment.TickCount64;
                var flags = control.Flags;
                if (control.HasFatalError || (flags & DirectGpuControlBlock.FlagGpuRebindRequired) != 0)
                    throw new InvalidOperationException("代理报告直传中断，请关闭视图后重新接回。");
                bool waiting = control.IsSecureDesktop || control.IsDesktopWaiting || (flags & DirectGpuControlBlock.FlagGpuRecovering) != 0;
                bool active = !waiting && control.ProducerOnline && control.IsWgcActive && control.IsGpuSharedActive && !control.IsProducerPaused;
                if (!active)
                {
                    baseline = control.PublishedSeq;
                    if (verified) { verified = false; started = now; probe = new(_server, _generation, texture, _adapter, now); }
                }
                if (active && (!verified || now - lastProbe > 5000))
                {
                    if (verified) probe = new(_server, _generation, texture, _adapter, now, recovering: true);
                    if (probe.TryBegin(now, true))
                    {
                        var status = await _server.CallMcpAsync(_generation, new McpCallFrame { Op = "gpu_direct_status" },
                            TimeSpan.FromSeconds(2), token, Valid);
                        var error = probe.Complete(Environment.TickCount64, status.Ok ? status.Data : null, out var issue, out _);
                        if (error != null || issue == DirectGpuReadiness.StatusIssue.StaleTarget ||
                            (verified && (!probe.TargetConfirmed || probe.AdapterLuid != _adapter)))
                            throw new InvalidOperationException("显存发布目标或显卡核验失败，已停止显示。");
                        verified = probe.TargetConfirmed && probe.AdapterLuid == _adapter && issue == DirectGpuReadiness.StatusIssue.None;
                        lastProbe = Environment.TickCount64;
                        continue;
                    }
                }
                var sequence = control.PublishedSeq;
                var ready = verified && active && sequence > baseline;
                if (!ready && now - started > 25000)
                    throw new InvalidOperationException("未在 25 秒内确认直传首帧，请核对目标桌面、分辨率和显卡。");
                _view = offer with { Phase = ready ? "stream" : waiting ? "waiting-desktop" : "waiting-frame", Sequence = ready ? sequence : 0 };
                await Task.Delay(100, token);
            }
            if (!token.IsCancellationRequested) throw new InvalidOperationException("代理代次或目标会话改变，已停止直传。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            FailureLog.Write("workspace.direct", error, _request, localOnly: true);
            _view = offer with { Phase = "failed", Error = error is InvalidOperationException ? error.Message : "直传准备失败，详情请查看工作区日志。" };
        }
        finally
        {
            control?.SetConsumerControl(false, 0);
            if (!Confirmed)
            {
                try
                {
                    var stop = new McpCallFrame { Op = "gpu_direct_stop", Text = _request };
                    var result = await _server.CallMcpAsync(_generation, stop, TimeSpan.FromSeconds(3), CancellationToken.None);
                    Confirmed = result.Ok && !result.DeliveryUncertain && result.Data is "worker_joined" or "no_publisher";
                    FailureLog.Write(Confirmed ? "workspace.direct-released" : result.Data == "different_publisher" ?
                        "workspace.direct-other-publisher" : "workspace.direct-unknown", correlation: _request, localOnly: true);
                }
                catch (Exception error) { FailureLog.Write("workspace.direct-stop", error, _request, localOnly: true); }
            }
            if (Confirmed) control?.Dispose();
            else _held = control;
        }
    }
    private DirectGpuControlBlock? _held;
    public void Retire() => _stop.Cancel();
    public void Dispose()
    {
        Retire();
        _monitor?.GetAwaiter().GetResult();
        _held?.Dispose();
        _stop.Dispose();
    }
}
