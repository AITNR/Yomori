using System.Diagnostics;
using System.Drawing;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Yomori.Lan;
using Yomori.Transport;
using ZXing;

if (args is ["--parent-fixture"])
{
    Console.WriteLine("parent-ready");
    Console.ReadLine();
    return;
}

int checks = 0;
void Check(bool value, string name)
{
    if (!value) throw new InvalidOperationException(name);
    checks++;
}
void Reject<T>(Action action, string name) where T : Exception
{
    try { action(); }
    catch (T) { checks++; return; }
    throw new InvalidOperationException(name);
}

var workspace = Guid.NewGuid();
var network = new LanNetwork(Guid.NewGuid().ToString("B"), Guid.NewGuid(), "Private", "LAN", "192.168.3.130", 25);
var options = new LanEndpointOptions(workspace, Guid.NewGuid(), network.AdapterId, network.NetworkId,
    network.Address, network.PrefixLength, 8443, "unused");
if (args is [] or ["--desktop-only"])
{
    DesktopLaunchChecks.Run(options, Check);
    if (args.Length > 0)
    {
        Console.WriteLine($"DesktopLaunchChecks PASS ({checks} checks)");
        return;
    }
}
if (args is ["--tasks-only"])
{
    await TaskAccessChecks.RunAsync(options, network, Check);
    Console.WriteLine($"TaskAccessChecks PASS ({checks} checks)");
    return;
}
if (args is [] or ["--input-only"])
{
    await InputApprovalChecks.RunAsync(options, network, Check);
    if (args.Length > 0)
    {
        Console.WriteLine($"InputApprovalChecks PASS ({checks} checks)");
        return;
    }
}
if (args is [] or ["--observation-only"])
{
    await ObservationApprovalChecks.RunAsync(options, network, Check);
    if (args.Length > 0)
    {
        Console.WriteLine($"ObservationApprovalChecks PASS ({checks} checks)");
        return;
    }
}
await PairingAuditChecks.RunAsync(options, network, Check);
if (args is ["--audit-only"])
{
    Console.WriteLine($"PairingAuditChecks PASS ({checks} checks)");
    return;
}
await TaskAccessChecks.RunAsync(options, network, Check);
var ip = LanEndpoint.Validate(options, [network]);
Check(ip.Equals(IPAddress.Parse(network.Address)), "selected-private-address");
foreach (var changed in new[] { options with { Workspace = Guid.Empty }, options with { Epoch = Guid.Empty },
    options with { Port = 0 }, options with { Port = 65536 }, options with { AdapterId = Guid.NewGuid().ToString() },
    options with { NetworkId = Guid.NewGuid() }, options with { PrefixLength = 24 }, options with { Address = "0.0.0.0" } })
    Reject<InvalidOperationException>(() => LanEndpoint.Validate(changed, [network]), "selection-change");
Reject<InvalidOperationException>(() => LanEndpoint.Validate(options, []), "public-network-or-disconnected");
Check(LanEndpoint.Allows(ip, 25, ip, IPAddress.Parse("192.168.3.194")), "wired-and-wifi-local-subnet");
foreach (var denied in new[] { "192.168.3.5", "192.168.3.128", "192.168.3.255", "127.0.0.1", "::1", "::ffff:192.168.3.175", "203.0.113.9" })
    Check(!LanEndpoint.Allows(ip, 25, ip, IPAddress.Parse(denied)), "outside-or-non-host");
Check(!LanEndpoint.Allows(ip, 25, IPAddress.Parse("192.168.3.131"), ip), "wrong-local-binding");
Check(!LanEndpoint.Allows(ip, 25, ip, null), "missing-remote");
Check(!LanEndpoint.Usable(IPAddress.Parse("172.20.3.4"), 8), "over-broad-route");
Check(LanEndpoint.Usable(IPAddress.Parse("10.1.2.3"), 8) && LanEndpoint.Usable(IPAddress.Parse("172.31.4.5"), 20), "private-ranges");
Check(LanNetworks.Discover().All(n => LanEndpoint.Usable(IPAddress.Parse(n.Address), n.PrefixLength)), "Windows-profile-enumeration");

