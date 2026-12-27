using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using static Yomori.Services.CodexRpc;

namespace Yomori.Services;

// Wire reference: MARYCOMPLEX/OpenDive a5ab2084, src/net/signaling.rs (MIT).
// One fixed authenticated origin, explicitly scoped media. No catalog, account rotation or HTTP fallback.
internal sealed record SkydiveEngine(string Workspace, string Model, string Effort)
{
    internal static void Validate(string model, string effort)
    {
        if (model is not { Length: >= 4 and <= 64 } || !model.StartsWith("sd-", StringComparison.Ordinal) ||
            !model.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new CodexFailure("请在设置中填写 Skydive 模型，例如 sd-fast。", CodexIssue.EngineModel);
        if (effort is not ("low" or "medium" or "high"))
            throw new CodexFailure("请选择低、中或高推理强度。", CodexIssue.EngineEffort);
    }
    public override string ToString() => $"{Model} · {Effort}";
}

internal sealed class SkydiveBackend : IDisposable
{
    internal const string Signal = "https://chatgpt.com/realtime/sd";
    private readonly HttpClient _http;
    private readonly string _workspace;
    private static CodexFailure InvalidAuth() => new("专用登录的授权格式不兼容，未建立连接。", CodexIssue.AuthFormat);
    private static CodexFailure Shape() => new("Skydive 响应结构不兼容，无法核实引擎。", CodexIssue.ResponseShape);
    private static CodexFailure Signaling(int stage = 1)
    {
        FailureLog.Write("sky.signal-validation", code: stage, level: FailureLog.Level.Warning, localOnly: true);
        string reason = stage switch
        {
            2 => "服务应答缺少可核实的会话或传输信息。",
            3 => "服务应答的会话、模型或数据通道不匹配。",
            _ => "本地连接请求不符合实时协商要求，未发送。"
        };
        return new CodexFailure(reason, CodexIssue.Signaling);
    }

    internal static string RequireAuthorization(JsonElement auth)
    {
        if (Text(auth, "authMethod") != "chatgpt")
            throw new CodexFailure("当前登录方式不支持 Skydive 实时连接。", CodexIssue.AuthMethod);
        if (Text(auth, "authToken") is not { Length: > 0 } token)
            throw new CodexFailure("未取得专用登录授权，请重新登录。", CodexIssue.AuthMissing);
        return token;
    }

    internal static async Task<SkydiveBackend> OpenAsync(CodexAppServerClient client, CodexAccount account, CancellationToken ct)
    {
        account.RequireWorkspace();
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
                throw new CodexFailure("无法确认账号与专用授权属于同一用户，未建立连接。", CodexIssue.Identity);
            return workspace;
        }
    }

