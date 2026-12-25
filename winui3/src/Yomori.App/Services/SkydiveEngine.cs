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
    private static CodexFailure Denied() => new("无法核实 Skydive 专用授权或引擎，请刷新账号和访问权限。不会改用普通模型。");

    internal static async Task<SkydiveBackend> OpenAsync(CodexAppServerClient client, string account, CancellationToken ct)
    {
        if (await client.AccountAsync(ct) != account) throw Denied();
        var auth = await client.Rpc.RequestAsync("getAuthStatus", new { includeToken = true, refreshToken = false }, ct);
        if (Text(auth, "authMethod") != "chatgpt" || Text(auth, "authToken") is not string token ||
            await client.AccountAsync(ct) != account) throw Denied();
        ct.ThrowIfCancellationRequested();
        return new(token, account, new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10), MaxResponseHeadersLength = 32 });
    }

    // Claims are used only for routing and account consistency. The service verifies entitlement.
    internal SkydiveBackend(string token, string account, HttpMessageHandler transport)
    {
        if (token.Length is < 16 or > 32768 || token.Split('.') is not [_, var payload, _] ||
            !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) throw Denied();
        var encoded = payload.Replace('-', '+').Replace('_', '/');
        using var doc = JsonDocument.Parse(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '=')));
        var root = doc.RootElement;
        if (!root.TryGetProperty("https://api.openai.com/auth", out var claims) ||
            Text(claims, "chatgpt_account_id") is not { Length: > 0 and <= 128 } workspace ||
            !workspace.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            !root.TryGetProperty("exp", out var exp) || !exp.TryGetInt64(out var expiry) || expiry <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60 ||
            string.IsNullOrWhiteSpace(account) || (account != Text(claims, "chatgpt_user_id") && account != Text(claims, "user_id") &&
            !(root.TryGetProperty("https://api.openai.com/profile", out var profile) && account == Text(profile, "email")))) throw Denied();
        _workspace = workspace;
        _http = new(transport) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 262144 };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.Add("ChatGPT-Account-Id", workspace);
        _http.DefaultRequestHeaders.Add("X-OpenAI-Product-Sku", "skydive");
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Yomori/1.0 (Windows) SkydiveEvents/1");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    private async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
        if (response.StatusCode != HttpStatusCode.OK) throw new CodexFailure((int)response.StatusCode switch
        {
            401 => "Skydive 登录已失效，请重新登录。",
            403 => "Skydive 拒绝访问，请核实账号和工作区权限。",
            429 => "Skydive 额度或速率受限，本轮已停止。",
            _ => "Skydive 未接受请求，不跟随重定向或切换模型。"
        });
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct), new() { MaxDepth = 24 });
        ct.ThrowIfCancellationRequested();
        return doc.RootElement.Clone();
    }

    internal async Task<SkydiveEngine[]> DiscoverAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Primary);
        return Parse(await SendAsync(request, ct), _workspace);
    }

    internal static SkydiveEngine[] Parse(JsonElement root, string workspace)
    {
        if (root.ValueKind != JsonValueKind.Object) throw Denied();
        if (root.TryGetProperty("engine", out var e) && e.ValueKind != JsonValueKind.Object) throw Denied();
        var rows = e.ValueKind == JsonValueKind.Object ? new[] { root, e } : new[] { root };
        string? model = null;
        bool assigned = false;
        var efforts = new List<string>();
        foreach (var row in rows)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in row.EnumerateObject())
            {
                if (!keys.Add(field.Name)) throw Denied();
                switch (field.Name)
                {
                    case "allowed" or "enabled" or "entitled" when field.Value.ValueKind != JsonValueKind.True: throw Denied();
                    case "error" when field.Value.ValueKind != JsonValueKind.Null: throw Denied();
                    case "url" or "signaling_url":
                        if (field.Value.GetString() is not (Signal or "https+skydive-v1://chatgpt.com/realtime/sd")) throw Denied();
                        assigned = true;
                        break;
                    case "default_model" or "model":
                        if (field.Value.GetString() is not { Length: > 0 and <= 96 } id || model != null && model != id ||
                            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) throw Denied();
                        model = id;
                        break;
                    case "reasoning_efforts":
                        if (efforts.Count != 0 || field.Value.ValueKind != JsonValueKind.Array) throw Denied();
                        foreach (var entry in field.Value.EnumerateArray())
                        {
                            var level = entry.GetString();
                            if (level is not ("none" or "xlow" or "low" or "medium" or "high" or "xhigh" or "2xhigh" or "3xhigh" or "max")) throw Denied();
                            if (!efforts.Contains(level)) efforts.Add(level);
                        }
                        if (efforts.Count == 0) throw Denied();
                        break;
                }
            }
        }
        if (!assigned) throw Denied();
        return efforts.Count == 0 ? [new(workspace, model, null)] : efforts.Select(x => new SkydiveEngine(workspace, model, x)).ToArray();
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
        if (engine.Workspace != _workspace || !VideoOnly(sdp)) throw Denied();
        if (!(await DiscoverAsync(ct)).Contains(engine)) throw Denied();
        var session = new { type = "skydive", model = engine.Model,
            computer = new { platform = "windows", reasoning_effort = engine.Effort } };
        using var request = new HttpRequestMessage(HttpMethod.Post, Signal);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { session, transport = new { type = "webrtc", dcid = 0, sdp } },
            new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        request.Content.Headers.ContentType = new("application/json");
        var answer = await SendAsync(request, ct);
        var transport = answer.GetProperty("transport");
        var accepted = answer.GetProperty("session");
        if (Text(accepted, "id") is not { Length: > 0 and <= 256 } id || id.Any(char.IsControl) ||
            (accepted.TryGetProperty("type", out _) && Text(accepted, "type") != "skydive") ||
            (engine.Model != null && accepted.TryGetProperty("model", out _) && Text(accepted, "model") != engine.Model) ||
            (transport.TryGetProperty("dcid", out var dcid) && dcid.GetInt32() != 0) ||
            Text(transport, "type") != "answer" || Text(transport, "sdp") is not string body || !VideoOnly(body)) throw Denied();
        return JsonSerializer.SerializeToUtf8Bytes(new { id, sdp = body });
    }

    public void Dispose() => _http.Dispose();
}