byte[] qr;
using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
using (var leaf = LanCertificates.Issue(ip, key, out var publicRoot))
using (var root = new X509Certificate2(publicRoot))
using (var chain = new X509Chain())
{
    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
    chain.ChainPolicy.CustomTrustStore.Add(root);
    chain.ChainPolicy.DisableCertificateDownloads = true;
    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
    Check(!root.HasPrivateKey && chain.Build(leaf), "public-issuer-and-private-server");
    Check(LanCertificates.Matches(leaf, ip, DateTimeOffset.UtcNow), "ip-san");
    Check(!LanCertificates.Matches(leaf, IPAddress.Parse("192.168.3.131"), DateTimeOffset.UtcNow), "wrong-ip-san");
    Check(!LanCertificates.Matches(leaf, ip, DateTimeOffset.UtcNow.AddYears(2)), "expired-server");
    Check(!LanCertificates.Matches(leaf, ip, DateTimeOffset.UtcNow.AddDays(-1)), "not-yet-valid-server");
    using var noKey = new X509Certificate2(leaf.RawData);
    Check(!LanCertificates.Matches(noKey, ip, DateTimeOffset.UtcNow), "no-server-key");
    using var endpoint = new LanEndpoint(options, ip, leaf);
    qr = endpoint.AddressQrPng();
    using var standard = new LanEndpoint(options with { Port = 443 }, ip, noKey);
    Check(standard.Origin == "https://192.168.3.130", "canonical-https-port");
}
const string origin = "https://192.168.3.130:8443";
using (var data = new MemoryStream(qr))
using (var image = new Bitmap(data))
{
    var bytes = new byte[image.Width * image.Height];
    for (int y = 0; y < image.Height; y++)
        for (int x = 0; x < image.Width; x++) bytes[y * image.Width + x] = image.GetPixel(x, y).R;
    var text = new BarcodeReaderGeneric().Decode(bytes, image.Width, image.Height, RGBLuminanceSource.BitmapFormat.Gray8)?.Text;
    Check(text == origin, "qr-encodes-origin-only");
}

var time = new TestClock();
using var store = new PairingSessionStore(workspace, time);
Check(store.State().Code == null && store.Authorize(null) == null, "off-by-default");
var first = store.IssueCode();
Check(first.Code?.Length == 6 && first.ExpiresAt == time.GetUtcNow().AddMinutes(2), "short-lived-code");
time.Advance(TimeSpan.FromMinutes(2));
Check(store.Exchange(first.Code!, "sample") == null, "expired-code");
var limited = store.IssueCode();
for (int i = 0; i < 5; i++) Check(store.Exchange("xxxxxx", "sample") == null, "wrong-code");
Check(store.Exchange(limited.Code!, "sample") == null, "attempt-budget");
var next = store.IssueCode();
Check(store.Exchange(next.Code!, "x\n") == null, "invalid-device");
var tickets = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => store.Exchange(next.Code!, "sample"))));
Check(tickets.Count(t => t != null) == 1, "single-use-under-concurrency");
var ticket = tickets.Single(t => t != null)!;
Check(store.Authorize(ticket.Token) == null && store.IsPending(ticket.Token), "no-auto-grant");
Check(store.State().Devices.Single().Confirmation == ticket.Confirmation && ticket.Confirmation.Length == 4, "both-sides-confirm");
Check(!ticket.ToString().Contains(ticket.Token) && !store.State().ToString()!.Contains(ticket.Confirmation), "redaction");
var device = store.State().Devices.Single().DeviceId;
Check(!store.Approve(device, [" "]) && !store.Approve(device, [null!]) && store.IsPending(ticket.Token), "invalid-channel-not-local");
Check(!store.Approve(Guid.NewGuid(), ["b"]) && store.Approve(device, ["a", "a"]), "desktop-approval");
Check(!store.Approve(device, ["b"]), "no-grant-overwrite");
var grant = store.Authorize(ticket.Token)!;
Check(grant.Workspace == workspace && grant.Channels.SequenceEqual(["a"]) && !store.IsPending(ticket.Token), "workspace-scope");
grant.Channels[0] = "unexpected";
Check(store.Authorize(ticket.Token)!.Channels[0] == "a", "independent-channel-copies");
var local = store.Exchange(store.IssueCode().Code!, "second")!;
Check(store.Approve(store.State().Devices.Single(d => d.Confirmation != null).DeviceId, [""]), "explicit-local");
Check(store.Revoke(device) && grant.Revoked.IsCancellationRequested && store.Authorize(ticket.Token) == null &&
    store.Authorize(local.Token)!.Channels.SequenceEqual([""]), "revoke-one-only");
