using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;
using Yomori.WebBridge;

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
try
{
    if (args is ["--web", var workspace, var epoch, var parent, "space and trailing\\"])
        await CheckWebAsync(Guid.Parse(workspace), Guid.Parse(epoch), int.Parse(parent), deadline.Token);
    else if (args is ["--bridge"]) await CheckBridgeAsync(deadline.Token);
    else if (args is ["--check-runner"])
    {
        // Keep the real elevated-token negative case separate from the ordinary-user fixture.
        using var identity = WindowsIdentity.GetCurrent();
        Check(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), "expected-admin-runner");
        try { LocalPipe.RequireOrdinaryWebProcess(); Check(false, "admin-web"); }
        catch (UnauthorizedAccessException error) when (error.Message == "web-integrity")
        {
            Console.WriteLine("PASS elevated runner rejected as Web");
        }
    }
    else if (args.Length == 0)
    {
        Check(LocalPipe.AllowsWebToken(false, "S-1-16-8192", 0, 0), "allow-normal-web");
        Check(LocalPipe.AllowsWebToken(true, "S-1-16-12288", 1, 0), "allow-elevated-bridge");
        foreach (var integrity in new[] { "S-1-16-4096", "S-1-16-8448", "S-1-16-12288", "S-1-16-16384" })
            Check(!LocalPipe.AllowsWebToken(false, integrity, 0, 0) && !LocalPipe.AllowsWebToken(false, integrity, 1, 0),
                "reject-non-medium-web");
        Check(!LocalPipe.AllowsWebToken(false, "S-1-16-8192", 1, 0) && !LocalPipe.AllowsWebToken(false, "S-1-16-8192", 0, 1),
            "reject-elevation-and-uiaccess");
        var path = Path.Combine(AppContext.BaseDirectory, "identity fixture", "webbridge", "Yomori.WebBridge.exe");
        using var bridge = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false, ArgumentList = { "--bridge" } })!;
        await bridge.WaitForExitAsync(deadline.Token);
        Check(bridge.ExitCode == 0, "bridge-fixture");
        Console.WriteLine("PASS WebIdentityChecks: image, PID, Web token, verified Bridge, bad epoch, idle handshake and reconnect");
    }
    else throw new InvalidDataException("fixture-arguments");
    return 0;
}
catch (Exception ex)
{
    // Test output must never include arguments, user identities or filesystem paths.
    Console.Error.WriteLine($"FAIL {ex.GetType().Name} {ex.HResult:X} {ex.TargetSite?.Name}");
    return 1;
}

static void Check(bool ok, string name)
{
    if (ok) return;
    Console.Error.WriteLine($"FAIL {name}");
    throw new InvalidOperationException();
}

static void Reject(Action action, string name)
{
    try { action(); }
    catch (UnauthorizedAccessException) { return; }
    Check(false, name);
}

