using System.Net;
using System.Text.Json;
using Yomori.Services;

namespace Yomori.Host;

// This is a separate, stateless public interface. Never deserialize a pipe Command here.
internal sealed class WorkspaceMcp : IAsyncDisposable
{
    internal sealed class Options(int port, LocalMcpAccess access, bool write)
    {
        internal WorkspaceMcp Start(HostState state) => new(port, access, write, state);
    }
    internal static Options? Configure(string[] args)
    {
        var token = Environment.GetEnvironmentVariable("YOMORI_WORKSPACE_MCP_TOKEN");
        Environment.SetEnvironmentVariable("YOMORI_WORKSPACE_MCP_TOKEN", null); // never inherited by workers
        bool write = args.Contains("--allow-mcp-write");
        if (!args.Contains("--allow-mcp"))
            return write ? throw new ArgumentException("MCP 未启用。") : null;
        if (token == null || token.Length is < 32 or > 256 || token.Any(c => c is < '!' or > '~') ||
            !int.TryParse(Environment.GetEnvironmentVariable("YOMORI_WORKSPACE_MCP_PORT"), out var port) || port is < 1024 or > 65535)
            throw new ArgumentException("请指定独立端口和令牌。");
        return new(port, new LocalMcpAccess(token), write);
    }
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cancel = new();
    private readonly Task[] _workers;
    private readonly HostState _state;
    private readonly LocalMcpAccess _access;
    private readonly int _port;
    private readonly bool _write;
    private const int MaxBytes = 512 * 1024;
    private WorkspaceMcp(int port, LocalMcpAccess access, bool write, HostState state)
    {
        (_port, _access, _write, _state) = (port, access, write, state);
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
        _listener.Start();
        state.ListeningMcpPort = port;
        _workers = Enumerable.Range(0, 4).Select(_ => ServeAsync()).ToArray();
    }
    internal void Stop()
    {
        if (_cancel.IsCancellationRequested) return;
        try { _cancel.Cancel(); }
        finally { _listener.Close(); }
    }
    public async ValueTask DisposeAsync()
    {
        Stop();

        await Task.WhenAll(_workers);
        _cancel.Dispose();
    }
    private async Task ServeAsync()
    {
        while (!_cancel.IsCancellationRequested)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var response = context.Response;
                using var abort = timeout.Token.Register(() => { try { response.Abort(); } catch (ObjectDisposedException) { } });
                var request = context.Request;
                if (request.RawUrl != "/mcp/" || !LocalMcpAccess.Accept(request.LocalEndPoint, request.RemoteEndPoint,
                    _port, request.Headers["Host"], request.Headers["Origin"])) { response.StatusCode = 403; continue; }
                if (_state.McpMode == "off" || !_access.Authorized(request.Headers["Authorization"])) { response.StatusCode = 401; continue; }
                if (request.HttpMethod != "POST") { response.StatusCode = 405; continue; }
                if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
                    { response.StatusCode = 415; continue; }
                if (request.ContentLength64 is < 1 or > MaxBytes) { response.StatusCode = 413; continue; }
                var bytes = new byte[(int)request.ContentLength64];
                await request.InputStream.ReadExactlyAsync(bytes.AsMemory(), timeout.Token);
                if (_state.McpMode == "off") { response.StatusCode = 401; continue; }
                object? result;
                try
                {
                    using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 24 });
                    var caller = request.Headers["X-Yomori-Skydive-Client"];
                    var sky = Guid.TryParseExact(caller, "N", out var key) && key.ToString("N") == caller ? key : Guid.Empty;
                    result = await RpcAsync(doc.RootElement, sky, timeout.Token);
                }
                catch (JsonException) { result = Error(null, -32700, "Parse error"); }
                if (result == null) { response.StatusCode = 202; continue; }
                var data = JsonSerializer.SerializeToUtf8Bytes(result);
                response.ContentType = "application/json; charset=utf-8";
                response.Headers["Cache-Control"] = "no-store";
                response.ContentLength64 = data.Length;
                await response.OutputStream.WriteAsync(data, timeout.Token);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or OperationCanceledException or IOException) { }
            catch (Exception ex) { Console.Error.WriteLine($"MCP rejected: {ex.GetType().Name}"); }
        }
    }
    private static object Error(object? id, int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
    private static bool Unique(JsonElement item) => item.ValueKind == JsonValueKind.Object &&
        item.EnumerateObject().Select(p => p.Name).Distinct().Count() == item.EnumerateObject().Count();
    // No arbitrary command forwarding. Only the selected tool determines its review scope.
    private static JsonElement ScopedArgs(string route, JsonElement args)
    {
        if (!args.TryGetProperty("action", out var a) || a.ValueKind != JsonValueKind.String ||
            args.TryGetProperty("scope", out _)) throw new ArgumentException();
        var verb = a.GetString();
        if (route == "yomori_frames")
        {
            if (verb is "pipe_open" or "pipe_status" or "pipe_close") return args;
            if (verb is "progress" or "result") return args;
            if (verb == "close" && args.EnumerateObject().Count() == 2 && args.TryGetProperty("review", out var review))
                return JsonSerializer.SerializeToElement(new { action = "stop", review });
            if (verb == "acquire" && args.EnumerateObject().Count() == 3 && args.TryGetProperty("review", out var id) &&
                args.TryGetProperty("step", out var step))
                return JsonSerializer.SerializeToElement(new { action = "acquire", review = id, step });
            if (verb != "open") throw new ArgumentException();
        }
        else if (verb != "start")
        {
            if (verb is "progress" or "stop" or "result" || (route == "yomori_input"
                ? verb is "execute" or "pause" or "resume" or "handoff" : verb == "poll")) return args;
            throw new ArgumentException();
        }
        var fields = args.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        fields["action"] = JsonSerializer.SerializeToElement("start");
        fields["scope"] = JsonSerializer.SerializeToElement(route switch
        {
            "yomori_window" => "foreground_metadata",
            "yomori_input" when fields.ContainsKey("x") => "foreground_click",
            "yomori_input" => fields.ContainsKey("keys") ? "foreground_sequence" : "foreground_navigation",
            "yomori_screenshot" or "yomori_frames" => "foreground_preview",
            _ => throw new ArgumentException()
        });
        return JsonSerializer.SerializeToElement(fields);
    }
    private async Task<object?> RpcAsync(JsonElement rpc, Guid sky, CancellationToken ct)
    {
        if (!Unique(rpc) || !rpc.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String || !version.ValueEquals("2.0") ||
            !rpc.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
            return Error(null, -32600, "Invalid Request");
        if (!rpc.TryGetProperty("id", out var id)) return null;
        if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return Error(null, -32600, "Invalid Request");
        id = id.Clone();
        object Ok(object result) => new { jsonrpc = "2.0", id, result };
        rpc.TryGetProperty("params", out var p);
        switch (method.GetString())
        {
            case "initialize":
                var v = Unique(p) && p.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.String ? pv.GetString() : null;
                return Ok(new { protocolVersion = v is "2025-03-26" or "2024-11-05" ? v : "2025-06-18",
                    capabilities = new { tools = new { listChanged = false } }, serverInfo = new { name = "Yomori.Host", version = "1.0" } });
            case "ping": return Ok(new { });
            case "tools/list": return Ok(new { tools = HostState.McpTools(_write && _state.McpMode == "write", sky != Guid.Empty && _state.SkyConfigured, _state.AllowInput) });
            case "tools/call":
                if (!Unique(p) || !p.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                    return Error(id, -32602, "Invalid tool");
                if (!p.TryGetProperty("arguments", out var args)) args = JsonSerializer.SerializeToElement(new { });
                if (!Unique(args)) return Error(id, -32602, "Invalid arguments");
                try
                {
                    var route = name.GetString()!;
                    var targets = route == "yomori_skydive";
                    if (route is "yomori_window" or "yomori_screenshot" or "yomori_input" or "yomori_frames")
                    {
                        args = ScopedArgs(route, args);
                        targets = true;
                    }
                    if (name.ValueEquals("yomori_stop") && args.TryGetProperty("review", out var review))
                    {
                        if (!_write || sky == Guid.Empty || args.EnumerateObject().Count() != 1) throw new ArgumentException();
                        args = JsonSerializer.SerializeToElement(new { action = "stop", review });
                        targets = true;
                    }
                    var (value, failed) = targets ? await _state.SkyTargetsAsync(sky, args, _write, ct, route, writeOnly: route is "yomori_stop" or "yomori_input")
                        : await _state.McpAsync(route, args, _write, ct, sky);
                    if (value is HostState.SkyImage image)
                        return Ok(new { content = new[] { new { type = "image", mimeType = "image/png", data = image.Png } }, isError = false });
                    var text = JsonSerializer.Serialize(value);
                    if (text.Length > MaxBytes) return Error(id, -32603, "Reduce page size");
                    return Ok(new { content = new[] { new { type = "text", text } }, isError = failed });
                }
                catch (ArgumentException) { return Error(id, -32602, "Invalid tool or arguments"); }
                catch (Exception) when (!ct.IsCancellationRequested) { return Error(id, -32603, "Check workspace and original request before retry"); }
            default: return Error(id, -32601, "Method not found");
        }
    }
}
