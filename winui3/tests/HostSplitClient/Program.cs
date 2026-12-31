using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

if (args.Length != 3 || !int.TryParse(args[1], out int hostPid) ||
    args[2] is not ("detach" or "drop" or "wrong-version")) return 2;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var ct = timeout.Token;
using var host = Process.GetProcessById(hostPid);
using var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut,
    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
await pipe.ConnectAsync(ct);
ProbeWire.CheckPeer(pipe, host, Path.Combine(AppContext.BaseDirectory, "..", "host", "HostSplitChecks.exe"));
var incompatible = args[2] == "wrong-version";
await ProbeWire.WriteAsync(pipe, new Hello(incompatible ? 0 : ProbeWire.Version, "attach"), ct);
var reply = await ProbeWire.ReadAsync<Hello>(pipe, ct);
if (reply.Version != ProbeWire.Version) return 3;
if (incompatible) return reply.Action == "incompatible" ? 0 : 4;
if (reply.Action != "ready") return 5;
var snapshot = await ProbeWire.ReadAsync<Snapshot>(pipe, ct);
if (snapshot.HostPid != hostPid || snapshot.Epoch == Guid.Empty || snapshot.Mount <= 0 ||
    snapshot.Connection <= 0 || snapshot.SimulatedFrame <= 0) return 6;
var history = snapshot.History;
if (history is null || string.IsNullOrEmpty(history.PreviousId) ||
    (snapshot.Status == "completed"
        ? history is not { Unread: 3, TaskId: not null, ChannelId: not null, BatchId: not null }
        : history is not { Unread: 0, TaskId: null, ChannelId: null, BatchId: null })) return 8;
Console.WriteLine(JsonSerializer.Serialize(snapshot));
Console.Out.Flush();
if (args[2] == "drop")
{
    // Exit without sending a detach message or running the normal disposal path.
    Environment.Exit(17);
}
await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "detach"), ct);
return await ProbeWire.ReadAsync<Hello>(pipe, ct) == new Hello(ProbeWire.Version, "released") ? 0 : 7;
