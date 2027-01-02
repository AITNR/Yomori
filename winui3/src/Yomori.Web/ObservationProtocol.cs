using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Yomori.Lan;
using Yomori.Transport;

namespace Yomori.Web;

// Dedicated, long-lived adapter. Never send approval waits or per-frame receipts through
// BridgeClient. Only the trusted owner can validate the pairing and mint a binding.
internal interface IObservationService
{
    ValueTask<IObservationConnection?> BindAsync(string cookie, Guid connectionId, IPAddress peerAddress,
        CancellationToken disconnected);
}

internal interface IObservationConnection : IAsyncDisposable
{
    DeviceGrant Grant { get; }
    CancellationToken Stopped { get; }
    IObservationInput? Input => null;

    // Only return an offer after a fresh local decision for this binding and target. The
    // media owner must validate SDP/ICE and the selected pair before sending any video.
    Task<string?> RequestOfferAsync(string channelId, CancellationToken ct);
    Task<bool> AcceptAnswerAsync(string answerSdp, CancellationToken ct);
    Task<bool> PrepareMaskedAnswerAsync(string answerSdp, CancellationToken ct) => Task.FromResult(false);
    Task<bool> ConfirmMaskedPortAsync(int port, CancellationToken ct) => Task.FromResult(false);
    Task<bool> HeartbeatAsync(CancellationToken ct);
    // A receipt is a hint. Only the sender can correlate a fresh, unique sent frame.
    Task AcknowledgeAsync(uint rtpTimestamp, long receivedAt, CancellationToken ct);
}

// The pipe acknowledges receipt immediately. Decisions, action results and local stops
// arrive independently so no desktop interaction blocks W4 heartbeats or frame reports.
internal interface IObservationInput
{
    Task<long> SubmitAsync(ObservationMessage command, CancellationToken ct);
    ChannelReader<ObservationMessage> Events { get; }
}

internal static class ObservationProtocol
{
    internal const int MaxMessageBytes = 64 * 1024;
    private static readonly JsonDocumentOptions Json = new() { MaxDepth = 1 };

    internal readonly struct Signal(string type, string? value = null, uint timestamp = 0, ObservationMessage? input = null,
        int port = 0, long receivedAt = 0)
    {
        internal readonly string Type = type;
        internal readonly string? Value = value;
        internal readonly uint Timestamp = timestamp;
        internal readonly ObservationMessage? Input = input;
        internal readonly int Port = port;
        internal readonly long ReceivedAt = receivedAt;

        internal Signal WithReceivedAt(long value) => new(Type, Value, Timestamp, Input, Port, value);
    }

    internal static async Task<Signal> ReceiveAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var size = 0;
        long receivedAt = 0;
        for (int fragment = 0; fragment < 64 && size < buffer.Length; fragment++)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(size), ct);
            if (fragment == 0) receivedAt = Stopwatch.GetTimestamp();
            if (part.MessageType == WebSocketMessageType.Close) return new("stop");
            if (part.MessageType != WebSocketMessageType.Text) break;
            size += part.Count;
            if (part.EndOfMessage)
            {
                var message = Parse(buffer.AsMemory(0, size));
                return message.Type == "frame" ? message.WithReceivedAt(receivedAt) : message;
            }
        }
        throw new InvalidDataException();
    }

    internal static Signal Parse(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes, Json);
        var data = document.RootElement;
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("type", out var type))
            throw new InvalidDataException();
        // Each shape has a fixed set of distinct required keys. Count all occurrences,
        // including duplicate and escaped keys, before extracting any value.
        var count = data.EnumerateObject().Count();
        var name = type.GetString();
        if (name is "inputRequest" or "inputAction" or "inputStop")
        {
            if (bytes.Length > 512) throw new InvalidDataException();
            ObservationMessage command = name switch
            {
                "inputRequest" when count == 5 => new(default, 0, name, data.GetProperty("mode").GetString(),
                    data.GetProperty("rtpTimestamp").GetUInt32(), data.GetProperty("key").GetInt32(),
                    data.GetProperty("shift").GetBoolean()),
                "inputAction" when count == 7 => new(default, 0, name, data.GetProperty("action").GetString(),
                    data.GetProperty("rtpTimestamp").GetUInt32(), Operation: data.GetProperty("operation").GetGuid(),
                    Step: data.GetProperty("sequence").GetInt64(), X: data.GetProperty("x").GetDouble(),
                    Y: data.GetProperty("y").GetDouble()),
                "inputStop" when count == 1 => new(default, 0, name),
                _ => throw new InvalidDataException()
            };
            return command.InputCommand ? new(name, input: command) : throw new InvalidDataException();
        }
        return name switch
        {
            "request" when count == 2 && data.TryGetProperty("channelId", out var id) &&
                id.GetString() is { } channel && ObservationWire.Channel(channel) => new("request", channel),
            "answer" when count == 2 && data.TryGetProperty("answerSdp", out var answer) &&
                answer.GetString() is { } sdp => new("answer", sdp),
            "confirm" when count == 2 && data.TryGetProperty("port", out var selected) &&
                selected.ValueKind == JsonValueKind.Number && selected.TryGetInt32(out var port) &&
                port is >= 1 and <= 65535 => new("confirm", port: port),
            "frame" when count == 2 && data.TryGetProperty("rtpTimestamp", out var rtp) &&
                rtp.TryGetUInt32(out var timestamp) => new("frame", timestamp: timestamp),
            "heartbeat" when count == 1 => new("heartbeat"),
            "stop" when count == 1 => new("stop"),
            _ => throw new InvalidDataException()
        };
    }

    internal static bool VideoOnly(string? sdp, string address, string direction) =>
        ObservationSdp.VideoOnly(sdp, address, direction);
}
