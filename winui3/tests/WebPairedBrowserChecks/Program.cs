using System.Diagnostics;
using System.IO.Pipes;
using System.Net.NetworkInformation;
using System.Text.Json;
using Yomori.Contracts;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;
using Yomori.WebMedia;
using Endpoint = Yomori.Lan.LanEndpoint;

internal static partial class PairedChecks
{
    private static readonly string Server = Path.GetFullPath("../server", AppContext.BaseDirectory);
    private static readonly string BridgeImage = Path.GetFullPath("../webbridge/Yomori.WebBridge.exe", AppContext.BaseDirectory);
    private static readonly string WebImage = Path.GetFullPath("../web/Yomori.Web.exe", AppContext.BaseDirectory);

    internal static async Task<int> RunAsync(Func<Task<int>> runWeb)
    {
        var args = Environment.GetCommandLineArgs()[1..];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var ct = deadline.Token;
        try
        {
            Require(Console.IsInputRedirected && Console.IsOutputRedirected);
            LocalPipe.RequireOrdinaryWebProcess();
            if (args is ["--bridge"] && Environment.ProcessPath == BridgeImage) await BridgeAsync(ct);
            else if (Environment.ProcessPath == WebImage) return await RunTestServerAsync(runWeb, ct);
            else if (args is ["--host", var pid] && Environment.ProcessPath == Path.Combine(Server, "Yomori.Host.exe"))
            {
                var options = JsonSerializer.Deserialize<LanEndpointOptions>((await Console.In.ReadLineAsync(ct))!)!;
                using var parent = Process.GetProcessById(int.Parse(pid));
                Require(parent.MainModule?.FileName == BridgeImage);
                parent.Exited += (_, _) => deadline.Cancel();
                parent.EnableRaisingEvents = true;
                await SnapshotHostAsync(options, parent.Id, ct);
            }
            else return 2;
            return 0;
        }
        catch (Exception error)
        {
            // Never include exception messages, HTTP payloads, SDP or pairing material in output.
            var lines = new StackTrace(error, true).GetFrames().Where(f => f.GetMethod()?.Module == typeof(PairedChecks).Module)
                .Select(f => Path.GetFileName(f.GetFileName()) + "@" + f.GetFileLineNumber());
            Console.Error.WriteLine($"FAIL {error.GetType().Name} {string.Join(',', lines)}");
            return 1;
        }
    }

    private static void Require(bool value)
    {
        if (!value) throw new InvalidDataException();
    }

    private static Process Start(string image, LanEndpointOptions options)
    {
        var start = new ProcessStartInfo(image)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(image)!,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        if (image == WebImage)
        {
            foreach (var arg in new[] { "--workspace", options.Workspace.ToString(), "--epoch", options.Epoch.ToString(),
                "--server", Server, "--bridge-pid", Environment.ProcessId.ToString(), "--bridge-pipe", WebBridgePipe.Name(options.Workspace, Server),
                "--address", options.Address, "--port", options.Port.ToString(), "--prefix", options.PrefixLength.ToString(),
                "--adapter", options.AdapterId, "--network", options.NetworkId.ToString(), "--certificate", options.CertificateSha256,
                ObservationComposition.StartupHint }) start.ArgumentList.Add(arg);
            return WebLauncher.Start(start);
        }
        start.ArgumentList.Add("--host");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        var child = Process.Start(start)!;
        child.StandardInput.WriteLine(JsonSerializer.Serialize(options));
        return child;
    }

    // The readonly snapshot endpoint remains separate from the optional recording input port.
    private static async Task SnapshotHostAsync(LanEndpointOptions options, int bridge, CancellationToken ct)
    {
        var cursor = new Cursor(options.Epoch, 1);
        var snapshot = new Snapshot(cursor, 1, false, new(1, false), [], [], null, null, 0, false, null,
            Agents: [new("sample", true, "ready")], TodayKey: "2027-01-01",
            Profile: new("v", "theme", false, false, false, [new("sample", "Synthetic colors", true, "")]));
#if PAIRED_INPUT
        var end = Task.Run(() => PairedInputHost.RunAsync(options.Workspace, options.Epoch, bridge, ct), ct);
#else
        var end = Task.Run(() => Require(Console.ReadLine() == "stop"), ct);
#endif
        while (true)
        {
            using var pipe = LocalPipe.Listen(LocalPipe.Name(options.Workspace, Server));
            var connect = pipe.WaitForConnectionAsync(ct);
            if (await Task.WhenAny(connect, end) == end) { await end; return; }
            await connect;
            Require(LocalPipe.Verify(pipe, BridgeImage) == bridge);
            var hello = await LocalPipe.ReadAsync<Hello>(pipe, ct);
            Require(hello.Workspace == options.Workspace && hello.Role == "web-readonly" && hello.Build == LocalPipe.Build &&
                hello.Major == Protocol.Major && hello.Minor == Protocol.Minor && hello.Required.SequenceEqual(WebReadCapabilities.Required));
            await LocalPipe.WriteAsync(pipe, new Welcome(hello.Workspace, Protocol.Major, Protocol.Minor, options.Epoch,
                Environment.ProcessId, WebReadCapabilities.Required, null, LocalPipe.Build, hello.Role), ct);
            var request = await LocalPipe.ReadAsync<Request>(pipe, ct);
            Require(request.Epoch == options.Epoch && request.Command.Operation == Guid.Empty);
            var reply = request.Command.Method switch
            {
                "health" => new Reply(request.Id, cursor),
                "snapshot" => new Reply(request.Id, cursor, Snapshot: snapshot),
                "changes" => new Reply(request.Id, cursor, Changes: []),
                _ => throw new InvalidDataException()
            };
            await LocalPipe.WriteAsync(pipe, reply, ct);
        }
    }

