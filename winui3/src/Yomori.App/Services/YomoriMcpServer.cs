// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Yomori.Models;
using Yomori.ViewModels;

namespace Yomori.Services;

/// <summary>
/// 主控进程内的本机回环 MCP Server（Streamable HTTP JSON-RPC）。
///
/// <para>服务固定只绑定 <c>127.0.0.1</c>，拒绝携带浏览器 <c>Origin</c> 头或非回环 <c>Host</c> 的请求，
/// 复用当前 <see cref="MainViewModel"/> 持有的内嵌 FreeRDP 会话。通道状态、输入锁和连接生命周期仍由主控端统一掌管。</para>
///
/// <para>读取工具无需写令牌；连接、断开及所有键鼠写工具同时要求 <c>YOMORI_MCP_TOKEN</c> 与短期单通道控制租约。
/// 未配置令牌时仅开放只读状态与画面观察，写操作一律失败关闭。</para>
/// </summary>
public sealed class YomoriMcpServer : IDisposable
{
    private const string ProtocolVersion = "2024-11-05";
    private const string TokenHeader = "X-Yomori-Mcp-Token";
    public const int DefaultPort = 23100;
    private const int MaxRequestBytes = 1_000_000;
    private const int MaxLeaseSeconds = 60;
    private static readonly TimeSpan ObserveKeepAwakeDuration = TimeSpan.FromSeconds(15);

    private readonly MainViewModel _viewModel;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string> _log;
    private readonly string _writeToken;
    private readonly bool _envForceDisabled;
    private readonly bool _envForceEnabled;
    private readonly int? _envPortOverride;
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _inputGate = new(1, 1);
    private readonly object _lifecycleGate = new();
    private readonly object _leaseGate = new();
    private readonly object _keepAwakeGate = new();
    private readonly Dictionary<string, KeepAwakeLease> _keepAwakeByChannel = new(StringComparer.OrdinalIgnoreCase);
    private readonly McpDesktopInput _desktopInput;
    private readonly Timer _housekeepingTimer;

    private CancellationTokenSource? _listenerStop;
    private HttpListener? _listener;
    private string? _controlToken;
    private string? _controlChannelId;
    private DateTimeOffset _controlExpiresAt;
    private TrackedKeyOperation? _trackedKey;
    private bool _enabled;
    private int _port;
    private int _disposed;

    public YomoriMcpServer(MainViewModel viewModel, DispatcherQueue dispatcher, Action<string> log)
    {
        _viewModel = viewModel;
        _dispatcher = dispatcher;
        _log = log;
        _writeToken = (Environment.GetEnvironmentVariable("YOMORI_MCP_TOKEN") ?? string.Empty).Trim();
        _envForceDisabled = string.Equals(Environment.GetEnvironmentVariable("YOMORI_MCP_DISABLE"), "1", StringComparison.OrdinalIgnoreCase);

        var envEnable = string.Equals(Environment.GetEnvironmentVariable("YOMORI_MCP_ENABLE"), "1", StringComparison.OrdinalIgnoreCase);
        var rawEnvPort = Environment.GetEnvironmentVariable("YOMORI_MCP_PORT");
        _envPortOverride = int.TryParse(rawEnvPort, out var parsedPort) && parsedPort is >= 1024 and <= 65535
            ? parsedPort
            : null;
        _envForceEnabled = !_envForceDisabled && (envEnable || _writeToken.Length > 0 || _envPortOverride.HasValue);

        _enabled = ResolveEffectiveEnabled(viewModel.Config.McpEnabled);
        _port = ResolveEffectivePort(viewModel.Config.McpPort);

        _desktopInput = new McpDesktopInput(SendTrackedKeyOnSessionAsync);
        _housekeepingTimer = new Timer(_ => RunHousekeeping(), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    public string Endpoint => $"http://127.0.0.1:{_port}/mcp/";

    public int Port => _port;

    public bool IsEnabled => _enabled;

    public bool IsEnvOverridden => _envForceDisabled || _envForceEnabled || _envPortOverride.HasValue;

    public bool InputTokenConfigured => _writeToken.Length > 0;

    public bool IsStarted
    {
        get
        {
            lock (_lifecycleGate)
            {
                return _listener?.IsListening == true;
            }
        }
    }

    public event Action? StatusChanged;

    internal static string? ValidateHttpOriginAndHost(string? originHeader, string? hostHeader)
    {
        if (!string.IsNullOrWhiteSpace(originHeader))
        {
            return "拒绝携带 Origin 请求头的浏览器跨站访问";
        }

        if (string.IsNullOrWhiteSpace(hostHeader))
        {
            return "缺少有效的本机回环 Host 请求头";
        }

        var host = hostHeader.Trim();
        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            if (close < 0)
            {
                return "拒绝非本机回环 Host 请求";
            }
            host = host[..(close + 1)];
        }
        else
        {
            var colon = host.LastIndexOf(':');
            if (colon > 0)
            {
                host = host[..colon];
            }
        }

        return string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase)
            ? null
            : "拒绝非本机回环 Host 请求";
    }

    private bool ResolveEffectiveEnabled(bool configEnabled)
    {
        if (_envForceDisabled) return false;
        if (_envForceEnabled) return true;
        return configEnabled;
    }

    private int ResolveEffectivePort(int configPort)
    {
        if (_envPortOverride is { } envPort)
        {
            return envPort;
        }
        return configPort is >= 1024 and <= 65535 ? configPort : DefaultPort;
    }

    /// <summary>设置页修改开关或端口后即时热应用，无需重启主控。</summary>
    public void ApplyConfig(bool configEnabled, int configPort)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var nextEnabled = ResolveEffectiveEnabled(configEnabled);
        var nextPort = ResolveEffectivePort(configPort);

        lock (_lifecycleGate)
        {
            if (_enabled == nextEnabled && _port == nextPort && (_listener?.IsListening == true || !nextEnabled))
            {
                return;
            }

            StopListenerUnsafe();
            _enabled = nextEnabled;
            _port = nextPort;
            if (_enabled)
            {
                StartListenerUnsafe();
            }
        }

        if (!_enabled)
        {
            _ = ReleaseAllHeldStateAsync("MCP 服务已停用");
        }

