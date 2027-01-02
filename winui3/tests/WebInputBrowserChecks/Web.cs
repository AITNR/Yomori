using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.Web;

internal static partial class Checks
{
    private static async Task WebAsync(Run run, int parent, CancellationToken ct)
    {
        LocalPipe.RequireOrdinaryWebProcess();
        using var control = Connect(run.Control("web"));
        using var bridge = new LocalPipe.WebBridgePeer(parent, BridgeImage);
        await control.ConnectAsync(ct);
        bridge.Verify(control);
        var session = await ObservationWire.ReadAsync<Session>(control, ct);
        var local = IPAddress.Parse(Local);
        var peer = IPAddress.Parse(Peer);
        using var client = new ObservationPipeClient(run.Options, parent);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IObservationService>(client);
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapObservationRoutes("fixture", run.Options, (here, remote) => LanEndpoint.Allows(local, 24, here, remote));
        await app.StartAsync(ct);

        // Playwright intercepts the browser socket. Only raw text from that socket goes
        // to TestServer. The fixture cookie lives in this process and never reaches Python.
        var python = Environment.GetEnvironmentVariable("YOMORI_WEB_TEST_PYTHON");
        var start = new ProcessStartInfo(python ?? "py.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-X", "utf8", "-B", "check_browser.py", run.Scenario }
        };
        if (python is null) start.ArgumentList.Insert(0, "-3.13");
        using var driver = Process.Start(start) ?? throw new InvalidOperationException();
        driver.BeginErrorReadLine(); // Never forward raw browser or Playwright diagnostics.
        WebSocket? socket = null;
        Guid operation = default;
        var operations = new HashSet<Guid>();
        var buffer = new byte[65536];
        bool closed = false, done = false;
        try
        {
            while (await driver.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                using var command = JsonDocument.Parse(line);
                var body = command.RootElement;
                var op = body.GetProperty("op").GetString()!;
                object result = new { };
                switch (op)
                {
                    case "init":
                        result = new { origin = $"https://{Local}:8443", channel = ChannelId, answer = Sdp(Peer, "recvonly"), peer = Peer };
                        break;
                    case "open":
                        var url = body.GetProperty("url").GetString();
                        var origin = body.GetProperty("origin").GetString();
                        Check(socket == null && url == $"wss://{Local}:8443/api/v1/observation" &&
                            origin == $"https://{Local}:8443", "observation WSS only");
                        var ws = app.GetTestServer().CreateWebSocketClient();
                        ws.ConfigureRequest = request =>
                        {
                            request.HttpContext.Connection.LocalIpAddress = local;
                            request.HttpContext.Connection.RemoteIpAddress = peer;
                            request.Headers.Origin = origin;
                            request.Headers.Cookie = string.Concat("fixture", "=", session.Cookie);
                        };
                        socket = await ws.ConnectAsync(new Uri(url!), ct);
                        break;
                    case "send":
                        var bytes = Encoding.UTF8.GetBytes(body.GetProperty("raw").GetString()!);
                        await socket!.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
                        break;
                    case "receive":
                        var read = await socket!.ReceiveAsync(buffer, ct).WaitAsync(Timeout, ct);
                        if (read.MessageType == WebSocketMessageType.Close)
                        {
                            Check(read.CloseStatus == WebSocketCloseStatus.NormalClosure && read.CloseStatusDescription == "closed", "clean close");
                            closed = true;
                            result = new { closed };
                            break;
                        }
                        Check(read.MessageType == WebSocketMessageType.Text && read.EndOfMessage, "complete WSS reply");
                        var raw = Encoding.UTF8.GetString(buffer, 0, read.Count);
                        using (var reply = JsonDocument.Parse(raw))
                        {
                            if (reply.RootElement.GetProperty("type").GetString() == "inputApproved")
                            {
                                operation = reply.RootElement.GetProperty("operation").GetGuid();
                                Check(operation != Guid.Empty && operations.Add(operation), "new operation");
                            }
                        }
                        result = new { raw };
                        break;
                    case "observe" or "frame" or "approve" or "deny" or "approved" or "idle" or "click" or "drag"
                        or "hold" or "frozen" or "done":
                        var step = new Step(op, op == "frame" ? 60 : 0, operation, WebChecks: _checks);
                        await ObservationWire.WriteAsync(control, step, ct);
                        var checkpoint = await ObservationWire.ReadAsync<Step>(control, ct);
                        Check(checkpoint == (step with { Stamp = checkpoint.Stamp }), "checkpoint " + op);
                        result = new { stamp = checkpoint.Stamp };
                        done = op == "done";
                        break;
                    default: throw new InvalidDataException();
                }
                await driver.StandardInput.WriteLineAsync(JsonSerializer.Serialize(result).AsMemory(), ct);
            }
            await driver.WaitForExitAsync(ct);
            Check(driver.ExitCode == 0 && closed && done, "browser assertions and teardown");
        }
        finally
        {
            socket?.Dispose();
            driver.StandardInput.Close();
            if (!driver.HasExited) driver.Kill(entireProcessTree: true);
        }
        await app.StopAsync(ct);
    }
}
