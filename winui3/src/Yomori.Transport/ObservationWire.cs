using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("Yomori.Web")]
[assembly: InternalsVisibleTo("Yomori.Lan")]
[assembly: InternalsVisibleTo("WebApiChecks")]
[assembly: InternalsVisibleTo("WebSignalingChecks")]
[assembly: InternalsVisibleTo("WebObservationPipeChecks")]
[assembly: InternalsVisibleTo("WebMediaChecks")]

namespace Yomori.Transport;

// One local duplex pipe per WSS. No Host commands, window identifiers, approval IDs,
// or media. Neither the fresh binding nor the pipe sequence is a browser field.
internal sealed record ObservationHello(Guid Workspace, Guid Epoch, int Version, string Build, int WebPid, int BridgePid);
internal sealed record ObservationBind(Guid ConnectionId, string Cookie, string Peer)
{
    public override string ToString() => nameof(ObservationBind);
}
internal sealed record ObservationGrant(Guid ConnectionId, Guid Binding, Guid DeviceId, string DeviceName,
    string[] Channels, DateTimeOffset ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Input = false);
internal sealed record ObservationMessage(Guid Binding, long Sequence, string Type, string? Value = null, uint? Timestamp = null,
    int? Key = null, bool? Shift = null, Guid? Operation = null, long? Step = null, double? X = null, double? Y = null,
    bool? Ok = null, bool? Released = null, int? Port = null, long? ReceivedAt = null)
{
    public override string ToString() => nameof(ObservationMessage);

    // Flat, closed shapes on both sides of the trust boundary. Step is a browser action
    // number. Sequence on asynchronous events refers to the original inputRequest pipe call.
    internal bool InputCommand => Type switch
    {
        "inputRequest" => Timestamp.HasValue && Shift.HasValue && Key.HasValue &&
            this == new ObservationMessage(Binding, Sequence, Type, Value, Timestamp, Key, Shift) && (Value switch
            {
                "key" => Key is 8 or 9 or 13 or 32 or (>= 37 and <= 40) or (>= 48 and <= 57) or (>= 65 and <= 90),
                "left" or "right" => Key == 0,
                "relative" => Key == 0 && Shift == false,
                _ => false
            }),
        "inputAction" => Timestamp.HasValue && Operation is { } id && id != Guid.Empty &&
            Step is > 0 and <= 9007199254740991 && X is { } x && Y is { } y &&
            this == new ObservationMessage(Binding, Sequence, Type, Value, Timestamp, Operation: id, Step: Step, X: x, Y: y) &&
            (Value == "relative" ? x is >= -2048 and <= 2048 && y is >= -2048 and <= 2048 &&
                x == Math.Truncate(x) && y == Math.Truncate(y) && (x != 0 || y != 0) :
                Value is "tap" or "begin" or "update" or "end" && x is >= 0 and <= 1 && y is >= 0 and <= 1),
        "inputStop" => this == new ObservationMessage(Binding, Sequence, Type),
        _ => false
    };

    internal bool InputEvent => Type switch
    {
        "inputApproved" => Operation is { } id && id != Guid.Empty &&
            this == new ObservationMessage(Binding, Sequence, Type, Operation: id),
        "inputDenied" => this == new ObservationMessage(Binding, Sequence, Type),
        "inputResult" => Operation is { } id && id != Guid.Empty && Step is > 0 && Ok.HasValue &&
            this == new ObservationMessage(Binding, Sequence, Type, Operation: id, Step: Step, Ok: Ok),
        "inputStopped" => Released.HasValue && this == new ObservationMessage(Binding, Sequence, Type, Released: Released),
        _ => false
    };

    internal bool Confirmation => Type == "confirm" && Port is >= 1 and <= 65535 &&
        this == new ObservationMessage(Binding, Sequence, Type, Port: Port);

    // Only the trusted Web receiver may attach this raw Stopwatch tick. A frame without it
    // is an old or untrusted pipe shape and must be rejected by the Bridge.
    internal bool FrameReceipt => Type == "frame" && Timestamp.HasValue && ReceivedAt is > 0 &&
        this == new ObservationMessage(Binding, Sequence, Type, Timestamp: Timestamp, ReceivedAt: ReceivedAt);

    internal bool Plain => Port == null && Key == null && Shift == null && Operation == null && Step == null &&
        X == null && Y == null && Ok == null && Released == null && ReceivedAt == null;
}

