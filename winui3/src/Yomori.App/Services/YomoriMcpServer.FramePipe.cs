using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private readonly ConcurrentDictionary<string, LocalFramePipe> _pipes = new();
    private readonly FrameCloseReceipts _pipeReceipts = new();

    private async Task ServePipeAsync(LocalFramePipe pipe, string first, string second)
    {
        try
        {
            await pipe.RunAsync(first, second).ConfigureAwait(false);
            await pipe.Completion.ConfigureAwait(false);
            _pipeReceipts.DisposeAndRemember(pipe.Id, static () => { });
        }
        catch (Exception error) { FailureLog.Write("frame-pipe.serve", error, pipe.DiagnosticId); }
        finally { _pipes.TryRemove(pipe.Id, out _); }
    }

    private async Task<object> FramePipeAsync(JsonElement args)
    {
        var diagnosticId = Guid.NewGuid().ToString("N")[..12];
        object Reject(string operation, string message)
        {
            FailureLog.Write(operation, correlation: diagnosticId, level: FailureLog.Level.Warning);
            return Err($"{message}。诊断编号 {diagnosticId}");
        }

        if (args.ValueKind != JsonValueKind.Object) return Reject("frame-pipe.invalid-action", "管道参数错误");
        var keys = args.EnumerateObject().Select(p => p.Name).ToArray();
        if (keys.Distinct().Count() != keys.Length || !args.TryGetProperty("action", out var action) ||
            action.ValueKind != JsonValueKind.String) return Reject("frame-pipe.invalid-action", "管道参数错误");
        var operation = action.GetString();
        if (operation is "status" or "close")
        {
            if (keys.Length != 2 || !args.TryGetProperty("stream", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() is not { Length: 32 } stream) return Reject("frame-pipe.invalid-stream-reference", "缺少只读流编号");
            if (!_pipes.TryGetValue(stream, out var live))
                return _pipeReceipts.Confirms(operation, stream) ? Ok(new { stream, closed = true }) :
                    Reject("frame-pipe.unknown-stream", "只读管道不存在");
            if (operation == "status") return Ok(new { stream, connected = live.Connected, confirmed = live.Returned, dropped = live.Dropped, video = live.VideoStatus });
            try
            {
                live.Stop();
                await live.Completion.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                return Ok(new { stream, closed = true });
            }
            catch (TimeoutException error)
            {
                FailureLog.Write("frame-pipe.close-timeout", error, live.DiagnosticId, elapsedMs: 6000);
                return Err($"关闭只读管道超时，仍在等待资源释放。诊断编号 {live.DiagnosticId}");
            }
            catch (Exception error)
            {
                FailureLog.Write("frame-pipe.close", error, live.DiagnosticId);
                return Err($"无法确认只读管道释放。诊断编号 {live.DiagnosticId}");
            }
        }
        if (operation != "open" || keys.Length != 3 || !args.TryGetProperty("window", out var window) ||
            !WindowFrameOpen.TryParse(window, out var request) || !args.TryGetProperty("client_pid", out var client) ||
            client.ValueKind != JsonValueKind.Number || !client.TryGetInt32(out int pid) || pid <= 0)
            return Reject("frame-pipe.invalid-open-arguments", "仅接受独立只读窗口、明确硬件 LUID 和客户端 PID");
        long started, serverStarted;
        try
        {
            started = LocalFramePipe.VerifyPeer(pid, diagnosticId);
            serverStarted = LocalFramePipe.VerifyPeer(Environment.ProcessId, diagnosticId);
        }
        catch (Exception error)
        {
            FailureLog.Write("frame-pipe.open-verify-peer", error, diagnosticId, pid);
            return Err($"无法核验同用户、同会话的本机客户端。诊断编号 {diagnosticId}");
        }
        ReadOnlyFramePump? pump = null;
        LocalFramePipe? pipe = null;
        string first = string.Empty, second = string.Empty;
        var stage = "open-lifetime";
        bool serving = false;
        try
        {
            CancellationToken lifetime;
            lock (_lifecycleGate) lifetime = _listenerCts?.Token ?? throw new InvalidOperationException("MCP 已关闭");
            stage = "open-source";
            (pump, first, second) = await OpenBufferedWindowAsync(request, diagnosticId).ConfigureAwait(false);
            stage = "open-bind-source";
            var source = pump.Source;
            lifetime.ThrowIfCancellationRequested();
            stage = "open-create-pipe";
            pipe = new LocalFramePipe(pid, started, pump, lifetime, diagnosticId) { Origin = source };
            var secret = pipe.Secret;
            stage = "open-register-pipe";
            if (!_pipes.TryAdd(pipe.Id, pipe)) throw new InvalidOperationException();
            _ = ServePipeAsync(pipe, first, second);
            serving = true;
            return Ok(new { stream = pipe.Id, protocol = LocalFramePipe.Protocol, pipe = pipe.Name, secret,
                serverPid = Environment.ProcessId, serverStarted = serverStarted.ToString(CultureInfo.InvariantCulture),
                channelId = source.Channel, sessionGeneration = source.Generation, width = source.Width, height = source.Height,
                adapterLuid = source.AdapterLuid.ToString(CultureInfo.InvariantCulture), format = "d3d11", forInput = false });
        }
        catch (Exception error)
        {
            FailureLog.Write("frame-pipe." + stage, error, diagnosticId, pid);
            try
            {
                if (pipe == null)
                {
                    if (pump != null) await pump.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    pipe.Stop();
                    if (!serving)
                    {
                        await pipe.RunAsync(first, second).ConfigureAwait(false);
                        await pipe.Completion.ConfigureAwait(false);
                    }
                }
            }
            catch (Exception cleanup) { FailureLog.Write("frame-pipe.cleanup-open", cleanup, diagnosticId, pid); }
            lock (_groupGate)
                if (stage == "open-source" && _windowVideo != null)
                    return Err($"连续视频流未能打开。请检查窗口并更新代理后重连，或关闭连续视频流后重新开流。诊断编号 {diagnosticId}");
            return Err($"窗口流初始化失败，未切换来源。诊断编号 {diagnosticId}");
        }
    }
}
