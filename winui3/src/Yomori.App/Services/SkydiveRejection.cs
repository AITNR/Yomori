using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yomori.Services;

// Only these enum values can cross the HTTP error boundary. Never attach server text to a failure.
internal enum SkyField
{
    Unknown = 0, Model = 1, Effort = 2, Input = 3, Computer = 4, Platform = 5, Keyboard = 6,
    Inspect = 7, Drawing = 8, Timing = 9, Extensions = 10, Previews = 11, Telemetry = 12,
    Transport = 13, Sdp = 14, DataChannel = 15, Instant = 16, Audio = 17, Video = 18,
    Codec = 19, SessionType = 20, TransportType = 21, Session = 22, Client = 23,
    Ice = 24, Fingerprint = 25, MediaDirection = 26, Workspace = 27, Version = 28
}
internal enum SkyReason { Unknown = 0, Missing = 1, Unsupported = 2, Invalid = 3, Access = 4, Unavailable = 5 }

internal readonly record struct SkydiveRejection(SkyField Field, SkyReason Reason)
{
    internal int Code => (int)Field * 10 + (int)Reason;
    internal string Hint()
    {
        string field = Field switch
        {
            SkyField.Model => "实时模型", SkyField.Effort => "推理强度", SkyField.Input => "初始输入",
            SkyField.Computer => "控制能力", SkyField.Platform => "平台", SkyField.Keyboard => "键盘能力",
            SkyField.Inspect => "画面检查能力", SkyField.Drawing => "绘图能力", SkyField.Timing => "时序能力",
            SkyField.Extensions => "指令扩展", SkyField.Previews => "预览能力", SkyField.Telemetry => "帧遥测",
            SkyField.Transport => "WebRTC 传输", SkyField.Sdp => "SDP 协商", SkyField.DataChannel => "数据通道",
            SkyField.Instant => "快速连接", SkyField.Audio => "音轨", SkyField.Video => "视频轨",
            SkyField.Codec => "视频编码", SkyField.SessionType => "会话类型", SkyField.TransportType => "传输类型",
            SkyField.Session => "会话参数", SkyField.Client => "客户端", SkyField.Ice => "ICE 连接参数",
            SkyField.Fingerprint => "证书指纹", SkyField.MediaDirection => "媒体方向", SkyField.Workspace => "工作区",
            SkyField.Version => "协议版本", _ => "未识别具体字段"
        };
        string reason = Reason switch
        {
            SkyReason.Missing => "缺少必填内容", SkyReason.Unsupported => "不支持的参数或能力",
            SkyReason.Invalid => "格式或取值不符", SkyReason.Access => "服务提示访问受限",
            SkyReason.Unavailable => "服务提示不可用", _ => "请求未被接受"
        };
        return $"{reason}（{field}，诊断 {Code:D3}）。";
    }

    internal static async Task<SkydiveRejection> ReadAsync(HttpContent content, CancellationToken request, CancellationToken caller)
    {
        const int limit = 16 * 1024;
        caller.ThrowIfCancellationRequested();
        if (content.Headers.ContentLength is > limit or 0) return default;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(request, caller);
        budget.CancelAfter(TimeSpan.FromMilliseconds(1500));
        var token = budget.Token;
        var bytes = new byte[limit + 1];
        try
        {
            using var stream = await content.ReadAsStreamAsync(token).WaitAsync(token).ConfigureAwait(false);
            int length = 0;
            while (length <= limit)
            {
                int n = await stream.ReadAsync(bytes.AsMemory(length), token).AsTask().WaitAsync(token).ConfigureAwait(false);
                if (n == 0) break;
                length += n;
            }
            token.ThrowIfCancellationRequested();
            if (length is 0 or > limit || content.Headers.ContentLength is long known && known != length) return default;
            using var doc = JsonDocument.Parse(bytes.AsMemory(0, length), new() { MaxDepth = 8 });
            return Classify(doc.RootElement);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or JsonException or
            InvalidOperationException or FormatException or NotSupportedException or RegexMatchTimeoutException)
        {
            caller.ThrowIfCancellationRequested();
            FailureLog.Write("sky.signal-detail-unavailable", code: 0, level: FailureLog.Level.Info, localOnly: true);
            return default;
        }
        finally { Array.Clear(bytes); }
    }

    private static bool Unique(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array) return node.EnumerateArray().All(Unique);
        if (node.ValueKind != JsonValueKind.Object) return true;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return node.EnumerateObject().All(p => names.Add(p.Name) && Unique(p.Value));
    }

    private static SkyField Parameter(string name) => name switch
    {
        "model" or "session.model" or "sd-fast" => SkyField.Model,
        "reasoning_effort" or "computer.reasoning_effort" or "session.computer.reasoning_effort" => SkyField.Effort,
        "input" or "session.input" or "input_text" or "prompt" => SkyField.Input,
        "computer" or "session.computer" => SkyField.Computer,
        "platform" or "computer.platform" or "session.computer.platform" => SkyField.Platform,
        "keyboard" or "keyboard.keys" or "computer.keyboard" or "computer.keyboard.keys" or "session.computer.keyboard" or "session.computer.keyboard.keys" => SkyField.Keyboard,
        "inspect" or "computer.inspect" or "session.computer.inspect" => SkyField.Inspect,
        "drawing" or "computer.drawing" or "session.computer.drawing" or "session.computer.drawing.supported" => SkyField.Drawing,
        "timing" or "computer.timing" or "session.computer.timing" or "sleep_mode" or "client_monotonic" or "client_action_freshness" => SkyField.Timing,
        "command_extensions" or "computer.command_extensions" or "session.computer.command_extensions" => SkyField.Extensions,
        "previews" or "computer.previews" or "session.computer.previews" or "label_text" => SkyField.Previews,
        "frame_telemetry" or "session.frame_telemetry" => SkyField.Telemetry,
        "transport" or "webrtc" => SkyField.Transport,
        "sdp" or "transport.sdp" or "offer" or "offer_sdp" or "sdp_offer" => SkyField.Sdp,
        "dcid" or "transport.dcid" or "datachannel" or "data_channel" => SkyField.DataChannel,
        "instant_connect" or "transport.instant_connect" => SkyField.Instant,
        "audio" or "audio_track" or "microphone" => SkyField.Audio,
        "video" or "video_track" => SkyField.Video,
        "codec" or "h264" or "h.264" or "profile-level-id" => SkyField.Codec,
        "session.type" => SkyField.SessionType, "transport.type" => SkyField.TransportType,
        "session" => SkyField.Session, "client" or "user-agent" => SkyField.Client,
        "ice" or "candidate" or "ice-ufrag" or "ice-pwd" => SkyField.Ice,
        "fingerprint" or "dtls" => SkyField.Fingerprint, "sendonly" or "recvonly" or "sendrecv" => SkyField.MediaDirection,
        "workspace" or "account" or "chatgpt-account-id" => SkyField.Workspace, "version" => SkyField.Version,
        _ => SkyField.Unknown
    };

    private static SkydiveRejection Classify(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !Unique(root)) return default;
        SkyField field = default;
        SkyReason reason = default;
        bool conflict = false;
        void AddField(SkyField value)
        {
            if (value == SkyField.Unknown) return;
            if (field != SkyField.Unknown && field != value) conflict = true;
            field = value;
        }
        void AddReason(SkyReason value)
        {
            if (reason != SkyReason.Unknown && reason != value) conflict = true;
            reason = value;
        }
        void Describe(string text, bool code)
        {
            string s = text.ToLowerInvariant().Trim();
            if (s is "invalid_request_error" or "invalid_request" or "bad_request" or "validation_error") return;
            string words = s.Replace('_', ' ');
            bool Has(params string[] keys) => keys.Any(k => words.Contains(k, StringComparison.Ordinal));
            if (s is "unsupported_country_region_territory" or "access_denied" or "insufficient_quota") AddReason(SkyReason.Access);
            else if (Has("access denied", "permission denied", "not entitled", "not authorized", "not eligible", "do not have access", "does not have access", "not enabled for", "not allowed for", "insufficient permissions", "forbidden")) AddReason(SkyReason.Access);
            else if (Has("missing", "required", "must provide", "must include", "cannot be empty", "must not be empty", "at least one")) AddReason(SkyReason.Missing);
            else if (Has("unsupported", "not supported", "unknown parameter", "unrecognized", "unexpected field", "extra forbidden", "not permitted", "not allowed")) AddReason(SkyReason.Unsupported);
            else if (Has("not found", "does not exist", "unavailable", "not available", "disabled")) AddReason(SkyReason.Unavailable);
            else if (Has("invalid", "malformed", "parse", "expected", "must be", "must have", "validation", "mismatch", "incorrect", "not valid")) AddReason(SkyReason.Invalid);
            if (code)
            {
                foreach (string prefix in new[] { "invalid_", "missing_", "unsupported_", "unknown_" })
                    if (s.StartsWith(prefix, StringComparison.Ordinal)) AddField(Parameter(s[prefix.Length..]));
                if (s is "model_not_found" or "model_not_available") AddField(SkyField.Model);
                return;
            }
            // In prose, ignore a container name if the same message identifies its child.
            // Independent fields (including conflicting structured paths) still fail closed.
            var mentioned = new HashSet<SkyField>();
            foreach (Match m in Regex.Matches(s, @"[a-z0-9_-]+(?:\.[a-z0-9_-]+)*", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
            {
                var found = Parameter(m.Value);
                if (found != SkyField.Unknown) mentioned.Add(found);
            }
            if (mentioned.Any(f => f is SkyField.Audio or SkyField.Video or SkyField.Codec or SkyField.Ice or
                SkyField.Fingerprint or SkyField.MediaDirection or SkyField.DataChannel)) mentioned.Remove(SkyField.Sdp);
            if (mentioned.Any(f => f is SkyField.Sdp or SkyField.Audio or SkyField.Video or SkyField.Codec or SkyField.Ice or
                SkyField.Fingerprint or SkyField.MediaDirection or SkyField.DataChannel or SkyField.Instant)) mentioned.Remove(SkyField.Transport);
            if (mentioned.Any(f => f is SkyField.Platform or SkyField.Keyboard or SkyField.Inspect or SkyField.Drawing or
                SkyField.Timing or SkyField.Extensions or SkyField.Previews or SkyField.Effort)) mentioned.Remove(SkyField.Computer);
            if (mentioned.Count > 1) mentioned.Remove(SkyField.Session);
            foreach (var found in mentioned) AddField(found);
        }
        void Inspect(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.String) { Describe(item.GetString()!, false); return; }
            if (item.ValueKind != JsonValueKind.Object) { conflict = true; return; }
            foreach (var property in item.EnumerateObject())
            {
                var value = property.Value;
                if (value.ValueKind == JsonValueKind.Null) continue;
                if (property.Name == "loc" && value.ValueKind == JsonValueKind.Array)
                {
                    var parts = value.EnumerateArray().Where(x => x.ValueKind != JsonValueKind.Number).Select(x => x.GetString()).ToList();
                    if (parts.FirstOrDefault() == "body") parts.RemoveAt(0);
                    var path = Parameter(string.Join(".", parts));
                    if (path == SkyField.Unknown) conflict = true;
                    AddField(path);
                }
                else if (property.Name is "param" or "parameter" or "field")
                {
                    string param = value.GetString() ?? "";
                    if (param.Length == 0) continue;
                    var path = Parameter(param);
                    if (path == SkyField.Unknown) conflict = true;
                    AddField(path);
                }
                else if ((property.Name is "code" or "type" or "message" or "msg" or "error_description") && value.ValueKind == JsonValueKind.String)
                    Describe(value.GetString()!, property.Name is "code" or "type");
            }
        }
        Inspect(root);
        foreach (string key in new[] { "error", "detail", "errors" })
        {
            if (!root.TryGetProperty(key, out var detail) || detail.ValueKind == JsonValueKind.Null) continue;
            if (detail.ValueKind == JsonValueKind.Array)
                foreach (var row in detail.EnumerateArray()) Inspect(row);
            else Inspect(detail);
        }
        return conflict ? default : new(field, reason);
    }
}