static async Task CheckBridgeAsync(CancellationToken ct)
{
    using var identity = WindowsIdentity.GetCurrent();
    bool elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    if (elevated) Reject(LocalPipe.RequireOrdinaryWebProcess, "admin-web");
    else LocalPipe.RequireOrdinaryWebProcess();

    var workspace = Guid.NewGuid();
    var epoch = Guid.NewGuid();
    var server = Path.GetFullPath("../server", AppContext.BaseDirectory);
    var webImage = Path.GetFullPath("../web/Yomori.Web.exe", AppContext.BaseDirectory);
    var name = WebBridgePipe.Name(workspace, server);
    var network = new LanNetwork(Guid.NewGuid().ToString(), Guid.NewGuid(), "fixture", "adapter", "192.168.1.2", 24);
    var options = new LanEndpointOptions(workspace, epoch, network.AdapterId, network.NetworkId, network.Address, 24, 8443, "fixture");
    using var desktop = LocalPipe.Listen(name + ".control");
    using var management = Connect(name + ".control");
    await Task.WhenAll(desktop.WaitForConnectionAsync(ct), management.ConnectAsync(ct));
    await using var control = new LanControl(management, Process.GetCurrentProcess(), options, () => [network]);
    using var probe = LocalPipe.ListenForMediumClient(name + ".probe");
    var start = new ProcessStartInfo(webImage)
    {
        WorkingDirectory = Path.GetDirectoryName(webImage)!, UseShellExecute = false, CreateNoWindow = true,
        ArgumentList = { "--web", workspace.ToString(), epoch.ToString(), Environment.ProcessId.ToString(), "space and trailing\\" }
    };
    using var web = WebLauncher.Start(start);
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var bridge = new BridgeServer(workspace, server, control, webImage);
    var listening = bridge.RunAsync(web, stop.Token);
    try
    {
        var connected = probe.WaitForConnectionAsync(ct);
        var exited = web.WaitForExitAsync(ct);
        Check(await Task.WhenAny(connected, exited) == connected, "web-early-exit");
        await connected;
        using var self = Process.GetCurrentProcess();
        Reject(() => LocalPipe.VerifyWebClient(probe, self, webImage), "wrong-client-pid");
        Reject(() => LocalPipe.VerifyWebClient(probe, web, Environment.ProcessPath!), "wrong-client-image");
        Check(LocalPipe.VerifyWebClient(probe, web, webImage) == web.Id, "verified-web");
        if (elevated) Reject(() => LocalPipe.Verify(probe, webImage), "host-must-reject-cross-integrity");
        else Check(LocalPipe.Verify(probe, webImage) == web.Id, "same-integrity-host");
        using var pinned = new LocalPipe.WebBridgePeer(web.Id, webImage);
        var wait = pinned.WaitForExitAsync(ct);
        Check(!wait.IsCompleted, "live-peer");
        await probe.WriteAsync(new byte[] { 1 }, ct);
        await Task.WhenAll(exited, wait);
        Check(web.ExitCode == 0 && !listening.IsCompleted && !bridge.WebReady.IsCompleted, "preflight-without-listener");
        Console.WriteLine(elevated ? "PASS elevated Bridge -> ordinary Web" : "PASS ordinary Bridge -> ordinary Web (UAC branch untested)");
    }
    finally
    {
        stop.Cancel();
        await listening.WaitAsync(TimeSpan.FromSeconds(2));
    }
}

static async Task CheckWebAsync(Guid workspace, Guid epoch, int parent, CancellationToken ct)
{
    LocalPipe.RequireOrdinaryWebProcess();
    var server = Path.GetFullPath("../server", AppContext.BaseDirectory);
    var name = WebBridgePipe.Name(workspace, server);
    var bridgeImage = Path.GetFullPath("../webbridge/Yomori.WebBridge.exe", AppContext.BaseDirectory);
    using (var probe = Connect(name + ".probe"))
    {
        await probe.ConnectAsync(ct);
        using var parentPeer = new LocalPipe.WebBridgePeer(parent, bridgeImage);
        parentPeer.Verify(probe);
        Reject(() => new LocalPipe.WebBridgePeer(parent, Environment.ProcessPath!).Dispose(), "wrong-server-image");
        using var wrong = new LocalPipe.WebBridgePeer(Environment.ProcessId, Environment.ProcessPath!);
        Reject(() => wrong.Verify(probe), "wrong-server-pid");
        await probe.ReadExactlyAsync(new byte[1], ct);
    }
    using (var stale = new BridgeClient(workspace, name, parent))
    {
        try { await stale.VerifyStartupAsync(server, Guid.NewGuid()); Check(false, "stale-epoch"); }
        catch (UnauthorizedAccessException ex) when (ex.Message == "bridge-not-ready") { }
    }
    using var bridge = new BridgeClient(workspace, name, parent);
    await bridge.VerifyStartupAsync(server, epoch);
    using (var stalled = Connect(name))
    {
        await stalled.ConnectAsync(ct);
        var elapsed = Stopwatch.StartNew();
        await stalled.WriteAsync(new byte[] { 1 }, ct); // Incomplete frame prefix.
        Check(await stalled.ReadAsync(new byte[1], ct) == 0 && elapsed.Elapsed >= TimeSpan.FromSeconds(9), "handshake-timeout");
    }
    var status = await bridge.CallAsync(new(Guid.NewGuid(), "status"), ct);
    Check(status.Status == "ready", "status-after-timeout");
}

static NamedPipeClientStream Connect(string name) => new(".", name, PipeDirection.InOut,
    PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
