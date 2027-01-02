using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using Yomori.Lan;
using Yomori.Transport;

internal static partial class PipeChecks
{
    // Direct frames from the verified child exercise validation independently of WSS parsing.
    private static async Task RawAsync(string name, LanEndpointOptions options, int parent,
        LocalPipe.WebBridgePeer bridge, string cookie, CancellationToken ct)
    {
        var hello = new ObservationHello(options.Workspace, options.Epoch, ObservationWire.Version,
            LocalPipe.Build, Environment.ProcessId, parent);
        async Task Open(NamedPipeClientStream pipe)
        {
            await pipe.ConnectAsync(ct);
            bridge.Verify(pipe);
        }
        foreach (var wrong in new[] { hello with { Workspace = Guid.NewGuid() }, hello with { Epoch = Guid.NewGuid() },
            hello with { WebPid = parent }, hello with { BridgePid = Environment.ProcessId },
            hello with { Build = "different-build" }, hello with { Version = 0 } })
        {
            using var pipe = Connect(name);
            await Open(pipe);
            await ObservationWire.WriteAsync(pipe, wrong, ct);
            await ClosedAsync(pipe, ct);
        }
        foreach (int length in new[] { -1, 0, ObservationWire.MaxBytes + 1 })
        {
            using var pipe = Connect(name);
            await Open(pipe);
            byte[] prefix = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, length);
            await pipe.WriteAsync(prefix, ct);
            await ClosedAsync(pipe, ct);
        }
        using (var stalled = Connect(name))
        {
            await Open(stalled);
            await stalled.WriteAsync(new byte[] { 1 }, ct);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Check(await stalled.ReadAsync(new byte[1], ct).AsTask().WaitAsync(TimeSpan.FromSeconds(8), ct) == 0 &&
                elapsed.Elapsed > TimeSpan.FromSeconds(4), "bounded-stalled-prefix");
        }
        async Task<Guid> Bind(NamedPipeClientStream pipe)
        {
            await Open(pipe);
            await ObservationWire.WriteAsync(pipe, hello, ct);
            Check(await ObservationWire.ReadAsync<ObservationHello>(pipe, ct) == hello, "verified-peer");
            var bind = new ObservationBind(Guid.NewGuid(), cookie, Peer);
            await ObservationWire.WriteAsync(pipe, bind, ct);
            var grant = await ObservationWire.ReadAsync<ObservationGrant>(pipe, ct);
            Check(grant.ConnectionId == bind.ConnectionId && grant.Binding != Guid.Empty, "unique-binding");
            return grant.Binding;
        }
        using var first = Connect(name);
        var original = await Bind(first);
        foreach (var invalid in new Func<Guid, object>[] {
            b => new ObservationMessage(original, 1, "request", "live"),
            b => new ObservationMessage(b, 2, "request", "live"),
            b => new ObservationMessage(b, 1, "request", "local"),
            b => new ObservationMessage(b, 1, "request", "unauthorized"),
            b => new ObservationMessage(b, 1, "request", "live", 0),
            b => new ObservationMessage(b, 1, "answer", Sdp(Peer, "recvonly")),
            b => new ObservationMessage(b, 1, "frame", Timestamp: uint.MaxValue),
            b => new ObservationMessage(b, 1, "heartbeat"),
            b => new ObservationMessage(b, 1, "request", "live", Key: 0),
            b => new ObservationMessage(b, 1, "inputRequest", "left", 0, 0, false),
            b => new ObservationMessage(b, 1, "inputStop"),
            b => new { Binding = b, Sequence = 1, Type = "request", Value = "live", TaskInput = new { } },
            b => new { Binding = b, Sequence = 1, Type = "request", Value = "live", Epoch = options.Epoch } })
        {
            using var pipe = Connect(name);
            var binding = await Bind(pipe);
            Check(binding != original, "different-binding");
            await ObservationWire.WriteAsync(pipe, invalid(binding), ct);
            await ClosedAsync(pipe, ct);
        }
        // Duplicate escaped keys and unexpected null fields are never valid on this wire.
        foreach (var extra in new[] { "\"T\\u0079pe\":\"request\"", "\"Timestamp\":null" })
        {
            using var pipe = Connect(name);
            var binding = await Bind(pipe);
            var bytes = Encoding.UTF8.GetBytes($$"""{"Binding":"{{binding}}","Sequence":1,"Type":"request","Value":"live",{{extra}}}""");
            byte[] prefix = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
            await pipe.WriteAsync(prefix, ct);
            await pipe.WriteAsync(bytes, ct);
            await ClosedAsync(pipe, ct);
        }
        Check(new ObservationBind(Guid.NewGuid(), cookie, Peer).ToString() == nameof(ObservationBind) &&
            new ObservationMessage(original, 1, "answer", Sdp(Peer, "recvonly")).ToString() == nameof(ObservationMessage), "redacted");
    }
}