    private static async Task BridgeAsync(CancellationToken ct)
    {
        Require(WebMediaSender.IsAvailable);
        // Use the OS default interface before launching Chromium. TestServer has
        // no real subnet. For a point-to-point address use a synthetic /24 only
        // inside this test. TestEndpoint and SyntheticHost require exact equality.
        var index = int.Parse(Environment.GetEnvironmentVariable("YOMORI_PAIRED_INTERFACE")!);
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .Where(n => n.Supports(NetworkInterfaceComponent.IPv4) && n.GetIPProperties().GetIPv4Properties().Index == index)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .First(a => a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred &&
                Endpoint.Usable(a.Address, a.PrefixLength == 32 ? 24 : a.PrefixLength));
        var prefix = address.PrefixLength == 32 ? 24 : address.PrefixLength;
        var o = new LanEndpointOptions(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString(), Guid.NewGuid(),
            address.Address.ToString(), prefix, 14433, "test-server");
        var network = new LanNetwork(o.AdapterId, o.NetworkId, "fixture", "fixture", o.Address, o.PrefixLength);
        var name = LanControlPipe.Name(o.Workspace, Server);
        using var desktop = LocalPipe.Listen(name);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(desktop.WaitForConnectionAsync(ct), client.ConnectAsync(ct));
        Require(LocalPipe.Verify(desktop, BridgeImage) == Environment.ProcessId);
        await using var lan = new LanControl(client, Process.GetCurrentProcess(), o, () => [network]);
        using var snapshot = Start(Path.Combine(Server, "Yomori.Host.exe"), o);
#if PAIRED_INPUT
        var scene = await snapshot.StandardOutput.ReadLineAsync(ct) ?? throw new EndOfStreamException();
        var host = new SyntheticHost(o, snapshot, scene);
        var inputPipe = await InputHostPipe.ConnectAsync(o.Workspace, o.Epoch, Server, ct) ?? throw new InvalidDataException();
#else
        var host = new SyntheticHost(o);
        InputHostPipe? inputPipe = null;
#endif
        // Synthetic-only test composition. Actual pairing, per-connection approval
        // and masked transport are required. This does not enable the packaged gate.
        await using var owner = await ObservationComposition.BindAsync(lan.Sessions, o, lan.Observations, host,
            host.Components(o.Address), hostAuthorized: true, realFramesVerified: true, TimeProvider.System,
            lan.Inputs, inputPipe, inputVerified: host.Input != null)
            ?? throw new InvalidDataException();
        Require((owner.Input != null) == (host.Input != null) && !lan.TasksEnabled);
        var ready = lan.ReadyAsync(null, ct);
        Require(await LocalPipe.ReadAsync<LanControlPipe.Ready>(desktop, ct) is
            { Error: null, ObservationAvailable: true } state && state.InputAvailable == (host.Input != null));
        await ready;
        var server = new BridgeServer(o.Workspace, Server, lan, WebImage);
        server.BindMedia(owner);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, lan.Stopping);
        using var web = Start(WebImage, o);
        var reads = server.RunAsync(web, lifetime.Token);
        var observations = owner.RunAsync(web, lifetime.Token);
        try
        {
            Require(await web.StandardOutput.ReadLineAsync(ct) == "started");
            await server.WebReady.WaitAsync(TimeSpan.FromSeconds(6), ct);
            Console.WriteLine(JsonSerializer.Serialize(new { origin = $"https://{o.Address}:{o.Port}",
                localPrefix = address.PrefixLength, testPrefix = prefix }));
            await DriveAsync(web, desktop, owner, host, lifetime.Token);
            await web.WaitForExitAsync(ct);
            Require(web.ExitCode == 0);
            await snapshot.StandardInput.WriteLineAsync("stop");
            await snapshot.WaitForExitAsync(ct);
            Require(snapshot.ExitCode == 0);
        }
        catch
        {
            Console.Error.WriteLine($"BridgePrepare={host.Preparing} PionPrepared={host.Prepared} " +
                $"PionConfirmed={host.Confirmed} SentAny={!host.Receipts.IsEmpty}");
            throw;
        }
        finally
        {
            lifetime.Cancel();
            web.StandardInput.Close();
            snapshot.StandardInput.Close();
            await Task.WhenAll(reads, observations).WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
