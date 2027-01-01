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

    private static void Ownership()
    {
        var a = new CodexObservationGuard.Target("a", "alice", 31, new object());
        var alias = new CodexObservationGuard.Target("b", "ALICE", 31, new object());
        var c = new CodexObservationGuard.Target("c", "carol", 32);
        using (var duplicates = CodexObservationGuard.BeginWrite(a, alias, c))
            Check(duplicates.Allows("a") && !duplicates.Allows("b") && duplicates.Allows("c"));
        using (var mcp = CodexObservationGuard.BeginMcp(a))
        {
            using var competing = CodexObservationGuard.BeginMcp(alias);
            using var batch = CodexObservationGuard.BeginWrite(alias, c);
            using var manual = CodexObservationGuard.BeginManual(a);
            Check(!mcp.Blocked && competing.Blocked && manual.Blocked && !mcp.Token.IsCancellationRequested);
            Check(CodexObservationGuard.InControl(alias) && !CodexObservationGuard.InControl(c));
            Check(CodexObservationGuard.StopAutomation(alias) && mcp.Token.IsCancellationRequested);
            Check(CodexObservationGuard.InControl(a)); // remains reserved until cleanup
            Check(!batch.Allows("b") && batch.Allows("c"));
        }
        CodexObservationGuard.Quarantine(a);
        var firstProof = CodexObservationGuard.IdleProofFor(a)!;
        var delayedProof = CodexObservationGuard.IdleProofFor(a)!;
        Check(firstProof != null && ReferenceEquals(firstProof, delayedProof) && CodexObservationGuard.InControl(alias));
        Check(!CodexObservationGuard.VerifiedIdle(c, firstProof!) && !CodexObservationGuard.VerifiedIdle(alias, firstProof!));
        Check(CodexObservationGuard.InControl(alias) && CodexObservationGuard.VerifiedIdle(a, firstProof!));
        using (var retry = CodexObservationGuard.BeginMcp(a))
        {
            Check(!retry.Blocked);
            CodexObservationGuard.Quarantine(a);
        }
        Check(!CodexObservationGuard.VerifiedIdle(a, delayedProof) && CodexObservationGuard.InControl(alias));
        using (var denied = CodexObservationGuard.BeginMcp(alias)) Check(denied.Blocked);
        Check(CodexObservationGuard.VerifiedIdle(a, CodexObservationGuard.IdleProofFor(a)!));
        using (var live = CodexObservationGuard.BeginMcp(a))
        {
            Check(CodexObservationGuard.BeginStop(alias, () => false) == null && !live.Token.IsCancellationRequested);
            using var hold = CodexObservationGuard.BeginStop(alias, () => true);
            Check(hold != null && live.Token.IsCancellationRequested);
            live.Dispose();
            using var blocked = CodexObservationGuard.BeginMcp(a);
            Check(blocked.Blocked && CodexObservationGuard.TryObserve(a) == null);
        }
        Check(!CodexObservationGuard.InControl(alias));
        foreach (bool locked in new[] { true, false, true })
        {
            Check(!SkyStopTrace.Blocked(true, locked, false));
            Check(SkyStopTrace.Blocked(true, locked, true));
            Check(!SkyStopTrace.StopForManualLock(locked, true, true, true));
            Check(!SkyStopTrace.StopForManualLock(locked, true, false, false));
            Check(SkyStopTrace.StopForManualLock(locked, true, false, true) == locked);
        }
        var emergency = new SkyStopTrace();
        using (var active = CodexObservationGuard.TryObserve(a, emergency) ?? throw new Exception("busy"))
        {
            Check(active.TryControl());
            using var blocked = CodexObservationGuard.BeginManual(alias);
            Check(blocked.Blocked && !active.Token.IsCancellationRequested);
            Check(CodexObservationGuard.StopAutomation() && active.Token.IsCancellationRequested);
            active.ManualInput();
            Check(emergency.Reason == SkyStopReason.Emergency);
        }
        var origin = new SkyStopTrace();
        using var grant = CodexObservationGuard.TryObserve(a, origin) ?? throw new Exception("admission leaked");
        Check(grant.TryControl());
        ChannelControlCoordinator.ReplaceLocks([alias]);
        Check(grant.Token.IsCancellationRequested && ChannelControlCoordinator.Locked(a));
        origin.Mark(SkyStopReason.Unknown);
        Check(origin.Reason == SkyStopReason.TotalLock && origin.Id != emergency.Id);
        Console.WriteLine("PASS Skydive lock separation: manual, probe, exclusive, emergency, alias and first cause");
        grant.Dispose();
        using (var manual = CodexObservationGuard.BeginManual(a)) Check(manual.Blocked);
        Check(CodexObservationGuard.TryObserve(a) == null);
        ChannelControlCoordinator.ReplaceLocks([]);
        using var relative = CodexObservationGuard.BeginRelative(alias);
        using var busy = CodexObservationGuard.BeginMcp(a);
        Check(!relative.Blocked && busy.Blocked && !ChannelControlCoordinator.Locked(a));
    }

    private static void ParallelChannels()
    {
        var owner = new CodexObservationGuard.Target("alpha", "alice", 11, new object());
        var other = new CodexObservationGuard.Target("beta", "bob", 12, new object());
        using (var work = CodexObservationGuard.BeginWrite(other))
        using (var live = CodexObservationGuard.TryObserve(owner) ?? throw new Exception("other task blocked sharing"))
        {
            Check(live.TryControl() && work.Allows(other.Id));
            Check(CodexObservationGuard.TryObserve(other) == null);
            Check(!CodexObservationGuard.StopAutomation(other) && !live.Token.IsCancellationRequested);
        }
        using (var live = CodexObservationGuard.TryObserve(owner) ?? throw new Exception("sharing not released"))
        {
            Check(live.TryControl());
            foreach (var alias in new CodexObservationGuard.Target[] { owner, new("account", "ALICE"), new("wts", "", 11), new("agent", "", null, owner.Server) })
            {
                using var work = CodexObservationGuard.BeginWrite(alias, other);
                Check(!work.Allows(alias.Id) && work.Allows(other.Id) && !live.Token.IsCancellationRequested);
            }
            ChannelControlCoordinator.ReplaceLocks([other]);
            try { Check(!live.Token.IsCancellationRequested); }
            finally { ChannelControlCoordinator.ReplaceLocks([]); }
        }
        Console.WriteLine("PASS Skydive parallel channels: both orders, aliases and independent stop");
    }

    private static void ManualInputDuringDispatch()
    {
        var channel = new CodexObservationGuard.Target("running", "alice", 31);
        var accountAlias = new CodexObservationGuard.Target("account-alias", "ALICE");
        var sessionAlias = new CodexObservationGuard.Target("session-alias", "", 31);
        using var dispatch = CodexObservationGuard.BeginWrite(channel);
        Check(dispatch.Allows(channel.Id));

        using (var manual = CodexObservationGuard.BeginManual(channel with { Id = "RUNNING" }))
            Check(!manual.Blocked);
        using (var relative = CodexObservationGuard.BeginRelative(channel))
        using (var keyboard = CodexObservationGuard.BeginManual(channel))
            Check(!relative.Blocked && !keyboard.Blocked);

        using (var manual = CodexObservationGuard.BeginManual(accountAlias)) Check(manual.Blocked);
        using (var relative = CodexObservationGuard.BeginRelative(sessionAlias)) Check(relative.Blocked);
        using (var mcp = CodexObservationGuard.BeginMcp(channel)) Check(mcp.Blocked);
        using (var observer = CodexObservationGuard.TryObserve(channel)) Check(observer is null);

        ChannelControlCoordinator.ReplaceLocks([channel]);
        try
        {
            using var manual = CodexObservationGuard.BeginManual(channel);
            using var relative = CodexObservationGuard.BeginRelative(channel);
            Check(manual.Blocked && relative.Blocked);
        }
        finally
        {
            ChannelControlCoordinator.ReplaceLocks([]);
        }
        using var unlocked = CodexObservationGuard.BeginManual(channel);
        Check(!unlocked.Blocked);
    }

    private static void RejectIsolation(Action action)
    {
        try { action(); }
        catch (CodexFailure failure) when (failure.Issue == CodexIssue.Isolation) { return; }
        throw new InvalidOperationException("Expected a Codex login isolation failure");
    }

    private static void LoginDirectories()
    {
        var temp = Directory.CreateTempSubdirectory("Yomori-CodexLogin-");
        try
        {
            string local = temp.FullName;
            var workspace = Guid.NewGuid();
            var operation = Guid.NewGuid();
            var root = Path.Combine(local, "Yomori", "Codex");
            var dedicated = Path.Combine(root, "workspaces", workspace.ToString("N"));
            var legacy = CodexAppServerClient.PrepareLogin(local, null, operation);
            Check(legacy.Home == Path.Combine(root, "home"));
            var oldFile = Path.Combine(legacy.Home, "auth.json");
            File.WriteAllText(oldFile, "{}");

            RejectIsolation(() => CodexAppServerClient.PrepareLogin(local, Guid.Empty, operation));
            RejectIsolation(() => CodexAppServerClient.PrepareLogin(local, workspace, Guid.Empty));
            RejectIsolation(() => CodexAppServerClient.PrepareLogin("", workspace, operation));
            Check(!Directory.Exists(Path.Combine(root, "workspaces")));
            var first = CodexAppServerClient.PrepareLogin(local, workspace, operation);
            Check(first.Home == Path.Combine(dedicated, "home") && Directory.Exists(first.Home));
            Check(first.Cwd == Path.Combine(dedicated, "work", operation.ToString("N")) && Directory.Exists(first.Cwd));
            var ownFile = Path.Combine(first.Home, "auth.json");
            Check(!File.Exists(ownFile));
            File.WriteAllText(ownFile, "{ }");
            Directory.CreateDirectory(Path.Combine(first.Home, "skills", ".system"));
            var again = CodexAppServerClient.PrepareLogin(local, workspace, Guid.NewGuid());
            var other = CodexAppServerClient.PrepareLogin(local, Guid.NewGuid(), operation);
            Check(again.Home == first.Home && again.Cwd != first.Cwd && Directory.Exists(again.Cwd));
            Check(other.Home != legacy.Home && other.Home != first.Home && other.Cwd != first.Cwd);
            Check(!File.Exists(Path.Combine(other.Home, "auth.json")));
            RejectIsolation(() => CodexAppServerClient.PrepareLogin(local, workspace, operation));
            Check(Directory.Exists(first.Cwd));

            foreach (var name in new[] { "config.toml", "AGENTS.md", "hooks.json", "plugins", "rules", Path.Combine("skills", "extra") })
            {
                var path = Path.Combine(first.Home, name);
                File.WriteAllText(path, "");
                RejectIsolation(() => CodexAppServerClient.PrepareLogin(local, workspace, Guid.NewGuid()));
                File.Delete(path);
            }
            LoginPathConflicts(local, workspace, operation, oldFile);
            Check(File.ReadAllText(oldFile) == "{}" && File.ReadAllText(ownFile) == "{ }");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void LoginPathConflicts(string temp, Guid workspace, Guid operation, string oldFile)
    {
        var root = Path.Combine("Yomori", "Codex");
        var group = Path.Combine(root, "workspaces");
        var dedicated = Path.Combine(group, workspace.ToString("N"));
        var home = Path.Combine(dedicated, "home");
        var work = Path.Combine(dedicated, "work");
        var auth = Path.Combine(home, "auth.json");
        var skills = Path.Combine(home, "skills");
        var entries = new[] { "Yomori", root, group, dedicated, home, work, Path.Combine(work, operation.ToString("N")),
            auth, skills, Path.Combine(skills, ".system") };
        foreach (var entry in entries)
        {
            var local = Path.Combine(temp, Guid.NewGuid().ToString("N"));
            var path = Path.Combine(local, entry);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (entry == auth) Directory.CreateDirectory(path);
            else File.WriteAllText(path, "");
            RejectIsolation(() => CodexAppServerClient.PrepareLogin(local, workspace, operation));
            Check(entry == auth ? Directory.Exists(path) : File.Exists(path));
        }

        var target = Directory.CreateDirectory(Path.Combine(temp, "link-target")).FullName;
        foreach (var entry in entries)
        foreach (var dangling in new[] { false, true })
        {
            var local = Path.Combine(temp, Guid.NewGuid().ToString("N"));
            var path = Path.Combine(local, entry);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var destination = dangling ? Path.Combine(target, "missing") : entry == auth ? oldFile : target;
            try
            {
                if (entry == auth) File.CreateSymbolicLink(path, destination);
                else Directory.CreateSymbolicLink(path, destination);
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) is 1 or 50 or 1314)
            {
                Console.WriteLine("Codex login link checks skipped: symbolic links unavailable on this volume or account.");
                return;
            }
            RejectIsolation(() => CodexAppServerClient.PrepareLogin(local, workspace, operation));
            Check((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0);
            Check(!Directory.EnumerateFileSystemEntries(target).Any());
        }
    }

    internal static void Run()
    {
        Reject(() => CodexAppServerClient.VerifyConfig(JsonSerializer.SerializeToElement(Config(true))));
        LoginDirectories();
        SharingConflicts();
        Ownership();
        ManualInputDuringDispatch();
        ParallelChannels();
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
        Reject(() => (Frame("test") with { CapturedAt = 1 }).RequireFresh());
        foreach (string scenario in new[] { "login", "restore", "cancel-login", "logout-failed", "native-auth-change",
            "logout-changed", "workspace-change", "missing-workspace", "rpc-denied" })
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
            await Fails(SkydiveBackend.OpenAsync(client, new CodexAccount("test", null), ct), CodexIssue.Workspace);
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
        if (scenario == "workspace-change")
        {
            var checking = client.RequireAccountAsync(expected, ct);
            await Reply("account/read", Owner("two"));
            await Fails(checking, CodexIssue.Workspace);
            return;
        }
        if (scenario == "rpc-denied")
        {
            var checking = client.AccountAsync(ct);
            await Send(new { id = (await Read("account/read")).GetProperty("id"), error = new { message = "sensitive-sentinel" } });
            await Fails(checking, CodexIssue.RequestRefused);
            return;
        }
        var login = client.LoginAsync(uri => Check(uri.Host == "auth.openai.com"), ct);
        await Reply("account/read", new { account = (object?)null });
        await Send(new { method = "account/login/completed", @params = new { loginId = "first", success = true } });
        await Reply("account/login/start", new { loginId = "first", type = "chatgpt", authUrl = "https://auth.openai.com/oauth/authorize" });
        await Account();
        Check(await login == expected);
    }
}