        NotifyStatusChanged();
    }

    public McpUiSnapshot GetUiSnapshot()
    {
        lock (_leaseGate)
        {
            var leaseActive = _controlToken is not null && _controlExpiresAt > DateTimeOffset.UtcNow;
            if (!leaseActive && _controlToken is not null)
            {
                ClearLeaseUnsafe();
                _ = _desktopInput.ReleaseAllAsync();
            }

            var remaining = leaseActive
                ? Math.Max(0, (int)Math.Ceiling((_controlExpiresAt - DateTimeOffset.UtcNow).TotalSeconds))
                : 0;
            return new McpUiSnapshot(
                _enabled,
                IsStarted,
                _port,
                Endpoint,
                _writeToken.Length > 0,
                leaseActive,
                leaseActive ? (_controlChannelId ?? string.Empty) : string.Empty,
                remaining);
        }
    }

    public async Task ForceReleaseLeaseFromUiAsync()
    {
        Task<string>? completion;
        lock (_leaseGate)
        {
            completion = _trackedKey?.Completion.Task;
            ClearLeaseUnsafe();
        }
        _ = await _desktopInput.ReleaseAllAsync().ConfigureAwait(false);
        NotifyStatusChanged();
        if (completion is not null)
        {
            try { await completion.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { /* UI 侧强制释放不阻塞界面 */ }
        }
        _log("[MCP] 已在主控界面手动释放 MCP 控制租约与按键状态。");
    }

    private void NotifyStatusChanged()
    {
        var handler = StatusChanged;
        if (handler is null) return;
        if (_dispatcher.HasThreadAccess)
        {
            handler();
        }
        else
        {
            _dispatcher.TryEnqueue(() => handler());
        }
    }

    public void Start()
    {
        lock (_lifecycleGate)
        {
            if (!_enabled)
            {
                NotifyStatusChanged();
                return;
            }

            StartListenerUnsafe();
        }
        NotifyStatusChanged();
    }

    private void StartListenerUnsafe()
    {
        if (_listener?.IsListening == true)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        var listener = new HttpListener();
        listener.Prefixes.Add(Endpoint);
        try
        {
            listener.Start();
            _listenerStop = cts;
            _listener = listener;
            _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
            _log(_writeToken.Length > 0
                ? $"[MCP] 本机回环服务已启动：{Endpoint}（读写模式，需控制租约）"
                : $"[MCP] 本机回环服务已启动：{Endpoint}（只读模式，未配置 YOMORI_MCP_TOKEN）");
        }
        catch (Exception ex)
        {
            cts.Dispose();
            try { listener.Close(); } catch { }
            _listener = null;
            _listenerStop = null;
            _log($"[MCP] 启动监听失败（{Endpoint}）：{ex.Message}");
        }
    }

    private void StopListenerUnsafe()
    {
        var cts = _listenerStop;
        var listener = _listener;
        _listenerStop = null;
        _listener = null;

        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _housekeepingTimer.Dispose(); } catch { }

        lock (_lifecycleGate)
        {
            StopListenerUnsafe();
        }

        lock (_leaseGate)
        {
            ClearLeaseUnsafe();
        }

        _desktopInput.Dispose();
        ReleaseAllKeepAwakeConsumers();
        _inputGate.Dispose();
    }

    private async Task ReleaseAllHeldStateAsync(string reason)
    {
        lock (_leaseGate)
        {
            ClearLeaseUnsafe();
        }
        _ = await _desktopInput.ReleaseAllAsync().ConfigureAwait(false);
        ReleaseAllKeepAwakeConsumers();
        _log($"[MCP] {reason}");
    }

    private void RunHousekeeping()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        string? leasedChannel = null;
        var leaseExpiredNow = false;

        lock (_leaseGate)
        {
            if (_controlToken is not null)
            {
                if (_controlExpiresAt <= now)
                {
                    ClearLeaseUnsafe();
                    leaseExpiredNow = true;
                }
                else
                {
                    leasedChannel = _controlChannelId;
                }
            }
        }

        if (leaseExpiredNow)
        {
            _ = _desktopInput.ReleaseAllAsync();
        }

        List<KeepAwakeLease>? expiredConsumers = null;
        lock (_keepAwakeGate)
        {
            foreach (var (channelId, entry) in _keepAwakeByChannel)
            {
                if (leasedChannel is not null && string.Equals(channelId, leasedChannel, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (entry.ExpiresAt <= now || entry.Client.State == RdpClientState.Idle || entry.Client.State == RdpClientState.Failed)
                {
                    expiredConsumers ??= new List<KeepAwakeLease>();
                    expiredConsumers.Add(entry);
                }
            }

            if (expiredConsumers is not null)
            {
                foreach (var entry in expiredConsumers)
                {
                    _keepAwakeByChannel.Remove(entry.ChannelId);
                }
            }
        }

        if (expiredConsumers is not null)
        {
            foreach (var entry in expiredConsumers)
            {
                DetachKeepAwakeEntry(entry);
            }
        }
    }

    private bool EnsureChannelKeepAwake(string channelId, RdpEmbeddedClient client, TimeSpan minDuration)
    {
        var wasPaused = client.IsEffectivelyDecodePaused;
        var expiresAt = DateTimeOffset.UtcNow.Add(minDuration);

        KeepAwakeLease? stale = null;
        var attachNew = false;
        lock (_keepAwakeGate)
        {
            if (_keepAwakeByChannel.TryGetValue(channelId, out var existing))
            {
                if (ReferenceEquals(existing.Client, client))
                {
                    if (expiresAt > existing.ExpiresAt)
                    {
                        existing.ExpiresAt = expiresAt;
                    }
                }
                else
                {
                    stale = existing;
                    _keepAwakeByChannel[channelId] = new KeepAwakeLease(channelId, client, expiresAt);
                    attachNew = true;
                }
            }
            else
            {
                _keepAwakeByChannel[channelId] = new KeepAwakeLease(channelId, client, expiresAt);
                attachNew = true;
            }
        }

        if (stale is not null)
        {
            DetachKeepAwakeEntry(stale);
        }

        if (attachNew)
        {
            client.AddFrameConsumer();
            Views.RdpView.AddBackgroundDecodeConsumer();
        }

        return wasPaused;
    }

    private void ReleaseChannelKeepAwake(string channelId)
    {
        KeepAwakeLease? removed = null;
        lock (_keepAwakeGate)
        {
            if (_keepAwakeByChannel.Remove(channelId, out var existing))
            {
                removed = existing;
            }
        }

        if (removed is not null)
        {
            DetachKeepAwakeEntry(removed);
        }
    }

    private void ReleaseAllKeepAwakeConsumers()
    {
        List<KeepAwakeLease> all;
        lock (_keepAwakeGate)
        {
            all = _keepAwakeByChannel.Values.ToList();
            _keepAwakeByChannel.Clear();
        }

        foreach (var entry in all)
        {
            DetachKeepAwakeEntry(entry);
        }
    }

    private static void DetachKeepAwakeEntry(KeepAwakeLease entry)
    {
        try { entry.Client.RemoveFrameConsumer(); } catch { }
        try { Views.RdpView.RemoveBackgroundDecodeConsumer(); } catch { }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (HttpListenerException) when (cancellation.IsCancellationRequested || !listener.IsListening)
            {
                return;
            }
            catch (Exception ex)
            {
                _log($"[MCP] 接收连接异常：{ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleContextAsync(context), cancellation);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context)
    {
        try
        {
            var securityError = ValidateHttpOriginAndHost(
                context.Request.Headers["Origin"],
                context.Request.Headers["Host"]);
            if (securityError is not null)
            {
                await WriteJsonAsync(context, null, 403, securityError).ConfigureAwait(false);
                return;
            }

            if (!string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(context, null, 405, "MCP JSON-RPC 端点仅接受 POST 请求").ConfigureAwait(false);
                return;
            }

            if (context.Request.ContentLength64 > MaxRequestBytes)
            {
                await WriteJsonAsync(context, null, 413, "请求体超出上限").ConfigureAwait(false);
                return;
            }

            using var memory = new MemoryStream();
            var buffer = new byte[16 * 1024];
            var totalRead = 0;
            while (true)
            {
                var read = await context.Request.InputStream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                if (read <= 0) break;
                totalRead += read;
                if (totalRead > MaxRequestBytes)
                {
                    await WriteJsonAsync(context, null, 413, "请求体超出上限").ConfigureAwait(false);
                    return;
                }
                memory.Write(buffer, 0, read);
            }

            using var doc = JsonDocument.Parse(memory.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonAsync(context, null, 400, "JSON-RPC 请求必须是对象").ConfigureAwait(false);
                return;
            }

            var id = GetId(root);
            var method = GetString(root, "method");
            if (method.Length == 0)
            {
                await WriteJsonAsync(context, id, 400, "缺少 method 字段").ConfigureAwait(false);
                return;
            }

            var result = await DispatchAsync(root, method, context.Request).ConfigureAwait(false);

            if (!id.HasValue)
            {
                context.Response.StatusCode = 202;
                return;
            }

            await WriteRpcAsync(context, id, result).ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            await WriteJsonAsync(context, null, 400, $"JSON 无效：{ex.Message}").ConfigureAwait(false);
        }
        catch (McpProtocolException ex)
        {
            await WriteJsonAsync(context, null, 400, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log($"[MCP] 请求处理失败：{ex.Message}");
            await WriteJsonAsync(context, null, 500, "MCP 请求处理失败").ConfigureAwait(false);
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch
            {
                // 客户端提前断开时关闭响应可能再次失败。
            }
        }
    }

    private async Task<object?> DispatchAsync(JsonElement request, string method, HttpListenerRequest httpRequest)
    {
        switch (method)
        {
            case "initialize":
                return new
                {
                    protocolVersion = ProtocolVersion,
                    capabilities = new { tools = new { } },
                    serverInfo = new { name = "Yomori", version = "mcp-in-process-v2" },
                };

            case "notifications/initialized":
            case "ping":
                return new { };

            case "tools/list":
                return new { tools = ToolDefinitions() };

            case "tools/call":
                return await CallToolAsync(request, httpRequest).ConfigureAwait(false);

            default:
                throw new McpProtocolException(-32601, $"不支持的方法：{method}");
        }
    }

    private async Task<object> CallToolAsync(JsonElement request, HttpListenerRequest httpRequest)
    {
        var parameters = GetObject(request, "params");
        var name = GetString(parameters, "name");
        var arguments = GetObject(parameters, "arguments");

        return name switch
        {
            "yomori_status" => ToolSuccess(await BuildStatusAsync().ConfigureAwait(false)),
            "yomori_observe" => await ObserveAsync(arguments).ConfigureAwait(false),
            "yomori_connect" => await ConnectAsync(arguments, httpRequest).ConfigureAwait(false),
            "yomori_disconnect" => await DisconnectAsync(arguments, httpRequest).ConfigureAwait(false),
            "yomori_acquire_control" => await AcquireControlAsync(httpRequest, arguments).ConfigureAwait(false),
            "yomori_release_control" => await RevokeControlAsync(httpRequest, arguments, stop: false).ConfigureAwait(false),
            "yomori_mouse_click" => await MouseClickAsync(httpRequest, arguments).ConfigureAwait(false),
            "yomori_mouse_drag" => await MouseDragAsync(httpRequest, arguments).ConfigureAwait(false),
            "yomori_mouse_wheel" => await MouseWheelAsync(httpRequest, arguments).ConfigureAwait(false),
            "yomori_key_press" => await KeyPressAsync(httpRequest, arguments).ConfigureAwait(false),
            "yomori_desktop_input" => await DesktopInputAsync(httpRequest, arguments).ConfigureAwait(false),
            "yomori_stop" => await RevokeControlAsync(httpRequest, arguments, stop: true).ConfigureAwait(false),
            _ => ToolError($"未知工具：{name}"),
        };
    }

    private async Task<object> BuildStatusAsync()
    {
        return await OnUiAsync(() =>
        {
            var clientMode = ClientModes.Normalize(_viewModel.RdpSettings.ClientMode);
            var channels = new List<object>();
            foreach (var channel in _viewModel.Channels)
            {
                var client = _viewModel.GetSurfaceClient(channel.Id);
                var size = _viewModel.SurfaceLastSize(channel.Id);
                channels.Add(new
                {
                    id = channel.Id,
                    name = channel.DisplayName,
                    host = channel.Host,
                    user = channel.User,
                    enabled = channel.Enabled,
                    credentialSaved = channel.CredentialSaved,
                    embedded = client is not null,
                    clientMode,
                    state = client?.State.ToString() ?? "Idle",
                    session = client?.Session ?? 0,
                    width = size.Width,
                    height = size.Height,
                    frameSeq = client?.FrameSequence ?? 0L,
                    capturedAtMs = client?.LastFrameTimestampMs ?? 0L,
                    decodePaused = client?.IsEffectivelyDecodePaused ?? false,
                    inputLocked = _viewModel.IsSurfaceInputLocked(channel.Id),
                    poppedOut = _viewModel.IsSurfacePoppedOut(channel.Id),
                });
            }

            return new
            {
                endpoint = Endpoint,
                transport = "streamable-http-compatible-json-rpc",
                inputEnabled = _writeToken.Length > 0,
                embeddedMode = _viewModel.IsEmbeddedMode,
                clientMode,
                windowMinimized = Views.RdpView.IsWindowOccluded,
                heldKeys = _desktopInput.ActiveCount,
                channels,
                controlLease = LeaseStatus(),
            };
        }).ConfigureAwait(false);
    }

    private async Task<object> ObserveAsync(JsonElement arguments)
    {
        var channelId = RequireChannelId(arguments);
        var surface = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
        if (surface.Error is not null)
        {
            return ToolError(surface.Error);
        }

        if (!string.Equals(surface.ClientMode, ClientModes.Embedded, StringComparison.OrdinalIgnoreCase))
        {
            return ToolError($"当前连接模式为 {surface.ClientMode}；MCP 画面读取与跟踪键鼠仅支持「内嵌到 Yomori 窗口（FreeRDP）」模式（client_mode=embedded）。");
        }

        if (surface.Client is null || surface.Client.State != RdpClientState.Connected)
        {
            return ToolError("通道当前没有已连接的内嵌画面");
        }

        var client = surface.Client;
        var beforeSeq = client.FrameSequence;
        var wokePaused = EnsureChannelKeepAwake(channelId, client, ObserveKeepAwakeDuration);
        if (wokePaused || beforeSeq == 0)
        {
            var waitDeadline = Environment.TickCount64 + 350;
            while (Environment.TickCount64 < waitDeadline && client.FrameSequence == beforeSeq)
            {
                await Task.Delay(15).ConfigureAwait(false);
            }
        }

        if (!client.TryCopyFrame(out var width, out var height, out var stride, out var pixels))
        {
            return ToolError("当前没有可读取的画面帧");
        }

        var frameSeq = client.FrameSequence;
        var capturedAtMs = client.LastFrameTimestampMs;
        if (capturedAtMs <= 0)
        {
            capturedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        var x = 0;
        var y = 0;
        var w = checked((int)width);
        var h = checked((int)height);
        var cropped = arguments.TryGetProperty("xywh", out var region);
        if (cropped)
        {
            if (region.ValueKind != JsonValueKind.Array || region.GetArrayLength() != 4 ||
                region[0].ValueKind != JsonValueKind.Number || !region[0].TryGetInt32(out x) ||
                region[1].ValueKind != JsonValueKind.Number || !region[1].TryGetInt32(out y) ||
                region[2].ValueKind != JsonValueKind.Number || !region[2].TryGetInt32(out w) ||
                region[3].ValueKind != JsonValueKind.Number || !region[3].TryGetInt32(out h) ||
                x < 0 || y < 0 || w <= 0 || h <= 0 || (long)x + w > width || (long)y + h > height)
            {
                return ToolError("xywh must be an integer rectangle inside the frame");
            }
        }

        var png = EncodePng((uint)w, (uint)h, stride, pixels, x, y);
        var metadata = new Dictionary<string, object>
        {
            ["channelId"] = channelId,
            ["width"] = w,
            ["height"] = h,
            ["capturedAt"] = DateTimeOffset.FromUnixTimeMilliseconds(capturedAtMs),
            ["capturedAtMs"] = capturedAtMs,
            ["frameSeq"] = frameSeq,
            ["decodePaused"] = client.IsEffectivelyDecodePaused,
            ["clientMode"] = surface.ClientMode,
            ["state"] = client.State.ToString(),
        };
        if (cropped)
        {
            metadata["frameSize"] = new[] { width, height };
            metadata["xywh"] = new[] { x, y, w, h };
        }

        return new
        {
            content = new object[]
            {
                new { type = "image", data = Convert.ToBase64String(png), mimeType = "image/png" },
                new { type = "text", text = JsonSerializer.Serialize(metadata) },
            },
            structuredContent = metadata,
        };
    }

    private async Task<object> ConnectAsync(JsonElement arguments, HttpListenerRequest request)
    {
        var authError = AuthorizeWrite(request);
        if (authError is not null)
        {
            return ToolError(authError);
        }

        var channelId = RequireChannelId(arguments);
        string? modeError = null;
        await OnUiAsync(() =>
        {
            if (!_viewModel.IsEmbeddedMode)
            {
                var mode = ClientModes.Normalize(_viewModel.RdpSettings.ClientMode);
                modeError = $"当前连接模式为 {mode}；MCP 连接仅支持 FreeRDP 内嵌模式（client_mode=embedded）。";
                return false;
            }

            _viewModel.ConnectChannelSurfaceNow(channelId);
            var client = _viewModel.GetSurfaceClient(channelId);
            if (client is not null)
            {
                EnsureChannelKeepAwake(channelId, client, ObserveKeepAwakeDuration);
            }
            return true;
        }).ConfigureAwait(false);

        if (modeError is not null)
        {
            return ToolError(modeError);
        }

        return ToolSuccess(new { channelId, accepted = true, state = "connecting" });
    }

    private async Task<object> DisconnectAsync(JsonElement arguments, HttpListenerRequest request)
    {
        var authError = AuthorizeWrite(request);
        if (authError is not null)
        {
            return ToolError(authError);
        }

        var channelId = RequireChannelId(arguments);
        _ = await _desktopInput.ReleaseAllAsync(channelId).ConfigureAwait(false);
        ReleaseChannelKeepAwake(channelId);

        await OnUiAsync(() =>
        {
            _viewModel.DisposeSurface(channelId, "MCP 请求断开");
            return true;
        }).ConfigureAwait(false);

        ReleaseLeaseIfChannel(channelId);
        return ToolSuccess(new { channelId, disconnected = true });
    }

    private async Task<object> AcquireControlAsync(HttpListenerRequest request, JsonElement arguments)
    {
        var authError = AuthorizeWrite(request);
        if (authError is not null)
        {
            return ToolError(authError);
        }

        var seconds = Math.Clamp(GetInt(arguments, "ttl_seconds", 30), 5, MaxLeaseSeconds);
        var channelId = RequireChannelId(arguments);
        var surface = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
        if (surface.Error is not null)
        {
            return ToolError(surface.Error);
        }

        if (!string.Equals(surface.ClientMode, ClientModes.Embedded, StringComparison.OrdinalIgnoreCase))
        {
            return ToolError($"当前连接模式为 {surface.ClientMode}；MCP 输入控制仅支持 FreeRDP 内嵌模式（client_mode=embedded）。");
        }

        bool acquired = false;
        object response;
        lock (_leaseGate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _trackedKey is not null)
            {
                return ToolError("正在结束跟踪按键或关闭服务，暂不能获取控制租约");
            }
            if (_controlToken is not null && _controlExpiresAt > DateTimeOffset.UtcNow)
            {
                return ToolError("已有其他 MCP 控制租约");
            }

            _controlToken = Guid.NewGuid().ToString("N");
            _controlExpiresAt = DateTimeOffset.UtcNow.AddSeconds(seconds);
            _controlChannelId = channelId;
            acquired = true;
            response = ToolSuccess(new
            {
                channelId,
                controlToken = _controlToken,
                expiresAt = _controlExpiresAt,
                ttlSeconds = seconds,
            });
        }

        if (acquired)
        {
            if (surface.Client is not null)
            {
                EnsureChannelKeepAwake(channelId, surface.Client, TimeSpan.FromSeconds(seconds + 5));
            }
            NotifyStatusChanged();
        }
        return response;
    }

    private async Task<object> MouseClickAsync(HttpListenerRequest request, JsonElement arguments)
    {
        var authError = AuthorizeWrite(request);
        if (authError is not null) return ToolError(authError);

        var channelId = RequireChannelId(arguments);
        var leaseError = ValidateLease(arguments, requireChannel: true, channelId);
        if (leaseError is not null) return ToolError(leaseError);

        var x = GetInt(arguments, "x", -1);
        var y = GetInt(arguments, "y", -1);
        if (x < 0 || y < 0 || x > ushort.MaxValue || y > ushort.MaxValue)
        {
            return ToolError("坐标必须是非负的 16 位整数");
        }

        if (!await _inputGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
        {
            return ToolError("输入通道正忙");
        }

        try
        {
            var surface = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
            if (surface.Error is not null) return ToolError(surface.Error);
            if (surface.Client is null || surface.Client.State != RdpClientState.Connected)
            {
                return ToolError("通道当前没有可输入的内嵌连接");
            }
            if (surface.InputLocked) return ToolError("通道输入已被锁定");

            EnsureChannelKeepAwake(channelId, surface.Client, ObserveKeepAwakeDuration);
            if (!surface.Client.TryCopyFrame(out var width, out var height, out _, out _)
                || x >= width || y >= height)
            {
                return ToolError("坐标超出当前画面范围，或当前没有新画面");
            }

            var client = surface.Client;
            await McpMouseClick.ExecuteAsync(client.SendMouseDispatchedAsync, async () =>
            {
                var error = ValidateLease(arguments, requireChannel: true, channelId);
                if (error is not null) throw new InvalidOperationException(error);
                var current = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
                if (current.Error is not null || !ReferenceEquals(current.Client, client)
                    || client.State != RdpClientState.Connected || current.InputLocked)
                    throw new InvalidOperationException("Mouse input channel changed or locked.");
                if (!client.TryCopyFrame(out var currentWidth, out var currentHeight, out _, out _)
                    || currentWidth != width || currentHeight != height)
                    throw new InvalidOperationException("Remote desktop dimensions changed.");
            }, (ushort)x, (ushort)y).ConfigureAwait(false);

            return ToolSuccess(new
            {
                channelId,
                x,
                y,
                width,
                height,
                move = true,
                down = true,
                up = true,
                transportDispatched = true,
                holdMilliseconds = McpMouseClick.HoldMilliseconds,
                gameResponseVerified = false,
            });
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or AggregateException)
        {
            return ToolError("Mouse click failed or unconfirmed; observe before another input: " + error.Message);
        }
        finally
        {
            _inputGate.Release();
        }
    }

    private async Task<object> MouseDragAsync(HttpListenerRequest request, JsonElement arguments)
    {
        var authError = AuthorizeWrite(request);
        if (authError is not null) return ToolError(authError);

        var channelId = RequireChannelId(arguments);
        var leaseError = ValidateLease(arguments, requireChannel: true, channelId);
        if (leaseError is not null) return ToolError(leaseError);

        var startX = GetInt(arguments, "start_x", -1);
        var startY = GetInt(arguments, "start_y", -1);
        var endX = GetInt(arguments, "end_x", -1);
        var endY = GetInt(arguments, "end_y", -1);
        if (startX < 0 || startY < 0 || endX < 0 || endY < 0
            || startX > ushort.MaxValue || startY > ushort.MaxValue
            || endX > ushort.MaxValue || endY > ushort.MaxValue)
        {
            return ToolError("拖动坐标必须是非负的 16 位整数");
        }

        if (!await _inputGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
        {
            return ToolError("输入通道正忙");
        }

        try
        {
            var surface = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
            if (surface.Error is not null) return ToolError(surface.Error);
            if (surface.Client is null || surface.Client.State != RdpClientState.Connected)
            {
                return ToolError("通道当前没有可输入的内嵌连接");
            }
            if (surface.InputLocked) return ToolError("通道输入已被锁定");

            EnsureChannelKeepAwake(channelId, surface.Client, ObserveKeepAwakeDuration);
            if (!surface.Client.TryCopyFrame(out var width, out var height, out _, out _)
                || startX >= width || startY >= height || endX >= width || endY >= height)
            {
                return ToolError("拖动坐标超出当前画面范围，或当前没有新画面");
            }

            var client = surface.Client;
            async Task Validate()
            {
                var error = ValidateLease(arguments, requireChannel: true, channelId);
                if (error is not null) throw new InvalidOperationException(error);
                var current = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
                if (current.Error is not null || !ReferenceEquals(current.Client, client)
                    || client.State != RdpClientState.Connected || current.InputLocked)
                    throw new InvalidOperationException("Mouse drag channel changed or locked.");
                if (!client.TryCopyFrame(out var currentWidth, out var currentHeight, out _, out _)
                    || currentWidth != width || currentHeight != height)
                    throw new InvalidOperationException("Remote desktop dimensions changed.");
            }

            await McpMouseDrag.ExecuteAsync(client.SendMouseDispatchedAsync, Validate,
                (ushort)startX, (ushort)startY, (ushort)endX, (ushort)endY).ConfigureAwait(false);
            return ToolSuccess(new
            {
                channelId,
                startX,
                startY,
                endX,
                endY,
                width,
                height,
                move = true,
                down = true,
                dragMove = true,
                up = true,
                transportDispatched = true,
                preDragMilliseconds = McpMouseDrag.PreDragMilliseconds,
                holdMilliseconds = McpMouseDrag.HoldMilliseconds,
                dragSteps = McpMouseDrag.DragSteps,
                dragStepMilliseconds = McpMouseDrag.DragStepMilliseconds,
                gameResponseVerified = false,
            });
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or AggregateException)
        {
            return ToolError("Mouse drag failed or unconfirmed; observe before another input: " + error.Message);
        }
        finally
        {
            _inputGate.Release();
        }
    }

    private async Task<object> MouseWheelAsync(HttpListenerRequest request, JsonElement arguments)
    {
        var authError = AuthorizeWrite(request);
        if (authError is not null) return ToolError(authError);

        var channelId = RequireChannelId(arguments);
        var leaseError = ValidateLease(arguments, requireChannel: true, channelId);
        if (leaseError is not null) return ToolError(leaseError);

        var x = GetInt(arguments, "x", -1);
        var y = GetInt(arguments, "y", -1);
        if (x < 0 || y < 0 || x > ushort.MaxValue || y > ushort.MaxValue)
        {
            return ToolError("滚轮坐标必须是非负的 16 位整数");
        }

        var delta = GetInt(arguments, "delta", 0);
        if (delta == 0 || Math.Abs((long)delta) > McpMouseWheel.MaxSteps)
        {
            return ToolError($"delta 必须是非零且绝对值不超过 {McpMouseWheel.MaxSteps} 的整数（正数向上、负数向下）");
        }

        if (!await _inputGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
        {
            return ToolError("输入通道正忙");
        }

        try
        {
            return await ExecuteWheelCoreAsync(arguments, channelId, (ushort)x, (ushort)y, delta).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or AggregateException or ArgumentOutOfRangeException)
        {
            return ToolError("Mouse wheel failed or unconfirmed; observe before another input: " + error.Message);
        }
        finally
        {
            _inputGate.Release();
        }
    }

    private async Task<object> ExecuteWheelCoreAsync(JsonElement arguments, string channelId, ushort x, ushort y, int delta)
    {
        var surface = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
        if (surface.Error is not null) return ToolError(surface.Error);
        if (surface.Client is null || surface.Client.State != RdpClientState.Connected)
        {
            return ToolError("通道当前没有可输入的内嵌连接");
        }
        if (surface.InputLocked) return ToolError("通道输入已被锁定");

        EnsureChannelKeepAwake(channelId, surface.Client, ObserveKeepAwakeDuration);
        if (!surface.Client.TryCopyFrame(out var width, out var height, out _, out _)
            || x >= width || y >= height)
        {
            return ToolError("滚轮坐标超出当前画面范围，或当前没有新画面");
        }

        var client = surface.Client;
        await McpMouseWheel.ExecuteAsync(client.SendMouseDispatchedAsync, async () =>
        {
            var error = ValidateLease(arguments, requireChannel: true, channelId);
            if (error is not null) throw new InvalidOperationException(error);
            var current = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
            if (current.Error is not null || !ReferenceEquals(current.Client, client)
                || client.State != RdpClientState.Connected || current.InputLocked)
                throw new InvalidOperationException("Mouse wheel channel changed or locked.");
            if (!client.TryCopyFrame(out var currentWidth, out var currentHeight, out _, out _)
                || currentWidth != width || currentHeight != height)
                throw new InvalidOperationException("Remote desktop dimensions changed.");
        }, x, y, delta).ConfigureAwait(false);

        return ToolSuccess(new
        {
            channelId,
            x = (int)x,
            y = (int)y,
            delta,
            steps = Math.Abs(delta),
            width,
            height,
            move = true,
            transportDispatched = true,
            gameResponseVerified = false,
        });
    }

    private async Task<object> DesktopInputAsync(HttpListenerRequest request, JsonElement arguments)
    {
        var authError = AuthorizeWrite(request);
        if (authError is not null) return ToolError(authError);

        var action = GetString(arguments, "action").Trim().ToLowerInvariant();
        if (action.Length == 0)
        {
            return ToolError("缺少 action（可选：wheel、key_down、key_up、release_all）");
        }

        var channelId = GetString(arguments, "channel_id");
        if (action != "release_all" && channelId.Length == 0)
        {
            return ToolError("缺少 channel_id");
        }

        var leaseError = ValidateLease(arguments, requireChannel: action != "release_all", channelId.Length > 0 ? channelId : null);
        if (leaseError is not null) return ToolError(leaseError);

        if (!await _inputGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
        {
            return ToolError("输入通道正忙");
        }

        try
        {
            switch (action)
            {
                case "wheel":
                {
                    var x = GetInt(arguments, "x", -1);
                    var y = GetInt(arguments, "y", -1);
                    var delta = GetInt(arguments, "delta", 0);
                    if (x < 0 || y < 0 || x > ushort.MaxValue || y > ushort.MaxValue)
                        return ToolError("滚轮坐标必须是非负的 16 位整数");
                    if (delta == 0 || Math.Abs((long)delta) > McpMouseWheel.MaxSteps)
                        return ToolError($"delta 必须是非零且绝对值不超过 {McpMouseWheel.MaxSteps} 的整数");
                    return await ExecuteWheelCoreAsync(arguments, channelId, (ushort)x, (ushort)y, delta).ConfigureAwait(false);
                }

                case "key_down":
                {
                    if (RdpNativeInterop.ycn_rdp_key_tracking_api_version() != 1)
                    {
                        return ToolError("desktop_input key_down requires a matching Native DLL; no key was queued.");
                    }

                    var scancode = GetInt(arguments, "scancode", -1);
                    if (scancode <= 0 || scancode > ushort.MaxValue)
                    {
                        return ToolError("scancode 必须是正的 16 位整数");
                    }

                    var extended = GetBool(arguments, "extended", false);
                    var maxHoldMs = GetInt(arguments, "max_hold_ms", McpDesktopInput.DefaultMaxHoldMilliseconds);
                    if (maxHoldMs is < McpDesktopInput.MinMaxHoldMilliseconds or > McpDesktopInput.MaxMaxHoldMilliseconds)
                    {
                        return ToolError($"max_hold_ms 必须是 {McpDesktopInput.MinMaxHoldMilliseconds}–{McpDesktopInput.MaxMaxHoldMilliseconds} 的整数");
                    }

                    var surface = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
                    if (surface.Error is not null) return ToolError(surface.Error);
                    if (surface.Client is null || surface.Client.State != RdpClientState.Connected)
                    {
                        return ToolError("通道当前没有可输入的内嵌连接");
                    }
                    if (surface.InputLocked) return ToolError("通道输入已被锁定");

                    var client = surface.Client;
                    var session = client.Session;
                    EnsureChannelKeepAwake(channelId, client, ObserveKeepAwakeDuration);

                    var result = await _desktopInput.KeyDownAsync(
                        channelId,
                        session,
                        (ushort)scancode,
                        extended,
                        maxHoldMs,
                        async () =>
                        {
                            var err = ValidateLease(arguments, requireChannel: true, channelId);
                            if (err is not null) throw new InvalidOperationException(err);
                            var current = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
                            if (session <= 0 || current.Error is not null || !ReferenceEquals(current.Client, client)
                                || client.Session != session || client.State != RdpClientState.Connected || current.InputLocked)
                            {
                                throw new InvalidOperationException("Keyboard input channel changed or locked.");
                            }
                        }).ConfigureAwait(false);

                    return ToolSuccess(new
                    {
                        action = "key_down",
                        channelId,
                        pressId = result.PressId,
                        scancode,
                        extended,
                        maxHoldMilliseconds = result.MaxHoldMilliseconds,
                        receipt = "native-dispatch",
                        dispatchVerified = true,
                        gameResponseVerified = false,
                    });
                }

                case "key_up":
                {
                    var pressId = GetString(arguments, "press_id");
                    if (pressId.Length == 0)
                    {
                        return ToolError("key_up 缺少 press_id");
                    }

                    var result = await _desktopInput.KeyUpAsync(pressId).ConfigureAwait(false);
                    if (result.Found && !result.DispatchVerified)
                    {
                        return ToolError("按键松开回执未确认；请停止输入并核查原会话。");
                    }

                    return ToolSuccess(new
                    {
                        action = "key_up",
                        channelId,
                        pressId,
                        found = result.Found,
                        autoReleased = result.AutoReleased,
                        dispatchVerified = result.DispatchVerified,
                        gameResponseVerified = false,
                    });
                }

                case "release_all":
                {
                    var result = await _desktopInput.ReleaseAllAsync(channelId.Length > 0 ? channelId : null).ConfigureAwait(false);
                    if (result.Unconfirmed > 0)
                    {
                        return ToolError($"已尝试释放全部持键（成功 {result.Released}，未确认 {result.Unconfirmed}）；请停止输入并检查原会话。");
                    }

                    return ToolSuccess(new
                    {
                        action = "release_all",
                        released = result.Released,
                        unconfirmed = result.Unconfirmed,
                    });
                }

                default:
                    return ToolError($"未知 desktop_input action：{action}（支持 wheel、key_down、key_up、release_all）");
            }
        }
        catch (EntryPointNotFoundException)
        {
            return ToolError("desktop_input requires a matching Native DLL; inspect the session before sending another input.");
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or AggregateException or ArgumentException)
        {
            return ToolError("desktop_input failed or unconfirmed; observe before another input: " + error.Message);
        }
        finally
        {
            _inputGate.Release();
        }
    }

    private async Task<bool> SendTrackedKeyOnSessionAsync(int session, bool down, bool extended, ushort scancode, CancellationToken cancellation)
    {
        if (session <= 0) return false;
        if (RdpNativeInterop.ycn_rdp_send_key_tracked(session, down ? 1 : 0, extended ? 1 : 0, scancode, out var ticket) != 0)
        {
            return false;
        }
        return await WaitForKeyDispatchAsync(session, ticket, cancellation).ConfigureAwait(false);
    }

    private async Task<object> KeyPressAsync(HttpListenerRequest request, JsonElement arguments)
    {
        var authError = AuthorizeWrite(request);
        if (authError is not null)
        {
            return ToolError(authError);
        }

        var channelId = RequireChannelId(arguments);
        var leaseError = ValidateLease(arguments, requireChannel: true, channelId);
        if (leaseError is not null)
        {
            return ToolError(leaseError);
        }

        var scancode = GetInt(arguments, "scancode", -1);
        if (scancode <= 0 || scancode > ushort.MaxValue)
        {
            return ToolError("scancode 必须是正的 16 位整数");
        }

        var tracked = arguments.TryGetProperty("hold_ms", out var hold);
        var holdMs = McpKeyPress.QueueHoldMilliseconds;
        if (tracked && (hold.ValueKind != JsonValueKind.Number || !hold.TryGetInt32(out holdMs)
                || holdMs is < McpKeyPress.MinHoldMilliseconds or > McpKeyPress.MaxHoldMilliseconds))
        {
            return ToolError("hold_ms 必须是 40–5000 的整数");
        }

        if (!await _inputGate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
        {
            return ToolError("输入通道正忙");
        }

        try
        {
            var surface = await ResolveSurfaceAsync(channelId).ConfigureAwait(false);
            if (surface.Error is not null)
            {
                return ToolError(surface.Error);
            }

            if (surface.Client is null || surface.Client.State != RdpClientState.Connected)
            {
                return ToolError("通道当前没有可输入的内嵌连接");
            }

            if (surface.InputLocked)
            {
                return ToolError("通道输入已被锁定");
            }

            var extended = GetBool(arguments, "extended", false);
            var client = surface.Client;
            var session = client.Session;
            EnsureChannelKeepAwake(channelId, client, ObserveKeepAwakeDuration);

            async Task ValidateAsync(CancellationToken cancellation = default)
            {
                var error = ValidateLease(arguments, requireChannel: true, channelId);
                if (error is not null) throw new InvalidOperationException(error);
                var current = await ResolveSurfaceAsync(channelId)
                    .WaitAsync(TimeSpan.FromMilliseconds(500), cancellation).ConfigureAwait(false);
                if (session <= 0 || current.Error is not null || !ReferenceEquals(current.Client, client)
                    || client.Session != session || client.State != RdpClientState.Connected || current.InputLocked)
                    throw new InvalidOperationException("Keyboard input channel changed or locked.");
            }

            if (tracked)
            {
                if (RdpNativeInterop.ycn_rdp_key_tracking_api_version() != 1)
                    return ToolError("hold_ms requires a matching Native DLL; no key was queued.");
                TrackedKeyOperation operation;
                lock (_leaseGate)
                {
                    var error = ValidateLease(arguments, requireChannel: true, channelId);
                    if (error is not null) return ToolError(error);
                    if (Volatile.Read(ref _disposed) != 0) return ToolError("MCP 正在关闭");
                    operation = new TrackedKeyOperation(_controlExpiresAt - DateTimeOffset.UtcNow);
                    _trackedKey = operation;
                }
                var release = "not-needed";
                ulong pendingDown = 0;
                var cancellation = operation.Cancellation.Token;
                try
                {
                    await McpKeyPress.ExecuteTrackedAsync(async down =>
                    {
                        if (down)
                        {
                            lock (_leaseGate)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                var error = ValidateLease(arguments, requireChannel: true, channelId);
                                if (error is not null) throw new InvalidOperationException(error);
                                if (RdpNativeInterop.ycn_rdp_send_key_tracked(session, 1, extended ? 1 : 0,
                                    (ushort)scancode, out pendingDown) != 0) return false;
                                release = "unconfirmed";
                            }
                            return await WaitForKeyDispatchAsync(session, pendingDown, cancellation).ConfigureAwait(false);
                        }
                        if (pendingDown == 0 || RdpNativeInterop.ycn_rdp_cancel_key_down(session, pendingDown) == 0)
                        {
                            release = "not-needed";
                            return true;
                        }
                        // Never send cleanup on the new session after a reconnect.
                        if (RdpNativeInterop.ycn_rdp_send_key_tracked(session, 0, extended ? 1 : 0,
                            (ushort)scancode, out var up) != 0) return false;
                        if (!await WaitForKeyDispatchAsync(session, up, CancellationToken.None).ConfigureAwait(false))
                            return false;
                        release = "dispatched";
                        return true;
                    }, () => ValidateAsync(cancellation), holdMs,
                        ms => McpKeyPress.HoldAsync(ms, () => ValidateAsync(cancellation), cancellation)).ConfigureAwait(false);
                }
                finally
                {
                    lock (_leaseGate)
                    {
                        if (release == "unconfirmed" && string.Equals(_controlToken, GetString(arguments, "control_token"), StringComparison.Ordinal))
                            ClearLeaseUnsafe();
                        operation.Completion.TrySetResult(release);
                        _trackedKey = null;
                    }
                    operation.Cancellation.Dispose();
                }
                return ToolSuccess(new
                {
                    channelId,
                    scancode,
                    extended,
                    down = true,
                    up = true,
                    holdMilliseconds = holdMs,
                    receipt = "native-dispatch",
                    dispatchVerified = true,
                    gameResponseVerified = false,
                });
            }

            await McpKeyPress.ExecuteAsync(
                down => RdpNativeInterop.ycn_rdp_send_key(session, down ? 1 : 0, extended ? 1 : 0, (ushort)scancode) == 0,
                () => ValidateAsync()).ConfigureAwait(false);
            return ToolSuccess(new
            {
                channelId,
                scancode,
                extended,
                down = true,
                up = true,
                queueHoldMilliseconds = McpKeyPress.QueueHoldMilliseconds,
                receipt = "queue-admission",
                dispatchVerified = false,
                gameResponseVerified = false,
            });
        }
        catch (EntryPointNotFoundException)
        {
            return ToolError("hold_ms requires a matching Native DLL; inspect the session before sending another key.");
        }
        catch (Exception error) when (error is InvalidOperationException or AggregateException or TimeoutException or OperationCanceledException)
        {
            return ToolError("Key press failed or unconfirmed; observe before another input: " + error.Message);
        }
        finally
        {
            _inputGate.Release();
        }
    }

    private static async Task<bool> WaitForKeyDispatchAsync(int session, ulong ticket, CancellationToken cancellation)
    {
        var deadline = Environment.TickCount64 + 2500;
        while (Environment.TickCount64 < deadline)
        {
            cancellation.ThrowIfCancellationRequested();
            if (RdpNativeInterop.ycn_rdp_key_receipt(session, ticket, out var outcome) != 0)
                return false;
            if (outcome != 0)
                return outcome == 1;
            await Task.Delay(5, cancellation).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<object> RevokeControlAsync(HttpListenerRequest request, JsonElement arguments, bool stop)
    {
        var authError = AuthorizeWrite(request);
        if (authError is not null) return ToolError(authError);

        Task<string>? completion;
        lock (_leaseGate)
        {
            var controlError = ValidateLease(arguments, requireChannel: false);
            if (controlError is not null) return ToolError(controlError);
            completion = _trackedKey?.Completion.Task;
            ClearLeaseUnsafe();
        }

        var heldRelease = await _desktopInput.ReleaseAllAsync().ConfigureAwait(false);
        var trackedKeyRelease = "no-active-tracked-key";
        if (completion is not null)
        {
            try { trackedKeyRelease = await completion.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false); }
            catch (TimeoutException) { trackedKeyRelease = "unconfirmed"; }
            if (trackedKeyRelease == "unconfirmed")
                return ToolError("已撤销租约，但跟踪按键的松开未确认；停止输入并检查原会话。");
        }

        if (heldRelease.Unconfirmed > 0)
        {
            return ToolError($"已撤销租约，但有 {heldRelease.Unconfirmed} 个 desktop_input 持键松开未确认；停止输入并检查原会话。");
        }

        return stop
            ? ToolSuccess(new { stopped = true, inputLeaseReleased = true, trackedKeyRelease, releasedHeldKeys = heldRelease.Released })
            : ToolSuccess(new { released = true, trackedKeyRelease, releasedHeldKeys = heldRelease.Released });
    }

    private sealed class TrackedKeyOperation
    {
        internal readonly CancellationTokenSource Cancellation;
        internal readonly TaskCompletionSource<string> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TrackedKeyOperation(TimeSpan leaseRemaining) =>
            Cancellation = new(leaseRemaining < TimeSpan.Zero ? TimeSpan.Zero : leaseRemaining);
    }

    private sealed class KeepAwakeLease
    {
        public KeepAwakeLease(string channelId, RdpEmbeddedClient client, DateTimeOffset expiresAt)
        {
            ChannelId = channelId;
            Client = client;
            ExpiresAt = expiresAt;
        }

        public string ChannelId { get; }
        public RdpEmbeddedClient Client { get; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    private async Task<SurfaceSnapshot> ResolveSurfaceAsync(string channelId)
    {
        return await OnUiAsync(() =>
        {
            var mode = ClientModes.Normalize(_viewModel.RdpSettings.ClientMode);
            var channel = _viewModel.Channels.FirstOrDefault(item =>
                string.Equals(item.Id, channelId, StringComparison.OrdinalIgnoreCase));
            if (channel is null)
            {
                return new SurfaceSnapshot(null, false, mode, $"找不到通道：{channelId}");
            }

            return new SurfaceSnapshot(
                _viewModel.GetSurfaceClient(channel.Id),
                _viewModel.IsSurfaceInputLocked(channel.Id),
                mode,
                null);
        }).ConfigureAwait(false);
    }

    private async Task<T> OnUiAsync<T>(Func<T> callback)
    {
        if (_dispatcher.HasThreadAccess)
        {
            return callback();
        }

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(() =>
            {
                try
                {
                    completion.SetResult(callback());
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            }))
        {
            throw new InvalidOperationException("Yomori UI 调度器已经关闭");
        }

        return await completion.Task.ConfigureAwait(false);
    }

    private string? AuthorizeWrite(HttpListenerRequest request)
    {
        if (_writeToken.Length == 0)
        {
            return "未配置 YOMORI_MCP_TOKEN，当前 MCP 仅开放只读工具";
        }

        return string.Equals(request.Headers[TokenHeader], _writeToken, StringComparison.Ordinal)
            ? null
            : "缺少有效的 MCP 写操作令牌";
    }

    private string? ValidateLease(JsonElement arguments, bool requireChannel, string? channelId = null)
    {
        var token = GetString(arguments, "control_token");
        var expiredNow = false;
        lock (_leaseGate)
        {
            if (_controlToken is null || _controlExpiresAt <= DateTimeOffset.UtcNow)
            {
                expiredNow = _controlToken is not null;
                ClearLeaseUnsafe();
            }
            else if (!string.Equals(token, _controlToken, StringComparison.Ordinal))
            {
                return "MCP 控制租约无效";
            }
            else if (requireChannel && !string.Equals(_controlChannelId, channelId, StringComparison.OrdinalIgnoreCase))
            {
                return "控制租约不属于当前通道";
            }
            else
            {
                return null;
            }
        }

        if (expiredNow)
        {
            _ = _desktopInput.ReleaseAllAsync();
        }
        return "没有有效的 MCP 控制租约";
    }

    private object LeaseStatus()
    {
        lock (_leaseGate)
        {
            if (_controlToken is null || _controlExpiresAt <= DateTimeOffset.UtcNow)
            {
                if (_controlToken is not null)
                {
                    ClearLeaseUnsafe();
                    _ = _desktopInput.ReleaseAllAsync();
                }
                return new { active = false };
            }

            return new { active = true, channelId = _controlChannelId, expiresAt = _controlExpiresAt };
        }
    }

    private void ReleaseLeaseIfChannel(string channelId)
    {
        var released = false;
        lock (_leaseGate)
        {
            if (string.Equals(_controlChannelId, channelId, StringComparison.OrdinalIgnoreCase))
            {
                ClearLeaseUnsafe();
                released = true;
            }
        }

        if (released)
        {
            _ = _desktopInput.ReleaseAllAsync(channelId);
        }
    }

    private void ClearLeaseUnsafe()
    {
        var hadToken = _controlToken is not null;
        _controlToken = null;
        _controlChannelId = null;
        _controlExpiresAt = default;
        _trackedKey?.Cancellation.Cancel();
        if (hadToken) NotifyStatusChanged();
    }

    private static object[] ToolDefinitions()
    {
        var channel = new Dictionary<string, object>
        {
            ["type"] = "string",
            ["description"] = "Yomori 通道 id",
        };
        var writeChannel = new Dictionary<string, object>(channel);

        return new object[]
        {
            new
            {
                name = "yomori_status",
                description = "读取 Yomori 主控、连接模式、通道帧时效序号、内嵌连接和输入锁状态。",
                inputSchema = new { type = "object", properties = new Dictionary<string, object>() },
            },
            new
            {
                name = "yomori_observe",
                description = "读取当前通道的原生像素画面及真实帧序号（frameSeq/capturedAtMs）；xywh 可选，使用全图坐标。",
                inputSchema = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["channel_id"] = channel,
                        ["xywh"] = new { type = "array", items = new { type = "integer" }, minItems = 4, maxItems = 4 },
                    },
                    required = new[] { "channel_id" },
                },
            },
            new
            {
                name = "yomori_connect",
                description = "连接已经配置好的 FreeRDP 内嵌通道，不接收账户凭据。",
                inputSchema = new { type = "object", properties = new Dictionary<string, object> { ["channel_id"] = writeChannel }, required = new[] { "channel_id" } },
            },
            new
            {
                name = "yomori_disconnect",
                description = "断开指定内嵌画面连接并释放 MCP 租约与持键。",
                inputSchema = new { type = "object", properties = new Dictionary<string, object> { ["channel_id"] = writeChannel }, required = new[] { "channel_id" } },
            },
            new
            {
                name = "yomori_acquire_control",
                description = "获取单通道短期输入租约（5–60 秒），租约期内保持后台解码不断帧。",
                inputSchema = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["channel_id"] = channel,
                        ["ttl_seconds"] = new { type = "integer", minimum = 5, maximum = MaxLeaseSeconds },
                    },
                    required = new[] { "channel_id" },
                },
            },
            new
            {
                name = "yomori_release_control",
                description = "释放当前 MCP 输入租约并清理活动持键。",
                inputSchema = new { type = "object", properties = new Dictionary<string, object> { ["control_token"] = new { type = "string" } }, required = new[] { "control_token" } },
            },
            new
            {
                name = "yomori_mouse_click",
                description = "在当前画面坐标执行一次左键点击。每次调用都会重新检查画面尺寸和输入锁并等待派发回执。",
                inputSchema = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["channel_id"] = channel,
                        ["control_token"] = new { type = "string" },
                        ["x"] = new { type = "integer", minimum = 0 },
                        ["y"] = new { type = "integer", minimum = 0 },
                    },
                    required = new[] { "channel_id", "control_token", "x", "y" },
                },
            },
            new
            {
                name = "yomori_mouse_drag",
                description = "在当前画面执行一次受控左键拖动。每个事件都会等待 Native 发送回执。",
                inputSchema = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["channel_id"] = channel,
                        ["control_token"] = new { type = "string" },
                        ["start_x"] = new { type = "integer", minimum = 0 },
                        ["start_y"] = new { type = "integer", minimum = 0 },
                        ["end_x"] = new { type = "integer", minimum = 0 },
                        ["end_y"] = new { type = "integer", minimum = 0 },
                    },
                    required = new[] { "channel_id", "control_token", "start_x", "start_y", "end_x", "end_y" },
                },
            },
            new
            {
                name = "yomori_mouse_wheel",
                description = "在指定坐标按格发送垂直滚轮事件（正数向上、负数向下，每格等待派发回执）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["channel_id"] = channel,
                        ["control_token"] = new { type = "string" },
                        ["x"] = new { type = "integer", minimum = 0 },
                        ["y"] = new { type = "integer", minimum = 0 },
                        ["delta"] = new { type = "integer", minimum = -McpMouseWheel.MaxSteps, maximum = McpMouseWheel.MaxSteps },
                    },
                    required = new[] { "channel_id", "control_token", "x", "y", "delta" },
                },
            },
            new
            {
                name = "yomori_key_press",
                description = "向当前通道发送扫描码。hold_ms 可选；指定时需配套 Native DLL，并等待按下与松开的派发回执。",
                inputSchema = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["channel_id"] = channel,
                        ["control_token"] = new { type = "string" },
                        ["scancode"] = new { type = "integer", minimum = 1, maximum = ushort.MaxValue },
                        ["extended"] = new { type = "boolean" },
                        ["hold_ms"] = new { type = "integer", minimum = McpKeyPress.MinHoldMilliseconds, maximum = McpKeyPress.MaxHoldMilliseconds },
                    },
                    required = new[] { "channel_id", "control_token", "scancode" },
                },
            },
            new
            {
                name = "yomori_desktop_input",
                description = "统一受控桌面输入原语：支持 wheel（逐格滚轮）、key_down / key_up（按 pressId 配对，最长 6000ms 超时自动松键）及 release_all（释放全部持键）。",
                inputSchema = new
                {
                    type = "object",
                    properties = new Dictionary<string, object>
                    {
                        ["channel_id"] = channel,
                        ["control_token"] = new { type = "string" },
                        ["action"] = new { type = "string", @enum = new[] { "wheel", "key_down", "key_up", "release_all" } },
                        ["x"] = new { type = "integer", minimum = 0 },
                        ["y"] = new { type = "integer", minimum = 0 },
                        ["delta"] = new { type = "integer", minimum = -McpMouseWheel.MaxSteps, maximum = McpMouseWheel.MaxSteps },
                        ["scancode"] = new { type = "integer", minimum = 1, maximum = ushort.MaxValue },
                        ["extended"] = new { type = "boolean" },
                        ["max_hold_ms"] = new { type = "integer", minimum = McpDesktopInput.MinMaxHoldMilliseconds, maximum = McpDesktopInput.MaxMaxHoldMilliseconds },
                        ["press_id"] = new { type = "string" },
                    },
                    required = new[] { "control_token", "action" },
                },
            },
            new
            {
                name = "yomori_stop",
                description = "紧急撤销 MCP 输入租约并释放所有活动按键。",
                inputSchema = new { type = "object", properties = new Dictionary<string, object> { ["control_token"] = new { type = "string" } }, required = new[] { "control_token" } },
            },
        };
    }

    private static object ToolSuccess(object data)
        => new
        {
            content = new[] { new { type = "text", text = JsonSerializer.Serialize(data) } },
            structuredContent = data,
        };

    private static object ToolError(string message)
        => new
        {
            isError = true,
            content = new[] { new { type = "text", text = message } },
        };

    private async Task WriteRpcAsync(HttpListenerContext context, JsonElement? id, object? result)
    {
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers["Mcp-Session-Id"] = _sessionId;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, result });
        await context.Response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpListenerContext context, JsonElement? id, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            jsonrpc = "2.0",
            id,
            error = new { code = -32600, message },
        });
        await context.Response.OutputStream.WriteAsync(payload, 0, payload.Length).ConfigureAwait(false);
    }

    private static JsonElement? GetId(JsonElement request)
        => request.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Undefined
            ? id.Clone()
            : null;

    private static JsonElement GetObject(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object
           && parent.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Object
            ? value
            : default;

    private static string GetString(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object
           && parent.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string RequireChannelId(JsonElement arguments)
    {
        var value = GetString(arguments, "channel_id");
        return value.Length > 0 ? value : throw new McpProtocolException(-32602, "缺少 channel_id");
    }

    private static int GetInt(JsonElement parent, string name, int fallback)
        => parent.ValueKind == JsonValueKind.Object
           && parent.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt32(out var result)
            ? result
            : fallback;

    private static bool GetBool(JsonElement parent, string name, bool fallback)
        => parent.ValueKind == JsonValueKind.Object
           && parent.TryGetProperty(name, out var value)
           && (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
            ? value.GetBoolean()
            : fallback;

    private static byte[] EncodePng(uint width, uint height, uint sourceStride, byte[] pixels, int x, int y)
    {
        using var bitmap = new Bitmap((int)width, (int)height, PixelFormat.Format32bppArgb);
        var rectangle = new Rectangle(0, 0, (int)width, (int)height);
        var data = bitmap.LockBits(rectangle, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            var rowBytes = checked((int)(width * 4));
            for (var row = 0; row < (int)height; row++)
            {
                var sourceOffset = checked((y + row) * (int)sourceStride + x * 4);
                var destination = IntPtr.Add(data.Scan0, row * data.Stride);
                System.Runtime.InteropServices.Marshal.Copy(pixels, sourceOffset, destination, rowBytes);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        using var output = new MemoryStream();
        bitmap.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

    public sealed record McpUiSnapshot(
        bool IsEnabled,
        bool IsStarted,
        int Port,
        string Endpoint,
        bool InputTokenConfigured,
        bool LeaseActive,
        string LeaseChannelId,
        int LeaseRemainingSeconds);

    private sealed record SurfaceSnapshot(RdpEmbeddedClient? Client, bool InputLocked, string ClientMode, string? Error);

    private sealed class McpProtocolException : Exception
    {
        public McpProtocolException(int code, string message) : base(message) => Code = code;
        public int Code { get; }
    }
}
