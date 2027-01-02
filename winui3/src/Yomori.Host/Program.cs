using System.IO.Pipes;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Host;
using Yomori.Transport;

if (args is ["--task-log-model-worker", ..]) return WorkspaceLogs.RunModelWorker(args);
if (args is ["--graphics-worker", var nonce, var parent]) return GraphicsWorker.Run(nonce, parent);
if (args.Length < 2 || args[0] != "--workspace" || !Guid.TryParse(args[1], out var workspaceId) ||
    workspaceId == Guid.Empty || args.Skip(2).Any(a => a is not ("--allow-local" or "--tray" or "--allow-agent" or "--allow-desktop" or "--allow-graphics" or "--allow-mcp" or "--allow-mcp-write" or "--allow-input" or "--allow-shots" or "--allow-session-finish" or "--allow-auto-connect" or "--allow-agent-repair" or "--allow-replay" or "--allow-agent-replay")) || args.Skip(2).Distinct().Count() != args.Length - 2)
{
    Console.Error.WriteLine("Yomori.Host --workspace <GUID> [--allow-local [--allow-replay]] [--tray] [--allow-agent [--allow-agent-replay] [--allow-agent-repair] [--allow-shots] [--allow-session-finish]] [--allow-desktop] [--allow-graphics [--allow-input] [--allow-auto-connect]] [--allow-mcp [--allow-mcp-write]]");
    return 2;
}
try
{
    if (args.Contains("--allow-auto-connect") && (!args.Contains("--allow-agent") || !args.Contains("--allow-graphics"))) return 2;
    if (args.Contains("--allow-agent-replay") && (!args.Contains("--allow-agent") || args.Contains("--allow-mcp-write"))) return 2;
    if (args.Contains("--allow-replay") && (!args.Contains("--allow-local") || args.Contains("--allow-mcp-write"))) return 2;
    if (args.Contains("--allow-input") && !args.Contains("--allow-graphics")) return 2;
    if (args.Contains("--allow-session-finish") && !args.Contains("--allow-agent")) return 2;
    if (args.Contains("--allow-agent-repair") && !args.Contains("--allow-agent")) return 2;
    if (args.Contains("--allow-shots") && !args.Contains("--allow-agent")) return 2;
    var access = WorkspaceMcp.Configure(args);
    using var installation = new FileStream(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
    using var workspace = new Workspace(workspaceId) { AllowReplay = args.Contains("--allow-replay"), AllowAgentReplay = args.Contains("--allow-agent-replay") };
    using var agent = args.Contains("--allow-agent") ? new WorkspaceAgents(workspace, args.Contains("--allow-shots"), args.Contains("--allow-session-finish"), args.Contains("--allow-auto-connect"), args.Contains("--allow-agent-repair")) : null;
    using var state = new HostState(workspace, args.Contains("--allow-local"), TimeProvider.System, agent, args.Contains("--allow-desktop"), args.Contains("--allow-graphics"));
    var name = LocalPipe.Name(workspaceId, AppContext.BaseDirectory);
    using var closing = new CancellationTokenSource();
    state.AllowInput = args.Contains("--allow-input");
    state.McpMode = access == null ? "off" : args.Contains("--allow-mcp-write") ? "write" : "read";
    await using var mcp = access?.Start(state);
    if (mcp != null) state.StopMcp = mcp.Stop;
    using var tray = args.Contains("--tray") ? new WorkspaceTray(workspaceId, () =>
    {
        if (!state.TryExitWhenIdle()) return false;
        closing.Cancel();
        return true;
    }) : null;
    if (tray != null)
    {
        state.TrayInstalled = await tray.Ready;
        state.AttachNotifications(tray);
    }
    // The probe must still run if DispatchAsync holds the state gate. A completed tick
    // proves admission through that same gate without issuing an artificial command.
    long ticks = 0;
    var progress = new Yomori.Services.WorkspaceProgress(15000);
    using var watchdog = new Timer(_ =>
    {
        if (!Monitor.TryEnter(progress)) return;
        try { progress.Sample("host-gate", state.Epoch.ToString("N"), (ulong)Interlocked.Read(ref ticks)); }
        finally { Monitor.Exit(progress); }
    }, null, 0, 1000);
    await state.TickAsync(closing.Token);
    Interlocked.Increment(ref ticks);
    Console.WriteLine($"ready pid={Environment.ProcessId} workspace={workspaceId:N} epoch={state.Epoch:N}");
    var clock = TickAsync();
    try { await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => ListenAsync())); }
    finally { closing.Cancel(); await clock; }
    return 0;

    async Task TickAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(closing.Token))
            {
                await state.TickAsync(closing.Token);
                Interlocked.Increment(ref ticks);
                if (state.AutoExitReady) { closing.Cancel(); break; }
            }
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
    }

    async Task ListenAsync()
    {
        while (!closing.IsCancellationRequested)
        {
            using var pipe = LocalPipe.Listen(name);
            try
            {
                await pipe.WaitForConnectionAsync(closing.Token);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
                wait.CancelAfter(TimeSpan.FromSeconds(10));
                var token = wait.Token;
                var peer = LocalPipe.Verify(pipe, Path.Combine(AppContext.BaseDirectory, "..", "client", "Yomori.Control.exe"),
                    Path.Combine(AppContext.BaseDirectory, "..", "Yomori.exe"));
                var hello = await LocalPipe.ReadAsync<Hello>(pipe, token);
                var error = hello.Workspace != workspaceId || hello.Major != Protocol.Major || hello.Minor != Protocol.Minor ||
                    string.IsNullOrWhiteSpace(hello.Build) || hello.Build != LocalPipe.Build ? "version" :
                    hello.Required == null || !hello.Required.All(Protocol.Capabilities.Contains) ? "capability" : null;
                await LocalPipe.WriteAsync(pipe, new Welcome(workspaceId, Protocol.Major, Protocol.Minor, state.Epoch,
                    Environment.ProcessId, Protocol.Capabilities, error, LocalPipe.Build), token);
                if (error != null) continue;
                var request = await LocalPipe.ReadAsync<Request>(pipe, token);
                Reply reply;
                try { reply = await state.DispatchAsync(request, peer, token); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    reply = new(request.Id, new(state.Epoch, 0), new Fault("storage", "data", "数据读写失败。", "检查磁盘、目录权限和操作记录。", true));
                }
                try { await LocalPipe.WriteAsync(pipe, reply, token); }
                finally { if (state.ShuttingDown && request.Command.Method == "shutdown" && reply.Error == null) closing.Cancel(); }
            }
            catch (OperationCanceledException) { }
            catch (UnauthorizedAccessException ex)
            {
                string reason = ex.Message.StartsWith("peer-", StringComparison.Ordinal) ? ex.Message : "denied";
                Console.Error.WriteLine($"pipe rejected: {reason}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"pipe rejected: {ex.GetType().Name} 0x{ex.HResult:X8}");
            }
        }
    }
}
catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { Console.Error.WriteLine("工作区已被占用。"); return 4; }
catch (Exception ex) { Console.Error.WriteLine($"后端启动失败 {ex.GetType().Name} 0x{ex.HResult:X8}"); return 5; }
