using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Yomori.Services;

internal static class CodexChannelChecks
{
    private static void Check(bool ok) { if (!ok) throw new InvalidOperationException("Codex validation failed"); }
    private static void Reject(Action action)
    {
        try { action(); } catch (CodexFailure) { return; }
        throw new InvalidOperationException("Unsafe Codex argument was accepted");
    }
    private static object Config(bool unsafeShell = false) => new
    {
        model_provider = "openai", chatgpt_base_url = "https://chatgpt.com/backend-api/", web_search = "disabled",
        features = CodexAppServerClient.Disabled.ToDictionary(s => s, s => unsafeShell && s == "shell_tool")
    };
    private static CodexFrame Frame(string png) => new(png, 800, 450, 1600, 900, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    private static void SharingConflicts()
    {
        var a = new CodexObservationGuard.Target("a", "alice", 11, new object());
        var b = new CodexObservationGuard.Target("b", "bob", 12, new object());
        using var other = CodexObservationGuard.BeginWrite(b);
        using var initial = CodexObservationGuard.TryObserve(a) ?? throw new Exception("other channel blocked observation");
        using (CodexObservationGuard.BeginWrite(b)) Check(!initial.Token.IsCancellationRequested);
        using var byName = CodexObservationGuard.BeginWrite(new CodexObservationGuard.Target("alias", "ALICE"));
        Check(initial.Token.IsCancellationRequested);
        initial.Dispose();
        using var bySession = CodexObservationGuard.BeginWrite(b with { LocalSession = 11 });
        byName.Dispose();
        Check(CodexObservationGuard.TryObserve(a) == null);
        bySession.Dispose();
        using var current = CodexObservationGuard.TryObserve(a) ?? throw new Exception("writer was not released");
        initial.Dispose();
        Check(!current.Token.IsCancellationRequested && CodexObservationGuard.TryObserve(a) == null);
        using (CodexObservationGuard.BeginWrite(b with { Server = a.Server })) Check(current.Token.IsCancellationRequested);
    }

    internal static void Run()
    {
        Reject(() => CodexAppServerClient.VerifyConfig(JsonSerializer.SerializeToElement(Config(true))));
        SharingConflicts();
        var firstTarget = new CodexObservationGuard.Target("one", "first");
        var secondTarget = new CodexObservationGuard.Target("two", "second");
        using (var first = CodexObservationGuard.TryObserve(firstTarget) ?? throw new Exception("missing first lease"))
        {
            Check(CodexObservationGuard.TryObserve(secondTarget) == null);
            first.Revoke();
            Check(CodexObservationGuard.TryObserve(secondTarget) == null); // Old GPU read still draining.
        }
        using (var second = CodexObservationGuard.TryObserve(secondTarget)) Check(second != null);
        Reject(() => CodexAppServerClient.LoginAddress("https://auth.openai.com.example.org/oauth/authorize"));
        Reject(() => CodexAppServerClient.LoginAddress("https://user@auth.openai.com/oauth/authorize"));
        Reject(() => CodexProposal.Pixel(-1, 800, 1600));
        Reject(() => CodexProposal.Pixel(800, 800, 1600));
        Check(CodexProposal.Pixel(799, 800, 1600) == 1599);
        Reject(() => (Frame("test") with { CapturedAt = 1 }).RequireFresh());
        foreach (var args in new object[] {
            new { observation = 2, action = "click", x = 5, y = 8, steps = 0, key = "none" },
            new { observation = 1, action = "key", x = 0, y = 0, steps = 0, key = "Alt+Tab" },
            new { observation = 1, action = "scroll", x = 1, y = 8, steps = 4, key = "none" },
            new { observation = 1, action = "click", x = 5, y = 8, steps = 0, key = "none", channel = "B" } })
            Reject(() => CodexProposal.Parse(JsonSerializer.SerializeToElement(args), 1, Frame("test")));
        foreach (string scenario in new[] { "preview", "revoke", "duplicate", "lost", "unknown", "restore", "cancel-login", "logout-failed", "changed", "no-vision" })
            SimulateAsync(scenario).GetAwaiter().GetResult();
    }

    private static async Task SimulateAsync(string scenario)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var name = "yomori-test-" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct), pipe.ConnectAsync(ct));
        using var rpc = new CodexRpc(pipe, pipe);
        var client = new CodexAppServerClient(rpc, "test-cwd");
        using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, true);
        async Task<JsonElement> Read(string? method)
        {
            var request = JsonSerializer.Deserialize<JsonElement>(await reader.ReadLineAsync(ct) ?? throw new EndOfStreamException());
            Check(CodexRpc.Text(request, "method") == method);
            return request;
        }
        async Task Send(object message) => await server.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n"), ct);
        async Task Reply(string method, object result) => await Send(new { id = (await Read(method)).GetProperty("id"), result });
        async Task Account() => await Reply("account/read", new { account = new { type = "chatgpt", email = "test" } });
        if (scenario == "restore")
        {
            var check = client.AccountAsync(ct);
            await Account();
            Check(await check == "test");
            var restored = client.LoginAsync(_ => throw new Exception("unexpected browser"), ct);
            await Account();
            Check(await restored == "test");
            var logout = client.LogoutAsync(ct);
            await Reply("account/logout", new { });
            await Reply("account/read", new { account = (object?)null });
            await logout;
            return;
        }
        if (scenario == "cancel-login")
        {
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = client.LoginAsync(_ => opened.TrySetResult(), stop.Token);
            await Reply("account/read", new { account = (object?)null });
            await Reply("account/login/start", new { loginId = "cancel", type = "chatgpt", authUrl = "https://auth.openai.com/oauth/authorize" });
            await opened.Task.WaitAsync(ct);
            stop.Cancel();
            await Reply("account/login/cancel", new { });
            try { await pending; throw new Exception("login accepted after cancellation"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            return;
        }
        if (scenario == "logout-failed")
        {
            var logout = client.LogoutAsync(ct);
            await Reply("account/logout", new { });
            await Account();
            try { await logout; throw new Exception("logout not verified"); } catch (CodexFailure) { }
            return;
        }
        var login = client.LoginAsync(uri => Check(uri.Host == "auth.openai.com"), ct);
        await Reply("account/read", new { account = (object?)null });
        await Send(new { method = "account/login/completed", @params = new { loginId = "first", success = true } });
        await Reply("account/login/start", new { loginId = "first", type = "chatgpt", authUrl = "https://auth.openai.com/oauth/authorize" });
        await Account();
        Check(await login == "test");
        int captures = 0;
        var session = new CodexChannelSession(client, _ => Task.FromResult(Frame(++captures == 1 ? "AQ==" : "Ag==")), () => { }, _ => { });
        var run = session.RunAsync("test", "vision", "sample", stop.Token);
        if (scenario is "changed" or "no-vision")
        {
            if (scenario == "changed") await Reply("account/read", new { account = new { type = "chatgpt", email = "other" } });
            else
            {
                await Account();
                await Reply("model/list", new { data = new[] { new { model = "text", inputModalities = new[] { "text" } } } });
            }
            try { await run; throw new Exception("model/account mismatch ignored"); } catch (CodexFailure) { Check(captures == 0); }
            return;
        }
        await Account();
        await Reply("model/list", new { data = new[] { new { model = "text", inputModalities = new[] { "text" } } }, nextCursor = "next" });
        await Reply("model/list", new { data = new[] { new { model = "vision", inputModalities = new[] { "text", "image" } } } });
        var open = await Read("thread/start");
        var options = open.GetProperty("params");
        Check(options.GetProperty("dynamicTools").GetArrayLength() == 3 && options.GetProperty("environments").GetArrayLength() == 0);
        await Send(new { id = open.GetProperty("id"), result = new { modelProvider = "openai", model = "vision", approvalPolicy = "never",
            sandbox = new { type = "readOnly", networkAccess = false }, cwd = "test-cwd", instructionSources = Array.Empty<string>(),
            runtimeWorkspaceRoots = Array.Empty<string>(), thread = new { id = "t", ephemeral = true, cliVersion = CodexAppServerClient.Version, environments = Array.Empty<string>() } } });
        await Reply("config/read", new { config = Config() });
        await Reply("mcpServerStatus/list", new { data = Array.Empty<string>() });
        var turn = await Read("turn/start");
        Check(CodexRpc.Text(turn.GetProperty("params").GetProperty("input")[1], "url") == "data:image/png;base64,AQ==");
        if (scenario == "lost")
        {
            server.Dispose();
            try { await run; throw new Exception("exit ignored"); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            return;
        }
        Task Tool(int id, string callId, string tool, object arguments) => Send(new { id, method = "item/tool/call",
            @params = new { threadId = "t", turnId = "v", callId, tool, arguments } });
        await Tool(100, "one", scenario == "unknown" ? "shell" : "observe_channel", new { });
        await Send(new { id = turn.GetProperty("id"), result = new { turn = new { id = "v" } } });
        if (scenario != "unknown")
        {
            var account = await Read("account/read");
            if (scenario == "revoke") stop.Cancel();
            else
            {
                await Send(new { id = account.GetProperty("id"), result = new { account = new { type = "chatgpt", email = "test" } } });
                var image = (await Read(null)).GetProperty("result").GetProperty("contentItems")[1];
                Check(CodexRpc.Text(image, "imageUrl") == "data:image/png;base64,Ag==");
                await Tool(101, scenario == "duplicate" ? "one" : "two", "act_on_channel",
                    new { observation = 2, action = "click", x = 799, y = 449, steps = 0, key = "none" });
            }
        }
        await Reply("turn/interrupt", new { });
        try { Check(await run is { X: 799, Y: 449 } && scenario == "preview" && captures == 2); }
        catch (OperationCanceledException) when (scenario == "revoke" && !ct.IsCancellationRequested) { Check(captures == 1); }
        catch (CodexFailure) when (scenario is "duplicate" or "unknown") { Check(captures == (scenario == "unknown" ? 1 : 2)); }
    }
}