    internal SkydiveBackend(string token, string account, HttpMessageHandler? transport = null, string? expectedWorkspace = null)
    {
        _workspace = ValidateIdentity(token, account);
        if (expectedWorkspace != null && expectedWorkspace != _workspace)
            throw new CodexFailure("专用授权与当前登录工作区不匹配，未建立连接。", CodexIssue.Workspace);
        _http = new(transport ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10), MaxResponseHeadersLength = 32 }) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.Add("ChatGPT-Account-Id", _workspace);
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
            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                // Neither the reason phrase nor the response body is safe to log or display.
                FailureLog.Write("sky.signal-http", code: status, level: FailureLog.Level.Warning);
                var (issue, hint) = status switch
                {
                    401 => (CodexIssue.Unauthorized, "登录已失效，请重新登录。"),
                    403 => (CodexIssue.Forbidden, "访问被拒绝，请核实账号和工作区权限。"),
                    429 => (CodexIssue.RateLimited, "额度或速率受限，本轮已停止。"),
                    >= 300 and < 400 => (CodexIssue.Redirect, "收到重定向，未跟随。"),
                    400 or 422 => (CodexIssue.HttpFailure, "连接请求未被接受，请核对实时模型和协商参数。"),
                    >= 500 and < 600 => (CodexIssue.HttpFailure, "实时服务或上游网关出错，本轮已停止。"),
                    _ => (CodexIssue.HttpFailure, "实时连接请求未被接受，本轮已停止。")
                };
                if (status is 400 or 422)
                {
                    var detail = await SkydiveRejection.ReadAsync(response.Content, token, ct);
                    ct.ThrowIfCancellationRequested();
                    FailureLog.Write("sky.signal-detail", code: detail.Code, level: FailureLog.Level.Warning, localOnly: true);
                    if (detail.Code == 0)
                    {
                        void Local(string name, int value) => FailureLog.Write(name, code: value, level: FailureLog.Level.Info, localOnly: true);
                        Local("sky.signal-form", (int)detail.Form);
                        Local("sky.signal-parameters", detail.Parameters);
                        Local("sky.signal-mentions", detail.Mentions);
                        Local("sky.signal-reasons", detail.Reasons);
                        Local("sky.signal-features", detail.Features);
                    }
                    hint = detail.Hint();
                }
                throw new CodexFailure($"Skydive 信令 HTTP {status}：{hint}", issue);
            }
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

    // Keep diagnostics numeric. Never include SDP, addresses, payloads or peer messages.
    internal enum MediaIssue { None, Syntax, Sections, SessionDirection, Port, AudioDirection, AudioSource,
        Opus, VideoDirection, H264, DataChannel, AudioDisabled }

    internal static bool ValidMedia(string sdp, bool answer, bool voice = false) =>
        InspectMedia(sdp, answer, voice) == MediaIssue.None;

    internal static MediaIssue InspectMedia(string sdp, bool answer, bool voice)
    {
        if (sdp.Length is < 10 or > 131072 || !sdp.StartsWith("v=0\r\n", StringComparison.Ordinal) || sdp.Contains('\0'))
            return MediaIssue.Syntax;
        var sections = sdp.Replace("\r\n", "\n").Split("\nm=", StringSplitOptions.None);
        if (sections.Length != 4 || sections.Any(section => section.Contains('\r'))) return MediaIssue.Sections;
        static bool Direction(string line) => line is "a=inactive" or "a=sendrecv" or "a=recvonly" or "a=sendonly";
        if (sections[0].Split('\n').Any(line => Direction(line.Trim()))) return MediaIssue.SessionDirection;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string section in sections.Skip(1))
        {
            var lines = section.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0 || lines.Any(l => l.StartsWith("m=", StringComparison.OrdinalIgnoreCase))) return MediaIssue.Syntax;
            var media = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (media.Length < 4 || !seen.Add(media[0])) return MediaIssue.Sections;
            if (!media[1].All(char.IsAsciiDigit) || !ushort.TryParse(media[1], out var port)) return MediaIssue.Port;
            if (port == 0 && !(answer && !voice && media[0] == "audio"))
                return media[0] == "audio" ? MediaIssue.AudioDisabled : MediaIssue.Port;
            var directions = lines.Where(Direction).ToArray();
            bool HasCodec(string codec) => lines.Any(l => l.StartsWith("a=rtpmap:", StringComparison.Ordinal) &&
                l[9..].Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries) is [var pt, var format] &&
                pt.All(char.IsAsciiDigit) && media.Skip(3).Contains(pt) && format.Equals(codec, StringComparison.OrdinalIgnoreCase));
            switch (media[0])
            {
                case "audio":
                    string expected = !voice ? "a=inactive" : answer ? "a=recvonly" : "a=sendonly";
                    if (directions.Length != 1 || directions[0] != expected) return MediaIssue.AudioDirection;
                    if ((!voice || answer) && lines.Any(l => l.StartsWith("a=msid:", StringComparison.OrdinalIgnoreCase) ||
                        l.StartsWith("a=ssrc", StringComparison.OrdinalIgnoreCase))) return MediaIssue.AudioSource;
                    if (port != 0 && !HasCodec("opus/48000/2")) return MediaIssue.Opus;
                    break;
                case "video":
                    if (directions.Length != 1 || directions[0] != (answer ? "a=recvonly" : "a=sendonly")) return MediaIssue.VideoDirection;
                    if (!HasCodec("H264/90000")) return MediaIssue.H264;
                    break;
                case "application":
                    if (!media.Skip(3).Contains("webrtc-datachannel")) return MediaIssue.DataChannel;
                    break;
                default: return MediaIssue.Sections;
            }
        }
        return seen.Count == 3 ? MediaIssue.None : MediaIssue.Sections;
    }

    private static CodexFailure InvalidAnswer(MediaIssue issue, bool voice)
    {
        int reason = (voice ? 420 : 400) + (int)issue;
        FailureLog.Write("sky.signal-validation", code: reason, level: FailureLog.Level.Warning, localOnly: true);
        string detail = issue switch
        {
            MediaIssue.AudioDirection => "音频方向与本轮授权不符",
            MediaIssue.AudioSource => "应答包含不允许的音频源",
            MediaIssue.AudioDisabled => "服务未接受语音轨道",
            MediaIssue.Opus => "未协商到匹配的 Opus 音频格式",
            MediaIssue.VideoDirection => "视频方向不匹配",
            MediaIssue.H264 => "未协商到匹配的 H.264 视频格式",
            MediaIssue.DataChannel => "缺少 WebRTC 数据通道",
            MediaIssue.Port => "媒体端口不可用",
            MediaIssue.SessionDirection => "存在不明确的会话级媒体方向",
            _ => "媒体描述不完整或包含重复区段"
        };
        string hint = voice && issue is MediaIssue.AudioDirection or MediaIssue.AudioSource or MediaIssue.AudioDisabled or MediaIssue.Opus
            ? "可关闭本轮语音，重新预览后用文字启动。" : "未应用应答，请保留诊断码。";
        return new CodexFailure($"实时应答 {reason}：{detail}。{hint}", CodexIssue.Signaling);
    }

    internal async Task<byte[]> ExchangeAsync(SkydiveEngine engine, string sdp, string? task, CancellationToken ct, Action? authorize = null, bool voice = false, bool supervised = false, bool console = false)
    {
        if (engine.Workspace != _workspace) throw new CodexFailure("登录工作区已改变，请重新核对账号。", CodexIssue.Workspace);
        if ((console && (!supervised || task != null || authorize == null)) || (voice && task == null && !console) || !ValidMedia(sdp, answer: false, voice: voice)) throw Signaling();
        SkydiveEngine.Validate(engine.Model, engine.Effort);
        if (task != null && (string.IsNullOrWhiteSpace(task) || task.Length > (supervised ? 1500 : 1000) || authorize == null)) throw Signaling();
        object[] input = task == null ? [] : [new { type = "message", role = "user",
            content = new[] { new { type = "input_text", text = task } } }];
        var session = new { type = "skydive", model = engine.Model, frame_telemetry = true, input,
            computer = new { platform = "windows", reasoning_effort = engine.Effort,
                keyboard = new { keys = supervised ? SkydiveCommands.AllowedKeys : new[] { "right" } }, previews = new[] { "label_text" } } };
        using var request = new HttpRequestMessage(HttpMethod.Post, Signal);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { session, transport = new { type = "webrtc", dcid = 0, sdp, instant_connect = true } },
            new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        request.Content.Headers.ContentType = new("application/json");
        var answer = await SendAsync(request, ct, authorize);
        static void ObjectCheck(JsonElement obj)
        {
            if (obj.ValueKind != JsonValueKind.Object) throw Shape();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in obj.EnumerateObject())
            {
                if (!names.Add(field.Name)) throw Shape();
                if ((field.Name is "allowed" or "enabled" or "entitled") && field.Value.ValueKind != JsonValueKind.True ||
                    field.Name == "error" && field.Value.ValueKind != JsonValueKind.Null)
                    throw new CodexFailure("服务未接受本次实时会话。", CodexIssue.ExplicitDenial);
            }
        }
        ObjectCheck(answer);
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("transport", out var transport) ||
            transport.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("session", out var accepted) ||
            Text(accepted, "id") is not { Length: > 0 and <= 256 } id || id.Any(char.IsControl) ||
            Text(transport, "sdp") is not string body) throw Signaling(2);
        if ((accepted.TryGetProperty("type", out _) && Text(accepted, "type") != "skydive") ||
            (accepted.TryGetProperty("model", out _) && Text(accepted, "model") != engine.Model) ||
            (transport.TryGetProperty("dcid", out var dcid) && (dcid.ValueKind != JsonValueKind.Number || !dcid.TryGetInt32(out var channel) || channel != 0)) ||
            (transport.TryGetProperty("type", out _) && Text(transport, "type") is not ("answer" or "webrtc"))) throw Signaling(3);
        var mediaIssue = InspectMedia(body, answer: true, voice);
        if (mediaIssue != MediaIssue.None) throw InvalidAnswer(mediaIssue, voice);
        ObjectCheck(accepted);
        ObjectCheck(transport);
        ct.ThrowIfCancellationRequested();
        return JsonSerializer.SerializeToUtf8Bytes(new { id, sdp = body, model = engine.Model });
    }

    public void Dispose() => _http.Dispose();
}
