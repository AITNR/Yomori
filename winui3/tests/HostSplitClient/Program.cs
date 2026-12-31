using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

if (args.Length is not (3 or 4) || !int.TryParse(args[1], out int hostPid)) return 2;
bool recovery = args[2] is "recover" or "measure";
if (recovery ? args.Length != 4 : args.Length != 3 ||
    args[2] is not ("detach" or "drop" or "wrong-version" or "media-exit" or "blocked" or "lose-response"
        or "slow" or "fast")) return 2;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var ct = timeout.Token;
using var host = Process.GetProcessById(hostPid);
using var pipe = new NamedPipeClientStream(".", args[0], PipeDirection.InOut,
    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
await pipe.ConnectAsync(ct);
ProbeWire.CheckPeer(pipe, host, Path.Combine(AppContext.BaseDirectory, "..", "host", "HostSplitChecks.exe"));
if (args[2] is "slow" or "fast") return await SubscriptionClient.RunAsync(pipe, args[2], ct);
if (recovery || args[2] == "lose-response")
    return await ControlClient.RunAsync(pipe, hostPid, args[2], recovery ? Guid.ParseExact(args[3], "N") : Guid.NewGuid(), ct);
var incompatible = args[2] == "wrong-version";
await ProbeWire.WriteAsync(pipe, new Hello(incompatible ? 0 : ProbeWire.Version, "attach"), ct);
var reply = await ProbeWire.ReadAsync<Hello>(pipe, ct);
if (reply.Version != ProbeWire.Version) return 3;
if (incompatible) return reply.Action == "incompatible" ? 0 : 4;
if (args[2] == "blocked") return reply.Action == "release-pending" ? 0 : 11;
if (reply.Action != "ready") return 5;
var snapshot = await ProbeWire.ReadAsync<Snapshot>(pipe, ct);
if (snapshot.HostPid != hostPid || snapshot.Epoch == Guid.Empty || snapshot.Mount <= 0 ||
    snapshot.Connection <= 0 || snapshot.SimulatedFrame <= 0) return 6;
var history = snapshot.History;
if (history is null || string.IsNullOrEmpty(history.PreviousId) ||
    (snapshot.Status == "completed"
        ? history is not { Unread: 3, TaskId: not null, ChannelId: not null, BatchId: not null }
        : history is not { Unread: 0, TaskId: null, ChannelId: null, BatchId: null })) return 8;
var frame = await ProbeWire.ReadAsync<FrameOffer>(pipe, ct);
if (frame.Producer <= 0 || frame.Producer == hostPid || frame.Resource == Guid.Empty || frame.Frame != snapshot.SimulatedFrame)
    return 9;
FrameOffer.Check(inspect_frame(frame.Name(), frame.Software ? 1 : 0, frame.Luid, frame.Frame,
    args[2] == "drop" ? 1 : 0, out uint pixel), "sample");
await ProbeWire.WriteAsync(pipe, new SampleReceipt(frame.Resource, frame.Frame, pixel.ToString("X8")), ct);
await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "simulate-input"), ct);
if (await ProbeWire.ReadAsync<Hello>(pipe, ct) != new Hello(ProbeWire.Version, "simulated")) return 10;
Console.WriteLine(JsonSerializer.Serialize(new Observation(snapshot, frame.Producer, pixel.ToString("X8"))));
Console.Out.Flush();
if (args[2] == "drop")
{
    // Exit without sending a detach message or running the normal disposal path.
    Environment.Exit(17);
}
await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "detach"), ct);
var expected = args[2] == "media-exit" ? "release-failed" : "released";
return await ProbeWire.ReadAsync<Hello>(pipe, ct) == new Hello(ProbeWire.Version, expected) ? 0 : 7;

[DllImport("HostSplitTexture.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
[DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
static extern int inspect_frame(string name, int software, ulong luid, int frame, int drop, out uint pixel);
