using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using static Yomori.Services.CodexRpc;

namespace Yomori.Services;

// Only for equality checks across app-server processes. Never serialize or log this binding.
internal sealed record CodexAccount(string Identity, string? Workspace)
{
    public override string ToString() => "ChatGPT";
    internal void RequireWorkspace()
    {
        if (Workspace == null) throw new CodexFailure("尚未确认登录工作区，请稍后重新查询。未共享画面。", CodexIssue.Workspace);
    }
}

// One dedicated local process per operation. No cmd.exe, inherited API credentials or shared Codex home.
internal sealed class CodexAppServerClient : IDisposable
{
    internal const string Version = "0.173.0";
    // Recheck the outbound tool list against a loopback provider before adding another CLI build.
    private const string WindowsX64 = "CA2AD541683B3743E62BC3FB8B4D226BB4B88B555314E902A9851B45DD5FCAF7";
    internal static readonly string[] Disabled = ("apps shell_tool shell_snapshot plugins browser_use browser_use_external computer_use " +
        "hooks image_generation multi_agent multi_agent_v2 unified_exec view_image skill_search goals tool_suggest code_mode " +
        "enable_request_compression in_app_local_automation default_mode_request_user_input remote_plugin memories " +
        "skill_mcp_dependency_install plugin_sharing in_app_browser request_permissions_tool tool_search multi_agent_v2_dynamic_tools").Split(' ');
    internal readonly CodexRpc Rpc;
    private readonly string _cwd;
    internal CodexAppServerClient(CodexRpc rpc, string cwd) => (Rpc, _cwd) = (rpc, cwd);