Check(store.Logout(local.Token) && store.Authorize(local.Token) == null, "self-logout");
var rejected = store.Exchange(store.IssueCode().Code!, "pending-device")!;
var rejectedId = store.State().Devices.Single().DeviceId;
Check(store.Revoke(rejectedId) && !store.IsPending(rejected.Token) && !store.Approve(rejectedId, ["a"]) &&
    !store.Revoke(rejectedId), "pending-revoke-is-final");
var expired = store.Exchange(store.IssueCode().Code!, "sample")!;
var expiredId = store.State().Devices.Single().DeviceId;
time.Advance(TimeSpan.FromMinutes(2));
Check(!store.Approve(expiredId, ["a"]) && !store.IsPending(expired.Token) && store.State().Devices.Length == 0,
    "pending-expired-before-desktop-approval");
var eightHours = store.Exchange(store.IssueCode().Code!, "sample")!;
time.Advance(TimeSpan.FromSeconds(90));
Check(store.Approve(store.State().Devices.Single().DeviceId, []), "status-only");
var status = store.Authorize(eightHours.Token)!;
Check(status.Channels.Length == 0, "no-channel-access");
Check(status.ExpiresAt == time.GetUtcNow().AddHours(8), "approval-starts-session-lifetime");
time.Advance(TimeSpan.FromHours(8) - TimeSpan.FromTicks(1));
Check(store.Authorize(eightHours.Token) != null && !status.Revoked.IsCancellationRequested, "session-live-before-expiry");
time.Advance(TimeSpan.FromTicks(1));
Check(store.Authorize(eightHours.Token) == null && status.Revoked.IsCancellationRequested, "session-expired");
var stale = store.Exchange(store.IssueCode().Code!, "sample")!;
store.IssueCode();
Check(!store.IsPending(stale.Token), "refresh-invalidates-pending");
store.Dispose();
Reject<ObjectDisposedException>(() => store.IssueCode(), "closed-store");

var name = LanControlPipe.Name(workspace, AppContext.BaseDirectory);
Check(name != LanControlPipe.Name(Guid.NewGuid(), AppContext.BaseDirectory) && name != LocalPipe.Name(workspace, AppContext.BaseDirectory), "separate-pipe");
var start = new LanControlPipe.Start(LocalPipe.Build, options);
var (launch, bridgeName) = LanDesktop.BridgeLaunch(workspace);
var directory = Path.Combine(AppContext.BaseDirectory, "webbridge");
Check(launch.WorkingDirectory == directory && launch.FileName == Path.Combine(directory, "Yomori.WebBridge.exe") &&
    !launch.UseShellExecute && launch.CreateNoWindow, "fixed-bridge-image");
Check(launch.ArgumentList.SequenceEqual(["--lan-control", bridgeName, "--parent", Environment.ProcessId.ToString()]) &&
    bridgeName == LanControlPipe.Name(workspace, directory) && bridgeName.StartsWith("Yomori.Lan.", StringComparison.Ordinal) &&
    bridgeName["Yomori.Lan.".Length..] is { Length: 64 } suffix && suffix.All(char.IsAsciiHexDigit), "bridge-arguments");
