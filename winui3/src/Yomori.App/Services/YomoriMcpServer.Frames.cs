using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly ConcurrentDictionary<string, FrameStream> _frames = new();
    private readonly FrameCloseReceipts _frameCloseReceipts = new();
    private readonly SemaphoreSlim _frameLimit = WindowGpuCapture.Limit;
    private System.Threading.Timer? _frameTimer;
    private int _nextMcpConsumerId = -1000;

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
        public int McpConsumerId;
        public bool ExcludeCursor;
        public long Last, Used = Environment.TickCount64;
        public McpReplyFrame? Outstanding;
        public long? AfterInputSequence;
        public bool Diagnostics;
        private int _disposed;
        public FrameOrigin? Origin;
        public bool DesktopReader => Origin != null && Exe == null;
        private async Task CloseDesktopAsync()
        {
            try
            {
                if (Server.CaptureEpoch(Generation) != Epoch) return;
                var reply = await Server.CallMcpAsync(Generation, new McpCallFrame {
                    Op = "gpu_desktop_stream_close_v1", Text = Slot.Target }, TimeSpan.FromSeconds(4),
                    CancellationToken.None, () => Server.CaptureEpoch(Generation) == Epoch).ConfigureAwait(false);
                if (!reply.Ok || reply.DeliveryUncertain || reply.Data != "closed")
                    FailureLog.Write("mcp-frame.desktop-close-unconfirmed", level: FailureLog.Level.Warning);
            }
            catch (Exception error) { FailureLog.Write("mcp-frame.desktop-close", error, localOnly: true); }
        }
        public bool Continuous;
        public volatile bool VideoRevoked;
        public bool Invalid => Lifetime.IsCancellationRequested || VideoRevoked ||
            (Origin != null && !Origin.Current(Luid)) ||
            (Continuous ? Server.VideoEpoch(Generation) : Server.CaptureEpoch(Generation)) != Epoch ||
            (!V2 && (Bridge == null || (Independent ? !Bridge.WindowSessionActive : !Bridge.IsGpuActive || Bridge.PreferredAdapterLuid != Luid)));
        public bool Expired => Invalid || Environment.TickCount64 - Used >= (Outstanding == null ? 30000 : 5000);
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (DesktopReader) _ = CloseDesktopAsync(); // agent also expires idle slots after 3 s
            try { Slot.Dispose(); }
            finally
            {
                if (McpConsumerId != 0) Bridge?.RemovePreviewConsumer(McpConsumerId);
                Limit?.Release();
                if (Outstanding != null) Slot.Timings?.Discard();
                Slot.Timings?.Report();
            }
        }
    }

    private async Task<object> StartFrameAsync(CancellationToken lifetime, string id, string? exe, string scope, string format, bool control, long? pinned, WindowFrameOpen? request = null, bool excludeCursor = false, string? reference = null)
    {
        var (channel, server) = await ResolveExactChannelAsync(id).ConfigureAwait(false);
        if (channel == null || server == null) return Err("需要确切且已连接的直连通道");
        var bridge = request?.Access != null ? null : await FrameBridgeAsync(channel.Id, server, independent: true).ConfigureAwait(false);
        if (bridge == null && request?.Access == null) return Err("直连通道未就绪");
        var opened = await OpenFrameAsync(lifetime, channel.Id, server, bridge, exe, format, control, pinned: pinned, request: request, excludeCursor: excludeCursor, reference: reference).ConfigureAwait(false);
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
        var channel = _desktop.Settings().Channels.SingleOrDefault(c => c != null && c.Id == id);
        if (channel == null || !ReferenceEquals(server, _desktop.FindExistingAgentServer(channel)))
            throw new InvalidOperationException("取帧通道已更换");
        var surface = _desktop.GetSurfaceClient(id);
        var bridge = surface?.DirectBridge as DirectGpuBridge;
        if (!_desktop.IsDirectGpuMode && bridge == null) return null;
        if (!_desktop.IsDirectGpuMode || surface?.State != RdpClientState.Connected || bridge == null ||
            (independent ? !bridge.WindowSessionActive : !bridge.IsGpuActive || bridge.PreferredAdapterLuid == 0))
            throw new InvalidOperationException("直连显存源未就绪或连接方式已更换，拒绝降级截图");
        return bridge;
    });

    private Task<bool> WindowConnectedAsync(string id, AgentSessionServer server) => OnUiAsync(() =>
    {
        var channel = _desktop.Settings().Channels.SingleOrDefault(c => c != null && c.Id == id);
        return channel != null && _desktop.IsDirectGpuMode && ReferenceEquals(server, _desktop.FindExistingAgentServer(channel)) &&
            _desktop.GetSurfaceClient(id)?.State == RdpClientState.Connected;
    });

    private async Task ValidateAsync(FrameStream stream)
    {
        using var elapsed = new FrameTimings.Span(stream.Slot.Timings, FrameTimings.Stage.Validate);
        if (stream.Origin is { } origin)
        {
            await ValidateOriginAsync(stream.Channel, origin, stream.Luid).ConfigureAwait(false);
            if (stream.Invalid) throw new InvalidOperationException("显存连接已改变");
            return;
        }
        if ((stream.V2 ? !await WindowConnectedAsync(stream.Channel, stream.Server).ConfigureAwait(false) :
            !ReferenceEquals(await FrameBridgeAsync(stream.Channel, stream.Server, stream.Independent).ConfigureAwait(false), stream.Bridge))
            || stream.Invalid)
            throw new InvalidOperationException("显存连接已改变");
    }

    private void RetireFrame(FrameStream stream)
    {
        if (!_frames.TryRemove(new KeyValuePair<string, FrameStream>(stream.Id, stream))) return;
        try { _frameCloseReceipts.DisposeAndRemember(stream.Id, stream.Dispose); }
        catch (Exception error) { FailureLog.Write("mcp-frame.dispose", error, stream.Channel); }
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
                if (expired)
                {
                    var invalid = s.Invalid;
                    s.Slot.Timings?.Invalidated(invalid);
                    if (s.Outstanding is { } pending)
                        FailureLog.Write(invalid ? "mcp-frame.source-lost" : "mcp-frame.return-timeout",
                            correlation: pending.Id, level: FailureLog.Level.Warning);
                }
            }
            catch (Exception error) { FailureLog.Write("mcp-frame.reap", error, s.Channel); }
            finally { if (s.Gate.Exit(expired)) RetireFrame(s); }
        }
    }

    private async Task<(McpReplyFrame Info, string Generation, int Epoch, long Luid)> ProbeFrameAsync(
        AgentSessionServer server, DirectGpuBridge? bridge, string? exe, long? pinned, CancellationToken lifetime, WindowFrameOpen? request,
        bool video = false, FrameOrigin? origin = null)
    {
        var v2 = request?.Access != null;
        var expected = origin?.Generation ?? (v2 ? server.CurrentGeneration ?? throw new InvalidOperationException("WINDOW_SESSION_CHANGED") : null);
        int? expectedEpoch = origin?.Epoch;
        if (v2)
        {
            var selector = request!.Value;
            if (!await WindowConnectedAsync(selector.Channel, server).ConfigureAwait(false)) throw new InvalidOperationException("WINDOW_SESSION_CHANGED");
            var (channel, current) = await ResolveExactChannelAsync(selector.Channel).ConfigureAwait(false);
            using var host = System.Diagnostics.Process.GetCurrentProcess();
            if (channel == null || current != server || RdpSessionService.FindSession(channel.User) is not { IsActive: true } session ||
                session.Id == host.SessionId || !server.MatchesWindowSession(session.Id)) throw new InvalidOperationException("WINDOW_SESSION_CHANGED");
            var (_, _, stopEpoch) = await server.CaptureGpuAsync(new McpCallFrame { Op = "window_v2_capabilities" }, expected, lifetime, expectedEpoch,
                validateReply: reply =>
                {
                    if (reply.Data == "window_v2") return;
                    FailureLog.Write("mcp-frame.invalid-capability-reply", correlation: reply.Id, level: FailureLog.Level.Warning);
                    throw new InvalidOperationException("WINDOW_V2_UNAVAILABLE");
                }).ConfigureAwait(false);
            expectedEpoch = stopEpoch;
        }
        var probe = new McpCallFrame { Op = video ? "gpu_video_info" : v2 ? "gpu_v2_info" : pinned.HasValue ? "gpu_window_info" : "gpu_info", ProcessExe = exe,
            Button = request?.Access ?? (video ? "foreground" : ""), Text = request?.Reference ?? "",
            Key = pinned?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "" };
        long luid = 0;
        var (info, generation, epoch) = await server.CaptureGpuAsync(probe, expected, lifetime, expectedEpoch,
            validateReply: reply => luid = FrameReplyValidation.CheckProbe(reply, pinned ?? bridge!.PreferredAdapterLuid,
                exe != null, exe == null ? bridge!.Width : 0, exe == null ? bridge!.Height : 0)).ConfigureAwait(false);
        return (info, generation, epoch, luid);
    }

    private async Task<FrameStream> OpenFrameAsync(CancellationToken lifetime, string id, AgentSessionServer server, DirectGpuBridge? bridge,
        string? exe, string format, bool control, int[]? crop = null, long? pinned = null, WindowFrameOpen? request = null, bool excludeCursor = false, string? reference = null)
    {
        if (!SkyListenerCurrent(lifetime)) throw new InvalidOperationException("MCP 已关闭");
        if (!await _frameLimit.WaitAsync(TimeSpan.FromSeconds(2), lifetime).ConfigureAwait(false))
            throw new InvalidOperationException("显存订阅数量已达上限");
        DirectFrameSlot? slot = null;
        FrameTimings? timing = null;
        var mcpConsumerId = 0;
        try
        {
            if (FrameTimings.Enabled && format != "png")
                timing = new FrameTimings(_log, exe != null, control, format == "bgra8", id);
            using var elapsed = new FrameTimings.Span(timing, FrameTimings.Stage.Open);
            var (channel, active) = await ResolveExactChannelAsync(id).ConfigureAwait(false);
            if (channel == null || active != server)
                throw new InvalidOperationException("目标通道不可用");
            if (pinned.HasValue && (pinned == 0 || exe == null || request?.Access == null && (control || format != "d3d11") || crop != null))
                throw new InvalidOperationException("独立显存流仅支持只读窗口 D3D11");
            FrameOrigin? origin = null;
            (McpReplyFrame info, string generation, int epoch, long luid) probe;
            if (bridge != null && !pinned.HasValue && request?.Access == null &&
                Version.TryParse(server.AgentVersion, out var version) && version >= (exe == null ? new Version(3, 2, 27) : DesktopSnapshotAgentVersion))
            {
                origin = await FrameOriginAsync(id, channel.User, server, bridge).ConfigureAwait(false);
                var (metadata, adapter) = await WindowGpuCapture.ProbeDesktopAsync(server, origin.Generation, origin.Epoch,
                    lifetime, stream: exe == null).ConfigureAwait(false);
                await ValidateOriginAsync(id, origin, adapter).ConfigureAwait(false);
                if (exe == null) probe = (metadata, origin.Generation, origin.Epoch, adapter);
                else
                {
                    request = new WindowFrameOpen(id, exe, adapter, control ? "control" : "observe", reference, Format: format);
                    probe = await ProbeFrameAsync(server, bridge, exe, adapter, lifetime, request, origin: origin).ConfigureAwait(false);
                }
            }
            else
            {
                if (reference != null) throw new InvalidOperationException("WINDOW_V2_UNAVAILABLE");
                if (bridge != null && !pinned.HasValue && request?.Access == null)
                {
                    if (!bridge.IsGpuActive || bridge.PreferredAdapterLuid == 0)
                        throw new InvalidOperationException("请更新通道代理至 3.2.27 或更高版本并重连，以使用独立显存流。");
                    mcpConsumerId = Interlocked.Decrement(ref _nextMcpConsumerId);
                    bridge.UpdatePreviewConsumer(mcpConsumerId, active: true, fpsCap: 60);
                }
                probe = await ProbeFrameAsync(server, bridge, exe, pinned, lifetime, request).ConfigureAwait(false);
            }
            var (info, generation, epoch, luid) = probe;
            slot = new DirectFrameSlot(luid, info.Width, info.Height, channel.User, format, crop, channel.Id);
            slot.Timings = timing;
            var stream = new FrameStream { Server = server, Bridge = bridge, Generation = generation, Lifetime = lifetime,
                Epoch = epoch, Luid = luid, Width = info.Width, Height = info.Height, Channel = channel.Id,
                Origin = origin, Independent = origin != null || pinned.HasValue, V2 = request?.Access != null,
                McpConsumerId = mcpConsumerId, ExcludeCursor = excludeCursor,
                Slot = slot, Format = format, Exe = exe, Binding = info.WindowBinding, Control = control, Limit = _frameLimit };
            await ValidateAsync(stream).ConfigureAwait(false);
            return stream;
        }
        catch (Exception error)
        {
            FailureLog.Write("mcp-frame.open", error, id);
            if (mcpConsumerId != 0) bridge?.RemovePreviewConsumer(mcpConsumerId);
            try { slot?.Dispose(); }
            catch (Exception cleanup) { FailureLog.Write("mcp-frame.cleanup-open-failure", cleanup, id); }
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
        WindowFrameFanout.Key Window, bool V2, CancellationToken Video);
    private sealed class CaptureGroup(FrameStream stream, WindowFrameProducer producer)
    {
        internal readonly FrameStream Stream = stream;
        internal readonly WindowFrameProducer Producer = producer;
        internal int Readers;
    }
    private readonly object _groupGate = new();
    private readonly Dictionary<GroupKey, CaptureGroup> _groups = new();

    private CancellationTokenSource? _windowVideo;
    private volatile int _windowVideoFps;

    internal void ApplyWindowVideo(bool enabled, int fps)
    {
        CancellationTokenSource? retired;
        lock (_groupGate)
        {
            _windowVideoFps = Math.Clamp(fps, 1, 60);
            if (enabled == (_windowVideo != null)) return;
            retired = _windowVideo;
            _windowVideo = enabled ? new CancellationTokenSource() : null;
        }
        if (retired == null) return;
        try { retired.Cancel(); }
        finally { retired.Dispose(); }
    }

    private CaptureGroup CreateGroup(GroupKey key, RdpChannel channel, string user, string diagnosticId)
    {
        var identity = key.Window.Source;
        var slot = new DirectFrameSlot(identity.AdapterLuid, identity.Width, identity.Height, user,
            key.Video.CanBeCanceled ? "publisher-d3d11" : "buffered-d3d11", null, identity.Channel);
        try
        {
            if (FrameTimings.Enabled) slot.Timings = new FrameTimings(_log, true, false, false, identity.Channel);
            var s = new FrameStream { Server = key.Server, Bridge = key.Bridge, Generation = identity.Generation,
                Lifetime = key.Listener, Continuous = key.Video.CanBeCanceled, Epoch = identity.Epoch, Luid = identity.AdapterLuid, Width = identity.Width,
                Height = identity.Height, Channel = identity.Channel, Independent = true, Slot = slot, Format = "d3d11",
                V2 = key.V2,
                Exe = key.Window.Executable, Binding = identity.Binding, Control = false, Limit = null };
            WindowPublisher? publisher = null;
            WindowFrameFanout.Key Current() => s.Invalid || key.Video.IsCancellationRequested || publisher?.Invalid == true
                ? throw new InvalidOperationException("窗口连接已换代") : key.Window;
            if (key.Video.CanBeCanceled)
            {
                var counters = new VideoCounters(() => _windowVideoFps);
                publisher = new WindowPublisher(this, key, s, channel, user, counters);
                return new(s, new WindowFrameProducer(key.Window, TimeProvider.System, s.Lifetime, Current,
                    publisher.NextAsync, publisher.Publish, key.Video, counters, publisher.StopAsync));
            }
            async Task<ReadOnlyFrameBuffer.Frame> Capture(CancellationToken token)
            {
                var r = await CaptureSourceAsync(s, token, null).ConfigureAwait(false);
                await ValidateAsync(s).ConfigureAwait(false);
                s.Last = r.FrameSeq;
                return new(Current().Source, r.FrameSeq, r.CapturedAtMs);
            }
            return new(s, new WindowFrameProducer(key.Window, TimeProvider.System, s.Lifetime, Current, Capture, slot.WithInput));
        }
        catch
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.yomori-mcp-server-fram.create-group.35614c7a", handledRoute: true);
            try { slot.Dispose(); }
            catch (Exception cleanup) { FailureLog.Write("mcp-frame.cleanup-create-group", cleanup, diagnosticId); }
            throw;
        }
    }

    private async Task ReleaseReaderAsync(GroupKey key, CaptureGroup group, DirectFrameSlot.BufferedPair? pair, string diagnosticId)
    {
        Exception? failure = null;
        void Record(string stage, Exception error)
        {
            failure ??= error;
            FailureLog.Write(stage, error, diagnosticId);
        }

        try
        {
            try { pair?.Dispose(); }
            catch (Exception error) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.yomori-mcp-server-fram.release-reader-asyn.06c2d8d5", handledRoute: true);
                Record("mcp-frame.release-reader-pair", error);
            }
            bool last;
            lock (_groupGate)
            {
                last = --group.Readers == 0;
                if (last) _groups.Remove(key);
            }
            if (last)
            {
                try { await group.Producer.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.yomori-mcp-server-fram.release-reader-asyn.c63a4455", handledRoute: true);
                    Record("mcp-frame.release-group-producer", error);
                }
                try { group.Stream.Dispose(); }
                catch (Exception error) {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.delegated.yomori-mcp-server-fram.release-reader-asyn.21d21319", handledRoute: true);
                    Record("mcp-frame.release-group-slot", error);
                }
            }
        }
        catch (Exception error) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.yomori-mcp-server-fram.release-reader-asyn.5a300b57", handledRoute: true);
            Record("mcp-frame.detach-reader-group", error);
        }
        finally
        {
            try { await ReleaseVideoBindingAsync(key).ConfigureAwait(false); }
            catch (Exception error)
            {
                failure ??= error;
                FailureLog.Write("mcp-frame.release-video-binding", error, diagnosticId);
            }
            try { _frameLimit.Release(); }
            catch (Exception error) {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.delegated.yomori-mcp-server-fram.release-reader-asyn.f9b12151", handledRoute: true);
                Record("mcp-frame.release-reader-capacity", error);
            }
        }
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }

    private static Task ReleaseVideoBindingAsync(GroupKey key) => key.Video.CanBeCanceled
        ? key.Server.ReleaseWindowVideoAsync(key.Window.Source.Generation, key.Window.Executable, key.Window.Source.Binding)
        : Task.CompletedTask;

    private async Task<(ReadOnlyFramePump Pump, string First, string Second)> OpenBufferedWindowAsync(WindowFrameOpen request,
        string diagnosticId, CancellationToken lifetime)
    {
        var (channel, server) = await ResolveExactChannelAsync(request.Channel).ConfigureAwait(false);
        if (channel == null || server == null || request.Access == "control") throw new InvalidOperationException("独立只读窗口通道不可用");
        var bridge = request.Access != null ? null : await FrameBridgeAsync(channel.Id, server, true).ConfigureAwait(false);
        if (bridge == null && request.Access == null) throw new InvalidOperationException("独立窗口通道不可用");
        if (!SkyListenerCurrent(lifetime)) throw new InvalidOperationException("MCP 已关闭");
        if (!await _frameLimit.WaitAsync(TimeSpan.FromSeconds(2), lifetime).ConfigureAwait(false))
            throw new InvalidOperationException("显存订阅数量已达上限");
        CaptureGroup? group = null;
        GroupKey? key = null;
        DirectFrameSlot.BufferedPair? pair = null;
        try
        {
            var user = channel.User;
            var sid = DirectGpuControlBlock.TryResolveUserSid(user, channel.Id) ?? throw new InvalidOperationException("无法核验窗口账户");
            CancellationToken video;
            lock (_groupGate) video = _windowVideo?.Token ?? default;
            if (video.CanBeCanceled && !server.SupportsVideoActivation)
                throw new InvalidOperationException("请先升级窗口视频代理至 3.2.25 并重连");
            var openingGeneration = video.CanBeCanceled ? server.CurrentGeneration : null;
            var openingEpoch = openingGeneration == null ? null : server.CaptureEpoch(openingGeneration);
            var (info, generation, epoch, luid) = await ProbeFrameAsync(server, bridge, request.Exe, request.Luid,
                lifetime, request, video.CanBeCanceled).ConfigureAwait(false);
            var identity = new ReadOnlyFrameBuffer.Source(channel.Id, generation, epoch, info.WindowBinding!, luid, info.Width, info.Height);
            key = new(server, bridge, lifetime, new(identity, sid, request.Exe), request.Access != null, video);
            if ((key.V2 ? !await WindowConnectedAsync(channel.Id, server).ConfigureAwait(false) : !ReferenceEquals(await FrameBridgeAsync(channel.Id, server, true).ConfigureAwait(false), bridge)) ||
                channel.User != user || (video.CanBeCanceled ? server.VideoEpoch(generation) : server.CaptureEpoch(generation)) != epoch)
                throw new InvalidOperationException("窗口连接已换代");
            lock (_groupGate)
            {
                lifetime.ThrowIfCancellationRequested();
                // Activation advances the input epoch before taking its group snapshot.
                // A probe must either be in that snapshot or fail and release its binding.
                if (video.CanBeCanceled && (generation != openingGeneration || openingEpoch == null ||
                    server.CaptureEpoch(generation) != openingEpoch || server.VideoEpoch(generation) != epoch))
                    throw new InvalidOperationException("开流时窗口状态已变化，请重新开流");
                if (video != (_windowVideo?.Token ?? default)) throw new InvalidOperationException("视频设置已更改，请重新开流");
                if (!_groups.TryGetValue(key, out group)) _groups.Add(key, group = CreateGroup(key, channel, user, diagnosticId));
                group.Readers++;
            }
            group.Producer.Current();
            pair = group.Stream.Slot.CreatePair();
            var first = pair.Resource(0);
            var second = pair.Resource(1);
            bool Copy(int index, bool reclaim) => pair.Copy(index, reclaim, video.CanBeCanceled);
            var pump = new ReadOnlyFramePump(group.Producer, Copy, pair.Returned,
                () => ReleaseReaderAsync(key, group, pair, diagnosticId), diagnosticId);
            return (pump, first, second);
        }
        catch (Exception error)
        {
            FailureLog.Write("mcp-frame.open-buffered", error, diagnosticId);
            try
            {
                if (group == null)
                {
                    try { if (key != null) await ReleaseVideoBindingAsync(key).ConfigureAwait(false); }
                    finally { _frameLimit.Release(); }
                }
                else await ReleaseReaderAsync(key!, group, pair, diagnosticId).ConfigureAwait(false);
            }
            catch (Exception cleanup) { FailureLog.Write("mcp-frame.cleanup-open-buffered", cleanup, diagnosticId); }
            throw;
        }
    }

    private async Task<McpReplyFrame> CaptureSourceAsync(FrameStream s, CancellationToken token, string? lease)
    {
        await ValidateAsync(s).ConfigureAwait(false);
        var op = s.Independent ? "gpu_window_read" : s.Format == "png" ? "gpu_png" : s.Control ? "gpu_control" : "gpu_read";
        if (s.V2) op = s.Format == "png" ? "gpu_v2_png" : "gpu_v2_read";
        if (s.DesktopReader) op = "gpu_desktop_stream_read_v1";
        var (r, _, _) = await s.Server.CaptureGpuAsync(new McpCallFrame { Op = op, Text = s.Slot.Target,
            AfterInputSequence = s.AfterInputSequence,
            Diagnostics = s.Diagnostics,
            ExcludeCursor = s.ExcludeCursor,
            Key = s.DesktopReader ? s.Luid.ToString(System.Globalization.CultureInfo.InvariantCulture) : s.Binding ?? "",
            ProcessExe = s.Exe, Width = s.Width, Height = s.Height, Button = lease ?? "" },
            s.Generation, token, s.Epoch, s.Slot.Timings).ConfigureAwait(false);
        FrameReplyValidation.CheckCapture(r, s.Width, s.Height, s.Last, s.Exe == null || s.Control ? null : s.Binding,
            allowMissingBinding: op == "gpu_png");
        CheckAge(r);
        token.ThrowIfCancellationRequested();
        return r;
    }

    private async Task<(McpReplyFrame Reply, string Png)> ReadFrameAsync(FrameStream s, CancellationToken token,
        int maxWidth = 0, string? lease = null)
    {
        var started = s.Diagnostics ? Stopwatch.GetTimestamp() : 0;
        var r = await CaptureSourceAsync(s, token, lease).ConfigureAwait(false);
        var ticks = r.FrameSeq;
        var delivery = s.Diagnostics ? Stopwatch.GetTimestamp() : 0;
        var png = s.Slot.Deliver(ticks, maxWidth);
        if (r.FrameDiagnostics is { } stages) stages["frame_delivery_us"] = Stopwatch.GetElapsedTime(delivery).Ticks / 10;
        await ValidateAsync(s).ConfigureAwait(false);
        CheckAge(r);
        token.ThrowIfCancellationRequested();
        if (s.AfterInputSequence is long seq && !s.Server.HasInputFence(s.Generation, s.Epoch, seq))
            throw new InvalidOperationException("WINDOW_INPUT_FENCE_INVALID");
        if (r.FrameDiagnostics is { } summary) summary["acquire_work_us"] = Stopwatch.GetElapsedTime(started).Ticks / 10;
        s.Last = ticks;
        return (r, png);
    }

    private static void CheckAge(McpReplyFrame reply) =>
        FrameReplyValidation.CheckAge(reply, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    private async Task<McpReplyFrame> ConfirmAsync(FrameStream s, McpReplyFrame source, string? lease = null)
    {
        await ValidateAsync(s).ConfigureAwait(false);
        CheckAge(source);
        if (s.Exe == null || source.WindowBinding != null) return source;
        var (r, _, _) = await s.Server.CaptureGpuAsync(new McpCallFrame { Op = s.V2 ? "gpu_v2_confirm" : "gpu_confirm",
            AfterInputSequence = s.AfterInputSequence, Text = s.Slot.Target, Key = source.Data, Button = s.V2 ? lease ?? "" : "" },
            s.Generation, s.Lifetime, s.Epoch, s.Slot.Timings, validateReply: reply =>
            {
                FrameReplyValidation.CheckConfirmation(reply, source, s.Width, s.Height);
                CheckAge(reply);
            }).ConfigureAwait(false);
        await ValidateAsync(s).ConfigureAwait(false);
        CheckAge(r);
        return r;
    }

    private async Task<(McpReplyFrame Reply, string? Generation)> CapturePngAsync(CancellationToken lifetime, string id, AgentSessionServer server,
        DirectGpuBridge? bridge, string? exe, int[]? crop, int maxWidth, string? lease, WindowFrameOpen? request = null,
        long? afterInputSequence = null, bool excludeCursor = false)
    {
        if (exe != null && (crop != null || maxWidth != 0)) throw new InvalidOperationException("窗口观察必须使用原生客户区");
        using var s = await OpenFrameAsync(lifetime, id, server, bridge, exe, "png", request?.Access == "control", crop, request?.Luid, request, excludeCursor).ConfigureAwait(false);
        s.AfterInputSequence = request?.AfterInputSequence ?? afterInputSequence;
        var (source, png) = await ReadFrameAsync(s, s.Lifetime, maxWidth, lease).ConfigureAwait(false);
        var r = await ConfirmAsync(s, source, lease).ConfigureAwait(false);
        (r.Width, r.Height) = s.Slot.Layout.Scaled(maxWidth);
        r.Data = png;
        return (r, s.Generation);
    }

    private async Task<object> FramesAsync(JsonElement args, CancellationToken lifetime)
    {
        string? Text(string key) => args.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var action = Text("action");
        if (action is "pipe_open" or "pipe_status" or "pipe_close")
        {
            var mapped = new Dictionary<string, object?> { ["action"] = action[5..] };
            foreach (var p in args.EnumerateObject())
                if (p.Name != "action") mapped[p.Name] = p.Value;
            return await FramePipeAsync(JsonSerializer.SerializeToElement(mapped), lifetime).ConfigureAwait(false);
        }
        string[] keys = action switch {
            "open" => ["action", "channel_id", "scope", "process_exe", "format", "for_input", "adapter_luid", "access", "window_ref", "exclude_cursor"],
            "acquire" => ["action", "stream", "after_seq", "after_input_sequence", "timeout_ms", "diagnostics"],
            "release" => ["action", "stream", "source_seq"],
            "close" => ["action", "stream"], _ => [] };
        var fields = args.EnumerateObject().Select(p => p.Name).ToArray();
        if (fields.Any(k => !keys.Contains(k)) || fields.Distinct().Count() != fields.Length) return Err("帧操作参数错误");
        if (action == "open")
        {
            var excludeCursor = false;
            if (args.TryGetProperty("exclude_cursor", out var ecProp))
            {
                if (ecProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Err("exclude_cursor 需为布尔值");
                excludeCursor = ecProp.GetBoolean();
            }
            var reference = Text("window_ref");
            if (args.TryGetProperty("window_ref", out _) && (reference == null || !WindowActivation.Token(reference) ||
                string.IsNullOrWhiteSpace(Text("process_exe")) || args.TryGetProperty("scope", out _) && Text("scope") != "window"))
                return Err("WINDOW_REF_INVALID");
            if (args.TryGetProperty("access", out _) && Text("access") is not ("control" or "observe") ||
                args.TryGetProperty("for_input", out var requested) && (requested.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                    Text("access") != null && (Text("access") == "control") != requested.GetBoolean())) return Err("WINDOW_ARGUMENTS_INVALID");
            if (args.TryGetProperty("adapter_luid", out _))
            {
                var openObj = new Dictionary<string, object?>();
                foreach (var p in args.EnumerateObject())
                    if (p.Name is "channel_id" or "process_exe" or "adapter_luid" or "access" or "window_ref" or "format")
                        openObj[p.Name] = p.Value;
                if (!openObj.ContainsKey("access") && args.TryGetProperty("for_input", out var fi) && fi.ValueKind == JsonValueKind.True)
                    openObj["access"] = "control";
                var openJson = JsonSerializer.SerializeToElement(openObj);
                if (!WindowFrameOpen.TryParse(openJson, out var req, "slot")) return Err("WINDOW_ARGUMENTS_INVALID");
                return await StartFrameAsync(lifetime, req.Channel, req.Exe, "window", req.Format, req.Access == "control", req.Luid, req, excludeCursor).ConfigureAwait(false);
            }
            var id = Text("channel_id");
            var exe = Text("process_exe");
            var scope = Text("scope") ?? (string.IsNullOrWhiteSpace(exe) ? "channel" : "window");
            var format = Text("format") ?? "d3d11";
            var control = (args.TryGetProperty("for_input", out var flag) && flag.ValueKind == JsonValueKind.True)
                || Text("access") == "control";
            if (string.IsNullOrWhiteSpace(id) || format is not ("d3d11" or "bgra8") || scope is not ("window" or "channel") ||
                (scope == "window" ? string.IsNullOrWhiteSpace(exe) : exe != null || control)) return Err("订阅范围或格式无效");
            return await StartFrameAsync(lifetime, id, exe, scope, format, control, null, excludeCursor: excludeCursor, reference: reference).ConfigureAwait(false);
        }
        var streamId = Text("stream") ?? "";
        if (!_frames.TryGetValue(streamId, out var s))
            return _frameCloseReceipts.Confirms(action, streamId)
                ? Ok(new { stream = streamId, closed = true }) : Err("帧流不存在");
        if (s.Lifetime != lifetime || !SkyListenerCurrent(lifetime)) return Err("帧订阅已失效");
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
                var confirmStart = s.Diagnostics ? Stopwatch.GetTimestamp() : 0;
                var r = await ConfirmAsync(s, pending).ConfigureAwait(false);
                var confirmUs = s.Diagnostics ? Stopwatch.GetElapsedTime(confirmStart).Ticks / 10 : 0;
                s.Outstanding = null;
                s.Used = Environment.TickCount64;
                timing?.Confirmed(r.CapturedAtMs);
                return Ok(new { stream = s.Id, sourceSeq = s.Last, sessionGeneration = s.Generation, channelId = s.Channel,
                    windowBinding = r.WindowBinding, frameSeq = r.FrameSeq, capturedAtMs = r.CapturedAtMs,
                    diagnostics = s.Diagnostics ? new { confirmation_us = confirmUs } : null });
            }
            if (s.Outstanding != null || args.GetProperty("after_seq").GetInt64() != s.Last) return Err("请先归还上一帧并使用最近的源序号");
            s.AfterInputSequence = null;
            s.Diagnostics = false;
            if (args.TryGetProperty("diagnostics", out var diagnostic))
            {
                if (!s.Control || s.Exe == null || diagnostic.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Err("WINDOW_DIAGNOSTICS_INVALID");
                s.Diagnostics = diagnostic.GetBoolean();
                if (s.Diagnostics && !s.Server.HasFrameDiagnostics(s.Generation)) return Err("WINDOW_DIAGNOSTICS_UNAVAILABLE");
            }
            if (args.TryGetProperty("after_input_sequence", out var fence))
            {
                if (!s.Control || s.Exe == null || fence.ValueKind != JsonValueKind.Number ||
                    !fence.TryGetInt64(out var seq) || seq <= 0) return Err("WINDOW_INPUT_FENCE_INVALID");
                s.AfterInputSequence = seq;
            }
            var timeout = args.TryGetProperty("timeout_ms", out var ms) ? ms.GetInt32() : 4000;
            if (timeout is < 1 or > 5000) return Err("超时范围为 1–5000 毫秒");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(s.Lifetime);
            deadline.CancelAfter(timeout);
            McpReplyFrame source;
            try { (source, _) = await ReadFrameAsync(s, deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.yomori-mcp-server-fram.frames-async.936ab430", handledRoute: true);
                timedOut = deadline.IsCancellationRequested && !s.Lifetime.IsCancellationRequested;
                throw;
            }
            s.Outstanding = source;
            s.Used = Environment.TickCount64;
            var cpu = s.Format == "bgra8";
            return Ok(new { stream = s.Id, sourceSeq = s.Last, slotGeneration = s.Id, channelId = s.Channel,
                sessionGeneration = s.Generation, capturedAtMs = source.CapturedAtMs, width = s.Width, height = s.Height,
                diagnostics = source.FrameDiagnostics,
                format = s.Format, resource = s.Slot.Resource, adapterLuid = s.Luid.ToString(),
                stride = cpu ? s.Width * 4 : 0, length = cpu ? s.Width * s.Height * 4 + 16 : 0,
                acquireKey = cpu ? (int?)null : 1, releaseKey = cpu ? (int?)null : 0 });
        }
        catch (Exception error)
        {
            retire = true;
            var stage = action == "release" ? "mcp-frame.release" : "mcp-frame.acquire";
            if (timedOut) stage = "mcp-frame.acquire-timeout";
            FailureLog.Write(stage, error, s.Channel,
                level: error is OperationCanceledException && !timedOut ? FailureLog.Level.Info : FailureLog.Level.Warning);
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
