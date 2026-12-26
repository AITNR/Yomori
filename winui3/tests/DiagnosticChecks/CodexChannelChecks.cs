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
        var click = JsonSerializer.SerializeToElement(new { observation = 1, action = "click", x = 400, y = 225, key = "none", steps = 0 });
        Check(CodexChannelSession.ParseDriveStep(click, 1, Frame("A")) == SkyStep.Open);
        Reject(() => CodexChannelSession.ParseDriveStep(click, 2, Frame("A")));
        Reject(() => CodexChannelSession.ParseDriveStep(click, 1, Frame("A") with { CapturedAt = 1 }));
        foreach (var forbidden in new object[] {
            new { observation = 1, action = "key", x = 0, y = 0, key = "Enter", steps = 0 },
            new { observation = 1, action = "click", x = 1, y = 1, key = "none", steps = 0 },
            new { observation = 1, action = "scroll", x = 400, y = 225, key = "none", steps = -2 } })
            Reject(() => CodexChannelSession.ParseDriveStep(JsonSerializer.SerializeToElement(forbidden), 1, Frame("A")));
        Check(CodexAppServerClient.InteractiveModelId("vision.v2:preview"));
        foreach (var invalid in new[] { "", "vision-batch", "model:Batch", "other/BATCH", "bad id", "bad\n", new string('a', 129) })
            Check(!CodexAppServerClient.InteractiveModelId(invalid));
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
        foreach (string scenario in new[] { "preview", "revoke", "duplicate", "lost", "unknown", "restore", "cancel-login", "logout-failed",
            "changed", "no-vision", "missing", "catalog-change", "thread-change", "frame-change", "observe-change", "stale", "refused",
            "rerouted", "native-auth-change", "catalog-loop", "answer", "logout-changed", "workspace-change", "missing-workspace",
            "cancel-start", "cancel-start-event", "multi-image", "unchanged", "resized",
            "drive-ok", "drive-stale", "drive-unconfirmed", "drive-change", "observe-deny-drive" })
            SimulateAsync(scenario).GetAwaiter().GetResult();
        Console.WriteLine("PASS OpenDive subscription: model filter, extra images, unchanged handoff and resize rejection");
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
        var expected = new CodexAccount("test", "one");
        object Owner(string workspace = "one") => new { account = new { type = "chatgpt", email = "test" },
            workspaceRouting = new { chatgptAccountId = workspace } };
        async Task Account() => await Reply("account/read", Owner());
        async Task Changed() => await Reply("account/read", new { account = new { type = "chatgpt", email = "other" } });
        async Task Fails(Task task, CodexIssue issue)
        {
            try { await task; throw new InvalidOperationException("Unexpected success: " + scenario); }
            catch (CodexFailure ex) { Check(ex.Issue == issue && !ex.Message.Contains("sensitive-sentinel")); }
        }
        if (scenario == "native-auth-change")
        {
            var opening = SkydiveBackend.OpenAsync(client, expected, ct);
            await Account();
            await Reply("getAuthStatus", new { authMethod = "chatgpt", authToken = "sensitive-sentinel" });
            await Changed();
            await Fails(opening, CodexIssue.AccountChanged);
            return;
        }
        if (scenario == "restore")
        {
            var check = client.AccountAsync(ct);
            await Account();
            Check(await check == expected);
            var restored = client.LoginAsync(_ => throw new Exception("unexpected browser"), ct);
            await Account();
            Check(await restored == expected);
            var logout = client.LogoutAsync(expected, ct);
            await Account();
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
        if (scenario == "missing-workspace")
        {
            await Fails(client.ReadCatalogAsync(new CodexAccount("test", null), ct), CodexIssue.Workspace);
            return;
        }
        if (scenario == "logout-changed")
        {
            var logout = client.LogoutAsync(expected, ct);
            await Changed();
            await Fails(logout, CodexIssue.AccountChanged);
            return;
        }
        if (scenario == "logout-failed")
        {
            var logout = client.LogoutAsync(expected, ct);
            await Account();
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
        Check(await login == expected);
        int captures = 0;
        string last = "";
        var submitted = new List<int>();
        bool driving = scenario.StartsWith("drive-", StringComparison.Ordinal);
        var steps = new List<SkyStep>();
        Task<int> Execute(SkyStep step, CodexFrame frame, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(driving && frame.Png == (steps.Count == 0 ? "AQ==" : "Ag=="));
            steps.Add(step);
            return Task.FromResult(scenario == "drive-unconfirmed" ? 0 : steps.Count);
        }
        var session = new CodexChannelSession(client, _ =>
        {
            var frame = Frame(++captures == 1 || scenario == "unchanged" ? "AQ==" : captures == 2 ? "Ag==" : "Aw==");
            if (scenario == "resized" && captures == 2) frame = frame with { ClientWidth = 1200 };
            return Task.FromResult(scenario == "stale" ? frame with { CapturedAt = 1 } : frame);
        }, () => { }, text => last = text, submitted.Add, driving ? Execute : null);
        var run = session.RunAsync(expected, "vision", "sample", stop.Token);
        if (scenario == "changed")
        {
            await Changed();
            await Fails(run, CodexIssue.AccountChanged);
            Check(captures == 0);
            return;
        }
        await Account();
        if (scenario == "catalog-loop")
        {
            for (int i = 0; i < 16; i++) await Reply("model/list", new { data = Array.Empty<object>(), nextCursor = "loop" });
            await Fails(run, CodexIssue.Catalog);
            Check(captures == 0);
            return;
        }
        if (scenario is "no-vision" or "missing")
        {
            await Reply("model/list", new { data = new[] { new { model = "different", inputModalities = new[] { scenario == "missing" ? "image" : "text" } } } });
            await Account();
            await Fails(run, CodexIssue.ModelUnavailable);
            Check(captures == 0);
            return;
        }
        await Reply("model/list", new { data = new[] { new { model = "text", inputModalities = new[] { "text" } } }, nextCursor = "next" });
        await Reply("model/list", new { data = new[] { new { model = "vision", inputModalities = new[] { "text", "image" } } } });
        if (scenario == "workspace-change")
        {
            await Reply("account/read", Owner("two"));
            await Fails(run, CodexIssue.Workspace);
            Check(captures == 0);
            return;
        }
        if (scenario == "catalog-change")
        {
            await Changed();
            await Fails(run, CodexIssue.AccountChanged);
            Check(captures == 0);
            return;
        }
        await Account();
        var open = await Read("thread/start");
        var options = open.GetProperty("params");
        Check(options.GetProperty("dynamicTools").GetArrayLength() == 3 && options.GetProperty("environments").GetArrayLength() == 0);
        Check(CodexRpc.Text(options.GetProperty("dynamicTools")[1], "name") == (driving ? "drive_step" : "act_on_channel"));
        await Send(new { id = open.GetProperty("id"), result = new { modelProvider = "openai", model = "vision", approvalPolicy = "never",
            sandbox = new { type = "readOnly", networkAccess = false }, cwd = "test-cwd", instructionSources = Array.Empty<string>(),
            runtimeWorkspaceRoots = Array.Empty<string>(), thread = new { id = "t", ephemeral = true, cliVersion = CodexAppServerClient.Version, environments = Array.Empty<string>() } } });
        await Reply("config/read", new { config = Config() });
        await Reply("mcpServerStatus/list", new { data = Array.Empty<string>() });
        if (scenario is "thread-change" or "frame-change")
        {
            if (scenario == "frame-change") await Account();
            await Changed();
            await Fails(run, CodexIssue.AccountChanged);
            Check(captures == (scenario == "frame-change" ? 1 : 0));
            return;
        }
        await Account();
        await Account();
        if (scenario == "stale")
        {
            try { await run; throw new InvalidOperationException("Stale frame accepted"); }
            catch (CodexFailure) { Check(captures == 1); }
            return;
        }
        var turn = await Read("turn/start");
        Check(CodexRpc.Text(turn.GetProperty("params").GetProperty("input")[1], "url") == "data:image/png;base64,AQ==");
        if (scenario is "cancel-start" or "cancel-start-event")
        {
            stop.Cancel();
            if (scenario == "cancel-start") await Send(new { id = turn.GetProperty("id"), result = new { turn = new { id = "v" } } });
            else await Send(new { method = "turn/started", @params = new { threadId = "t", turn = new { id = "v" } } });
            var interrupt = await Read("turn/interrupt");
            Check(CodexRpc.Text(interrupt.GetProperty("params"), "threadId") == "t" && CodexRpc.Text(interrupt.GetProperty("params"), "turnId") == "v");
            await Send(new { id = interrupt.GetProperty("id"), result = new { } });
            try { await run; throw new Exception("turn resumed after stop"); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { Check(captures == 1); }
            return;
        }
        if (scenario == "refused")
        {
            await Send(new { id = turn.GetProperty("id"), error = new { message = "sensitive-sentinel" } });
            await Fails(run, CodexIssue.RequestRefused);
            return;
        }
        if (scenario is "answer" or "rerouted")
        {
            if (scenario == "answer")
            {
                await Send(new { method = "item/completed", @params = new { threadId = "t", turnId = "v", item = new { type = "agentMessage", text = "result" } } });
                await Send(new { method = "turn/completed", @params = new { threadId = "t", turn = new { id = "v", status = "completed" } } });
            }
            else await Send(new { method = "model/rerouted", @params = new { threadId = "t", turnId = "v" } });
            await Send(new { id = turn.GetProperty("id"), result = new { turn = new { id = "v" } } });
            if (scenario == "answer") Check(await run == null && last.Contains("result") && last.Contains("未执行键鼠"));
            else
            {
                await Reply("turn/interrupt", new { });
                await Fails(run, CodexIssue.Interrupted);
            }
            return;
        }
        if (scenario == "lost")
        {
            server.Dispose();
            try { await run; throw new Exception("exit ignored"); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            return;
        }
        Task Tool(int id, string callId, string tool, object arguments) => Send(new { id, method = "item/tool/call",
            @params = new { threadId = "t", turnId = "v", callId, tool, arguments } });
        if (driving || scenario == "observe-deny-drive")
        {
            await Send(new { id = turn.GetProperty("id"), result = new { turn = new { id = "v" } } });
            await Tool(201, "first", "drive_step", new { observation = 1, action = "key", x = 0, y = 0, key = "Right", steps = 0 });
            if (scenario is "observe-deny-drive" or "drive-change")
            {
                if (driving) await Changed();
                await Reply("turn/interrupt", new { });
                await Fails(run, driving ? CodexIssue.AccountChanged : CodexIssue.Protocol);
                Check(steps.Count == 0 && captures == 1);
                return;
            }
            await Account();
            if (scenario == "drive-unconfirmed")
            {
                await Reply("turn/interrupt", new { });
                await Fails(run, CodexIssue.Protocol);
                Check(steps.Count == 1 && captures == 1);
                return;
            }
            await Account();
            var firstReply = await Read(null);
            Check(firstReply.GetProperty("id").GetInt32() == 201 && firstReply.GetProperty("result").GetProperty("contentItems")[1].GetProperty("imageUrl").GetString() == "data:image/png;base64,Ag==");
            await Tool(202, "second", "drive_step", new { observation = scenario == "drive-stale" ? 1 : 2, action = "click", x = 400, y = 225, key = "none", steps = 0 });
            if (scenario == "drive-stale")
            {
                await Reply("turn/interrupt", new { });
                await Fails(run, CodexIssue.Protocol);
                Check(steps.Count == 1 && captures == 2);
                return;
            }
            await Account();
            await Account();
            var secondReply = await Read(null);
            Check(secondReply.GetProperty("id").GetInt32() == 202 && secondReply.GetProperty("result").GetProperty("contentItems")[1].GetProperty("imageUrl").GetString() == "data:image/png;base64,Aw==");
            await Send(new { method = "turn/completed", @params = new { threadId = "t", turn = new { id = "v", status = "completed" } } });
            Check(await run == null && submitted.SequenceEqual(new[] { 1, 2, 3 }) && last.Contains("确认 2 步") &&
                steps.SequenceEqual(new[] { SkyStep.Right, SkyStep.Open }));
            return;
        }
        if (scenario is "unchanged" or "resized" or "multi-image")
        {
            await Send(new { id = turn.GetProperty("id"), result = new { turn = new { id = "v" } } });
            await Send(new { method = "item/completed", @params = new { threadId = "t", turnId = "v",
                item = new { type = "agentMessage", text = "old-message" } } });
            for (int i = 0; i < 2; i++)
            {
                await Tool(120 + i, "observe" + i, "observe_channel", new { });
                await Account();
                await Account();
                if (scenario == "resized" || (scenario == "unchanged" && i == 1))
                {
                    await Reply("turn/interrupt", new { });
                    if (scenario == "resized") await Fails(run, CodexIssue.Protocol);
                    else Check(await run == null && last.Contains("交还") && !last.Contains("old-message"));
                    Check(submitted.SequenceEqual(new[] { 1 }) && captures == i + 2);
                    return;
                }
                var items = (await Read(null)).GetProperty("result").GetProperty("contentItems");
                if (scenario == "unchanged") Check(items.GetArrayLength() == 1 && !items.GetRawText().Contains("inputImage"));
                else Check(items.GetArrayLength() == 2 && CodexRpc.Text(items[1], "imageUrl") ==
                    "data:image/png;base64," + (i == 0 ? "Ag==" : "Aw=="));
            }
            await Send(new { method = "item/completed", @params = new { threadId = "t", turnId = "v",
                item = new { type = "agentMessage", phase = "commentary", text = "not-final" } } });
            await Send(new { method = "turn/completed", @params = new { threadId = "t", turn = new { id = "v", status = "completed" } } });
            Check(await run == null && captures == 3 && submitted.SequenceEqual(new[] { 1, 2, 3 }) &&
                !last.Contains("not-final") && !last.Contains("old-message") && last.Contains("未收到文字回复"));
            return;
        }
        await Tool(100, "one", scenario == "unknown" ? "shell" : "observe_channel", new { });
        await Send(new { id = turn.GetProperty("id"), result = new { turn = new { id = "v" } } });
        if (scenario != "unknown")
        {
            var account = await Read("account/read");
            if (scenario == "revoke") stop.Cancel();
            else
            {
                await Send(new { id = account.GetProperty("id"), result = Owner() });
                if (scenario == "observe-change")
                {
                    await Changed();
                    await Reply("turn/interrupt", new { }); // No image tool response after the identity change.
                    await Fails(run, CodexIssue.AccountChanged);
                    Check(captures == 2);
                    return;
                }
                await Account();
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