LanControlPipe.CheckStart(start, bridgeName, directory + Path.DirectorySeparatorChar);
Reject<InvalidDataException>(() => LanControlPipe.CheckStart(start, bridgeName, Path.Combine(AppContext.BaseDirectory, "server")), "wrong-bridge-directory");
LanControlPipe.CheckStart(start, name, AppContext.BaseDirectory);
Reject<InvalidDataException>(() => LanControlPipe.CheckStart(start with { Options = options with { Epoch = Guid.Empty } },
    name, AppContext.BaseDirectory), "missing-host-epoch");
Reject<InvalidDataException>(() => LanControlPipe.CheckStart(start with { Build = "other" }, name, AppContext.BaseDirectory), "wrong-build");
Reject<InvalidDataException>(() => LanControlPipe.CheckStart(start, name + "other", AppContext.BaseDirectory), "wrong-workspace");
using (var buffer = new MemoryStream())
{
    await LocalPipe.WriteAsync(buffer, start, default);
    buffer.Position = 0;
    Check(await LocalPipe.ReadAsync<LanControlPipe.Start>(buffer, default) == start, "strict-frame-roundtrip");
}
Reject<InvalidDataException>(() => LocalPipe.ReadAsync<LanControlPipe.Start>(new MemoryStream(BitConverter.GetBytes(int.MaxValue)), default).GetAwaiter().GetResult(), "oversized-frame");
Reject<EndOfStreamException>(() => LocalPipe.ReadAsync<LanControlPipe.Start>(new MemoryStream([1, 0, 0, 0]), default).GetAwaiter().GetResult(), "partial-frame");
Reject<JsonException>(() => LocalPipe.ReadAsync<LanControlPipe.Request>(new MemoryStream([7, 0, 0, 0, .. "{\"x\":1}"u8.ToArray()]), default).GetAwaiter().GetResult(), "reject-extra-fields");

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
var ct = deadline.Token;
var fixtureStart = new ProcessStartInfo(Environment.ProcessPath!)
{
    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
};
if (string.Equals(Path.GetFileNameWithoutExtension(fixtureStart.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
    fixtureStart.ArgumentList.Add(typeof(TestClock).Assembly.Location);
fixtureStart.ArgumentList.Add("--parent-fixture");
using var fixture = Process.Start(fixtureStart)!;
Check(await fixture.StandardOutput.ReadLineAsync(ct) == "parent-ready" && !fixture.HasExited, "parent-fixture-started");
using var server = LocalPipe.Listen(name);
using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
await Task.WhenAll(server.WaitForConnectionAsync(ct), client.ConnectAsync(ct));
await using var control = new LanControl(client, fixture, options, () => [network]);
var report = control.ReadyAsync(null, ct);
var ready = await LocalPipe.ReadAsync<LanControlPipe.Ready>(server, ct);
Check(ready.Build == LocalPipe.Build && ready.Error == null, "ready-frame");
await report;
Reject<InvalidOperationException>(() => control.ReadyAsync(null, ct).GetAwaiter().GetResult(), "single-ready");
async Task<LanControlPipe.Response> Send(Stream transport, LanControlPipe.Request request)
{
    await LocalPipe.WriteAsync(transport, request, ct);
    return await LocalPipe.ReadAsync<LanControlPipe.Response>(transport, ct);
}
Check(!(await Send(server, new("unknown"))).Accepted, "unknown-management-operation");
var issued = (await Send(server, new("issue"))).State;
var pending = control.Sessions.Exchange(issued.Code!, "test-client")!;
var target = (await Send(server, new("status"))).State.Devices.Single();
Check(!(await Send(server, new("approve", target.DeviceId))).Accepted, "missing-scope-is-not-approval");
Check((await Send(server, new("approve", target.DeviceId, ["a"]))).Accepted, "desktop-to-bridge-approval");
var live = control.Sessions.Authorize(pending.Token)!;
var other = control.Sessions.Exchange((await Send(server, new("issue"))).State.Code!, "other-client")!;
var otherId = (await Send(server, new("status"))).State.Devices.Single(d => d.Confirmation != null).DeviceId;
Check((await Send(server, new("approve", otherId, [""]))).Accepted, "explicit-local-through-pipe");
var localGrant = control.Sessions.Authorize(other.Token)!;
Check(localGrant.Channels.SequenceEqual([""]) && (await Send(server, new("revoke", otherId))).Accepted &&
    localGrant.Revoked.IsCancellationRequested && control.Sessions.Authorize(other.Token) == null &&
    control.Sessions.Authorize(pending.Token) != null, "pipe-revoke-one-device");
Check(!fixture.HasExited && !control.Stopping.IsCancellationRequested && !live.Revoked.IsCancellationRequested, "live-before-parent-exit");
fixture.StandardInput.Close();
await fixture.WaitForExitAsync(ct);
Check(fixture.ExitCode == 0, "parent-fixture-clean-exit");
await Task.Delay(Timeout.Infinite, control.Stopping).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(ct);
Check(live.Revoked.IsCancellationRequested && control.Sessions.Authorize(pending.Token) == null, "parent-exit-revokes");
using (var errorServer = LocalPipe.Listen(name + ".error"))
using (var errorClient = new NamedPipeClientStream(".", name + ".error", PipeDirection.InOut, PipeOptions.Asynchronous))
{
    await Task.WhenAll(errorServer.WaitForConnectionAsync(ct), errorClient.ConnectAsync(ct));
    await using var failed = new LanControl(errorClient, Process.GetCurrentProcess(), options, () => [network]);
    var failedReport = failed.ReadyAsync("no-listener", ct);
    var failure = await LocalPipe.ReadAsync<LanControlPipe.Ready>(errorServer, ct);
    await failedReport;
    Check(failure.Build == LocalPipe.Build && failure.Error == "no-listener" && failed.Stopping.IsCancellationRequested,
        "startup-error-stops-bridge");
}
async Task CheckLostLease(string scenario, Func<LanNetwork[]> discover, bool closePipe = false)
{
    var pipeName = name + "." + scenario;
    using var desktop = LocalPipe.Listen(pipeName);
    using var bridge = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
    await Task.WhenAll(desktop.WaitForConnectionAsync(ct), bridge.ConnectAsync(ct));
    var change = false;
    await using var lease = new LanControl(bridge, Process.GetCurrentProcess(), options,
        () => Volatile.Read(ref change) ? discover() : [network]);
    await Task.WhenAll(lease.ReadyAsync(null, ct), LocalPipe.ReadAsync<LanControlPipe.Ready>(desktop, ct));
    var code = (await Send(desktop, new("issue"))).State.Code!;
    var pair = lease.Sessions.Exchange(code, "status-only")!;
    var id = (await Send(desktop, new("status"))).State.Devices.Single().DeviceId;
    Check((await Send(desktop, new("approve", id, []))).Accepted, scenario + "-empty-scope");
    var authorized = lease.Sessions.Authorize(pair.Token)!;
    var unused = (await Send(desktop, new("issue"))).State.Code!;
    Check(authorized.Channels.Length == 0 && !authorized.Revoked.IsCancellationRequested, scenario + "-before");
    if (closePipe) desktop.Dispose();
    else Volatile.Write(ref change, true);
    await Task.Delay(Timeout.Infinite, lease.Stopping).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(ct);
    Check(authorized.Revoked.IsCancellationRequested && lease.Sessions.Authorize(pair.Token) == null &&
        lease.Sessions.Exchange(unused, "later") == null, scenario + "-revokes-grants-and-code");
}
await CheckLostLease("network-loss", () => []);
await CheckLostLease("network-switch", () => [network with { NetworkId = Guid.NewGuid() }]);
await CheckLostLease("adapter-switch", () => [network with { AdapterId = Guid.NewGuid().ToString("B") }]);
await CheckLostLease("address-change", () => [network with { Address = "192.168.3.131" }]);
await CheckLostLease("prefix-change", () => [network with { PrefixLength = 24 }]);
await CheckLostLease("network-error", () => throw new InvalidOperationException());
await CheckLostLease("pipe-loss", () => [network], closePipe: true);
Console.WriteLine($"LanChecks PASS ({checks} checks)");

sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan span) => _now += span;
}
