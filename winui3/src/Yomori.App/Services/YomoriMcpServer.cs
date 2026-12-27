// -*- coding: utf-8 -*-
// 通用无状态本机回环 Streamable HTTP MCP 服务（对接 Rust 3.1+ 会话代理）。
// 默认关闭（mcp_enabled=false），在「设置 → 开发者」开启即全面放权；本机免密直连，拒绝浏览器 Origin 请求。

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Yomori.Models;
using Yomori.ViewModels;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer : IDisposable
{
    public const int DefaultPort = 23100;
    private const string ServerInstructions =
        "Yomori 多会话远程桌面与自动化任务控制服务（全面放权模式）。" +
        "仅单通道在线/配置时可省略 channel；yomori_screenshot 自适应优先走 GPU 显存直连返回 1:1 物理像素 PNG（不经过 FreeRDP 压缩），" +
        "本地视觉程序如需零拷贝高速连续显存帧请使用 yomori_frames；yomori_input 绝对坐标与截图一致，3D 视角旋转用 action=\"move_relative\" + dx/dy，按键支持直观键名（Esc、Enter、Space、F8、Ctrl+C），文本输入用 action=\"type\"。" +
        "yomori_tasks 以及 yomori_config 的 tasks/subtasks 只操作旧版队列；日历任务库与排期使用 yomori_config 的 task_library/calendar，MCP 不会切换日历模式。";

    private static readonly string[] SupportedProtocols = { "2025-06-18", "2025-03-26", "2024-11-05" };
    private static readonly JsonSerializerOptions JsonRead = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions JsonWrite = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private static readonly object[] ToolDefinitions =
    {
        Tool("yomori_status", "查询全局与通道状态",
            "查看日常任务队列进度、各远程通道连接/会话代理状态、运行能力以及最新运行日志；传 diagnosticId 可查单条脚本诊断。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"可选按通道名、用户名或 ID 筛选"},"log_lines":{"type":"integer","minimum":0,"maximum":100,"description":"返回最近日志行数，默认 15"},"diagnosticId":{"type":"string","maxLength":64,"description":"可选 12 位脚本诊断编号"},"view":{"enum":["full","summary"],"description":"默认 full；summary 只读摘要"},"limit":{"type":"integer","minimum":1,"maximum":50,"description":"summary 每页条数，默认 10"},"cursor":{"type":"string","minLength":1,"maxLength":96,"description":"仅传上页返回的 nextCursor"}},"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_connect", "连接或断开远程通道",
            "发起或断开指定通道的远程桌面会话，连接后自动等待会话代理就绪。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"通道名、用户名或 ID；单通道配置时可省略"},"disconnect":{"type":"boolean","description":"为 true 时断开通道，默认 false 连接通道"}},"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: true),
        Tool("yomori_screenshot", "自适应 GPU 显存直连截图",
            "截取目标通道整屏、xywh 局部或指定进程窗口客户区 1:1 原始像素 PNG。direct_gpu 下优先直读 GPU 显存（不经 FreeRDP），不可用时自动无缝回退到代理本地截屏。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"通道名、用户名或 ID；单通道在线时可省略"},"process_exe":{"type":"string","description":"可选目标进程文件名（如 game.exe），传入时截取该窗口客户区"},"xywh":{"type":"array","items":{"type":"integer"},"minItems":4,"maxItems":4,"description":"可选原图裁剪区域 [x, y, width, height]"},"max_width":{"type":"integer","minimum":64,"maximum":3840,"description":"可选最大输出宽度（省流量预览用；省略时保持 1:1 原生分辨率）"},"exclude_cursor":{"type":"boolean","description":"可选；为 true 时不绘制鼠标光标（不影响主控预览光标）"}},"additionalProperties":false}""",
            readOnly: true, destructive: false, idempotent: true),
        Tool("yomori_frames", "统一 GPU 显存帧流订阅与高速管道",
            "面向本机 AI/视觉程序的零拷贝显存帧接口。支持拉帧订阅（open/acquire/release/close，d3d11 共享纹理或 bgra8 共享内存，可传 adapter_luid 开独立窗口流）及双槽连续显存管道（pipe_open/pipe_status/pipe_close）。大模型看单帧图请直接用 yomori_screenshot。",
            """{"type":"object","properties":{"action":{"enum":["open","acquire","release","close","pipe_open","pipe_status","pipe_close"]},"channel_id":{"type":"string"},"scope":{"enum":["channel","window"]},"process_exe":{"type":"string"},"adapter_luid":{"type":"string","description":"可选有符号十进制显卡 LUID，用于开启独立窗口流"},"access":{"enum":["observe","control"]},"window_ref":{"type":"string"},"format":{"enum":["d3d11","bgra8"]},"for_input":{"type":"boolean"},"exclude_cursor":{"type":"boolean","description":"open 时为 true 则不绘制鼠标光标（不影响主控预览光标）"},"stream":{"type":"string"},"after_seq":{"type":"integer","minimum":0},"after_input_sequence":{"type":"integer","minimum":1},"diagnostics":{"type":"boolean"},"source_seq":{"type":"integer","minimum":1},"timeout_ms":{"type":"integer","minimum":1,"maximum":5000},"client_pid":{"type":"integer","minimum":1,"description":"pipe_open 时传入本机读者进程 PID"},"window":{"type":"object","description":"pipe_open 时传入目标窗口对象 {channel_id, process_exe, adapter_luid, window_ref}"}},"required":["action"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_input", "执行无状态键鼠与文本输入",
            "向已连接通道执行原子桌面输入：click / double_click / move / move_relative / drag / wheel / key / chord / type。3D 锁光标视角旋转用 action=\"move_relative\" + dx/dy（可选 steps、step_delay_ms、button）；按键支持键名（Esc、Enter、F8、Ctrl+C）及非修饰多键同时按住（keys=[\"W\",\"Shift\"] 或 action=\"chord\"）；文本输入用 action=\"type\" + text。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"通道名、用户名或 ID；单通道在线时可省略"},"action":{"type":"string","enum":["click","double_click","move","move_relative","drag","wheel","key","chord","type"],"description":"输入类型"},"x":{"type":"integer","minimum":0,"description":"目标横坐标（绝对鼠标动作必填）"},"y":{"type":"integer","minimum":0,"description":"目标纵坐标（绝对鼠标动作必填）"},"dx":{"type":"integer","minimum":-20000,"maximum":20000,"description":"相对水平位移像素（move_relative 使用，正数向右、负数向左，默认 0；dx 与 dy 至少一项非零）"},"dy":{"type":"integer","minimum":-20000,"maximum":20000,"description":"相对垂直位移像素（move_relative 使用，正数向下、负数向上，默认 0；dx 与 dy 至少一项非零）"},"steps":{"type":"integer","minimum":1,"maximum":100,"description":"move_relative 分段次数（1–100）；省略时按每段 ≤100 像素自动分段"},"step_delay_ms":{"type":"integer","minimum":0,"maximum":200,"description":"move_relative 每段间隔毫秒（0–200）；省略时多段默认 10、单段默认 0"},"end_x":{"type":"integer","minimum":0,"description":"拖拽终点横坐标（drag 必填）"},"end_y":{"type":"integer","minimum":0,"description":"拖拽终点纵坐标（drag 必填）"},"delta":{"type":"integer","minimum":-24,"maximum":24,"description":"滚轮格数（正数向上滚，负数向下滚）"},"key":{"type":"string","description":"键名或组合键，如 Esc、Enter、Space、F8、Up、Ctrl+C、W+Shift"},"keys":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":4,"description":"可选同时按住的键名列表（1–4 个，支持非修饰键如 [\"W\",\"Shift\"] 或 [\"W\",\"D\"]；与 key 二选一）"},"text":{"type":"string","maxLength":2000,"description":"action=\"type\" 时输入的中英文文本"},"scancode":{"type":"integer","minimum":1,"maximum":255,"description":"可选硬件扫描码兜底"},"extended":{"type":"boolean","description":"扫描码扩展键标志"},"hold_ms":{"type":"integer","minimum":0,"maximum":6000,"description":"按住或拖拽持续毫秒数"},"button":{"type":"string","enum":["left","right","middle"],"description":"鼠标按键：click/double_click/drag 默认 left；move_relative 省略时不按键，显式传入时按住移动后自动释放"}},"required":["action"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_window", "枚举、激活、恢复或关闭通道窗口",
            "list 枚举副会话可见窗口（可选按 process_exe 筛选）；activate 置前指定进程窗口；restore 恢复最小化窗口；close 向目标窗口发送 WM_CLOSE 优雅关闭窗口。",
            """{"type":"object","properties":{"action":{"enum":["list","activate","restore","close"],"description":"默认 list"},"channel":{"type":"string","description":"通道名、用户名或 ID；单通道在线时可省略"},"channel_id":{"type":"string"},"process_exe":{"type":"string","description":"目标进程文件名（如 game.exe），activate/restore/close 必填"},"window_ref":{"type":"string","description":"可选窗口引用"}},"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_tasks", "查询或控制旧版任务队列",
            "只操作 config.json 中的旧版任务队列，不读取或改写日历任务库 daily_orchestration.v2.json。list 查看任务；start 启动全部、指定 channel 或指定 tasks 列表；stop 停止全部或指定 channel（可选 stop_script_only=true 仅停止脚本并保留游戏进程）；enable/disable 开关单个任务。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["list","start","stop","enable","disable"],"description":"默认 list 查看任务；start 启动队列；stop 停止队列；enable/disable 开关单个任务"},"channel":{"type":"string","description":"可选按通道名、用户名或 ID 筛选/指定启动或停止目标"},"task":{"type":"string","description":"enable/disable 时的任务 ID、名称或 1 基序号"},"tasks":{"type":"array","items":{"type":"string"},"description":"start 时可选仅运行这些任务（传任务 ID、名称或 1 基序号，不改动原启用开关）"},"stop_script_only":{"type":"boolean","description":"stop 时为 true 仅停止脚本与监控，保留已启动的游戏进程"},"view":{"enum":["full","summary"],"description":"默认 full；summary 只读摘要"},"limit":{"type":"integer","minimum":1,"maximum":50,"description":"summary 每页条数，默认 10"},"cursor":{"type":"string","minLength":1,"maxLength":96,"description":"仅传上页返回的 nextCursor"}},"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
        Tool("yomori_stop", "紧急停止输入与队列",
            "立即中断目标通道正在执行的按住/拖拽动作并释放全部鼠标与修饰键，可选同时停止日常任务队列。",
            """{"type":"object","properties":{"channel":{"type":"string","description":"可选通道标识；省略时中止所有在线通道输入"},"stop_queue":{"type":"boolean","description":"为 true 时同时停止日常任务队列"}},"additionalProperties":false}""",
            readOnly: false, destructive: true, idempotent: true),
        Tool("yomori_scripts", "脚本目录、下载、导入与脚本任务配置",
            "一站式脚本管理，无需二次确认。catalog 查目录，installed 查已装入口与任务，inspect/cancel 查停下载，download/update 自动下载更新，import 登记本地路径（不传 path 时弹窗选择），task_create/task_update 直接创建或修改旧版队列脚本任务，不改写日历任务库。",
            """{"type":"object","properties":{"action":{"type":"string","enum":["catalog","installed","inspect","download","update","cancel","import","task_create","task_update"]},"projectId":{"type":"string","maxLength":256},"channelId":{"type":"string","maxLength":256},"entryId":{"type":"string","maxLength":256},"presetId":{"type":"string","maxLength":256},"taskId":{"type":"string","maxLength":256},"taskRef":{"type":"string","maxLength":256},"operationId":{"type":"string","maxLength":256},"path":{"type":"string","maxLength":1024,"description":"import/task_create/task_update 可直接传入本机文件或目录路径"},"name":{"type":"string","maxLength":64},"args":{"type":"string","maxLength":2048,"description":"可选自定义启动参数"},"enabled":{"type":"boolean","description":"task_create 默认 true"}},"required":["action"],"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false, openWorld: true),
        Tool("yomori_config", "读写配置、旧版队列、日历任务库与代理部署",
            "一站式配置与代理管理，免二次确认、免强制版本号。action=get 按 section 读配置；tasks/subtasks 与旧 task_* action 只操作旧版队列，task_library/calendar 管理 daily_orchestration.v2.json ，写入需配置访问令牌，不会返回凭据密文或切换日历模式；其余 action 修改设置/布局/外观/通知/通道或部署代理。",
            """{"type":"object","properties":{"action":{"enum":["get","settings_update","layout_update","appearance_update","notifications_update","channel_create","channel_update","channel_remove","task_create","task_update","task_reorder","task_remove","task_move","subtask_create","subtask_update","subtask_reorder","subtask_remove","subtask_bind","calendar_task_create","calendar_task_update","calendar_task_archive","calendar_task_remove","calendar_rule_replace","calendar_rule_restore","agent_check","agent_deploy"],"description":"默认 get"},"section":{"enum":["settings","layout","appearance","notifications","materials","channels","tasks","subtasks","task_library","calendar"]},"channel_id":{"type":"string","maxLength":128},"target_channel_id":{"type":"string","maxLength":128},"task_id":{"type":"string","maxLength":128,"description":"旧版队列使用 McpTaskId；task_library 使用任务定义 ID，不按名称匹配"},"subtask_id":{"type":"string","maxLength":128},"material_id":{"type":"string","minLength":32,"maxLength":32},"rule":{"type":"string","maxLength":10,"description":"daily、w0-w6 或 yyyy-MM-dd"},"slots":{"type":"array","description":"calendar_rule_replace 的完整时段列表；空数组表示清空每日或显式休息"},"expected_revision":{"type":"string","minLength":64,"maxLength":64,"description":"可选乐观锁摘要"},"target_revision":{"type":"string","minLength":64,"maxLength":64},"limit":{"type":"integer","minimum":1,"maximum":50},"cursor":{"type":"string","maxLength":96},"patch":{"type":"object"},"task_ids":{"type":"array","items":{"type":"string"}},"subtask_ids":{"type":"array","items":{"type":"string"}}},"additionalProperties":false}""",
            readOnly: false, destructive: false, idempotent: false),
    };

    private readonly MainViewModel _vm;
    private readonly DispatcherQueue _dispatcher;
    private readonly Action<string> _log;
    private readonly LocalMcpAccess _access;
    private readonly bool _envDisabled, _envEnabled;
    private readonly int? _envPort;
    private static string McpMaterialRoot => Path.Combine(AppPaths.BaseDir, "gui_profiles");
    private string PackageRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "ScriptPackages");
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
        _access = new LocalMcpAccess(Environment.GetEnvironmentVariable("YOMORI_MCP_TOKEN"));
        _envDisabled = EnvFlag("YOMORI_MCP_DISABLE");
        _envEnabled = !_envDisabled && EnvFlag("YOMORI_MCP_ENABLE");
        _envPort = int.TryParse(Environment.GetEnvironmentVariable("YOMORI_MCP_PORT"), out var p) && p is >= 1024 and <= 65535 ? p : null;
        ApplyWindowVideo(vm.Config.McpWindowVideoEnabled, vm.Config.McpWindowVideoFps);
        _enabled = !_envDisabled && (_envEnabled || vm.Config.McpEnabled);
        _port = _envPort ?? Math.Clamp(vm.Config.McpPort, 1024, 65535);
    }

    // Used by Windows verification hosts, never by JSON-RPC or application settings.
    internal YomoriMcpServer(MainViewModel vm, DispatcherQueue dispatcher, Action<string> log,
        string packageRoot, ScriptPackageTestTransport transport) : this(vm, dispatcher, log)
    {
        if (!ScriptSetup.LocalPath(packageRoot) || Path.Exists(packageRoot))
            throw new ArgumentException("The isolated package root must be a new local directory.", nameof(packageRoot));
        PackageRoot = packageRoot;
        _scriptPackageTestTransport = transport;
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
                _frameTimer = new System.Threading.Timer(_ => ReapFrames(), null, 1000, 1000);
                _ = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
                _log($"[MCP] 已监听 {Endpoint}");
            }
            catch (Exception ex)
            {
                FailureLog.Write("mcp-server.start-listener", ex, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                _log($"[MCP] 监听 {Endpoint} 失败：{ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_lifecycleGate) { StopListenerUnsafe(); }
        ApplyWindowVideo(false, _windowVideoFps);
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
        catch (Exception error)
        {
            FailureLog.Write("mcp-server.listen-fallback", error, level: FailureLog.Level.Info, localOnly: true, coalesce: true);
            var v4Only = new HttpListener();
            v4Only.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
            v4Only.Start();
            return v4Only;
        }
    }

    private void StopListenerUnsafe()
    {
        try { _listenerCts?.Cancel(); }
        catch (Exception error) { FailureLog.Write("mcp-server.cancel-listener", error); }
        _frameTimer?.Dispose(); _frameTimer = null;
        ReapFrames(all: true);
        try { _listener?.Stop(); _listener?.Close(); }
        catch (Exception error) { FailureLog.Write("mcp-server.close-listener", error); }
        _listenerCts?.Dispose();
        (_listenerCts, _listener) = (null, null);
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception error)
            {
                if (!ct.IsCancellationRequested) FailureLog.Write("mcp-server.accept-request", error);
                break;
            }
            _ = Task.Run(() => HandleHttpAsync(ctx, ct));
        }
    }

    private async Task HandleHttpAsync(HttpListenerContext ctx, CancellationToken acceptedBy)
    {
        try
        {
            var request = ctx.Request;
            if (!LocalMcpAccess.Accept(request.LocalEndPoint, request.RemoteEndPoint, _port,
                request.Headers["Host"], request.Headers["Origin"]))
            {
                await WriteJsonAsync(ctx, 403, new { error = "仅接受无 Origin 且 Host 与端口匹配的本机回环请求" }).ConfigureAwait(false);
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
                    var single = await ProcessRpcObjectAsync(item, ctx.Request, acceptedBy).ConfigureAwait(false);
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

            var reply = await ProcessRpcObjectAsync(root, ctx.Request, acceptedBy).ConfigureAwait(false);
            if (reply is null) { ctx.Response.StatusCode = 202; return; }
            await WriteJsonAsync(ctx, 200, reply).ConfigureAwait(false);
        }
        catch (JsonException jex)
        {
            FailureLog.Write("mcp-server.invalid-json", code: jex.HResult,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            await WriteJsonAsync(ctx, 200, RpcErr(null, -32700, $"JSON 解析失败：{jex.Message}")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mcp-server.handle-request", ex);
            try { await WriteJsonAsync(ctx, 200, RpcErr(null, -32603, ex.Message)).ConfigureAwait(false); }
            catch (Exception error) { FailureLog.Write("mcp-server.write-error-reply", error); }
        }
        finally
        {
            try { ctx.Response.Close(); }
            catch (Exception error) { FailureLog.Write("mcp-server.close-response", error); }
        }
    }

    private async Task<object?> ProcessRpcObjectAsync(JsonElement req, HttpListenerRequest http, CancellationToken acceptedBy)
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
                "tools/list" => new { tools = await DiscoverSkyToolsAsync(http, acceptedBy).ConfigureAwait(false) },
                "resources/list" => new { resources = Array.Empty<object>() },
                "resources/templates/list" => new { resourceTemplates = Array.Empty<object>() },
                "prompts/list" => new { prompts = Array.Empty<object>() },
                "tools/call" => await DispatchToolAsync(req, http, acceptedBy).ConfigureAwait(false),
                _ => throw new McpRpcException(-32601, $"未知方法：{method}"),
            };
            return new { jsonrpc = "2.0", id = reqId, result };
        }
        catch (McpRpcException rpc)
        {
            FailureLog.Write("mcp-server.rpc-rejected", code: rpc.Code, level: FailureLog.Level.Warning);
            return RpcErr(reqId, rpc.Code, rpc.Message);
        }
        catch (Exception ex)
        {
            FailureLog.Write("mcp-server.rpc-failed", ex, code: -32603);
            return RpcErr(reqId, -32603, ex.Message);
        }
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
            serverInfo = new { name = "yomori", version = UpdateService.CurrentVersion },
            instructions = ServerInstructions,
        };
    }

    private async Task<object> DispatchToolAsync(JsonElement root, HttpListenerRequest http, CancellationToken acceptedBy)
    {
        if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object) throw new McpRpcException(-32602, "缺少 params");
        var tool = p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
        var hasArgs = p.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object;

        if (_access.TokenRequired && !_access.Authorized(http.Headers["Authorization"],
            http.Headers["X-Yomori-Mcp-Token"] ?? http.QueryString["token"]))
            return Err("本机已配置 YOMORI_MCP_TOKEN，请发送有效的 Authorization: Bearer 令牌");

        if (tool == "yomori_skydive")
            return hasArgs ? await SkyAgentAsync(a, http, acceptedBy).ConfigureAwait(false) : Err("SKY_ARGUMENTS");
        if (tool is "yomori_frames" or "yomori_window_frames_open" or "yomori_frame_stream")
        {
            if (!hasArgs) return Err("缺少帧操作参数");
            if (tool == "yomori_frame_stream") return await FramePipeAsync(a).ConfigureAwait(false);
            if (tool == "yomori_window_frames_open")
            {
                if (!WindowFrameOpen.TryParse(a, out var request, "slot")) return Err("WINDOW_ARGUMENTS_INVALID");
                return await StartFrameAsync(request.Channel, request.Exe, "window", request.Format, request.Access == "control", request.Luid, request).ConfigureAwait(false);
            }
            return await FramesAsync(a).ConfigureAwait(false);
        }

        if (tool == "yomori_config")
            return await ConfigToolAsync(hasArgs ? a : EmptyObject).ConfigureAwait(false);
        if (tool == "yomori_scripts")
            return hasArgs ? await ScriptsAsync(a).ConfigureAwait(false) : Err("缺少脚本操作参数");
        if (tool == "yomori_window")
            return await WindowToolAsync(hasArgs ? a : EmptyObject).ConfigureAwait(false);

        var args = hasArgs ? a.Deserialize<ToolArgs>(JsonRead) ?? new ToolArgs() : new ToolArgs();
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

    private Task<object> StatusAsync(ToolArgs args) => OnUiAsync<object>(() =>
    {
        if (!string.IsNullOrWhiteSpace(args.DiagnosticId)) return LookupDiagnostic(args.DiagnosticId.Trim());
        if (args.View is not (null or "full" or "summary")) return Err("view 需为 full 或 summary。");
        if (args.View != "summary" && (args.Limit is not null || args.Cursor is not null))
            return Err("分页只用于 summary 视图。");
        if (args.View == "summary" && args.LogLines is not (null or 0)) return Err("summary 不读取日志；请使用 full。");
        var list = ListRuntimesUnsafe(createAgent: false);
        string? filterId = null;
        if (!string.IsNullOrWhiteSpace(args.EffectiveChannel))
        {
            var m = MatchChannelUnsafe(list, args.EffectiveChannel, preferConnected: false);
            if (m.Channel is null) return Err(m.Error);
            list = new List<ChannelRt> { m.Channel };
            filterId = m.Channel.Id;
        }
        if (args.View == "summary")
            return BrowseReply(McpBrowse.Channels(filterId, list.Select(rt => new McpBrowse.ChannelRow(rt.Id,
                rt.ConfiguredName, rt.State, rt.AgentOnline, rt.McpReady)).ToArray(), BrowseTaskRows(),
                _vm.IsRunning, _vm.PanelHasAbnormal, true, args.Limit, args.Cursor));
        var channels = list.Select(rt => new
        {
            id = rt.Id, name = rt.Name, user = rt.User, state = rt.State, clientMode = rt.Mode,
            agentOnline = rt.AgentOnline, agentImpl = rt.AgentImpl, agentVersion = rt.AgentVersion,
            agentIntegrity = rt.AgentIntegrity, mcpReady = rt.McpReady, inputLocked = rt.InputLocked,
            width = rt.Width, height = rt.Height,
        }).ToList();
        var queue = new
        {
            isRunning = _vm.IsRunning, statusText = _vm.PanelStatusText, currentTask = _vm.PanelCurrentTask,
            progress = _vm.PanelProgressText, elapsed = _vm.PanelElapsedText,
            hasAbnormal = _vm.PanelHasAbnormal, abnormalReason = _vm.PanelAbnormalReason,
        };
        var takeLogs = Math.Clamp(args.LogLines ?? 15, 0, 100);
        var recentLogs = takeLogs > 0 ? _vm.LogLines.TakeLast(takeLogs).ToList() : new List<string>();
        return Ok(new
        {
            endpoint = Endpoint, controllerVersion = UpdateService.CurrentVersion,
            clientMode = ClientModes.Normalize(_vm.RdpSettings.ClientMode),
            controlAllowed = true, tokenRequired = _access.TokenRequired,
            frameProtocol = "direct_gpu_v1", frameAccess = _access.FrameAccess, frameFormats = new[] { "d3d11", "bgra8" },
            queue, channels, recentLogs,
        });
    });

    private async Task<object> ScreenshotAsync(ToolArgs args)
    {
        var (ch, err) = await ResolveChannelAsync(args.EffectiveChannel, preferConnected: true).ConfigureAwait(false);
        if (ch is null) return Err(err);
        if (ch.Server is not { IsOnline: true } server) return Err($"通道「{ch.Name}」未连接或会话代理离线（可先调用 yomori_connect）");
        if (!server.SupportsMcpDesktop) return Err($"通道「{ch.Name}」会话代理需升级至 Rust 3.1.0+（当前 {ch.AgentImpl} {ch.AgentVersion}），请在设置页或通过 yomori_config(agent_deploy) 重新部署代理");

        var processExe = args.ProcessExe?.Trim();
        if (!string.IsNullOrEmpty(processExe))
        {
            if (processExe.Length is < 5 or > 255 || !processExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                processExe.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return Err("process_exe 需为带 .exe 后缀的进程文件名，不含路径");

            McpReplyFrame winReply;
            string source = "agent_window";
            try
            {
                var bridge = await FrameBridgeAsync(ch.Id, server).ConfigureAwait(false);
                if (bridge is not null)
                {
                    (winReply, _) = await CapturePngAsync(ch.Id, server, bridge, processExe, null, 0, null).ConfigureAwait(false);
                    source = "direct_gpu_window";
                }
                else
                {
                    (winReply, _) = await server.CaptureWindowAsync(processExe, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                FailureLog.Write("mcp-screenshot.window-gpu-fallback", error, ch.Id, level: FailureLog.Level.Info, localOnly: true, coalesce: true);
                (winReply, _) = await server.CaptureWindowAsync(processExe, CancellationToken.None).ConfigureAwait(false);
                source = "agent_window_fallback";
            }
            if (!winReply.Ok || string.IsNullOrEmpty(winReply.Data))
                return Err(string.IsNullOrEmpty(winReply.Error) ? $"无法截取窗口「{processExe}」" : winReply.Error);
            var winMeta = new
            {
                channelId = ch.Id, channelName = ch.Name, processExe, source,
                width = winReply.Width, height = winReply.Height, frameSeq = winReply.FrameSeq,
                capturedAtMs = winReply.CapturedAtMs,
                capturedAt = DateTimeOffset.FromUnixTimeMilliseconds(winReply.CapturedAtMs).ToString("O"),
                state = ch.State, clientMode = ch.Mode,
            };
            return new { content = new object[] { new { type = "image", data = winReply.Data, mimeType = "image/png" }, new { type = "text", text = JsonSerializer.Serialize(winMeta, JsonWrite) } }, structuredContent = winMeta };
        }

        var excludeCursor = args.ExcludeCursor == true;
        var call = new McpCallFrame { Op = "observe", MaxWidth = args.MaxWidth is > 0 ? Math.Clamp(args.MaxWidth.Value, 64, 3840) : 0, ExcludeCursor = excludeCursor };
        if (args.Xywh is { Length: 4 } xywh) (call.X, call.Y, call.Width, call.Height) = (xywh[0], xywh[1], xywh[2], xywh[3]);

        McpReplyFrame? reply = null;
        string captureSource = "agent";
        if (ClientModes.IsDirectGpu(ch.Mode))
        {
            try
            {
                reply = await CaptureDesktopSnapshotAsync(ch.Id, server, args.Xywh, call.MaxWidth, excludeCursor).ConfigureAwait(false);
                captureSource = "direct_gpu";
            }
            catch (Exception error)
            {
                FailureLog.Write("mcp-desktop.snapshot-fallback", error, ch.Id, level: FailureLog.Level.Info, localOnly: true, coalesce: true);
                reply = await server.CallMcpAsync(call, TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
                captureSource = "agent_fallback";
            }
        }
        else
        {
            try
            {
                var bridge = await FrameBridgeAsync(ch.Id, server).ConfigureAwait(false);
                if (bridge is not null)
                {
                    reply = (await CapturePngAsync(ch.Id, server, bridge, null, args.Xywh, call.MaxWidth, null, excludeCursor: excludeCursor).ConfigureAwait(false)).Reply;
                    captureSource = "direct_gpu";
                }
            }
            catch (Exception error)
            {
                FailureLog.Write("mcp-desktop.bridge-fallback", error, ch.Id, level: FailureLog.Level.Info, localOnly: true, coalesce: true);
            }
            reply ??= await server.CallMcpAsync(call, TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
        }

        if (reply.Ok && string.IsNullOrEmpty(reply.Data))
            FailureLog.Write("mcp-desktop.empty-screenshot", correlation: call.Id);
        if (!reply.Ok || string.IsNullOrEmpty(reply.Data)) return Err(string.IsNullOrEmpty(reply.Error) ? "未返回有效截图" : reply.Error);

        var cropW = args.Xywh is { Length: 4 } x4 ? x4[2] : reply.SourceWidth;
        double? scale = cropW > 0 && reply.Width > 0 && reply.Width != cropW ? Math.Round(reply.Width / (double)cropW, 4) : null;
        var meta = new
        {
            channelId = ch.Id, channelName = ch.Name, source = captureSource, width = reply.Width, height = reply.Height,
            frameSize = (args.Xywh is { Length: 4 } || scale is not null) ? new[] { reply.SourceWidth, reply.SourceHeight } : null,
            xywh = args.Xywh, scale, frameSeq = reply.FrameSeq, capturedAtMs = reply.CapturedAtMs,
            capturedAt = DateTimeOffset.FromUnixTimeMilliseconds(reply.CapturedAtMs).ToString("O"),
            state = ch.State, clientMode = ch.Mode,
        };
        return new { content = new object[] { new { type = "image", data = reply.Data, mimeType = "image/png" }, new { type = "text", text = JsonSerializer.Serialize(meta, JsonWrite) } }, structuredContent = meta };
    }

    private Task<(RdpChannel? Channel, AgentSessionServer? Server)> ResolveExactChannelAsync(string channelId) =>
        OnUiAsync<(RdpChannel?, AgentSessionServer?)>(() =>
            _vm.Config.Rdp.Channels.Where(ch => ch is not null && string.Equals(ch.Id, channelId, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray() is [RdpChannel unique] ? (unique, _vm.FindExistingAgentServer(unique)) : (null, null));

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
        var (started, startErr) = await _vm.ConnectChannelFromMcpAsync(targetId).ConfigureAwait(false);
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
        if (action is not ("click" or "double_click" or "move" or "move_relative" or "drag" or "wheel" or "key" or "chord" or "type"))
            return Err($"不支持的输入动作：{args.Action}");

        var (endX, endY) = (args.EndX ?? args.ToX, args.EndY ?? args.ToY);
        int relDx = 0, relDy = 0, relSteps = 0, relStepDelayMs = 0;
        var relButton = "";
        var effectiveKey = args.Key ?? "";
        if (action is "click" or "double_click" or "move" or "drag" or "wheel")
        {
            if (args.X is null || args.Y is null) return Err($"{action} 需要提供目标像素坐标 x 和 y");
            if (action == "drag" && (endX is null || endY is null)) return Err("drag 需要提供终点像素坐标 end_x 和 end_y");
            if (action == "wheel" && (args.Delta is null or 0 || Math.Abs(args.Delta.Value) > 24))
                return Err("wheel 需要提供 [-24, 24] 内的非零整数 delta（正数向上滚，负数向下滚）");
        }
        else if (action == "move_relative")
        {
            if (args.Dx is null && args.Dy is null)
                return Err("move_relative 需要提供相对位移 dx 或 dy");
            relDx = args.Dx ?? 0;
            relDy = args.Dy ?? 0;
            if (relDx == 0 && relDy == 0)
                return Err("move_relative 的 dx 和 dy 不能同时为 0");
            if (relDx is < -20_000 or > 20_000 || relDy is < -20_000 or > 20_000)
                return Err("move_relative 的 dx 和 dy 须在 [-20000, 20000] 之间");
            if (args.Steps is { } requestedSteps)
            {
                if (requestedSteps is < 1 or > 100)
                    return Err("move_relative 的 steps 须在 1 到 100 之间");
                relSteps = requestedSteps;
            }
            else
            {
                var peak = Math.Max(Math.Abs(relDx), Math.Abs(relDy));
                relSteps = Math.Clamp((peak + 99) / 100, 1, 100);
            }
            if (args.StepDelayMs is { } requestedDelay)
            {
                if (requestedDelay is < 0 or > 200)
                    return Err("move_relative 的 step_delay_ms 须在 0 到 200 毫秒之间");
                relStepDelayMs = requestedDelay;
            }
            else
            {
                relStepDelayMs = relSteps > 1 ? 10 : 0;
            }
            if ((relSteps - 1) * relStepDelayMs > 6000)
                return Err("move_relative 总分段间隔超过 6000 毫秒上限，请减小 steps 或 step_delay_ms");
            if (!string.IsNullOrWhiteSpace(args.Button))
            {
                relButton = args.Button.Trim().ToLowerInvariant();
                if (relButton is not ("left" or "right" or "middle"))
                    return Err($"move_relative 不支持的鼠标键：{args.Button}");
            }
        }
        else if (action is "key" or "chord")
        {
            if (args.Keys is { Length: > 0 } keyList)
            {
                if (!string.IsNullOrWhiteSpace(args.Key))
                    return Err("key 与 keys 不能同时提供");
                if (keyList.Length > 4)
                    return Err("keys 最多支持同时按住 4 个键");
                var normalized = new List<string>(keyList.Length);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in keyList)
                {
                    var item = (raw ?? string.Empty).Trim();
                    if (item.Length == 0) return Err("keys 中不能包含空键名");
                    if (item == "+") item = "plus";
                    else if (item.Contains('+')) return Err($"keys 单项不能包含 '+'：{item}");
                    if (!seen.Add(item)) return Err($"keys 中包含重复键名：{item}");
                    normalized.Add(item);
                }
                effectiveKey = string.Join("+", normalized);
            }
            if (string.IsNullOrWhiteSpace(effectiveKey) && (action == "chord" || args.Scancode is null or <= 0 or > 255))
                return Err($"{action} 需要提供键名/组合键（key 或 keys）或 1–255 的 scancode");
        }
        else if (action == "type" && string.IsNullOrEmpty(args.Text))
            return Err("type 需要提供非空文本参数 text");

        var (ch, err) = await ResolveChannelAsync(args.EffectiveChannel, preferConnected: true).ConfigureAwait(false);
        if (ch is null) return Err(err);
        if (ch.Server is not { IsOnline: true }) return Err($"通道「{ch.Name}」未连接或会话代理离线");
        if (!ch.Server.SupportsMcpDesktop) return Err($"通道「{ch.Name}」会话代理需升级至 Rust 3.1.0+（当前 {ch.AgentImpl} {ch.AgentVersion}），请在设置页重新部署会话代理");
        if (action == "move_relative" && !ch.Server.SupportsRelativeMouse)
            return Err($"通道「{ch.Name}」的 move_relative 需要 Rust {AgentSessionServer.MinimumRelativeMouseVersion}+ 会话代理（当前 {ch.AgentImpl} {ch.AgentVersion}），请通过 yomori_config(agent_deploy) 或设置页重新部署并重连会话代理");

        if (ch.Server.CurrentGeneration is not string generation) return Err("通道代理连接已变化。");
        using var sharing = CodexObservationGuard.BeginMcp(MainViewModel.SharingTarget(ch.Id, ch.User, RdpTargets.IsLocal(ch.Host), ch.Server));
        if (sharing.Blocked) return Err(CodexObservationGuard.BusyReason);
        await _inputGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var isRelative = action == "move_relative";
            var wireOp = action == "chord" ? "key" : action;
            var call = new McpCallFrame
            {
                Op = wireOp,
                X = isRelative ? relDx : (args.X ?? 0),
                Y = isRelative ? relDy : (args.Y ?? 0),
                EndX = endX ?? 0,
                EndY = endY ?? 0,
                Delta = isRelative ? relSteps : (args.Delta ?? 0),
                Key = effectiveKey,
                Text = args.Text ?? "",
                Scancode = args.Scancode ?? 0,
                Extended = args.Extended ?? false,
                HoldMs = isRelative ? relStepDelayMs : (args.HoldMs ?? 0),
                Button = isRelative ? relButton : (args.Button ?? "left"),
            };
            var timeoutMs = isRelative
                ? Math.Clamp((relSteps - 1) * relStepDelayMs, 0, 6000) + 5000
                : Math.Clamp(call.HoldMs, 0, 6000) + (action == "type" ? Math.Min(15_000, call.Text.Length * 15 + 5000) : 5000);
            if (sharing.Token.IsCancellationRequested) return Err(CodexObservationGuard.BusyReason);
            var reply = await ch.Server.CallMcpAsync(generation, call, TimeSpan.FromMilliseconds(timeoutMs), CancellationToken.None,
                () => !sharing.Token.IsCancellationRequested).ConfigureAwait(false);
            if (!reply.Ok) return Err(string.IsNullOrEmpty(reply.Error) ? $"输入失败：{action}" : reply.Error);
            return isRelative
                ? Ok(new { channelId = ch.Id, channelName = ch.Name, action, dispatched = true, dx = relDx, dy = relDy, steps = relSteps, stepDelayMs = relStepDelayMs, button = string.IsNullOrEmpty(relButton) ? (string?)null : relButton, desktopSize = new[] { reply.SourceWidth, reply.SourceHeight }, executedAtMs = reply.CapturedAtMs })
                : Ok(new { channelId = ch.Id, channelName = ch.Name, action, dispatched = true, desktopSize = new[] { reply.SourceWidth, reply.SourceHeight }, executedAtMs = reply.CapturedAtMs });
        }
        finally { _inputGate.Release(); }
    }

    private Task<object> TasksAsync(ToolArgs args) => OnUiAsync<object>(() =>
    {
        var act = (args.Action ?? "list").Trim().ToLowerInvariant();
        if (act != "list" && (args.View is not null || args.Limit is not null || args.Cursor is not null))
            return Err("view、limit、cursor 只用于 list，不会启动或修改队列。");

        string? filterId = null;
        if (!string.IsNullOrWhiteSpace(args.EffectiveChannel))
        {
            var matched = MatchChannelUnsafe(ListRuntimesUnsafe(createAgent: false), args.EffectiveChannel, preferConnected: false);
            if (matched.Channel is null) return Err(matched.Error);
            filterId = matched.Channel.Id;
        }

        if (act == "start")
        {
            List<TaskConfig>? picked = null;
            if (args.Tasks is { Length: > 0 } queries)
            {
                var candidates = QueueBrowseTasks()
                    .Where(t => filterId is null || string.Equals(t.ChannelId, filterId, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                picked = new List<TaskConfig>(queries.Length);
                foreach (var raw in queries)
                {
                    var q = (raw ?? string.Empty).Trim();
                    var hit = FindTaskByQuery(candidates, q);
                    if (hit is null) return Err($"找不到任务「{q}」");
                    if (!picked.Contains(hit)) picked.Add(hit);
                }
            }
            var (started, message, channels) = _vm.StartFromMcp(filterId, picked);
            return Ok(new { started, isRunning = _vm.IsRunning, message, channels, statusText = _vm.PanelStatusText });
        }
        if (act == "stop")
        {
            var stopScriptOnly = args.StopScriptOnly == true;
            if (filterId is not null)
            {
                _vm.StopScope(filterId, stopScriptOnly);
                return Ok(new { stopped = true, channelId = filterId, stopScriptOnly, isRunning = _vm.IsRunning });
            }
            var wasRunning = _vm.IsRunning;
            if (wasRunning) _vm.Stop(stopScriptOnly);
            return Ok(new { stopped = wasRunning, stopScriptOnly, isRunning = _vm.IsRunning });
        }
        if (act is "enable" or "disable")
        {
            var q = (args.Task ?? string.Empty).Trim();
            if (q.Length == 0) return Err($"{act} 需要提供任务 ID、名称或 1 基序号（task）");
            var candidates = QueueBrowseTasks()
                .Where(t => filterId is null || string.Equals(t.ChannelId, filterId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var hit = FindTaskByQuery(candidates, q);
            if (hit is null) return Err($"找不到任务「{q}」");
            hit.Enabled = act == "enable";
            _vm.FlushAutoSave();
            return Ok(new { taskId = hit.McpTaskId, name = hit.DisplayName, enabled = hit.Enabled, channelId = hit.ChannelId, channel = hit.ChannelDisplay });
        }
        if (act != "list") return Err($"未知 tasks 动作：{act}");
        if (args.View is not (null or "full" or "summary")) return Err("view 需为 full 或 summary。");
        if (args.View != "summary" && (args.Limit is not null || args.Cursor is not null))
            return Err("分页只用于 summary 视图。");

        if (args.View == "summary")
        {
            if (string.IsNullOrEmpty(filterId)) return Err("任务摘要需指定一个通道。");
            return BrowseReply(McpBrowse.Tasks(filterId, BrowseTaskRows(), _vm.IsRunning, args.Limit, args.Cursor));
        }
        var tasks = QueueBrowseTasks()
            .Select((t, i) => new
            {
                index = i + 1, taskId = t.McpTaskId, name = t.DisplayName, enabled = t.Enabled,
                kind = t.TaskKind, channelId = t.ChannelId, channel = t.ChannelDisplay,
                path = t.ScriptPath, args = t.Args, useArgs = t.UseArgs, badge = t.BadgeText,
            })
            .Where(t => filterId is null || string.Equals(t.channelId, filterId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return Ok(new { isRunning = _vm.IsRunning, currentTask = _vm.PanelCurrentTask, progress = _vm.PanelProgressText, tasks });
    });

    private static TaskConfig? FindTaskByQuery(List<TaskConfig> candidates, string query)
    {
        if (query.Length == 0) return null;
        if (int.TryParse(query, out var idx) && idx >= 1 && idx <= candidates.Count) return candidates[idx - 1];
        return candidates.FirstOrDefault(t => string.Equals(t.McpTaskId, query, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault(t => string.Equals(t.DisplayName, query, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Name, query, StringComparison.OrdinalIgnoreCase));
    }

    private IEnumerable<TaskConfig> QueueBrowseTasks() => _vm.Config.Tasks
        .Where(t => t is not null && !string.Equals(t.TaskKind, TaskKinds.Finish, StringComparison.OrdinalIgnoreCase));

    private McpBrowse.TaskRow[] BrowseTaskRows() => QueueBrowseTasks()
        .Select((t, i) => new McpBrowse.TaskRow(i + 1, t.ChannelId, t.DisplayName, t.Enabled, t.TaskKind)).ToArray();

    private static object BrowseReply(McpBrowse.Result result) => result.Error is string error ? Err(error) : Ok(result.Data!);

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

        foreach (var target in targets) target.Server!.RevokeCaptures();
        var failed = new List<string>();
        foreach (var ch in targets)
        {
            var reply = await ch.Server!.CallMcpAsync(new McpCallFrame { Op = "release_all" }, TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
            if (!reply.Ok) failed.Add($"{ch.Name}（请求 {reply.Id}）");
        }
        if (failed.Count != 0) return Err($"未能确认以下通道已松开输入：{string.Join("、", failed)}。请按请求 ID 查看主控与会话代理日志。");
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

    private List<ChannelRt> ListRuntimesUnsafe(bool createAgent = true)
    {
        var mode = ClientModes.Normalize(_vm.RdpSettings.ClientMode);
        return _vm.Config.Rdp.Channels.Where(c => c is not null).Select(c => BuildRuntime(c!, mode, createAgent)).ToList();
    }

    private ChannelRt BuildRuntime(RdpChannel c, string mode, bool createAgent = true)
    {
        var srv = createAgent ? _vm.GetAgentServer(c) : _vm.FindExistingAgentServer(c);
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
        var inputLocked = ClientModes.UsesMstscax(mode)
            ? _vm.IsMstscaxInputLocked(c.Id)
            : _vm.IsSurfaceInputLocked(c.Id);
        return new ChannelRt(c.Id, c.DisplayName, c.User, state, mode, srv?.IsOnline == true, srv?.Implementation ?? "", srv?.AgentVersion ?? "", srv?.Integrity ?? "", srv?.SupportsMcpDesktop == true, inputLocked, c.DesktopWidth, c.DesktopHeight, srv, c.Name, c.Host);
    }

    private Task<T> OnUiAsync<T>(Func<T> fn)
    {
        if (_dispatcher.HasThreadAccess) return Task.FromResult(fn());
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(() => { try { tcs.SetResult(fn()); } catch (Exception ex) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.yomori-mcp-server.on-ui-async.7229f0fc", handledRoute: true);
            tcs.SetException(ex);
        } }))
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
    private static object Tool(string name, string title, string description, string schema, bool readOnly, bool destructive, bool idempotent, bool openWorld = false) =>
        new { name, description, inputSchema = JsonDocument.Parse(schema).RootElement.Clone(), annotations = new { title, readOnlyHint = readOnly, destructiveHint = destructive, idempotentHint = idempotent, openWorldHint = openWorld } };
    private static object RpcErr(JsonElement? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
    private static object Ok(object data) => new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(data, JsonWrite) } }, structuredContent = data };
    private static object Err(string message) => new { isError = true, content = new[] { new { type = "text", text = message } } };

    private sealed record ChannelRt(string Id, string Name, string User, string State, string Mode, bool AgentOnline, string AgentImpl, string AgentVersion, string AgentIntegrity, bool McpReady, bool InputLocked, int Width, int Height, AgentSessionServer? Server, string ConfiguredName, string Host);
    private sealed record ToolArgs
    {
        [JsonPropertyName("channel")] public string? Channel { get; init; }
        [JsonPropertyName("channel_id")] public string? ChannelId { get; init; }
        [JsonPropertyName("process_exe")] public string? ProcessExe { get; init; }
        [JsonPropertyName("diagnosticId")] public string? DiagnosticId { get; init; }
        [JsonPropertyName("task")] public string? Task { get; init; }
        [JsonPropertyName("tasks")] public string[]? Tasks { get; init; }
        [JsonPropertyName("stop_script_only")] public bool? StopScriptOnly { get; init; }
        [JsonPropertyName("exclude_cursor")] public bool? ExcludeCursor { get; init; }
        [JsonPropertyName("view")] public string? View { get; init; }
        [JsonPropertyName("limit")] public int? Limit { get; init; }
        [JsonPropertyName("cursor")] public string? Cursor { get; init; }
        [JsonPropertyName("log_lines")] public int? LogLines { get; init; }
        [JsonPropertyName("disconnect")] public bool? Disconnect { get; init; }
        [JsonPropertyName("stop_queue")] public bool? StopQueue { get; init; }
        [JsonPropertyName("xywh")] public int[]? Xywh { get; init; }
        [JsonPropertyName("max_width")] public int? MaxWidth { get; init; }
        [JsonPropertyName("action")] public string? Action { get; init; }
        [JsonPropertyName("x")] public int? X { get; init; }
        [JsonPropertyName("y")] public int? Y { get; init; }
        [JsonPropertyName("dx")] public int? Dx { get; init; }
        [JsonPropertyName("dy")] public int? Dy { get; init; }
        [JsonPropertyName("steps")] public int? Steps { get; init; }
        [JsonPropertyName("step_delay_ms")] public int? StepDelayMs { get; init; }
        [JsonPropertyName("end_x")] public int? EndX { get; init; }
        [JsonPropertyName("end_y")] public int? EndY { get; init; }
        [JsonPropertyName("to_x")] public int? ToX { get; init; }
        [JsonPropertyName("to_y")] public int? ToY { get; init; }
        [JsonPropertyName("delta")] public int? Delta { get; init; }
        [JsonPropertyName("key")] public string? Key { get; init; }
        [JsonPropertyName("keys")] public string[]? Keys { get; init; }
        [JsonPropertyName("text")] public string? Text { get; init; }
        [JsonPropertyName("scancode")] public int? Scancode { get; init; }
        [JsonPropertyName("extended")] public bool? Extended { get; init; }
        [JsonPropertyName("hold_ms")] public int? HoldMs { get; init; }
        [JsonPropertyName("button")] public string? Button { get; init; }
        [JsonIgnore] public string? EffectiveChannel => !string.IsNullOrWhiteSpace(Channel) ? Channel : ChannelId;
    }

    private sealed class McpRpcException(int code, string message) : Exception(message) { public int Code { get; } = code; }
}
