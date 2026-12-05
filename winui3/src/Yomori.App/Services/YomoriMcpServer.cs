// -*- coding: utf-8 -*-
// 通用无状态本机回环 Streamable HTTP MCP 服务（对接默认 Rust 3.1+ 会话代理）。
// 默认关闭（mcp_enabled=false），在「设置 → 开发者」开启；本机免密直连，拒绝浏览器 Origin 请求。

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Yomori.Models;
using Yomori.ViewModels;

namespace Yomori.Services;

public sealed class YomoriMcpServer : IDisposable
{
    public const int DefaultPort = 23100;
    private const string ServerInstructions =
        "Yomori 多会话远程桌面与日常任务队列控制服务。" +
        "仅单通道在线/配置时可省略 channel；截图默认返回 1:1 物理像素 PNG，yomori_input 坐标与截图一致；" +
        "按键支持直观键名（如 Esc、Enter、Space、F8、Up、Ctrl+C），输入文本使用 action=\"type\"。";

    private static readonly string[] SupportedProtocols = { "2025-06-18", "2025-03-26", "2024-11-05" };
    private static readonly JsonSerializerOptions JsonRead = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions JsonWrite = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly object[] ToolDefinitions =
    {
        Tool("yomori_status", "查询全局与通道状态",
            "查看日常任务队列进度、各远程通道连接/会话代理状态以及最新运行日志。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"可选按通道名、用户名或 ID 筛选"},"log_lines":{"type":"integer","minimum":0,"maximum":100,"description":"返回最近日志行数，默认 15"}},"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_screenshot", "截取通道桌面画面",
            "截取目标通道整帧或 xywh 局部 PNG（支持通道名/用户名/ID，单通道在线时可省略 channel）。默认返回 1:1 原始像素。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"通道名、用户名或 ID；单通道在线时可省略"},"xywh":{"type":"array","items":{"type":"integer"},"minItems":4,"maxItems":4,"description":"可选原图裁剪区域 [x, y, width, height]"},"max_width":{"type":"integer","minimum":64,"maximum":3840,"description":"可选最大输出宽度（2K/4K 省流量预览用；省略时保持 1:1 原生分辨率）"}},"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_connect", "连接或断开远程通道",
            "发起或断开指定通道的远程桌面会话，连接后自动等待会话代理就绪。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"通道名、用户名或 ID；单通道配置时可省略"},"disconnect":{"type":"boolean","description":"为 true 时断开通道，默认 false 连接通道"}},"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: true),
        Tool("yomori_input", "执行无状态键鼠与文本输入",
            "向已连接通道执行原子桌面输入：click / double_click / move / drag / wheel / key / type。按键支持键名（Esc、Enter、F8、Ctrl+C）；文本输入用 action=\"type\" + text。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"通道名、用户名或 ID；单通道在线时可省略"},"action":{"type":"string","enum":["click","double_click","move","drag","wheel","key","type"],"description":"输入类型"},"x":{"type":"integer","minimum":0,"description":"目标横坐标（鼠标类动作必填）"},"y":{"type":"integer","minimum":0,"description":"目标纵坐标（鼠标类动作必填）"},"end_x":{"type":"integer","minimum":0,"description":"拖拽终点横坐标（drag 必填）"},"end_y":{"type":"integer","minimum":0,"description":"拖拽终点纵坐标（drag 必填）"},"delta":{"type":"integer","minimum":-24,"maximum":24,"description":"滚轮格数（正数向上滚，负数向下滚）"},"key":{"type":"string","description":"键名或组合键，如 Esc、Enter、Space、F8、Up、Ctrl+C"},"text":{"type":"string","maxLength":2000,"description":"action=\"type\" 时输入的中英文文本"},"scancode":{"type":"integer","minimum":1,"maximum":255,"description":"可选硬件扫描码兜底"},"extended":{"type":"boolean","description":"扫描码扩展键标志"},"hold_ms":{"type":"integer","minimum":0,"maximum":6000,"description":"按住或拖拽持续毫秒数"},"button":{"type":"string","enum":["left","right","middle"],"description":"鼠标按键，默认 left"}},"required":["action"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_tasks", "查询或控制日常任务队列",
            "查看任务清单（list），启动（start）或停止（stop）日常队列，或按名称/序号启用与禁用单个任务（enable/disable）。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["list","start","stop","enable","disable"],"description":"默认 list 查看任务；start 启动队列；stop 停止队列；enable/disable 开关单个任务"},"channel":{"type":"string","description":"list 时可选按通道筛选"},"task":{"type":"string","description":"enable/disable 时的任务名称或 1 基序号"}},"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_stop", "紧急停止输入与队列",
            "立即中断目标通道正在执行的按住/拖拽动作并释放全部鼠标与修饰键，可选同时停止日常任务队列。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"可选通道标识；省略时中止所有在线通道输入"},"stop_queue":{"type":"boolean","description":"为 true 时同时停止日常任务队列"}},"additionalProperties":false}""",
            readOnly: false, destructive: true, idempotent: true),
    };

    private readonly MainViewModel _vm;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string> _log;
    private readonly string _writeToken;
    private readonly bool _envDisabled, _envEnabled;
    private readonly int? _envPort;
    private readonly string _sessionId = Guid.NewGuid().ToString("N");
    private readonly object _lifecycleGate = new();
    private readonly SemaphoreSlim _inputGate = new(1, 1);

    private HttpListener? _listener;
    private CancellationTokenSource? _listenerCts;
    private bool _enabled;
    private int _port, _disposed;

    public YomoriMcpServer(MainViewModel vm, DispatcherQueue dispatcher, Action<string> log)
    {
        (_vm, _dispatcher, _log) = (vm, dispatcher, log);
        _writeToken = (Environment.GetEnvironmentVariable("YOMORI_MCP_TOKEN") ?? string.Empty).Trim();
        _envDisabled = EnvFlag("YOMORI_MCP_DISABLE");
        _envEnabled = !_envDisabled && EnvFlag("YOMORI_MCP_ENABLE");
        _envPort = int.TryParse(Environment.GetEnvironmentVariable("YOMORI_MCP_PORT"), out var p) && p is >= 1024 and <= 65535 ? p : null;
        _enabled = !_envDisabled && (_envEnabled || vm.Config.McpEnabled);
        _port = _envPort ?? Math.Clamp(vm.Config.McpPort, 1024, 65535);
    }

    public string Endpoint => $"http://127.0.0.1:{_port}/mcp/";
    public bool IsEnabled => _enabled;
    public bool IsEnvOverridden => _envDisabled || _envEnabled;

    public void Start() => ApplyConfig(_vm.Config.McpEnabled, _vm.Config.McpPort);

    public void ApplyConfig(bool configEnabled, int configPort)
    {
        var wantEnabled = !_envDisabled && (_envEnabled || configEnabled);
        var wantPort = _envPort ?? Math.Clamp(configPort, 1024, 65535);
        lock (_lifecycleGate)
        {
            if (_disposed != 0) return;
            var wasListening = _listener is { IsListening: true };
            var portChanged = _port != wantPort;
            (_enabled, _port) = (wantEnabled, wantPort);
            if (!wantEnabled)
            {
                StopListenerUnsafe();
                if (wasListening) _log("[MCP] 已关闭本机 MCP 服务。");
                return;
            }
            if (wasListening && !portChanged) return;
            StopListenerUnsafe();
            try
            {
                var listener = StartLoopbackListener(_port);
                var cts = new CancellationTokenSource();
                (_listener, _listenerCts) = (listener, cts);
                _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
                _log($"[MCP] 已监听 {Endpoint}（{(_vm.Config.McpAllowControl ? "允许控制" : "只读模式")}）");
            }
            catch (Exception ex) { _log($"[MCP] 监听 {Endpoint} 失败：{ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_lifecycleGate) { StopListenerUnsafe(); }
        _inputGate.Dispose();
    }

    private static HttpListener StartLoopbackListener(int port)
    {
        try
        {
            var dual = new HttpListener();
            dual.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
            dual.Prefixes.Add($"http://localhost:{port}/mcp/");
            dual.Start();
            return dual;
        }
        catch
        {
            var v4Only = new HttpListener();
            v4Only.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
            v4Only.Start();
            return v4Only;
        }
    }

    private void StopListenerUnsafe()
    {
        try { _listenerCts?.Cancel(); } catch { }
        try { _listener?.Stop(); _listener?.Close(); } catch { }
        _listenerCts?.Dispose();
        (_listenerCts, _listener) = (null, null);
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); } catch { break; }
            _ = Task.Run(() => HandleHttpAsync(ctx), ct);
        }
    }

    private async Task HandleHttpAsync(HttpListenerContext ctx)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(ctx.Request.Headers["Origin"]))
            {
                await WriteJsonAsync(ctx, 403, new { error = "拒绝浏览器 Origin 跨站请求" }).ConfigureAwait(false);
                return;
            }
            var host = ExtractHostname(ctx.Request.Headers["Host"]);
            if (host.Length > 0 && host is not ("127.0.0.1" or "localhost" or "::1" or "[::1]"))
            {
                await WriteJsonAsync(ctx, 403, new { error = $"非法 Host：{host}" }).ConfigureAwait(false);
                return;
            }

            var verb = ctx.Request.HttpMethod.ToUpperInvariant();
            if (verb is "OPTIONS" or "DELETE")
            {
                if (verb == "OPTIONS") ctx.Response.Headers["Allow"] = "POST, DELETE, OPTIONS";
                ctx.Response.StatusCode = 204;
                return;
            }
            if (verb == "GET")
            {
                ctx.Response.Headers["Allow"] = "POST, DELETE, OPTIONS";
                ctx.Response.StatusCode = 405;
                return;
            }
            if (verb != "POST" || ctx.Request.ContentLength64 > 512_000)
            {
                await WriteJsonAsync(ctx, 400, new { error = "仅支持不超过 512 KB 的 JSON-RPC POST 请求" }).ConfigureAwait(false);
                return;
            }

            ctx.Response.Headers["Mcp-Session-Id"] = _sessionId;
            using var doc = await JsonDocument.ParseAsync(ctx.Request.InputStream).ConfigureAwait(false);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                var replies = new List<object>();
                foreach (var item in root.EnumerateArray())
                {
                    var single = await ProcessRpcObjectAsync(item, ctx.Request).ConfigureAwait(false);
                    if (single is not null) replies.Add(single);
                }
                if (replies.Count == 0) { ctx.Response.StatusCode = 202; return; }
                await WriteJsonAsync(ctx, 200, replies).ConfigureAwait(false);
                return;
            }
            if (root.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonAsync(ctx, 200, RpcErr(null, -32600, "JSON-RPC 请求体须为对象或数组")).ConfigureAwait(false);
                return;
            }

            var reply = await ProcessRpcObjectAsync(root, ctx.Request).ConfigureAwait(false);
            if (reply is null) { ctx.Response.StatusCode = 202; return; }
            await WriteJsonAsync(ctx, 200, reply).ConfigureAwait(false);
        }
        catch (JsonException jex) { await WriteJsonAsync(ctx, 200, RpcErr(null, -32700, $"JSON 解析失败：{jex.Message}")).ConfigureAwait(false); }
        catch (Exception ex) { await WriteJsonAsync(ctx, 200, RpcErr(null, -32603, ex.Message)).ConfigureAwait(false); }
        finally { try { ctx.Response.Close(); } catch { } }
    }

    private async Task<object?> ProcessRpcObjectAsync(JsonElement req, HttpListenerRequest http)
    {
        var hasId = req.TryGetProperty("id", out var idProp) && idProp.ValueKind is not JsonValueKind.Undefined;
        var reqId = hasId ? (JsonElement?)idProp.Clone() : null;
        var method = req.TryGetProperty("method", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
        if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal)) return null;
        if (method.Length == 0) return RpcErr(reqId, -32600, "缺少 method");

        try
        {
            object result = method switch
            {
                "initialize" => BuildInitializeResult(req),
                "ping" => new { },
                "tools/list" => new { tools = ToolDefinitions },
                "resources/list" => new { resources = Array.Empty<object>() },
                "resources/templates/list" => new { resourceTemplates = Array.Empty<object>() },
                "prompts/list" => new { prompts = Array.Empty<object>() },
                "tools/call" => await DispatchToolAsync(req, http).ConfigureAwait(false),
                _ => throw new McpRpcException(-32601, $"未知方法：{method}"),
            };
            return new { jsonrpc = "2.0", id = reqId, result };
        }
        catch (McpRpcException rpc) { return RpcErr(reqId, rpc.Code, rpc.Message); }
        catch (Exception ex) { return RpcErr(reqId, -32603, ex.Message); }
    }

    private static object BuildInitializeResult(JsonElement req)
    {
        var requested = req.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String
            ? pv.GetString() ?? "" : "";
        var negotiated = SupportedProtocols.FirstOrDefault(v => string.Equals(v, requested, StringComparison.Ordinal)) ?? SupportedProtocols[1];
        return new
        {
            protocolVersion = negotiated,
            capabilities = new { tools = new { listChanged = false } },
            serverInfo = new { name = "yomori", version = "2.6.0" },
            instructions = ServerInstructions,
        };
    }

    private async Task<object> DispatchToolAsync(JsonElement root, HttpListenerRequest http)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object) throw new McpRpcException(-32602, "缺少 params");
        var tool = p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        var args = p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<ToolArgs>(a.GetRawText(), JsonRead) ?? new ToolArgs() : new ToolArgs();

        var isReadOnly = tool is "yomori_status" or "yomori_screenshot" or "yomori_observe"
            || (tool == "yomori_tasks" && (string.IsNullOrWhiteSpace(args.Action) || string.Equals(args.Action.Trim(), "list", StringComparison.OrdinalIgnoreCase)));
        if (!isReadOnly)
        {
            if (!_vm.Config.McpAllowControl) return Err("已在「设置 → 开发者」关闭 MCP 控制权限（当前仅允许只读观察）");
            if (_writeToken.Length > 0 && !VerifyToken(http)) return Err("MCP 访问令牌无效（请传入 Authorization: Bearer <token> 或 ?token=<token>）");
        }

        return tool switch
        {
            "yomori_status" => await StatusAsync(args).ConfigureAwait(false),
            "yomori_screenshot" or "yomori_observe" => await ScreenshotAsync(args).ConfigureAwait(false),
            "yomori_connect" => await ConnectAsync(args).ConfigureAwait(false),
            "yomori_input" => await InputAsync(args).ConfigureAwait(false),
            "yomori_tasks" => await TasksAsync(args).ConfigureAwait(false),
            "yomori_stop" => await StopAsync(args).ConfigureAwait(false),
            _ => throw new McpRpcException(-32602, $"未知工具：{tool}"),
        };
    }

    private bool VerifyToken(HttpListenerRequest http)
    {
        var auth = (http.Headers["Authorization"] ?? string.Empty).Trim();
        var given = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? auth["Bearer ".Length..].Trim()
            : (http.Headers["X-Yomori-Mcp-Token"] ?? http.QueryString["token"] ?? string.Empty).Trim();
        return given.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(_writeToken));
    }

    private Task<object> StatusAsync(ToolArgs args) => OnUiAsync<object>(() =>
    {
        var list = ListRuntimesUnsafe();
        if (!string.IsNullOrWhiteSpace(args.EffectiveChannel))
        {
            var m = MatchChannelUnsafe(list, args.EffectiveChannel, preferConnected: false);
            if (m.Channel is null) return Err(m.Error);
            list = new List<ChannelRt> { m.Channel };
        }
        var channels = list.Select(rt => new
        {
            id = rt.Id, name = rt.Name, user = rt.User, state = rt.State, clientMode = rt.Mode,
            agentOnline = rt.AgentOnline, agentImpl = rt.AgentImpl, agentVersion = rt.AgentVersion,
            agentIntegrity = rt.AgentIntegrity, mcpReady = rt.McpReady, width = rt.Width, height = rt.Height,
        }).ToList();
        var queue = new
        {
            isRunning = _vm.IsRunning, statusText = _vm.PanelStatusText, currentTask = _vm.PanelCurrentTask,
            progress = _vm.PanelProgressText, elapsed = _vm.PanelElapsedText,
            hasAbnormal = _vm.PanelHasAbnormal, abnormalReason = _vm.PanelAbnormalReason,
        };
        var takeLogs = Math.Clamp(args.LogLines ?? 15, 0, 100);
        var recentLogs = takeLogs > 0 ? _vm.LogLines.TakeLast(takeLogs).ToList() : new List<string>();
        return Ok(new { endpoint = Endpoint, clientMode = ClientModes.Normalize(_vm.RdpSettings.ClientMode), controlAllowed = _vm.Config.McpAllowControl, tokenRequired = _writeToken.Length > 0, queue, channels, recentLogs });
    });

    private async Task<object> ScreenshotAsync(ToolArgs args)
    {
        var (ch, err) = await ResolveChannelAsync(args.EffectiveChannel, preferConnected: true).ConfigureAwait(false);
        if (ch is null) return Err(err);
        if (ch.Server is not { IsOnline: true }) return Err($"通道「{ch.Name}」未连接或会话代理离线（可先调用 yomori_connect）");
        if (!ch.Server.SupportsMcpDesktop) return Err($"通道「{ch.Name}」会话代理需升级至 Rust 3.1.0+（当前 {ch.AgentImpl} {ch.AgentVersion}），请在设置页重新部署会话代理");

        var call = new McpCallFrame { Op = "observe", MaxWidth = args.MaxWidth is > 0 ? Math.Clamp(args.MaxWidth.Value, 64, 3840) : 0 };
        if (args.Xywh is { Length: 4 } xywh) (call.X, call.Y, call.Width, call.Height) = (xywh[0], xywh[1], xywh[2], xywh[3]);
        var reply = await ch.Server.CallMcpAsync(call, TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
        if (!reply.Ok || string.IsNullOrEmpty(reply.Data)) return Err(string.IsNullOrEmpty(reply.Error) ? "未返回有效截图" : reply.Error);

        var cropW = args.Xywh is { Length: 4 } x4 ? x4[2] : reply.SourceWidth;
        double? scale = cropW > 0 && reply.Width > 0 && reply.Width != cropW ? Math.Round(reply.Width / (double)cropW, 4) : null;
        var meta = new
        {
            channelId = ch.Id, channelName = ch.Name, width = reply.Width, height = reply.Height,
            frameSize = (args.Xywh is { Length: 4 } || scale is not null) ? new[] { reply.SourceWidth, reply.SourceHeight } : null,
            xywh = args.Xywh, scale, frameSeq = reply.FrameSeq, capturedAtMs = reply.CapturedAtMs,
            capturedAt = DateTimeOffset.FromUnixTimeMilliseconds(reply.CapturedAtMs).ToString("O"),
            state = ch.State, clientMode = ch.Mode,
        };
        return new { content = new object[] { new { type = "image", data = reply.Data, mimeType = "image/png" }, new { type = "text", text = JsonSerializer.Serialize(meta, JsonWrite) } }, structuredContent = meta };
    }

    private async Task<object> ConnectAsync(ToolArgs args)
    {
        var (ch, err) = await ResolveChannelAsync(args.EffectiveChannel, preferConnected: false).ConfigureAwait(false);
        if (ch is null) return Err(err);
        if (args.Disconnect == true)
        {
            if (ch.Server is { IsOnline: true, SupportsMcpDesktop: true } srv)
                await srv.CallMcpAsync(new McpCallFrame { Op = "release_all" }, TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
            await OnUiAsync(() => { _vm.CloseMstscaxChannel(ch.Id); _vm.DisposeSurface(ch.Id); return true; }).ConfigureAwait(false);
            return Ok(new { channelId = ch.Id, name = ch.Name, state = "Disconnected" });
        }

        var (targetId, targetName) = (ch.Id, ch.Name);
        var (started, startErr) = await OnUiAsync(() => (_vm.TryConnectChannelFromMcp(targetId, out var msg), msg)).ConfigureAwait(false);
        if (!started) return Err($"通道「{targetName}」发起连接失败：{startErr}");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            (ch, _) = await ResolveChannelAsync(targetId, preferConnected: false).ConfigureAwait(false);
            if (ch is { State: "Connected", AgentOnline: true }) break;
            await Task.Delay(250).ConfigureAwait(false);
        }
        return ch is { State: "Connected" }
            ? Ok(new { channelId = ch.Id, name = ch.Name, state = ch.State, clientMode = ch.Mode, agentOnline = ch.AgentOnline, agentImpl = ch.AgentImpl, agentVersion = ch.AgentVersion, mcpReady = ch.McpReady, width = ch.Width, height = ch.Height })
            : Err($"通道「{targetName}」未在 15 秒内连接就绪（state={ch?.State ?? "未知"}）");
    }

    private async Task<object> InputAsync(ToolArgs args)
    {
        var action = (args.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (action == "key_press") action = "key";
        if (action is not ("click" or "double_click" or "move" or "drag" or "wheel" or "key" or "type"))
            return Err($"不支持的输入动作：{args.Action}");

        var (endX, endY) = (args.EndX ?? args.ToX, args.EndY ?? args.ToY);
        if (action is "click" or "double_click" or "move" or "drag" or "wheel")
        {
            if (args.X is null || args.Y is null) return Err($"{action} 需要提供目标像素坐标 x 和 y");
            if (action == "drag" && (endX is null || endY is null)) return Err("drag 需要提供终点像素坐标 end_x 和 end_y");
            if (action == "wheel" && (args.Delta is null or 0 || Math.Abs(args.Delta.Value) > 24))
                return Err("wheel 需要提供 [-24, 24] 内的非零整数 delta（正数向上滚，负数向下滚）");
        }
        else if (action == "key" && string.IsNullOrWhiteSpace(args.Key) && (args.Scancode is null or <= 0 or > 255))
            return Err("key 需要提供键名（如 Esc/Enter/F8/Ctrl+C）或 1–255 的 scancode");
        else if (action == "type" && string.IsNullOrEmpty(args.Text))
            return Err("type 需要提供非空文本参数 text");

        var (ch, err) = await ResolveChannelAsync(args.EffectiveChannel, preferConnected: true).ConfigureAwait(false);
        if (ch is null) return Err(err);
        if (ch.Server is not { IsOnline: true }) return Err($"通道「{ch.Name}」未连接或会话代理离线");
        if (!ch.Server.SupportsMcpDesktop) return Err($"通道「{ch.Name}」会话代理需升级至 Rust 3.1.0+（当前 {ch.AgentImpl} {ch.AgentVersion}），请在设置页重新部署会话代理");

        await _inputGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var call = new McpCallFrame
            {
                Op = action, X = args.X ?? 0, Y = args.Y ?? 0, EndX = endX ?? 0, EndY = endY ?? 0,
                Delta = args.Delta ?? 0, Key = args.Key ?? "", Text = args.Text ?? "",
                Scancode = args.Scancode ?? 0, Extended = args.Extended ?? false,
                HoldMs = args.HoldMs ?? 0, Button = args.Button ?? "left",
            };
            var timeoutMs = Math.Clamp(call.HoldMs, 0, 6000) + (action == "type" ? Math.Min(15_000, call.Text.Length * 15 + 5000) : 5000);
            var reply = await ch.Server.CallMcpAsync(call, TimeSpan.FromMilliseconds(timeoutMs), CancellationToken.None).ConfigureAwait(false);
            return reply.Ok
                ? Ok(new { channelId = ch.Id, channelName = ch.Name, action, dispatched = true, desktopSize = new[] { reply.SourceWidth, reply.SourceHeight }, executedAtMs = reply.CapturedAtMs })
                : Err(string.IsNullOrEmpty(reply.Error) ? $"输入失败：{action}" : reply.Error);
        }
        finally { _inputGate.Release(); }
    }

    private Task<object> TasksAsync(ToolArgs args) => OnUiAsync<object>(() =>
    {
        var act = (args.Action ?? "list").Trim().ToLowerInvariant();
        if (act == "start")
        {
            if (_vm.IsRunning) return Ok(new { started = false, isRunning = true, message = "任务队列已在运行中" });
            _vm.Start();
            return Ok(new { started = true, isRunning = _vm.IsRunning, statusText = _vm.PanelStatusText });
        }
        if (act == "stop")
        {
            var wasRunning = _vm.IsRunning;
            if (wasRunning) _vm.Stop();
            return Ok(new { stopped = wasRunning, isRunning = _vm.IsRunning });
        }
        if (act is "enable" or "disable")
        {
            var q = (args.Task ?? string.Empty).Trim();
            if (q.Length == 0) return Err($"{act} 需要提供任务名称或 1 基序号（task）");
            var candidates = _vm.Config.Tasks.Where(t => t is not null && !string.Equals(t.TaskKind, TaskKinds.Finish, StringComparison.OrdinalIgnoreCase)).ToList();
            TaskConfig? hit = int.TryParse(q, out var idx) && idx >= 1 && idx <= candidates.Count
                ? candidates[idx - 1]
                : candidates.FirstOrDefault(t => string.Equals(t!.DisplayName, q, StringComparison.OrdinalIgnoreCase) || string.Equals(t.Name, q, StringComparison.OrdinalIgnoreCase));
            if (hit is null) return Err($"找不到任务「{q}」");
            hit.Enabled = act == "enable";
            _vm.FlushAutoSave();
            return Ok(new { name = hit.DisplayName, enabled = hit.Enabled, channel = hit.ChannelDisplay });
        }
        if (act != "list") return Err($"未知 tasks 动作：{act}");

        string? filterId = null;
        if (!string.IsNullOrWhiteSpace(args.EffectiveChannel))
        {
            var matched = MatchChannelUnsafe(ListRuntimesUnsafe(), args.EffectiveChannel, preferConnected: false);
            if (matched.Channel is null) return Err(matched.Error);
            filterId = matched.Channel.Id;
        }
        var tasks = _vm.Config.Tasks
            .Where(t => t is not null && !string.Equals(t.TaskKind, TaskKinds.Finish, StringComparison.OrdinalIgnoreCase))
            .Select((t, i) => new { index = i + 1, name = t!.DisplayName, enabled = t.Enabled, kind = t.TaskKind, channelId = t.ChannelId, channel = t.ChannelDisplay, badge = t.BadgeText })
            .Where(t => filterId is null || string.Equals(t.channelId, filterId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return Ok(new { isRunning = _vm.IsRunning, currentTask = _vm.PanelCurrentTask, progress = _vm.PanelProgressText, tasks });
    });

    private async Task<object> StopAsync(ToolArgs args)
    {
        var targets = await OnUiAsync(() =>
        {
            if (args.StopQueue == true && _vm.IsRunning) _vm.Stop();
            var all = ListRuntimesUnsafe();
            if (string.IsNullOrWhiteSpace(args.EffectiveChannel)) return all.Where(x => x.Server is { IsOnline: true, SupportsMcpDesktop: true }).ToList();
            var m = MatchChannelUnsafe(all, args.EffectiveChannel, preferConnected: false);
            return m.Channel?.Server is { IsOnline: true, SupportsMcpDesktop: true } ? new List<ChannelRt> { m.Channel } : new List<ChannelRt>();
        }).ConfigureAwait(false);

        foreach (var ch in targets)
            await ch.Server!.CallMcpAsync(new McpCallFrame { Op = "release_all" }, TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
        return Ok(new { stopped = true, channels = targets.Select(x => x.Name).ToArray(), queueStopped = args.StopQueue == true });
    }

    private Task<(ChannelRt? Channel, string Error)> ResolveChannelAsync(string? query, bool preferConnected) =>
        OnUiAsync(() => MatchChannelUnsafe(ListRuntimesUnsafe(), query, preferConnected));

    private static (ChannelRt? Channel, string Error) MatchChannelUnsafe(List<ChannelRt> all, string? query, bool preferConnected)
    {
        if (all.Count == 0) return (null, "当前未配置任何远程通道");
        var q = (query ?? string.Empty).Trim();
        if (q.Length == 0)
        {
            if (preferConnected)
            {
                var ready = all.Where(x => x.State == "Connected" || x.AgentOnline).ToList();
                if (ready.Count == 1) return (ready[0], string.Empty);
                if (ready.Count > 1) return (null, $"当前有 {ready.Count} 个通道在线（{string.Join("、", ready.Select(x => x.Name))}），请指定 channel");
            }
            return all.Count == 1 ? (all[0], string.Empty) : (null, $"请指定 channel（可选：{string.Join("、", all.Select(x => x.Name))}）");
        }
        var hit = all.FirstOrDefault(x => string.Equals(x.Id, q, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(x => string.Equals(x.Name, q, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(x => string.Equals(x.User, q, StringComparison.OrdinalIgnoreCase));
        return hit is not null ? (hit, string.Empty) : (null, $"找不到通道「{q}」（可选：{string.Join("、", all.Select(x => x.Name))}）");
    }

    private List<ChannelRt> ListRuntimesUnsafe()
    {
        var mode = ClientModes.Normalize(_vm.RdpSettings.ClientMode);
        return _vm.Config.Rdp.Channels.Where(c => c is not null).Select(c => BuildRuntime(c!, mode)).ToList();
    }

    private ChannelRt BuildRuntime(RdpChannel c, string mode)
    {
        var srv = _vm.GetAgentServer(c);
        var state = _vm.MstscaxState(c.Id) switch
        {
            MstscaxSurfaceState.Connected => "Connected",
            MstscaxSurfaceState.Connecting => "Connecting",
            _ => _vm.GetSurfaceClient(c.Id)?.State switch
            {
                RdpClientState.Connected => "Connected",
                RdpClientState.Connecting => "Connecting",
                _ => RdpSessionService.IsSessionActive(c.User) ? "Connected" : "Disconnected",
            },
        };
        return new ChannelRt(c.Id, c.DisplayName, c.User, state, mode, srv?.IsOnline == true, srv?.Implementation ?? "", srv?.AgentVersion ?? "", srv?.Integrity ?? "", srv?.SupportsMcpDesktop == true, c.DesktopWidth, c.DesktopHeight, srv);
    }

    private static string ExtractHostname(string? rawHost)
    {
        var h = (rawHost ?? string.Empty).Trim();
        if (h.StartsWith('[')) { var c = h.IndexOf(']'); return c > 0 ? h[..(c + 1)] : h; }
        return h.Split(':')[0].Trim();
    }

    private Task<T> OnUiAsync<T>(Func<T> fn)
    {
        if (_dispatcher.HasThreadAccess) return Task.FromResult(fn());
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(() => { try { tcs.SetResult(fn()); } catch (Exception ex) { tcs.SetException(ex); } }))
            tcs.SetException(new InvalidOperationException("UI 线程不可用"));
        return tcs.Task;
    }

    private static async Task WriteJsonAsync(HttpListenerContext ctx, int status, object body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, JsonWrite);
        await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
    }

    private static bool EnvFlag(string name) => string.Equals((Environment.GetEnvironmentVariable(name) ?? "").Trim(), "1", StringComparison.Ordinal);
    private static object Tool(string name, string title, string description, string schema, bool readOnly, bool destructive, bool idempotent) =>
        new { name, description, inputSchema = JsonDocument.Parse(schema).RootElement.Clone(), annotations = new { title, readOnlyHint = readOnly, destructiveHint = destructive, idempotentHint = idempotent, openWorldHint = false } };
    private static object RpcErr(JsonElement? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
    private static object Ok(object data) => new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(data, JsonWrite) } }, structuredContent = data };
    private static object Err(string message) => new { isError = true, content = new[] { new { type = "text", text = message } } };

    private sealed record ChannelRt(string Id, string Name, string User, string State, string Mode, bool AgentOnline, string AgentImpl, string AgentVersion, string AgentIntegrity, bool McpReady, int Width, int Height, AgentSessionServer? Server);
    private sealed record ToolArgs
    {
        [JsonPropertyName("channel")] public string? Channel { get; init; }
        [JsonPropertyName("channel_id")] public string? ChannelId { get; init; }
        [JsonPropertyName("task")] public string? Task { get; init; }
        [JsonPropertyName("log_lines")] public int? LogLines { get; init; }
        [JsonPropertyName("disconnect")] public bool? Disconnect { get; init; }
        [JsonPropertyName("stop_queue")] public bool? StopQueue { get; init; }
        [JsonPropertyName("xywh")] public int[]? Xywh { get; init; }
        [JsonPropertyName("max_width")] public int? MaxWidth { get; init; }
        [JsonPropertyName("action")] public string? Action { get; init; }
        [JsonPropertyName("x")] public int? X { get; init; }
        [JsonPropertyName("y")] public int? Y { get; init; }
        [JsonPropertyName("end_x")] public int? EndX { get; init; }
        [JsonPropertyName("end_y")] public int? EndY { get; init; }
        [JsonPropertyName("to_x")] public int? ToX { get; init; }
        [JsonPropertyName("to_y")] public int? ToY { get; init; }
        [JsonPropertyName("delta")] public int? Delta { get; init; }
        [JsonPropertyName("key")] public string? Key { get; init; }
        [JsonPropertyName("text")] public string? Text { get; init; }
        [JsonPropertyName("scancode")] public int? Scancode { get; init; }
        [JsonPropertyName("extended")] public bool? Extended { get; init; }
        [JsonPropertyName("hold_ms")] public int? HoldMs { get; init; }
        [JsonPropertyName("button")] public string? Button { get; init; }
        [JsonIgnore] public string? EffectiveChannel => !string.IsNullOrWhiteSpace(Channel) ? Channel : ChannelId;
    }

    private sealed class McpRpcException(int code, string message) : Exception(message) { public int Code { get; } = code; }
}