    private static Process Launch(string home, string cwd)
    {
        string npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules", "@openai", "codex");
        const string vendor = @"vendor\x86_64-pc-windows-msvc\bin\codex.exe";
        string[] candidates = [Path.Combine(npm, "node_modules", "@openai", "codex-win32-x64", vendor),
            Path.Combine(npm, vendor), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "Codex", "codex.exe")];
        Directory.CreateDirectory(home);
        foreach (var name in new[] { "config.toml", "AGENTS.md", "hooks.json", "plugins", "rules" })
            if (Path.Exists(Path.Combine(home, name))) throw IsolationError();
        string skills = Path.Combine(home, "skills");
        if (Directory.Exists(skills) && Directory.EnumerateFileSystemEntries(skills).Any(p => Path.GetFileName(p) != ".system"))
            throw IsolationError();
        Directory.CreateDirectory(cwd);
        foreach (var exe in candidates)
        {
            if (!File.Exists(exe)) continue;
            using var image = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Convert.ToHexString(SHA256.HashData(image)) != WindowsX64) continue;
            var start = new ProcessStartInfo(exe) { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Environment.Clear();
            foreach (string key in "SystemRoot WINDIR USERNAME USERPROFILE LOCALAPPDATA APPDATA TEMP TMP PROGRAMDATA COMSPEC SYSTEMDRIVE".Split(' '))
                if (Environment.GetEnvironmentVariable(key) is string value) start.Environment[key] = value;
            start.Environment["PATH"] = Environment.SystemDirectory;
            start.Environment["CODEX_HOME"] = home;
            foreach (string arg in new[] { "app-server", "--listen", "stdio://" }) start.ArgumentList.Add(arg);
            foreach (string config in new[] { "model_provider=\"openai\"", "web_search=\"disabled\"", "cli_auth_credentials_store=\"file\"",
                "analytics.enabled=false", "check_for_update_on_startup=false", "history.persistence=\"none\"" }
                .Concat(Disabled.Select(feature => $"features.{feature}=false")))
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(config);
            }
            return Process.Start(start) ?? throw new CodexFailure("无法启动 Codex。");
        }
        throw new CodexFailure($"需要已核验的 Windows x64 Codex CLI {Version}（npm 默认全局安装），未启动其他版本。");
    }

    internal static async Task<CodexAppServerClient> StartAsync(CancellationToken ct)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Yomori", "Codex");
        string home = Path.Combine(root, "home"), cwd = Path.Combine(root, "work", Guid.NewGuid().ToString("N"));
        CodexAppServerClient? client = null;
        try
        {
            var process = await Task.Run(() => Launch(home, cwd), ct);
            client = new CodexAppServerClient(new CodexRpc(process), cwd);
            var hello = await client.Rpc.RequestAsync("initialize", new { clientInfo = new { name = "yomori", title = "Yomori", version = "1.0.0" },
                capabilities = new { experimentalApi = true } }, ct);
            if (!string.Equals(Text(hello, "codexHome"), home, StringComparison.OrdinalIgnoreCase)) throw IsolationError();
            await client.Rpc.InitializedAsync(ct);
            await client.VerifyAsync(ct);
            return client;
        }
        catch
        {
            if (!ct.IsCancellationRequested) FailureLog.Write("codex.start-or-config");
            if (client != null) client.Dispose(); else RemoveEmpty(cwd);
            throw;
        }
    }

    private static CodexFailure IsolationError() => new("无法核实 Codex 工具或账户隔离，已停止。请检查专用配置和 CLI 版本。", CodexIssue.Isolation);
    internal static void VerifyConfig(JsonElement config)
    {
        bool Set(string key) => config.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null &&
            !(v.ValueKind == JsonValueKind.Object && !v.EnumerateObject().Any());
        if (Text(config, "model_provider") != "openai" || Text(config, "web_search") != "disabled" ||
            new[] { "mcp_servers", "plugins", "hooks", "openai_base_url", "model_providers", "developer_instructions", "instructions",
                "model_instructions_file", "notify" }.Any(Set) || Text(config, "chatgpt_base_url") != "https://chatgpt.com/backend-api/" ||
            !config.TryGetProperty("features", out var flags) ||
            Disabled.Any(f => !flags.TryGetProperty(f, out var on) || on.ValueKind != JsonValueKind.False)) throw IsolationError();
    }

    internal async Task VerifyAsync(CancellationToken ct)
    {
        VerifyConfig((await Rpc.RequestAsync("config/read", new { }, ct)).GetProperty("config"));
        var servers = await Rpc.RequestAsync("mcpServerStatus/list", new { }, ct);
        if (servers.GetProperty("data").GetArrayLength() != 0 || Text(servers, "nextCursor") != null) throw IsolationError();
    }

    internal async Task<CodexAccount?> AccountAsync(CancellationToken ct)
    {
        var result = await Rpc.RequestAsync("account/read", new { refreshToken = false }, ct);
        var account = result.GetProperty("account");
        if (account.ValueKind == JsonValueKind.Null) return null;
        if (Text(account, "type") != "chatgpt") throw IsolationError();
        var identity = Text(result, "userId") ?? Text(account, "email");
        if (string.IsNullOrWhiteSpace(identity)) throw IsolationError();
        string? workspace = null;
        if (result.TryGetProperty("workspaceRouting", out var routing) && routing.ValueKind != JsonValueKind.Null)
        {
            workspace = Text(routing, "chatgptAccountId");
            if (workspace is not { Length: > 0 and <= 128 } || !workspace.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new CodexFailure("无法核实登录工作区，请重新查询。", CodexIssue.Workspace);
        }
        return new CodexAccount(identity, workspace);
    }

    internal static Uri LoginAddress(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != "auth.openai.com" ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/oauth/authorize") throw IsolationError();
        return uri;
    }

    internal async Task<CodexAccount> LoginAsync(Action<Uri> openBrowser, CancellationToken ct)
    {
        if (await AccountAsync(ct) is { } current) return current;
        var result = await Rpc.RequestAsync("account/login/start", new { type = "chatgpt" }, ct);
        var loginId = Text(result, "loginId");
        if (Text(result, "type") != "chatgpt" || string.IsNullOrEmpty(loginId)) throw IsolationError();
        try
        {
            ct.ThrowIfCancellationRequested();
            openBrowser(LoginAddress(Text(result, "authUrl")));
            while (true)
            {
                var evt = await Rpc.NextAsync(ct);
                if (Text(evt, "method") != "account/login/completed") throw IsolationError();
                var p = evt.GetProperty("params");
                if (Text(p, "loginId") != loginId) continue;
                if (p.GetProperty("success").GetBoolean() && await AccountAsync(ct) is { } account) return account;
                throw new CodexFailure("登录未完成，请重试。");
            }
        }
        catch
        {
            if (!ct.IsCancellationRequested) FailureLog.Write("codex.login-incomplete", level: FailureLog.Level.Warning);
            await BestEffortAsync("account/login/cancel", new { loginId });
            throw;
        }
    }

    internal async Task LogoutAsync(CodexAccount expected, CancellationToken ct)
    {
        await RequireAccountAsync(expected, ct);
        await Rpc.RequestAsync("account/logout", new { }, ct);
        if (await AccountAsync(ct) != null) throw new CodexFailure("未能确认注销，请重试。");
    }

    internal async Task RequireAccountAsync(CodexAccount expected, CancellationToken ct)
    {
        var actual = await AccountAsync(ct);
        if (actual == null || actual.Identity != expected.Identity)
            throw new CodexFailure("登录已失效或账号发生变化，请核对专用登录后重新查询和预览。", CodexIssue.AccountChanged);
        if (actual.Workspace != expected.Workspace)
            throw new CodexFailure("登录工作区发生变化，已停止。请重新查询和预览。", CodexIssue.Workspace);
    }

    // The caller just read the account. Do not publish a catalog fetched across an account change.
    internal async Task<string[]> ReadCatalogAsync(CodexAccount account, CancellationToken ct)
    {
        account.RequireWorkspace();
        var models = await ModelsAsync(ct);
        await RequireAccountAsync(account, ct);
        return models;
    }

    // Interactive subscription turns cannot use batch-only catalog entries.
    internal static bool InteractiveModelId(string id) => id.Length is > 0 and <= 128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '~' or '.' or '_' or ':' or '/' or '-') &&
        !id.EndsWith("-batch", StringComparison.OrdinalIgnoreCase) &&
        !id.EndsWith(":batch", StringComparison.OrdinalIgnoreCase) &&
        !id.EndsWith("/batch", StringComparison.OrdinalIgnoreCase);

    internal async Task<string[]> ModelsAsync(CancellationToken ct)
    {
        string? cursor = null;
        var models = new List<string>();
        for (int page = 0; page < 16; page++)
        {
            var response = await Rpc.RequestAsync("model/list", new { cursor, limit = 100, includeHidden = false }, ct);
            foreach (var row in response.GetProperty("data").EnumerateArray())
            {
                if (row.TryGetProperty("hidden", out var hidden) && hidden.GetBoolean() ||
                    !row.TryGetProperty("inputModalities", out var modes) || !modes.EnumerateArray().Any(m => m.GetString() == "image") ||
                    Text(row, "model") is not string id || !InteractiveModelId(id) || models.Contains(id)) continue;
                if (row.TryGetProperty("isDefault", out var primary) && primary.GetBoolean()) models.Insert(0, id);
                else models.Add(id);
            }
            cursor = Text(response, "nextCursor");
            if (string.IsNullOrEmpty(cursor)) return models.ToArray();
        }
        throw new CodexFailure("模型列表分页异常。", CodexIssue.Catalog);
    }

    internal async Task<string> OpenThreadAsync(CodexAccount account, string model, object[] tools, string instructions, CancellationToken ct)
    {
        await RequireAccountAsync(account, ct);
        if (!(await ReadCatalogAsync(account, ct)).Contains(model))
            throw new CodexFailure("所选视觉模型已不可用，请刷新账号和模型后重新选择。", CodexIssue.ModelUnavailable);
        var response = await Rpc.RequestAsync("thread/start", new { model, modelProvider = "openai", ephemeral = true, cwd = _cwd,
            sandbox = "read-only", approvalPolicy = "never", environments = Array.Empty<object>(), allowProviderModelFallback = false,
            baseInstructions = instructions, dynamicTools = tools }, ct);
        var thread = response.GetProperty("thread");
        var sandbox = response.GetProperty("sandbox");
        if (Text(response, "modelProvider") != "openai" || Text(response, "model") != model || Text(thread, "cliVersion") != Version ||
            Text(response, "approvalPolicy") != "never" || Text(sandbox, "type") != "readOnly" || sandbox.GetProperty("networkAccess").GetBoolean() ||
            !string.Equals(Text(response, "cwd"), _cwd, StringComparison.OrdinalIgnoreCase) || !thread.GetProperty("ephemeral").GetBoolean() ||
            thread.GetProperty("environments").GetArrayLength() != 0 || response.GetProperty("instructionSources").GetArrayLength() != 0 ||
            response.GetProperty("runtimeWorkspaceRoots").GetArrayLength() != 0 || Text(thread, "id") is not { Length: > 0 } id) throw IsolationError();
        await VerifyAsync(ct);
        return id;
    }

    internal async Task BestEffortAsync(string method, object data)
    {
        using var deadline = new CancellationTokenSource(1000);
        try { await Rpc.RequestAsync(method, data, deadline.Token); }
        catch { FailureLog.Write("codex.interrupt-unconfirmed", level: FailureLog.Level.Warning); }
    }

    private static void RemoveEmpty(string cwd)
    {
        try { if (Directory.Exists(cwd)) Directory.Delete(cwd, false); }
        catch { FailureLog.Write("codex.remove-workdir", level: FailureLog.Level.Warning); }
    }
    public void Dispose() { Rpc.Dispose(); RemoveEmpty(_cwd); }
}
