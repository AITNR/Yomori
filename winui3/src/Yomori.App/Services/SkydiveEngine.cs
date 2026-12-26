using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using static Yomori.Services.CodexRpc;

namespace Yomori.Services;

// Windows-only subset of opendyv-auth/backend.rs and opendyv-transceiver/signaling.rs.
// No URL overrides, credential-store scanning, preview flags, redirects or fallback models.
internal sealed record SkydiveEngine(string Workspace, string? Model, string? Effort)
{
    internal string Preference => (Model ?? "") + "/" + (Effort ?? "");
    public override string ToString() => $"Skydive · {Model ?? "服务默认引擎"} · {Effort ?? "默认速度"}";
}

internal sealed class SkydiveBackend : IDisposable
{
    internal const string Primary = "https://chatgpt.com/backend-api/tbo/primary";
    internal const string Signal = "https://chatgpt.com/realtime/sd";
    private readonly HttpClient _http;
    private readonly string _workspace;
    private static CodexFailure InvalidAuth() => new("专用登录的授权格式不兼容，未查询引擎。", CodexIssue.AuthFormat);
    private static CodexFailure Shape() => new("Skydive 响应结构不兼容，无法核实引擎。", CodexIssue.ResponseShape);
    private static CodexFailure Signaling() => new("实时会话或视频协商不匹配，已停止。", CodexIssue.Signaling);

    internal static string RequireAuthorization(JsonElement auth)
    {
        if (Text(auth, "authMethod") != "chatgpt")
            throw new CodexFailure("当前登录方式不支持查询 Skydive 引擎。", CodexIssue.AuthMethod);
        if (Text(auth, "authToken") is not { Length: > 0 } token)
            throw new CodexFailure("未取得专用登录授权，请重新登录。", CodexIssue.AuthMissing);
        return token;
    }

    internal static async Task<SkydiveBackend> OpenAsync(CodexAppServerClient client, CodexAccount account, CancellationToken ct)
    {
        await client.RequireAccountAsync(account, ct);
        var auth = await client.Rpc.RequestAsync("getAuthStatus", new { includeToken = true, refreshToken = false }, ct);
        await client.RequireAccountAsync(account, ct);
        ct.ThrowIfCancellationRequested();
        return new(RequireAuthorization(auth), account.Identity, expectedWorkspace: account.Workspace);
    }