internal static class ObservationWire
{
    internal const int Version = 1, MaxBytes = 64 * 1024;
    internal static string Name(Guid workspace, string serverDirectory) =>
        "Yomori.WebBridge.Observation." + LocalPipe.Name(workspace, serverDirectory)["Yomori.Host.".Length..];

    internal static bool Channel(string? id) => id is { Length: > 0 and <= 64 } &&
        !id.Equals("local", StringComparison.OrdinalIgnoreCase) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static bool ValidCookie(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 2, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static async Task WriteAsync<T>(Stream pipe, T value, CancellationToken ct)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (payload.Length > MaxBytes) throw new InvalidDataException();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
        write.CancelAfter(TimeSpan.FromSeconds(2));
        await pipe.WriteAsync(header, write.Token).ConfigureAwait(false);
        await pipe.WriteAsync(payload, write.Token).ConfigureAwait(false);
    }

    internal static async Task<T> ReadAsync<T>(Stream pipe, CancellationToken ct) where T : class
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is <= 0 or > MaxBytes) throw new InvalidDataException();
        var payload = new byte[length];
        await pipe.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 2 });
        // All frames are flat objects. Only a grant can contain an array of strings.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in doc.RootElement.EnumerateObject())
            if (!names.Add(field.Name) || field.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Object)
                throw new InvalidDataException();
        return doc.RootElement.Deserialize<T>(Json) ?? throw new InvalidDataException();
    }
}

internal static class ObservationSdp
{
    private const int MaxSdpBytes = 32 * 1024;

