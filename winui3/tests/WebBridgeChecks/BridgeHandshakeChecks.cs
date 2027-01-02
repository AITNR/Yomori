using System.IO.Pipes;
using Yomori.Client;
using Yomori.Contracts;
using Yomori.Transport;
using Yomori.WebBridge;

internal static class BridgeHandshakeChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var workspace = Guid.NewGuid();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var name = "Yomori.WebBridgeChecks." + Guid.NewGuid().ToString("N");
        using var server = LocalPipe.Listen(name);
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(server.WaitForConnectionAsync(ct), pipe.ConnectAsync(ct));
        var pid = LocalPipe.Verify(pipe, Environment.ProcessPath!);
        check(pid == Environment.ProcessId && LocalPipe.Verify(server, Environment.ProcessPath!) == pid,
            "isolated handshake pipe identity mismatch");
        var web = new HostClient(workspace, AppContext.BaseDirectory, "web-readonly", WebReadCapabilities.Required);
        var control = new HostClient(workspace, AppContext.BaseDirectory);
        string[] required = ["snapshot", "changes", "history", "activity", "paired-build"];
        var welcome = new Welcome(workspace, Protocol.Major, Protocol.Minor, Guid.NewGuid(), pid, required, null,
            LocalPipe.Build, "web-readonly");

        async Task<bool> Accepts(HostClient client, Welcome answer)
        {
            var pending = client.HandshakeAsync(pipe, pid, ct);
            var hello = await LocalPipe.ReadAsync<Hello>(server, ct);
            var isWeb = client == web;
            check(hello.Workspace == workspace && hello.Build == LocalPipe.Build && hello.Major == Protocol.Major &&
                hello.Minor == Protocol.Minor && hello.Role == (isWeb ? "web-readonly" : "control") &&
                hello.Required.SequenceEqual(isWeb ? required : Protocol.Capabilities), "unexpected role, version or requested capabilities");
            await LocalPipe.WriteAsync(server, answer, ct);
            try { await pending; return true; }
            catch (InvalidDataException) { return false; }
        }

        check(await Accepts(web, welcome), "Web role declined the exact read-only capability set");
        check(await Accepts(web, welcome with { Capabilities = Protocol.Capabilities }), "Web role declined the full Host set");
        foreach (var missing in required)
            check(!await Accepts(web, welcome with { Capabilities = required.Where(c => c != missing).ToArray() }),
                "Web role accepted missing capability " + missing);
        var desktop = welcome with { Role = "control" };
        check(!await Accepts(control, desktop), "default control client admitted a partial Host");
        check(await Accepts(control, desktop with { Capabilities = Protocol.Capabilities }), "default control client lost full access");
        foreach (var invalid in new[] { desktop, welcome with { Minor = Protocol.Minor + 1 }, welcome with { Major = Protocol.Major + 1 },
            welcome with { Pid = pid + 1 }, welcome with { Build = "other" }, welcome with { Epoch = Guid.Empty },
            welcome with { Workspace = Guid.NewGuid() }, welcome with { Error = "capability" } })
            check(!await Accepts(web, invalid), "Web role accepted mismatched peer, role, build, workspace or version");
    }
}
