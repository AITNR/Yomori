using System.IO.Pipes;
using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Host;
using Yomori.Transport;

var launchApproval = Environment.GetEnvironmentVariable("YOMORI_PROGRAM_APPROVAL");
Environment.SetEnvironmentVariable("YOMORI_PROGRAM_APPROVAL", null);
if (args is ["--migration"]) return HostMigrationMode.Run();
if (args is ["--task-log-model-worker", ..]) return WorkspaceLogs.RunModelWorker(args);
if (args is ["--graphics-worker", var nonce, var parent]) return GraphicsWorker.Run(nonce, parent);
if (args is ["--select-web-window", ..]) return await WebWindowSelector.RunAsync(args);
if (args.Length < 2 || args[0] != "--workspace" || !Guid.TryParse(args[1], out var workspaceId) ||
    workspaceId == Guid.Empty || args.Skip(2).Any(a => a is not ("--allow-local" or "--tray" or "--allow-agent" or "--allow-desktop" or "--allow-graphics" or "--allow-mcp" or "--allow-mcp-write" or "--allow-input" or "--allow-shots" or "--allow-session-finish" or "--allow-auto-connect" or "--allow-agent-repair" or "--allow-replay" or "--allow-agent-replay" or "--allow-web" or "--allow-web-tasks" or "--allow-web-observation" or "--allow-web-input")) || args.Skip(2).Distinct().Count() != args.Length - 2)
{
    Console.Error.WriteLine("Yomori.Host --workspace <GUID> [--allow-local [--allow-replay]] [--tray] [--allow-agent [--allow-agent-replay] [--allow-agent-repair] [--allow-shots] [--allow-session-finish]] [--allow-desktop] [--allow-graphics [--allow-input] [--allow-auto-connect]] [--allow-mcp [--allow-mcp-write]] [--allow-web [--allow-web-tasks] [--allow-web-observation (requires --allow-graphics)] [--allow-web-input (requires --allow-web-observation, --allow-agent, --allow-graphics)]]");
    return 2;
}
try
{
    bool allowWebTasks = args.Contains("--allow-web-tasks");
    if (allowWebTasks && !args.Contains("--allow-web")) return 2;
    bool allowWebObservation = args.Contains("--allow-web-observation");
    if (allowWebObservation && (!args.Contains("--allow-web") || !args.Contains("--allow-graphics"))) return 2;
    bool allowWebInput = args.Contains("--allow-web-input");
    if (allowWebInput && (!allowWebObservation || !args.Contains("--allow-agent") || !args.Contains("--allow-graphics"))) return 2;
    if (args.Contains("--allow-auto-connect") && (!args.Contains("--allow-agent") || !args.Contains("--allow-graphics"))) return 2;
    if (args.Contains("--allow-agent-replay") && (!args.Contains("--allow-agent") || args.Contains("--allow-mcp-write"))) return 2;
    if (args.Contains("--allow-replay") && (!args.Contains("--allow-local") || args.Contains("--allow-mcp-write"))) return 2;
    if (args.Contains("--allow-input") && !args.Contains("--allow-graphics")) return 2;
    if (args.Contains("--allow-session-finish") && !args.Contains("--allow-agent")) return 2;
    if (args.Contains("--allow-agent-repair") && !args.Contains("--allow-agent")) return 2;
    if (args.Contains("--allow-shots") && !args.Contains("--allow-agent")) return 2;
    using var migration = HostMigrationMode.Enter(workspaceId, args);
    var access = WorkspaceMcp.Configure(args);
    using var installation = new FileStream(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
    using var workspace = new Workspace(workspaceId) { AllowReplay = args.Contains("--allow-replay"), AllowAgentReplay = args.Contains("--allow-agent-replay") };
    using var agent = args.Contains("--allow-agent") ? new WorkspaceAgents(workspace, args.Contains("--allow-shots"), args.Contains("--allow-session-finish"), args.Contains("--allow-auto-connect"), args.Contains("--allow-agent-repair")) : null;
    var selections = allowWebObservation && agent != null ? new WebWindowSelections() : null;
    var webInput = allowWebInput ? new ControllerInputEndpoint() : null;
    using var state = new HostState(workspace, args.Contains("--allow-local"), TimeProvider.System, agent, args.Contains("--allow-desktop"), args.Contains("--allow-graphics"),
        launchApproval, restorePlans: launchApproval == null && args.Skip(2).All(a => a == "--tray"))
    {
        ObservationSelection = webInput != null && selections != null ? new WebInputSelections(selections) : selections,
        WebInputEndpoint = webInput
    };
    launchApproval = null;
    var name = LocalPipe.Name(workspaceId, AppContext.BaseDirectory);
    using var closing = new CancellationTokenSource();
    state.AllowInput = args.Contains("--allow-input");
    state.McpMode = access == null ? "off" : args.Contains("--allow-mcp-write") ? "write" : "read";
    await using var mcp = access?.Start(state);
    if (mcp != null) state.StopMcp = mcp.Stop;
    using var tray = args.Contains("--tray") ? new WorkspaceTray(workspaceId, state.ReadTrayMenu, () =>
    {
        if (!state.TryExitWhenIdle()) return false;
        closing.Cancel();
        return true;
    }, state.ReadTrayStartReview) : null;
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
    int shutdownAcknowledged = 0;
    var listeners = Enumerable.Range(0, 8).Select(_ => ListenAsync()).ToList();
    if (allowWebTasks) listeners.Add(WebTaskPipe.ListenAsync(workspaceId, state, closing.Token));
    if (allowWebInput) listeners.Add(state.ListenWebInputAsync(workspaceId, closing.Token));
    if (selections != null)
        listeners.AddRange(agent!.All.Select(a => selections.ListenAsync(workspaceId, a, state.ReadObservationDisplayAsync, closing.Token)));
    if (allowWebObservation) listeners.Add(WebObservationHostPipe.ListenAsync(workspaceId, state.Epoch,
        state.ObservationTargets(), closing.Token, webInput));
    try { await Task.WhenAll(listeners); }
    finally { closing.Cancel(); await clock; }
    if (Volatile.Read(ref shutdownAcknowledged) != 0 && state.ShuttingDown)
        HostMigrationMode.RecordExit(workspaceId, state.Epoch);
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
                var peerImages = new List<string>
                {
                    Path.Combine(AppContext.BaseDirectory, "..", "client", "Yomori.Control.exe"),
                    Path.Combine(AppContext.BaseDirectory, "..", "Yomori.exe")
                };
                var webImages = new[] { Path.Combine(AppContext.BaseDirectory, "..", "webbridge", "Yomori.WebBridge.exe") };
                if (args.Contains("--allow-web")) peerImages.AddRange(webImages);
                var peer = LocalPipe.Verify(pipe, peerImages.ToArray());
                var webImage = webImages.Select(Path.GetFullPath).ToArray();
                using var peerProcess = System.Diagnostics.Process.GetProcessById(peer);
                var isWebBridge = webImage.Any(path => string.Equals(peerProcess.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase));
                var hello = await LocalPipe.ReadAsync<Hello>(pipe, token);
                var error = hello.Workspace != workspaceId || hello.Major != Protocol.Major || hello.Minor != Protocol.Minor ||
                    string.IsNullOrWhiteSpace(hello.Build) || hello.Build != LocalPipe.Build ||
                    (isWebBridge ? hello.Role != "web-readonly" : hello.Role != "control") ||
                    (hello.Role == "web-readonly" && !args.Contains("--allow-web")) ? "version" :
                    hello.Required == null || !hello.Required.All(Protocol.Capabilities.Contains) ? "capability" : null;
                await LocalPipe.WriteAsync(pipe, new Welcome(workspaceId, Protocol.Major, Protocol.Minor, state.Epoch,
                    Environment.ProcessId, Protocol.Capabilities, error, LocalPipe.Build, hello.Role), token);
                if (error != null) continue;
                var request = await LocalPipe.ReadAsync<Request>(pipe, token);
                Reply reply;
                try { reply = await state.DispatchAsync(request, peer, token, hello.Role == "web-readonly"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    reply = new(request.Id, new(state.Epoch, 0), new Fault("storage", "data", "数据读写失败。", "检查磁盘、目录权限和操作记录。", true));
                }
                try
                {
                    await LocalPipe.WriteAsync(pipe, reply, token);
                    if (state.ShuttingDown && request.Command.Method == "shutdown" && reply.Error == null)
                        Interlocked.Exchange(ref shutdownAcknowledged, 1);
                }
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
catch (MigrationMutexBusy) { Console.Error.WriteLine("已有程序占用后台启动锁。"); return 4; }
catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { Console.Error.WriteLine("工作区已被占用。"); return 4; }
catch (Exception ex) { Console.Error.WriteLine($"后端启动失败 {ex.GetType().Name} 0x{ex.HResult:X8}"); return 5; }