    // Envelope checks in Web and independently inside the trusted Bridge. Full codec negotiation, DTLS and
    // selected-pair checks stay in the trusted media service, including after ICE connects.
    internal static bool VideoOnly(string? sdp, string address, string direction, string? verifiedOffer = null)
    {
        // SDP here is printable ASCII, so this character bound is also the UTF-8 byte bound.
        if (sdp is not { Length: > 0 and <= MaxSdpBytes } ||
            !sdp.StartsWith("v=0\r\n", StringComparison.Ordinal) || sdp.Any(c => c is not ('\r' or '\n') && (c < ' ' || c > '~')))
            return false;
        var lines = sdp.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var media = Array.FindIndex(lines, l => l.StartsWith("m=", StringComparison.Ordinal));
        if (media < 0 || lines.Count(l => l.StartsWith("m=", StringComparison.Ordinal)) != 1) return false;
        var video = lines[media].Split(' ');
        if (video.Length < 4 || video[0] != "m=video" || !ValidPort(video[1]) || video[2] != "UDP/TLS/RTP/SAVPF") return false;
        var payloads = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in video.Skip(3))
            if (id.Length is < 1 or > 3 || !id.All(char.IsAsciiDigit) || !byte.TryParse(id, out var pt) ||
                pt > 127 || !payloads.Add(id)) return false;
        // An answer must negotiate this offer's mid and a subset of its payload IDs.
        string[]? offered = verifiedOffer?.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (offered != null && (Array.Find(offered, l => l.StartsWith("m=video ", StringComparison.Ordinal)) is not { } videoOffer ||
            !payloads.IsSubsetOf(videoOffer.Split(' ').Skip(3)))) return false;
        var attributes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < lines.Length; ++i)
        {
            var line = lines[i];
            if (line.Length < 3 || !char.IsAsciiLetterLower(line[0]) || line[1] != '=' || line.Contains('\r') || line.Contains('\n')) return false;
            if (line.StartsWith("c=", StringComparison.Ordinal) || line.StartsWith("a=rtcp:", StringComparison.OrdinalIgnoreCase))
            {
                var endpoint = line[2..].Split(' ');
                if (endpoint.Length != (line[0] == 'c' ? 3 : 4) || endpoint[^3] != "IN" || endpoint[^2] != "IP4" ||
                    (endpoint[^1] != address && endpoint[^1] != "0.0.0.0")) return false;
            }
            if (line[0] != 'a')
            {
                if (line[0] is not ('v' or 'o' or 's' or 'c' or 't' or 'b' or 'm')) return false;
                continue;
            }
            var parts = line[2..].Split(':', 2);
            var name = parts[0].ToLowerInvariant();
            if (name.Length == 0 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return false;
            var value = parts.Length == 2 ? parts[1] : "";
            switch (name)
            {
                case "sendonly" or "recvonly" or "inactive" or "sendrecv":
                    if (i <= media || line != direction || !attributes.Add("direction")) return false;
                    break;
                case "rtpmap":
                    var codec = value.Split(' ');
                    if (i <= media || codec.Length != 2 || !payloads.Remove(codec[0]) ||
                        !codec[1].Equals("H264/90000", StringComparison.OrdinalIgnoreCase)) return false;
                    break;
                case "ice-ufrag" or "ice-pwd" or "mid":
                    if (name == "mid" && offered != null && !offered.Contains("a=mid:" + value)) return false;
                    if (value.Length == 0 || value.Contains(' ') || !attributes.Add(name)) return false;
                    break;
                case "setup":
                    if (value is not ("actpass" or "active" or "passive") || !attributes.Add(name)) return false;
                    break;
                case "fingerprint":
                    if (!value.StartsWith("sha-256 ", StringComparison.OrdinalIgnoreCase) || value.Length != 103 ||
                        value[8..].Split(':').Any(pair => pair.Length != 2 || !pair.All(char.IsAsciiHexDigit)) ||
                        !attributes.Add(name)) return false;
                    break;
                case "candidate":
                    if (i <= media || !HostCandidate(value, address) || !attributes.Add(name)) return false;
                    break;
                case "cryptex":
                    if (line != "a=cryptex" || !attributes.Add(name)) return false;
                    break;
                case "group" or "msid-semantic" or "msid" or "ssrc-group" or "ssrc" or "ice-options" or
                    "ice-lite" or "end-of-candidates" or "extmap" or "extmap-allow-mixed" or "bundle-only" or
                    "rtcp" or "rtcp-mux" or "rtcp-rsize" or "rtcp-fb" or "fmtp" or "framerate":
                    break;
                default: return false;
            }
        }
        return payloads.Count == 0 && lines.Contains("a=rtcp-mux") && attributes.IsSupersetOf(
            ["direction", "candidate", "ice-ufrag", "ice-pwd", "fingerprint", "setup", "mid"]);
    }

    // Chromium createAnswer() before gathering. This is a separate closed dialect, never
    // a way to repair an invalid candidate list. The answer supplies no peer endpoint.
    internal static bool MaskedAnswer(string? sdp, string? offer, string local)
    {
        const string group = "a=group:BUNDLE 0", codec = "a=rtpmap:96 H264/90000";
        if (sdp is not { Length: > 0 and <= MaxSdpBytes } || offer == null ||
            !VideoOnly(offer, local, "a=sendonly") || !sdp.EndsWith("\r\n", StringComparison.Ordinal)) return false;
        // Only the single Pion constrained-baseline track verified in the isolated fixture.
        var offered = offer.Split("\r\n");
        var media = Array.FindIndex(offered, line => line.StartsWith("m=", StringComparison.Ordinal));
        if (media < 4 || offered[1].Split(' ') is not ["o=-", var id, var revision, "IN", "IP4", "0.0.0.0"] ||
            !Number(id) || !Number(revision) || offered[2] != "s=-" || offered[3] != "t=0 0" ||
            offered[media].Split(' ') is not ["m=video", _, "UDP/TLS/RTP/SAVPF", "96"] ||
            offered.Count(line => line.StartsWith("a=group:", StringComparison.OrdinalIgnoreCase)) != 1 ||
            !offered.Take(media).Contains(group) || !offered.Contains("a=setup:actpass") ||
            !offered.Skip(media).Contains("a=mid:0") || !offered.Contains(codec) ||
            offered.Count(line => line.StartsWith("a=fmtp:", StringComparison.OrdinalIgnoreCase)) != 1 ||
            !offered.Skip(media).Any(Baseline)) return false;

        var lines = sdp[..^2].Split("\r\n");
        if (lines.Length is < 4 or > 32 || lines[0] != "v=0" || lines[2] != "s=-" || lines[3] != "t=0 0" ||
            lines[1].Split(' ') is not ["o=-", var session, var version, "IN", "IP4", "127.0.0.1"] ||
            !Number(session) || !Number(version)) return false;
        var attributes = new HashSet<string>(StringComparer.Ordinal);
        var video = false;
        foreach (string line in lines.Skip(4))
        {
            if (line == "m=video 9 UDP/TLS/RTP/SAVPF 96" && !video && attributes.Contains("a=group"))
            {
                video = true;
                continue;
            }
            var name = line.Split(':', 2)[0];
            if (!attributes.Add(name)) return false;
            if (line == "a=cryptex") continue;
            if (!video)
            {
                if (line is not (group or "a=extmap-allow-mixed" or "a=msid-semantic: WMS" or "a=msid-semantic: WMS *"))
                    return false;
                continue;
            }
            switch (line)
            {
                case "c=IN IP4 0.0.0.0" or "a=rtcp:9 IN IP4 0.0.0.0" or "a=mid:0" or "a=setup:active" or
                    "a=recvonly" or "a=rtcp-mux" or "a=rtcp-rsize" or codec or "a=ice-options:trickle" or
                    "a=ice-options:trickle renomination": break;
                default:
                    if (name == "a=ice-ufrag" && Ice(line, 4) || name == "a=ice-pwd" && Ice(line, 22) ||
                        name == "a=fingerprint" && Fingerprint(line) || Baseline(line)) break;
                    return false;
            }
        }
        return video && attributes.IsSupersetOf(["c=IN IP4 0.0.0.0", "a=mid", "a=setup", "a=recvonly",
            "a=rtcp-mux", "a=rtpmap", "a=fmtp", "a=ice-ufrag", "a=ice-pwd", "a=fingerprint"]);

        static bool Number(string text) => text.Length is > 0 and <= 20 && text.All(char.IsAsciiDigit);
        static bool Ice(string line, int min) => line.Split(':', 2) is [_, var value] && value.Length >= min &&
            value.Length <= 256 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/');
        static bool Fingerprint(string line)
        {
            const string prefix = "a=fingerprint:sha-256 ";
            return line.StartsWith(prefix, StringComparison.Ordinal) && line[prefix.Length..].Split(':') is { Length: 32 } bytes &&
                bytes.All(b => b.Length == 2 && b.All(char.IsAsciiHexDigit));
        }
        static bool Baseline(string line)
        {
            const string prefix = "a=fmtp:96 ";
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var fields = line[prefix.Length..].Split(';').Select(s => s.Trim(' ')).ToArray();
            return fields.Contains("packetization-mode=1") && fields.Contains("profile-level-id=42e01f", StringComparer.OrdinalIgnoreCase) &&
                (fields.Length == 2 || fields.Length == 3 && fields.Contains("level-asymmetry-allowed=1"));
        }
    }

    private static bool ValidPort(string value) => value.Length is > 0 and <= 5 && value.All(char.IsAsciiDigit) &&
        ushort.TryParse(value, out var port) && port != 0;

    private static bool HostCandidate(string value, string address)
    {
        var fields = value.Split(' ');
        if (fields.Length < 8 || fields.Length % 2 != 0 || fields[0].Length is < 1 or > 32 ||
            !fields[0].All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/') || fields[1] != "1" ||
            !fields[2].Equals("udp", StringComparison.OrdinalIgnoreCase) || !fields[3].All(char.IsAsciiDigit) ||
            !uint.TryParse(fields[3], out _) ||
            fields[4] != address || !ValidPort(fields[5]) || fields[6] != "typ" || fields[7] != "host") return false;
        for (int i = 8; i < fields.Length; i += 2)
            if (fields[i] is not ("generation" or "network-id" or "network-cost" or "ufrag") ||
                fields[i + 1].Length == 0) return false;
        return true;
    }
}
