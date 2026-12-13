using System.Collections.Concurrent;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly ConcurrentDictionary<string, FrameStream> _frames = new();
    private readonly FrameCloseReceipts _frameCloseReceipts = new();
    private readonly SemaphoreSlim _frameLimit = new(8, 8);
    private System.Threading.Timer? _frameTimer;

    private sealed class FrameStream : IDisposable
    {
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly FrameUseGate Gate = new();
        public required AgentSessionServer Server;
        public required DirectGpuBridge? Bridge;
        public required string Channel, Generation, Format;
        public required long Luid;
        public required int Epoch, Width, Height;
        public required DirectFrameSlot Slot;
        public required CancellationToken Lifetime;
        public required SemaphoreSlim? Limit;
        public string? Exe, Binding;
        public bool Control;
        public bool Independent;
        public bool V2;
        public long Last, Used = Environment.TickCount64;
        public McpReplyFrame? Outstanding;
        private int _disposed;
        public bool Invalid => Lifetime.IsCancellationRequested || Server.CaptureEpoch(Generation) != Epoch ||
            (!V2 && (Bridge == null || (Independent ? !Bridge.WindowSessionActive : !Bridge.IsGpuActive || Bridge.PreferredAdapterLuid != Luid)));
        public bool Expired => Invalid || Environment.TickCount64 - Used >= (Outstanding == null ? 30000 : 5000);
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Slot.Dispose(); }
            finally
            {
                Limit?.Release();
                if (Outstanding != null) Slot.Timings?.Discard();
                Slot.Timings?.Report();
            }
        }
    }

    private async Task<object> StartFrameAsync(string id, string? exe, string scope, string format, bool control, long? pinned, WindowFrameOpen? request = null)
    {
        var (channel, server) = await ResolveExactChannelAsync(id).ConfigureAwait(false);
        if (channel == null || server == null) return Err("需要确切且已连接的直连通道");
        var bridge = request?.Access != null ? null : await FrameBridgeAsync(channel.Id, server, pinned.HasValue).ConfigureAwait(false);
        if (bridge == null && request?.Access == null) return Err("直连通道未就绪");
        var opened = await OpenFrameAsync(channel.Id, server, bridge, exe, format, control, pinned: pinned, request: request).ConfigureAwait(false);
        lock (_lifecycleGate)
        {
            if (opened.Invalid || !_frames.TryAdd(opened.Id, opened))
            {
                opened.Slot.Timings?.Invalidated(true);
                opened.Dispose();
                return Err("帧订阅已失效");
            }
        }
        return Ok(new { stream = opened.Id, channelId = opened.Channel, sessionGeneration = opened.Generation,
            width = opened.Width, height = opened.Height, format, scope, forInput = control,
            adapterLuid = opened.Luid.ToString(System.Globalization.CultureInfo.InvariantCulture) });
    }

    private Task<DirectGpuBridge?> FrameBridgeAsync(string id, AgentSessionServer server, bool independent = false) => OnUiAsync<DirectGpuBridge?>(() =>
    {
        var channel = _vm.Config.Rdp.Channels.SingleOrDefault(c => c != null && c.Id == id);
        if (channel == null || !ReferenceEquals(server, _vm.FindExistingAgentServer(channel)))
            throw new InvalidOperationException("取帧通道已更换");
        var surface = _vm.GetSurfaceClient(id);
        var bridge = surface?.DirectBridge as DirectGpuBridge;
        if (!_vm.IsDirectGpuMode && bridge == null) return null;
        if (!_vm.IsDirectGpuMode || surface?.State != RdpClientState.Connected || bridge == null ||
            (independent ? !bridge.WindowSessionActive : !bridge.IsGpuActive || bridge.PreferredAdapterLuid == 0))
            throw new InvalidOperationException("直连显存源未就绪或连接方式已更换，拒绝降级截图");
        return bridge;
    });

    private Task<bool> WindowConnectedAsync(string id, AgentSessionServer server) => OnUiAsync(() =>
    {
        var channel = _vm.Config.Rdp.Channels.SingleOrDefault(c => c != null && c.Id == id);
        return channel != null && _vm.IsDirectGpuMode && ReferenceEquals(server, _vm.FindExistingAgentServer(channel)) &&
            _vm.GetSurfaceClient(id)?.State == RdpClientState.Connected;
    });

    private async Task ValidateAsync(FrameStream stream)
    {
        using var elapsed = new FrameTimings.Span(stream.Slot.Timings, FrameTimings.Stage.Validate);
        if ((stream.V2 ? !await WindowConnectedAsync(stream.Channel, stream.Server).ConfigureAwait(false) :
            !ReferenceEquals(await FrameBridgeAsync(stream.Channel, stream.Server, stream.Independent).ConfigureAwait(false), stream.Bridge))
            || stream.Invalid || (stream.Control && !_vm.Config.McpAllowControl))
            throw new InvalidOperationException("显存连接或权限已改变");
    }

    private void RetireFrame(FrameStream stream)
    {
        if (_frames.TryRemove(new KeyValuePair<string, FrameStream>(stream.Id, stream)))
            _frameCloseReceipts.DisposeAndRemember(stream.Id, stream.Dispose);
    }

    private void ReapFrames(bool all = false)
    {
        foreach (var entry in _frames)
        {
            var s = entry.Value;
            if (all)
            {
                if (s.Gate.RequestRetirement()) RetireFrame(s);
                continue;
            }
            if (!s.Gate.TryEnter()) continue;
            bool expired = true;
            try
            {
                expired = s.Expired;
                if (expired) s.Slot.Timings?.Invalidated(s.Invalid);
            }
            finally { if (s.Gate.Exit(expired)) RetireFrame(s); }
        }
    }

    private async Task<(McpReplyFrame Info, string Generation, int Epoch, long Luid)> ProbeFrameAsync(
        AgentSessionServer server, DirectGpuBridge? bridge, string? exe, long? pinned, CancellationToken lifetime, WindowFrameOpen? request)
    {
        var v2 = request?.Access != null;
        var expected = v2 ? server.CurrentGeneration ?? throw new InvalidOperationException("WINDOW_SESSION_CHANGED") : null;
        int? expectedEpoch = null;
        if (v2)
        {
            var selector = request!.Value;
            if (!await WindowConnectedAsync(selector.Channel, server).ConfigureAwait(false)) throw new InvalidOperationException("WINDOW_SESSION_CHANGED");
            var (channel, current) = await ResolveExactChannelAsync(selector.Channel).ConfigureAwait(false);
            using var host = System.Diagnostics.Process.GetCurrentProcess();
            if (channel == null || current != server || RdpSessionService.FindSession(channel.User) is not { IsActive: true } session ||
                session.Id == host.SessionId || !server.MatchesWindowSession(session.Id)) throw new InvalidOperationException("WINDOW_SESSION_CHANGED");
            var (capability, _, stopEpoch) = await server.CaptureGpuAsync(new McpCallFrame { Op = "window_v2_capabilities" }, expected, lifetime).ConfigureAwait(false);
            if (capability.Data != "window_v2") throw new InvalidOperationException("WINDOW_V2_UNAVAILABLE");
            expectedEpoch = stopEpoch;
        }
        var probe = new McpCallFrame { Op = v2 ? "gpu_v2_info" : pinned.HasValue ? "gpu_window_info" : "gpu_info", ProcessExe = exe,
            Button = request?.Access ?? "", Text = request?.Reference ?? "",
            Key = pinned?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "" };
        var (info, generation, epoch) = await server.CaptureGpuAsync(probe, expected, lifetime, expectedEpoch).ConfigureAwait(false);
        if (!long.TryParse(info.Data, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var luid) ||
            luid == 0 || luid != (pinned ?? bridge!.PreferredAdapterLuid) ||
            info.FrameSeq != 0 || info.Width != info.SourceWidth || info.Height != info.SourceHeight ||
            (exe == null ? info.WindowBinding != null || info.Width != bridge!.Width || info.Height != bridge.Height : string.IsNullOrEmpty(info.WindowBinding)))
            throw new InvalidOperationException("无法核验显存源、窗口或适配器，请检查代理版本");
        return (info, generation, epoch, luid);
    }

    private async Task<FrameStream> OpenFrameAsync(string id, AgentSessionServer server, DirectGpuBridge? bridge,
        string? exe, string format, bool control, int[]? crop = null, long? pinned = null, WindowFrameOpen? request = null)
    {
        CancellationToken lifetime;
        lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? throw new InvalidOperationException("MCP 已关闭");
        if (!_frameLimit.Wait(0)) throw new InvalidOperationException("显存订阅数量已达上限");
        DirectFrameSlot? slot = null;
        FrameTimings? timing = null;
        try
        {
            if (FrameTimings.Enabled && format != "png")
                timing = new FrameTimings(_log, exe != null, control, format == "bgra8");
            using var elapsed = new FrameTimings.Span(timing, FrameTimings.Stage.Open);
            var (channel, active) = await ResolveExactChannelAsync(id).ConfigureAwait(false);
            if (channel == null || active != server || !LocalMcpAccess.CanOpen(exe != null, control, _vm.Config.McpAllowControl))
                throw new InvalidOperationException("目标通道或控制权限不可用");
            if (pinned.HasValue && (pinned == 0 || exe == null || request?.Access == null && (control || format != "d3d11") || crop != null))
                throw new InvalidOperationException("独立显存流仅支持只读窗口 D3D11");
            var (info, generation, epoch, luid) = await ProbeFrameAsync(server, bridge, exe, pinned, lifetime, request).ConfigureAwait(false);
            slot = new DirectFrameSlot(luid, info.Width, info.Height, channel.User, format, crop);
            slot.Timings = timing;
            var stream = new FrameStream { Server = server, Bridge = bridge, Generation = generation, Lifetime = lifetime,
                Epoch = epoch, Luid = luid, Width = info.Width, Height = info.Height, Channel = channel.Id,
                Independent = pinned.HasValue, V2 = request?.Access != null,
                Slot = slot, Format = format, Exe = exe, Binding = info.WindowBinding, Control = control, Limit = _frameLimit };
            await ValidateAsync(stream).ConfigureAwait(false);
            return stream;
        }
        catch (Exception error)
        {
            try { slot?.Dispose(); }
            finally
            {
                _frameLimit.Release();
                timing?.Failed(error);
                timing?.Report();
            }
            throw;
        }
    }

    private sealed record GroupKey(AgentSessionServer Server, DirectGpuBridge? Bridge, CancellationToken Listener,
        WindowFrameFanout.Key Window, bool V2);
    private sealed class CaptureGroup(FrameStream stream, WindowFrameProducer producer)
    {
        internal readonly FrameStream Stream = stream;
        internal readonly WindowFrameProducer Producer = producer;
        internal int Readers;
    }
    private readonly object _groupGate = new();
    private readonly Dictionary<GroupKey, CaptureGroup> _groups = new();

    private CaptureGroup CreateGroup(GroupKey key, string user)
    {
        var identity = key.Window.Source;
        var slot = new DirectFrameSlot(identity.AdapterLuid, identity.Width, identity.Height, user, "buffered-d3d11", null);
        try
        {
            if (FrameTimings.Enabled) slot.Timings = new FrameTimings(_log, true, false, false);
            var s = new FrameStream { Server = key.Server, Bridge = key.Bridge, Generation = identity.Generation,
                Lifetime = key.Listener, Epoch = identity.Epoch, Luid = identity.AdapterLuid, Width = identity.Width,
                Height = identity.Height, Channel = identity.Channel, Independent = true, Slot = slot, Format = "d3d11",
                V2 = key.V2,
                Exe = key.Window.Executable, Binding = identity.Binding, Control = false, Limit = null };
            WindowFrameFanout.Key Current() => s.Invalid ? throw new InvalidOperationException("窗口连接已换代") : key.Window;
            async Task<ReadOnlyFrameBuffer.Frame> Capture(CancellationToken token)
            {
                var r = await CaptureSourceAsync(s, token, null).ConfigureAwait(false);
                await ValidateAsync(s).ConfigureAwait(false);
                s.Last = r.FrameSeq;
                return new(Current().Source, r.FrameSeq, r.CapturedAtMs);
            }
            return new(s, new WindowFrameProducer(key.Window, TimeProvider.System, s.Lifetime, Current, Capture, slot.WithInput));
        }
        catch { slot.Dispose(); throw; }
    }

    private async Task ReleaseReaderAsync(GroupKey key, CaptureGroup group, DirectFrameSlot.BufferedPair? pair)
    {
        try
        {
            pair?.Dispose();
            lock (_groupGate)
            {
                if (--group.Readers != 0) return;
                _groups.Remove(key);
            }
            try { await group.Producer.DisposeAsync().ConfigureAwait(false); }
            finally { group.Stream.Dispose(); }
        }
        finally { _frameLimit.Release(); }
    }

    internal async Task<(ReadOnlyFramePump Pump, string First, string Second)> OpenBufferedWindowAsync(WindowFrameOpen request)
    {
        var (channel, server) = await ResolveExactChannelAsync(request.Channel).ConfigureAwait(false);
        if (channel == null || server == null || request.Access == "control") throw new InvalidOperationException("独立只读窗口通道不可用");
        var bridge = request.Access != null ? null : await FrameBridgeAsync(channel.Id, server, true).ConfigureAwait(false);
        if (bridge == null && request.Access == null) throw new InvalidOperationException("独立窗口通道不可用");
        CancellationToken lifetime;
        lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? throw new InvalidOperationException("MCP 已关闭");
        if (!_frameLimit.Wait(0)) throw new InvalidOperationException("显存订阅数量已达上限");
        CaptureGroup? group = null;
        GroupKey? key = null;
        DirectFrameSlot.BufferedPair? pair = null;
        try
        {
            if (!LocalMcpAccess.CanOpen(true, false, _vm.Config.McpAllowControl)) throw new UnauthorizedAccessException();
            var user = channel.User;
            var sid = DirectGpuControlBlock.TryResolveUserSid(user) ?? throw new InvalidOperationException("无法核验窗口账户");
            var (info, generation, epoch, luid) = await ProbeFrameAsync(server, bridge, request.Exe, request.Luid, lifetime, request).ConfigureAwait(false);
            var identity = new ReadOnlyFrameBuffer.Source(channel.Id, generation, epoch, info.WindowBinding!, luid, info.Width, info.Height);
            key = new(server, bridge, lifetime, new(identity, sid, request.Exe), request.Access != null);
            if ((key.V2 ? !await WindowConnectedAsync(channel.Id, server).ConfigureAwait(false) : !ReferenceEquals(await FrameBridgeAsync(channel.Id, server, true).ConfigureAwait(false), bridge)) ||
                channel.User != user || server.CaptureEpoch(generation) != epoch) throw new InvalidOperationException("窗口连接已换代");
            lock (_groupGate)
            {
                lifetime.ThrowIfCancellationRequested();
                if (!_groups.TryGetValue(key, out group)) _groups.Add(key, group = CreateGroup(key, user));
                group.Readers++;
            }
            group.Producer.Current();
            pair = group.Stream.Slot.CreatePair();
            var first = pair.Resource(0);
            var second = pair.Resource(1);
            var pump = new ReadOnlyFramePump(group.Producer, pair.Copy, pair.Returned, () => ReleaseReaderAsync(key, group, pair));
            return (pump, first, second);
        }
        catch
        {
            if (group == null) _frameLimit.Release();
            else await ReleaseReaderAsync(key!, group, pair).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<McpReplyFrame> CaptureSourceAsync(FrameStream s, CancellationToken token, string? lease)
    {
        await ValidateAsync(s).ConfigureAwait(false);
        var op = s.Independent ? "gpu_window_read" : s.Format == "png" ? "gpu_png" : s.Control ? "gpu_control" : "gpu_read";
        if (s.V2) op = s.Format == "png" ? "gpu_v2_png" : "gpu_v2_read";
        var (r, _, _) = await s.Server.CaptureGpuAsync(new McpCallFrame { Op = op, Text = s.Slot.Target,
            Key = s.Binding ?? "", ProcessExe = s.Exe, Width = s.Width, Height = s.Height, Button = lease ?? "" },
            s.Generation, token, s.Epoch, s.Slot.Timings).ConfigureAwait(false);
        if (r.Width != s.Width || r.Height != s.Height || r.SourceWidth != s.Width || r.SourceHeight != s.Height ||
            r.FrameSeq <= s.Last || !long.TryParse(r.Data, out var ticks) || ticks != r.FrameSeq ||
            (s.Exe == null ? r.WindowBinding != null : s.Control ? r.WindowBinding != null :
             r.WindowBinding != s.Binding && !(op == "gpu_png" && r.WindowBinding == null)))
            throw new InvalidOperationException("显存帧序号、目标或尺寸无效");
        CheckAge(r);
        token.ThrowIfCancellationRequested();
        return r;
    }

    private async Task<(McpReplyFrame Reply, string Png)> ReadFrameAsync(FrameStream s, CancellationToken token,
        int maxWidth = 0, string? lease = null)
    {
        var r = await CaptureSourceAsync(s, token, lease).ConfigureAwait(false);
        var ticks = r.FrameSeq;
        var png = s.Slot.Deliver(ticks, maxWidth);
        await ValidateAsync(s).ConfigureAwait(false);
        CheckAge(r);
        token.ThrowIfCancellationRequested();
        s.Last = ticks;
        return (r, png);
    }

    private static void CheckAge(McpReplyFrame reply)
    {
        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - reply.CapturedAtMs;
        if (age is < 0 or >= 5000) throw new InvalidOperationException("显存帧时间无效或已过期");
    }

    private async Task<McpReplyFrame> ConfirmAsync(FrameStream s, McpReplyFrame source, string? lease = null)
    {
        await ValidateAsync(s).ConfigureAwait(false);
        CheckAge(source);
        if (s.Exe == null || source.WindowBinding != null) return source;
        var (r, _, _) = await s.Server.CaptureGpuAsync(new McpCallFrame { Op = s.V2 ? "gpu_v2_confirm" : "gpu_confirm", Text = s.Slot.Target, Key = source.Data, Button = s.V2 ? lease ?? "" : "" },
            s.Generation, s.Lifetime, s.Epoch, s.Slot.Timings).ConfigureAwait(false);
        if (string.IsNullOrEmpty(r.WindowBinding) || r.Data != source.Data || r.CapturedAtMs != source.CapturedAtMs ||
            r.FrameSeq <= 0 || r.Width != s.Width || r.Height != s.Height || r.SourceWidth != s.Width || r.SourceHeight != s.Height)
            throw new InvalidOperationException("窗口观察确认不匹配");
        await ValidateAsync(s).ConfigureAwait(false);
        CheckAge(r);
        return r;
    }

    private async Task<(McpReplyFrame Reply, string? Generation)> CapturePngAsync(string id, AgentSessionServer server,
        DirectGpuBridge? bridge, string? exe, int[]? crop, int maxWidth, string? lease, WindowFrameOpen? request = null)
    {
        if (exe != null && (crop != null || maxWidth != 0)) throw new InvalidOperationException("窗口观察必须使用原生客户区");
        using var s = await OpenFrameAsync(id, server, bridge, exe, "png", request?.Access == "control", crop, request?.Luid, request).ConfigureAwait(false);
        var (source, png) = await ReadFrameAsync(s, s.Lifetime, maxWidth, lease).ConfigureAwait(false);
        var r = await ConfirmAsync(s, source, lease).ConfigureAwait(false);
        (r.Width, r.Height) = s.Slot.Layout.Scaled(maxWidth);
        r.Data = png;
        return (r, s.Generation);
    }

    private async Task<object> FramesAsync(JsonElement args)
    {
        string? Text(string key) => args.TryGetProperty(key, out var value) ? value.GetString() : null;
        var action = Text("action");
        string[] keys = action switch {
            "open" => ["action", "channel_id", "scope", "process_exe", "format", "for_input"],
            "acquire" => ["action", "stream", "after_seq", "timeout_ms"],
            "release" => ["action", "stream", "source_seq"],
            "close" => ["action", "stream"], _ => [] };
        var fields = args.EnumerateObject().Select(p => p.Name).ToArray();
        if (fields.Any(k => !keys.Contains(k)) || fields.Distinct().Count() != fields.Length) return Err("帧操作参数错误");
        if (action == "open")
        {
            var id = Text("channel_id");
            var exe = Text("process_exe");
            var scope = Text("scope");
            var format = Text("format") ?? "d3d11";
            var control = args.TryGetProperty("for_input", out var flag) && flag.GetBoolean();
            if (string.IsNullOrWhiteSpace(id) || format is not ("d3d11" or "bgra8") || scope is not ("window" or "channel") ||
                (scope == "window" ? string.IsNullOrWhiteSpace(exe) : exe != null || control)) return Err("订阅范围或格式无效");
            return await StartFrameAsync(id, exe, scope, format, control, null).ConfigureAwait(false);
        }
        var streamId = Text("stream") ?? "";
        if (!_frames.TryGetValue(streamId, out var s))
            return _frameCloseReceipts.Confirms(action, streamId)
                ? Ok(new { stream = streamId, closed = true }) : Err("帧流不存在");
        if (!s.Gate.TryEnter()) return Err("帧流正在处理请求");
        bool retire = false;
        var timing = s.Slot.Timings;
        var timedOut = false;
        try
        {
            if (action == "close") { retire = true; return Ok(new { stream = s.Id, closed = true }); }
            using var elapsed = new FrameTimings.Span(timing,
                action == "release" ? FrameTimings.Stage.Release : FrameTimings.Stage.Acquire);
            if (s.Expired) throw new InvalidOperationException("帧流已过期");
            if (action == "release")
            {
                if (s.Outstanding is not { } pending || args.GetProperty("source_seq").GetInt64() != s.Last)
                    return Err("不能归还其他帧");
                s.Slot.CheckReturned();
                var r = await ConfirmAsync(s, pending).ConfigureAwait(false);
                s.Outstanding = null;
                s.Used = Environment.TickCount64;
                timing?.Confirmed(r.CapturedAtMs);
                return Ok(new { stream = s.Id, sourceSeq = s.Last, sessionGeneration = s.Generation, channelId = s.Channel,
                    windowBinding = r.WindowBinding, frameSeq = r.FrameSeq, capturedAtMs = r.CapturedAtMs });
            }
            if (s.Outstanding != null || args.GetProperty("after_seq").GetInt64() != s.Last) return Err("请先归还上一帧并使用最近的源序号");
            var timeout = args.TryGetProperty("timeout_ms", out var ms) ? ms.GetInt32() : 4000;
            if (timeout is < 1 or > 5000) return Err("超时范围为 1–5000 毫秒");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(s.Lifetime);
            deadline.CancelAfter(timeout);
            McpReplyFrame source;
            try { (source, _) = await ReadFrameAsync(s, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                timedOut = deadline.IsCancellationRequested && !s.Lifetime.IsCancellationRequested;
                throw;
            }
            s.Outstanding = source;
            s.Used = Environment.TickCount64;
            var cpu = s.Format == "bgra8";
            return Ok(new { stream = s.Id, sourceSeq = s.Last, slotGeneration = s.Id, channelId = s.Channel,
                sessionGeneration = s.Generation, capturedAtMs = source.CapturedAtMs, width = s.Width, height = s.Height,
                format = s.Format, resource = s.Slot.Resource, adapterLuid = s.Luid.ToString(),
                stride = cpu ? s.Width * 4 : 0, length = cpu ? s.Width * s.Height * 4 + 16 : 0,
                acquireKey = cpu ? (int?)null : 1, releaseKey = cpu ? (int?)null : 0 });
        }
        catch (Exception error)
        {
            retire = true;
            if (timing != null && error.Message == "帧流已过期") timing.Invalidated(s.Invalid);
            else timing?.Failed(error, timedOut);
            throw;
        }
        finally
        {
            bool dispose = true;
            try { dispose = retire || s.Invalid; }
            finally { if (s.Gate.Exit(dispose)) RetireFrame(s); }
        }
    }
}
