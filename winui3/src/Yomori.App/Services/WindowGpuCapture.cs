using System.Drawing;
using System.Globalization;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

internal sealed record CodexTarget(string Channel, string Name, string Host, string User, RdpEmbeddedClient Client,
    int NativeSession, DirectGpuBridge Bridge, AgentSessionServer Server, string Generation, int Epoch, int WindowsSession)
{
    // Synchronous re-resolution compares only the original connection. The exact
    // instance retained by a choice additionally pins its device until retirement.
    private sealed class Device { internal long Value; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CodexTarget, Device> Devices = new();
    internal long Luid => Devices.TryGetValue(this, out var pin) ? Volatile.Read(ref pin.Value) : 0;
    internal async Task BindAsync(CancellationToken ct)
    {
        Verify();
        var (_, adapter) = await WindowGpuCapture.ProbeDesktopAsync(Server, Generation, Epoch, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var pin = Devices.GetValue(this, static _ => new Device());
        long previous = Interlocked.CompareExchange(ref pin.Value, adapter, 0);
        if (previous != 0 && previous != adapter) throw new CodexFailure("采集显卡已变化，请重新选择目标。");
        Verify();
    }

    internal bool Current => Client.State == RdpClientState.Connected && Client.Session == NativeSession &&
        ReferenceEquals(Client.DirectBridge, Bridge) && Bridge.WindowSessionActive &&
        (Luid == 0 || Bridge.PreferredAdapterLuid == 0 || Bridge.PreferredAdapterLuid == Luid) &&
        Server.CurrentWindowsSession(Generation) == WindowsSession && Server.CaptureEpoch(Generation) == Epoch;

    internal void Verify()
    {
        if (!Current || RdpSessionService.FindSession(User) is not { IsActive: true } session || session.Id != WindowsSession || !Current)
            throw new CodexFailure("通道连接、账户或显存源已变化，请重新选窗。");
    }
}

internal enum SkyScope { Preview, Window, SessionDesktop }

internal sealed record CodexWindow(CodexTarget Target, string Exe, string Reference, string Label, long ListedAt, SkyScope Scope = SkyScope.Preview, bool Foreground = false)
{
    internal bool Controlled => Scope != SkyScope.Preview;
    internal bool Monitor => Scope == SkyScope.SessionDesktop && Exe == "Yomori.SessionDesktop" && Reference.Length == 0;
    internal static CodexWindow Desktop(CodexTarget target) => new(target, "Yomori.SessionDesktop", "", "整个副会话桌面", Environment.TickCount64, SkyScope.SessionDesktop, true);
    // Agent references last 30 s. Leave room for capability checks and the capture gate.
    internal bool ReferenceExpired => Environment.TickCount64 - ListedAt >= 27_000;
    public override string ToString() => Label;
}

// A private, explicitly scoped GPU slot, not an MCP subscription. Lives from local preview to end of consent.
internal sealed partial class WindowGpuCapture : IDisposable
{
    internal static readonly SemaphoreSlim Limit = new(8, 8);
    internal static async Task<(McpReplyFrame Info, long Adapter)> ProbeDesktopAsync(AgentSessionServer server,
        string generation, int epoch, CancellationToken ct, bool stream = false)
    {
        long adapter = 0;
        var (info, _, _) = await server.CaptureGpuAsync(new McpCallFrame {
            Op = stream ? "gpu_desktop_stream_info_v1" : "gpu_desktop_snapshot_info" }, generation, ct, epoch,
            validateReply: reply => adapter = FrameReplyValidation.CheckDesktopSnapshotProbe(reply)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return (info, adapter);
    }

    internal readonly CodexWindow Window;
    internal bool LocalConsole { get; private init; }
    internal bool DesktopControl { get; private init; }
    private readonly DirectFrameSlot _slot;
    private readonly string _binding;
    internal string ControlSource => _binding;
    private string? _viewOnly;
    internal string? ConfirmedBinding => _viewOnly ?? _confirmed?.WindowBinding;
    internal long VideoTicks => _last;
    private long _last;
    private long _lastReadStarted;
    private long _verifiedAt;
    internal bool FreshPreview => SkyFramePolicy.Fresh(_verifiedAt, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private async Task<McpReplyFrame> ReadSourceAsync(string slot, bool reopen, CodexIssue phase, CancellationToken ct,
        bool adaptive = false, bool urgent = false, int pendingSerial = 0, bool shortPoll = false)
    {
        var call = new McpCallFrame { Op = "gpu_v2_png", Key = _binding, Text = slot, ProcessExe = Window.Exe,
            Width = ClientWidth, Height = ClientHeight, X = phase is CodexIssue.FirstVideo or CodexIssue.VideoIdle ? 2 : 1,
            Y = adaptive && urgent ? 1 : 0, Delta = pendingSerial,
            EndX = shortPoll ? 1 : 0,
            Button = reopen ? SkyFramePolicy.Reopen : adaptive ? SkyFramePolicy.Sample : SkyFramePolicy.Capability };
        long began = Environment.TickCount64;
        try
        {
            var reply = await QueryAsync(Window.Target, call, ct).ConfigureAwait(false);
            if (reply.Data == SkyFramePolicy.Idle || reopen)
                FailureLog.Write(reply.Data == SkyFramePolicy.Idle ? "sky.frame-idle" : "sky.frame-reopened", correlation: call.Id,
                    code: (int)phase, elapsedMs: Environment.TickCount64 - began, localOnly: true, level: FailureLog.Level.Info);
            return reply;
        }
        catch (Exception error) when (error is not (OperationCanceledException or AgentSessionServer.CaptureUnconfirmedException))
        {
            var issue = error is AgentSessionServer.SkyCaptureException { Copy: true } ? CodexIssue.CaptureCopy : CodexIssue.CaptureSource;
            FailureLog.Write("sky.frame-source", correlation: call.Id, code: (int)phase, elapsedMs: Environment.TickCount64 - began,
                localOnly: true, level: FailureLog.Level.Warning);
            throw SkyFramePolicy.Failure(issue);
        }
    }

    // The agent retires an idle v2 binding after 35 s. Never renew it by silently selecting another window.
    internal bool Expired => _last > 0 && Environment.TickCount64 - _lastReadStarted >= 30_000;
    private int _disposed;

    private WindowGpuCapture(CodexWindow window, McpReplyFrame info)
    {
        Window = window;
        _binding = info.WindowBinding!;
        var t = window.Target;
        _slot = new DirectFrameSlot(t.Luid, info.Width, info.Height, t.User, "png", null, t.Channel);
    }

    internal Task CloseSourceAsync() => CloseSourceAsync(Window, _binding);

    private static async Task CloseSourceAsync(CodexWindow window, string binding)
    {
        if (!window.Controlled) return;
        var t = window.Target;
        if (!t.Server.IsCurrentGeneration(t.Generation)) return; // old worker owns teardown on disconnect
        var response = await t.Server.CallMcpAsync(t.Generation, new McpCallFrame { Op = "sky_close_v1", Key = binding },
            TimeSpan.FromSeconds(4), CancellationToken.None, () => t.Server.IsCurrentGeneration(t.Generation)).ConfigureAwait(false);
        if ((!response.Ok || response.DeliveryUncertain || response.Data != "closed") && t.Server.IsCurrentGeneration(t.Generation))
            throw new AgentSessionServer.CaptureUnconfirmedException();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _slot.Dispose(); } finally { Limit.Release(); }
    }

    private static async Task<McpReplyFrame> QueryAsync(CodexTarget target, McpCallFrame call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        target.Verify();
        var (reply, _, _) = await target.Server.CaptureGpuAsync(call, target.Generation, ct, target.Epoch,
            drainObservation: call.Op is "gpu_v2_info" or "gpu_v2_png" or "sky_window_check_v1").ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        target.Verify();
        return reply;
    }

    // A metadata query only. No WGC source, frame, input binding or cloud session is opened.
    internal static async Task<CodexWindow> SelectLocalAsync(CodexWindow row, bool clear = false)
    {
        if (row.Scope != SkyScope.Window) return row;
        var reply = await QueryAsync(row.Target, new McpCallFrame { Op = "sky_select_v1", Key = row.Reference,
            Button = clear ? "clear" : "choose" }, CancellationToken.None).ConfigureAwait(false);
        if (clear) return row;
        if (!WindowActivation.Token(reply.Data) || reply.FrameSeq != 0 || reply.WindowBinding != null) throw SkyReceipt.Invalid();
        return row with { Reference = reply.Data, ListedAt = Environment.TickCount64 };
    }
    internal static async Task<bool> MonitorAvailableAsync(CodexTarget target, CancellationToken ct)
    {
        var reply = await QueryAsync(target, new McpCallFrame { Op = "window_input_capabilities", Text = "sky_monitor_v1" }, ct).ConfigureAwait(false);
        return reply.Data == "sky_monitor_v1" && reply.FrameSeq == 0 && reply.WindowBinding == null;
    }

    internal static async Task<List<CodexWindow>> ListAsync(CodexTarget target, CancellationToken ct)
    {
        // Metadata only. Unlike windows_list, fullscreen_inspect supplies the exe for each explicit window_ref.
        if (target.Luid == 0) await target.BindAsync(ct).ConfigureAwait(false);
        long listedAt = Environment.TickCount64;
        var reply = await QueryAsync(target, new McpCallFrame { Op = "fullscreen_inspect" }, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(reply.Data);
        var rows = new List<CodexWindow>();
        foreach (var item in doc.RootElement.GetProperty("windows").EnumerateArray())
        {
            string? exe = CodexRpc.Text(item, "process_exe"), reference = CodexRpc.Text(item, "window_ref");
            if (exe is not { Length: >= 5 and <= 255 } || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                exe.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || reference == null || !WindowActivation.Token(reference) ||
                !item.GetProperty("visible").GetBoolean()) continue;
            var r = item.GetProperty("client_bounds");
            int w = checked(r[2].GetInt32() - r[0].GetInt32()), h = checked(r[3].GetInt32() - r[1].GetInt32());
            if (!DirectFrameLayout.SupportsSize(w, h)) continue;
            string state = item.GetProperty("foreground").GetBoolean() ? " · 前台" : "";
            rows.Add(new(target, exe, reference, $"{rows.Count + 1}. {exe} · {w}×{h}{state}", listedAt, Foreground: state.Length != 0));
        }
        return rows;
    }

    internal static async Task<WindowGpuCapture> OpenAsync(CodexWindow window, CancellationToken ct, bool desktopControl = false, bool localConsole = false)
    {
        if (desktopControl && !window.Monitor) throw SkyReceipt.Invalid();
        if (!window.Monitor && !WindowActivation.Token(window.Reference)) throw new CodexFailure("需要重新选择窗口。");
        if (!await Limit.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false)) throw new CodexFailure("显存取帧繁忙。");
        string? pending = null;
        try
        {
            var t = window.Target;
            await t.BindAsync(ct).ConfigureAwait(false);
            var capability = await QueryAsync(t, new McpCallFrame { Op = "window_v2_capabilities" }, ct).ConfigureAwait(false);
            if (capability.Data != "window_v2") throw new CodexFailure("请更新通道代理并重连。");
            if (!localConsole && !window.Monitor && window.ReferenceExpired) throw new CodexFailure("窗口列表已过期，请刷新后重新选窗。");
            if (window.Controlled)
            {
                if (!window.Foreground || window.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase))
                    throw SkyReceipt.Invalid();
                var caps = await QueryAsync(t, new McpCallFrame { Op = "window_input_capabilities", Text = UnifiedInputSession.Capability }, ct).ConfigureAwait(false);
                if (caps.Data != UnifiedInputSession.Capability) throw new CodexFailure("通道代理不支持安全控制，请更新代理并重新连接。");
                var receipts = await QueryAsync(t, new McpCallFrame { Op = "window_input_capabilities", Text = UnifiedInputSession.ReceiptCapability }, ct).ConfigureAwait(false);
                if (receipts.Data != UnifiedInputSession.ReceiptCapability || receipts.FrameSeq != 0 || receipts.WindowBinding != null)
                    throw new CodexFailure("请更新配套代理并重新连接，以核验操作是否已投递。", CodexIssue.InputRetired);
                var frames = await QueryAsync(t, new McpCallFrame { Op = "window_input_capabilities", Text = SkyFramePolicy.Sample }, ct).ConfigureAwait(false);
                if (frames.Data != SkyFramePolicy.Sample || frames.FrameSeq != 0 || frames.WindowBinding != null)
                    throw new CodexFailure("请更新配套通道代理并重新连接，以支持静态画面采集。", CodexIssue.CaptureSource);
            }
            if (localConsole || desktopControl)
            {
                var shell = await QueryAsync(t, new McpCallFrame { Op = "window_input_capabilities", Text = UnifiedInputSession.ShellCapability }, ct).ConfigureAwait(false);
                if (shell.Data != UnifiedInputSession.ShellCapability || shell.FrameSeq != 0 || shell.WindowBinding != null)
                    throw new CodexFailure("请更新通道代理并重新连接，以使用持续控制。", CodexIssue.InputRetired);
            }
            if (localConsole && desktopControl)
            {
                var proof = await QueryAsync(t, new McpCallFrame { Op = "window_input_capabilities", Text = MonitorProof }, ct).ConfigureAwait(false);
                if (proof.Data != MonitorProof || proof.FrameSeq != 0 || proof.WindowBinding != null || proof.DeliveryUncertain)
                    throw new CodexFailure("请同步更新通道代理并重新连接，以核验整屏切换后的画面。", CodexIssue.InputRetired);
            }
            string access = window.Scope switch
            {
                SkyScope.Preview => "observe", SkyScope.Window => localConsole ? "sky-window-v2" : "sky-window-v1", SkyScope.SessionDesktop => desktopControl ? "sky-monitor-v3" : window.Monitor ? "sky-monitor-v1" : "sky-desktop-v1",
                _ => throw SkyReceipt.Invalid()
            };
            t.Verify();
            var (info, _, _) = await t.Server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_v2_info", Button = access,
                ProcessExe = window.Exe, Text = window.Reference, Key = t.Luid.ToString(CultureInfo.InvariantCulture) },
                t.Generation, ct, t.Epoch, validateReply: reply =>
                {
                    if (!window.Controlled) return;
                    if (string.IsNullOrEmpty(reply.WindowBinding)) throw new AgentSessionServer.CaptureUnconfirmedException();
                    pending = reply.WindowBinding;
                }, drainObservation: true).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            t.Verify();
            FrameReplyValidation.CheckProbe(info, t.Luid, true, 0, 0);
            var capture = new WindowGpuCapture(window, info) { DesktopControl = desktopControl, LocalConsole = localConsole };
            pending = null; // The returned slot now owns the binding and the capacity permit.
            return capture;
        }
        catch (Exception error)
        {
            try
            {
                if (pending != null) await CloseSourceAsync(window, pending).ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                FailureLog.Write("codex.window-slot-rollback", code: cleanup.HResult, localOnly: true);
                throw new AgentSessionServer.CaptureUnconfirmedException();
            }
            finally { Limit.Release(); }
            if (!ct.IsCancellationRequested) FailureLog.Write("codex.window-slot-open", level: FailureLog.Level.Warning);
            if (window.Controlled && error is not (OperationCanceledException or AgentSessionServer.CaptureUnconfirmedException or CodexFailure { Issue: not null }))
                throw SkyFramePolicy.Failure(CodexIssue.CaptureSource);
            throw;
        }
    }

    internal bool IsTestWindow => Window.Exe.Equals("WindowInputProbe.exe", StringComparison.OrdinalIgnoreCase);

    internal async Task<SkyReceipt> CheckProbeAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (!IsTestWindow || _last <= 0 || Expired) throw new CodexFailure("仅可对同一构建的专用测试窗口实测，请重新预览。");
        var layout = _slot.Layout;
        var sequence = _last.ToString(CultureInfo.InvariantCulture);
        var started = Environment.TickCount64;
        var reply = await QueryAsync(Window.Target, new McpCallFrame { Op = "sky_window_check_v1", Button = "probe",
            Key = _binding, Text = sequence, ProcessExe = Window.Exe, Width = layout.Width, Height = layout.Height,
            X = layout.Width / 2, Y = layout.Height / 2 }, ct).ConfigureAwait(false);
        if (_last.ToString(CultureInfo.InvariantCulture) != sequence || Environment.TickCount64 - started >= 750)
            throw new CodexFailure("目标核验已过期。");
        return SkyReceipt.Parse(reply.Data, sequence, started);
    }

    internal static bool MatchesProbe(CodexFrame frame, int step)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(frame.Png));
        using var image = new Bitmap(stream);
        var p = image.GetPixel(image.Width * 29 / 32, image.Height * 5 / 32);
        return Math.Abs(p.R - (32 + 36 * step)) <= 10 && Math.Abs(p.G - 91) <= 10 && Math.Abs(p.B - 196) <= 10;
    }

    internal DirectFrameSlot OpenVideoSlot()
    {
        var t = Window.Target;
        t.Verify();
        return new(t.Luid, _slot.Layout.Width, _slot.Layout.Height, t.User, "buffered-d3d11", null, t.Channel, video: true);
    }

    internal bool Sampled { get; private set; }
    internal async Task<long?> ReadVideoAsync(DirectFrameSlot video, Action<IntPtr, long> encode, bool reopen, CodexIssue phase,
        CancellationToken ct, bool adaptive, bool urgent, int pendingSerial = 0, bool shortPoll = false, SkyStageTimings? timings = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_last <= 0 || Expired) throw new CodexFailure("原预览已过期，请重新预览。");
        _lastReadStarted = Environment.TickCount64;
        var layout = _slot.Layout;
        long began = SkyStageTimings.Start();
        var reply = Window.Controlled ? await ReadSourceAsync(video.Target, reopen, phase, ct, adaptive, urgent, pendingSerial, shortPoll).ConfigureAwait(false) :
            await QueryAsync(Window.Target, new McpCallFrame { Op = "gpu_v2_png", Key = _binding,
                Button = "sky-video-v1", Text = video.Target, ProcessExe = Window.Exe, Width = layout.Width,
                Height = layout.Height }, ct).ConfigureAwait(false);
        bool yielded = shortPoll && reply.Data == "sky_poll_unwritten_v1";
        timings?.End(yielded ? "yield" : reply.Data == SkyFramePolicy.Idle ? "idle" : reopen ? "rebuild" :
            reply.SkySampled ? "sample" : adaptive ? "resident" : "fixed", began);
        if (yielded) return -1; // no slot write, no confirmation, no new input evidence
        if (DesktopControl && pendingSerial > 0 && !adaptive && !reopen &&
            reply.Data == FormattableString.Invariant($"sky_unwritten_v1:{pendingSerial}")) return 0;
        Sampled = reply.SkySampled;
        if (Sampled && (!adaptive || reopen || !Window.Controlled)) throw SkyFramePolicy.Failure(CodexIssue.CaptureCopy);
        if (Window.Controlled && reply.Data == SkyFramePolicy.Idle) return null;
        FrameReplyValidation.CheckCapture(reply, layout.Width, layout.Height, _last, Window.Controlled ? null : _binding, false);
        if (!LocalConsole) FrameReplyValidation.CheckAge(reply, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        began = SkyStageTimings.Start();
        if (Window.Controlled) await ConfirmAsync(reply, video.Target, null, null, ct,
            LocalConsole && DesktopControl && !adaptive && !reopen && !Sampled).ConfigureAwait(false);
        if (Window.Controlled) timings?.End("confirm", began);
        began = SkyStageTimings.Start();
        video.WithVideoTexture(texture => { ct.ThrowIfCancellationRequested(); encode(texture, reply.CapturedAtMs); });
        timings?.End("encode", began);
        ct.ThrowIfCancellationRequested();
        Window.Target.Verify();
        _last = reply.FrameSeq;
        return reply.CapturedAtMs;
    }

    // The owner serializes reads and waits for cancellation to settle before disposing the slot.
    internal async Task<CodexFrame> ReadAsync(CancellationToken ct, string? lease = null, long? after = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (Expired) throw new CodexFailure("窗口预览已过期，请刷新窗口并重新预览。");
        _lastReadStarted = Environment.TickCount64;
        var t = Window.Target;
        var layout = _slot.Layout;
        McpReplyFrame reply;
        if (Window.Controlled && lease == null && after == null)
        {
            var policy = new SkyFramePolicy(_lastReadStarted);
            var phase = _last == 0 ? CodexIssue.PreviewFrame : CodexIssue.BeforeSignal;
            bool reopen = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                reply = await ReadSourceAsync(_slot.Target, reopen, phase, ct).ConfigureAwait(false);
                long now = Environment.TickCount64;
                if (policy.Expired(now)) throw SkyFramePolicy.Failure(phase);
                if (reply.Data != SkyFramePolicy.Idle) break;
                reopen = policy.OnIdle(now, !FreeRdpChannelInput.HasPending);
                if (!reopen) throw SkyFramePolicy.Failure(phase);
            }
        }
        else reply = await QueryAsync(t, new McpCallFrame { Op = "gpu_v2_png", Key = _binding, Text = _slot.Target,
            Button = lease ?? "", AfterInputSequence = after,
            ProcessExe = Window.Exe, Width = layout.Width, Height = layout.Height }, ct).ConfigureAwait(false);
        FrameReplyValidation.CheckCapture(reply, layout.Width, layout.Height, _last, Window.Controlled ? null : _binding, false);
        FrameReplyValidation.CheckAge(reply, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (Window.Controlled) await ConfirmAsync(reply, _slot.Target, lease, after, ct).ConfigureAwait(false);
        var frame = CheckedImage(layout, width => _slot.Deliver(reply.FrameSeq, width), reply.CapturedAtMs, LocalConsole);
        t.Verify();
        FrameReplyValidation.CheckAge(reply, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        ct.ThrowIfCancellationRequested();
        _last = reply.FrameSeq;
        _verifiedAt = reply.CapturedAtMs;
        return frame;
    }

    internal static CodexFrame CheckedImage(DirectFrameLayout layout, Func<int, string> encode, long capturedAt, bool live = false)
    {
        int maxWidth = Math.Min(1280, 1280 * layout.Width / layout.Height);
        if (maxWidth < 1) throw new CodexFailure("窗口比例异常。");
        var (width, height) = layout.Scaled(maxWidth);
        string data = encode(maxWidth);
        using (var stream = new MemoryStream(Convert.FromBase64String(data)))
        using (var image = new Bitmap(stream))
        {
            if (image.Width != width || image.Height != height || height > 1280)
                throw new CodexFailure("窗口画面尺寸异常，已停止。");
            if (live) return new(data, width, height, layout.Width, layout.Height, capturedAt);
            using var thumb = new Bitmap(image, 32, 32);
            bool visible = false;
            for (int y = 0; !visible && y < 32; y++)
                for (int x = 0; x < 32; x++)
                    if (thumb.GetPixel(x, y).GetBrightness() > .03f) { visible = true; break; }
            if (!visible)
                throw new CodexFailure("窗口画面全黑，已停止。");
        }
        return new(data, width, height, layout.Width, layout.Height, capturedAt);
    }
}