    // Claims are used only for routing and account consistency. The service verifies entitlement.
    private static string ValidateIdentity(string token, string account)
    {
        if (token.Length is < 16 or > 32768 || token.Split('.') is not [_, var payload, _] ||
            !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) throw InvalidAuth();
        var encoded = payload.Replace('-', '+').Replace('_', '/');
        JsonDocument doc;
        try { doc = JsonDocument.Parse(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='))); }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            FailureLog.Write("sky.auth-format", code: (int)CodexIssue.AuthFormat);
            throw InvalidAuth();
        }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidAuth();
            if (!root.TryGetProperty("https://api.openai.com/auth", out var claims) ||
                Text(claims, "chatgpt_account_id") is not { Length: > 0 and <= 128 } workspace ||
                !workspace.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new CodexFailure("无法核实登录工作区，请检查专用登录。", CodexIssue.Workspace);
            if (!root.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number ||
                !exp.TryGetInt64(out var expiry) || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60)
                throw new CodexFailure("授权有效期不足或无法确认，请重新登录。", CodexIssue.AuthExpiry);
            if (string.IsNullOrWhiteSpace(account) || (account != Text(claims, "chatgpt_user_id") && account != Text(claims, "user_id") &&
                !(root.TryGetProperty("https://api.openai.com/profile", out var profile) && account == Text(profile, "email"))))
                throw new CodexFailure("无法确认账号与专用授权属于同一用户，未查询引擎。", CodexIssue.Identity);
            return workspace;
        }
    }

    internal SkydiveBackend(string token, string account, HttpMessageHandler? transport = null, string? expectedWorkspace = null)
    {
        _workspace = ValidateIdentity(token, account);
        if (expectedWorkspace != null && expectedWorkspace != _workspace)
            throw new CodexFailure("专用授权与当前登录工作区不匹配，未查询引擎。", CodexIssue.Workspace);
        _http = new(transport ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10), MaxResponseHeadersLength = 32 }) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.Add("ChatGPT-Account-Id", _workspace);
        _http.DefaultRequestHeaders.Add("X-OpenAI-Product-Sku", "skydive");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Yomori/1.0 (Windows) SkydiveEvents/1");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    // A send attempt does not prove delivery. Keep the deadline active through the bounded body read.
    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken ct, Action? sending = null)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        bool headers = false;
        try
        {
            sending?.Invoke();
            token.ThrowIfCancellationRequested();
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            headers = true;
            token.ThrowIfCancellationRequested();
            if (response.StatusCode != HttpStatusCode.OK) throw ((int)response.StatusCode switch
            {
                401 => new CodexFailure("Skydive 登录已失效，请重新登录。", CodexIssue.Unauthorized),
                403 => new CodexFailure("Skydive 拒绝访问，请核实账号和工作区权限。", CodexIssue.Forbidden),
                429 => new CodexFailure("Skydive 额度或速率受限，本轮已停止。", CodexIssue.RateLimited),
                >= 300 and < 400 => new CodexFailure("Skydive 返回重定向，已停止且未跟随。", CodexIssue.Redirect),
                _ => new CodexFailure("Skydive 返回非预期 HTTP 状态，已停止。", CodexIssue.HttpFailure)
            });
            const int limit = 262144;
            if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException();
            using var stream = await response.Content.ReadAsStreamAsync(token);
            var bytes = new byte[limit + 1];
            int size = 0, read;
            while ((read = await stream.ReadAsync(bytes.AsMemory(size), token)) != 0)
            {
                size += read;
                if (size > limit) throw new InvalidDataException();
            }
            using var doc = JsonDocument.Parse(bytes.AsMemory(0, size), new() { MaxDepth = 24 });
            token.ThrowIfCancellationRequested();
            return doc.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            FailureLog.Write("sky.request-timeout", code: (int)CodexIssue.NetworkTimeout);
            throw new CodexFailure(headers ? "读取 Skydive 响应超时。" : "等待 Skydive 响应超时。", CodexIssue.NetworkTimeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            var issue = headers ? CodexIssue.ResponseBody : CodexIssue.NoResponse;
            FailureLog.Write("sky.request-failed", code: (int)issue);
            throw new CodexFailure(headers ? "Skydive 响应不完整、过大或不是有效 JSON。" : "未收到 Skydive 响应，请检查网络连接。", issue);
        }
    }

    internal async Task<SkydiveEngine[]> DiscoverAsync(CancellationToken ct, Action? sending = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Primary);
        var engines = Parse(await SendAsync(request, ct, sending), _workspace, ct);
        ct.ThrowIfCancellationRequested();
        return engines;
    }

    internal static SkydiveEngine[] Parse(JsonElement root, string workspace, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (root.ValueKind != JsonValueKind.Object) throw Shape();
        root.TryGetProperty("engine", out var e);
        var rows = e.ValueKind == JsonValueKind.Object ? new[] { root, e } : new[] { root };
        string? model = null;
        bool assigned = false;
        var efforts = new List<string>();
        foreach (var row in rows)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in row.EnumerateObject())
            {
                ct.ThrowIfCancellationRequested();
                if (!keys.Add(field.Name)) throw Shape();
                switch (field.Name)
                {
                    case "allowed" or "enabled" or "entitled" when field.Value.ValueKind == JsonValueKind.False:
                        throw new CodexFailure("Skydive 响应明确拒绝本次分配。", CodexIssue.ExplicitDenial);
                    case "allowed" or "enabled" or "entitled" when field.Value.ValueKind != JsonValueKind.True:
                    case "error" when field.Value.ValueKind != JsonValueKind.Null: throw Shape();
                    case "url" or "signaling_url":
                        if (field.Value.ValueKind != JsonValueKind.String) throw Shape();
                        if (!IsSupportedSignal(field.Value))
                            throw new CodexFailure("分配的实时连接地址不受支持，未连接。", CodexIssue.SignalTarget);
                        assigned = true;
                        break;
                    case "default_model" or "model":
                        if (field.Value.ValueKind != JsonValueKind.String) throw Shape();
                        if (field.Value.GetString() is not { Length: > 0 and <= 96 } id || model != null && model != id ||
                            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'))
                            throw new CodexFailure("引擎标识无效或冲突，未选择其他模型。", CodexIssue.EngineModel);
                        model = id;
                        break;
                    case "reasoning_efforts":
                        if (efforts.Count != 0 || field.Value.ValueKind != JsonValueKind.Array) throw Shape();
                        foreach (var entry in field.Value.EnumerateArray())
                        {
                            if (entry.ValueKind != JsonValueKind.String) throw Shape();
                            var level = entry.GetString();
                            if (level is not ("none" or "xlow" or "low" or "medium" or "high" or "xhigh" or "2xhigh" or "3xhigh" or "max"))
                                throw new CodexFailure("引擎返回了不支持的速度选项。", CodexIssue.EngineEffort);
                            if (!efforts.Contains(level)) efforts.Add(level);
                        }
                        if (efforts.Count == 0) throw new CodexFailure("引擎未提供有效速度选项。", CodexIssue.EngineEffort);
                        break;
                }
            }
        }
        if (e.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined)) throw Shape();
        if (!assigned)
        {
            var (shape, evidence) = ClassifyMissingAssignment(root, ct);
            string detail = shape switch
            {
                AssignmentShape.Empty => "服务返回了空对象。",
                AssignmentShape.NestedAddressKey => "其他层级的地址字段未匹配已知引擎地址。",
                AssignmentShape.NestedKnownTarget => "其他层级出现已知地址，但无法确认它是本次引擎分配。",
                AssignmentShape.MultipleCandidates => "其他层级有多个地址字段，无法核实引擎分配。",
                AssignmentShape.NonStringKey => "其他层级的同名字段不是地址字符串。",
                AssignmentShape.OptionsOnly => "识别到模型或速度信息，但缺少引擎地址。",
                AssignmentShape.EngineObject => evidence.HasFlag(AssignmentEvidence.EngineHasFields)
                    ? "找到了引擎对象，但缺少引擎地址。" : "引擎对象为空。",
                AssignmentShape.OtherContainer => "响应包含未识别的对象或列表。",
                _ => "响应中未识别到引擎分配信息。"
            };
            ct.ThrowIfCancellationRequested();
            throw new CodexFailure($"子码 {(int)shape:D2}：{detail}未连接，不能据此判断订阅权限。", CodexIssue.NoAssignment)
                { MissingAssignment = shape, Evidence = evidence };
        }
        return efforts.Count == 0 ? [new(workspace, model, null)] : efforts.Select(x => new SkydiveEngine(workspace, model, x)).ToArray();
    }

    private static bool IsSupportedSignal(JsonElement value) =>
        value.ValueEquals(Signal) || value.ValueEquals("https+skydive-v1://chatgpt.com/realtime/sd");

    // Diagnostic only. The HTTP reader bounds bytes and depth. Inspect all siblings
    // before classifying; even an exact nested match is never an assignment.
    private static (AssignmentShape Shape, AssignmentEvidence Evidence) ClassifyMissingAssignment(
        JsonElement root, CancellationToken ct)
    {
        var flags = AssignmentEvidence.None;
        int items = 0;

        void Visit(JsonElement node, int depth, bool directEngine = false)
        {
            ct.ThrowIfCancellationRequested();
            if (node.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return;
            if (depth > 6) flags |= AssignmentEvidence.BeyondSixLevels;
            if (depth > 1 && !directEngine) flags |= AssignmentEvidence.OtherContainer;
            if (node.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in node.EnumerateArray())
                {
                    items++;
                    Visit(item, depth + 1);
                }
                return;
            }
            foreach (var field in node.EnumerateObject())
            {
                items++;
                if (directEngine) flags |= AssignmentEvidence.EngineHasFields;
                bool isEngine = depth == 1 && field.NameEquals("engine");
                if (isEngine) flags |= AssignmentEvidence.Engine;
                if (depth == 1 || directEngine)
                {
                    if (field.NameEquals("model") || field.NameEquals("default_model") || field.NameEquals("reasoning_efforts"))
                        flags |= AssignmentEvidence.Options;
                }
                else if (field.NameEquals("url") || field.NameEquals("signaling_url"))
                {
                    if (field.Value.ValueKind != JsonValueKind.String) flags |= AssignmentEvidence.NonString;
                    else
                    {
                        if (flags.HasFlag(AssignmentEvidence.NestedString)) flags |= AssignmentEvidence.MultipleStrings;
                        flags |= AssignmentEvidence.NestedString;
                        if (IsSupportedSignal(field.Value)) flags |= AssignmentEvidence.KnownTarget;
                    }
                }
                Visit(field.Value, depth + 1, isEngine);
            }
        }

        Visit(root, 1);
        if (items > 256) flags |= AssignmentEvidence.Over256Items;
        var shape = items == 0 ? AssignmentShape.Empty :
            flags.HasFlag(AssignmentEvidence.MultipleStrings) ? AssignmentShape.MultipleCandidates :
            flags.HasFlag(AssignmentEvidence.KnownTarget) ? AssignmentShape.NestedKnownTarget :
            flags.HasFlag(AssignmentEvidence.NestedString) ? AssignmentShape.NestedAddressKey :
            flags.HasFlag(AssignmentEvidence.Options) ? AssignmentShape.OptionsOnly :
            flags.HasFlag(AssignmentEvidence.Engine) ? AssignmentShape.EngineObject :
            flags.HasFlag(AssignmentEvidence.NonString) ? AssignmentShape.NonStringKey :
            flags.HasFlag(AssignmentEvidence.OtherContainer) ? AssignmentShape.OtherContainer : AssignmentShape.OtherFields;
        return (shape, flags);
    }

    private static bool VideoOnly(string sdp)
    {
        if (sdp.Length is < 10 or > 131072 || !sdp.StartsWith("v=0\r\n", StringComparison.Ordinal) || sdp.Contains('\0')) return false;
        var lines = sdp.Split('\n').Select(x => x.Trim()).ToArray();
        var media = lines.Where(x => x.StartsWith("m=", StringComparison.OrdinalIgnoreCase)).ToArray();
        return media.Length == 2 && media.Any(x => x.StartsWith("m=video ") && !x.StartsWith("m=video 0 ")) &&
            media.Any(x => x.StartsWith("m=application ") && !x.StartsWith("m=application 0 ")) &&
            lines.Any(x => x.StartsWith("a=rtpmap:") && x.EndsWith(" H264/90000", StringComparison.OrdinalIgnoreCase));
    }

    internal async Task<byte[]> ExchangeAsync(SkydiveEngine engine, string sdp, CancellationToken ct)
    {
        if (engine.Workspace != _workspace) throw new CodexFailure("登录工作区已改变，请重新查询引擎。", CodexIssue.Workspace);
        if (!VideoOnly(sdp)) throw Signaling();
        if (!(await DiscoverAsync(ct)).Contains(engine)) throw new CodexFailure("引擎分配已变化，请重新查询。", CodexIssue.EngineChanged);
        var session = new { type = "skydive", model = engine.Model,
            computer = new { platform = "windows", reasoning_effort = engine.Effort } };
        using var request = new HttpRequestMessage(HttpMethod.Post, Signal);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { session, transport = new { type = "webrtc", dcid = 0, sdp } },
            new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        request.Content.Headers.ContentType = new("application/json");
        var answer = await SendAsync(request, ct);
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("transport", out var transport) ||
            transport.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("session", out var accepted) ||
            Text(accepted, "id") is not { Length: > 0 and <= 256 } id || id.Any(char.IsControl) ||
            (accepted.TryGetProperty("type", out _) && Text(accepted, "type") != "skydive") ||
            (engine.Model != null && accepted.TryGetProperty("model", out _) && Text(accepted, "model") != engine.Model) ||
            (transport.TryGetProperty("dcid", out var dcid) && (dcid.ValueKind != JsonValueKind.Number || !dcid.TryGetInt32(out var channel) || channel != 0)) ||
            Text(transport, "type") != "answer" || Text(transport, "sdp") is not string body || !VideoOnly(body)) throw Signaling();
        return JsonSerializer.SerializeToUtf8Bytes(new { id, sdp = body });
    }

    public void Dispose() => _http.Dispose();
}
