using Yomori.Transport;
using Yomori.WebBridge;

internal static partial class Checks
{
    private static async Task RejectedAsync(Guid workspace, ObservationHostHello hello, object? query, CancellationToken ct)
    {
        using var pipe = Client(WebObservationHostWire.Name(workspace, Server));
        await pipe.ConnectAsync(1500, ct);
        await LocalPipe.WriteAsync(pipe, hello, ct);
        if (query != null)
        {
            var response = await WebTaskWire.ReadAsync<ObservationHostWelcome>(pipe, ct);
            Check(response.Available, "probe unavailable");
            await LocalPipe.WriteAsync(pipe, query, ct);
        }
        try { Check(await pipe.ReadAsync(new byte[1], ct) == 0, "accepted unexpected request"); }
        catch (IOException) { Check(true, "closed"); }
    }

    private static async Task BridgeAsync(CancellationToken ct)
    {
        Guid workspace = Guid.NewGuid(), epoch = Guid.NewGuid();
        var hello = Hello(workspace, epoch);
        var host = Path.Combine(Server, "Yomori.Host.exe");
        Guid previous = Guid.Empty;
        foreach (var final in new[] { "exit", "retire", "lost", "quit" })
        {
            using var process = Start(host, "--host", workspace.ToString(), epoch.ToString(), Environment.ProcessId.ToString());
            async Task ChangeAsync(string action)
            {
                await process.StandardInput.WriteLineAsync(action);
                if (action != "quit") Check(await process.StandardOutput.ReadLineAsync(ct) == "changed", "fixture mutation");
            }
            try
            {
                Check(await process.StandardOutput.ReadLineAsync(ct) == "ready", "fixture Host");
                if (final == "exit")
                {
                    foreach (var bad in new[] { hello with { Epoch = Guid.NewGuid() }, hello with { Workspace = Guid.NewGuid() },
                        hello with { Pid = 1 }, hello with { Role = "web-readonly" }, hello with { Role = WebTaskWire.Role },
                        hello with { Build = "other" } }) await RejectedAsync(workspace, bad, null, ct);
                    foreach (object bad in new object[] { new { Channel = "a", Hwnd = 1 }, new { Channel = "a", Command = "surface-mount" },
                        new { Channel = "a", TargetGeneration = Guid.NewGuid() }, new { Channel = "a", Lease = Guid.NewGuid() },
                        new { Channel = "wrong" }, new { Channel = "a!" }, new { Channel = "" } })
                        await RejectedAsync(workspace, hello, bad, ct);
                }

                using var client = new LocalObservationHost(workspace, epoch, Server, ct);
                Check(await client.IsAvailableAsync(ct), "trusted probe");
                HostObservationWindow Open(string channel = "a")
                {
                    var current = client.Inspect(channel);
                    Check(current != null && current.Workspace == workspace && current.Epoch == epoch && current.Channel == channel &&
                        current.TargetGeneration != previous && current.TargetGeneration != Guid.Empty && current.DedicatedWindow &&
                        current.Hwnd == 300 && current.Title == "fixture" && current.Width == 640 && current.Height == 360 &&
                        current.ProcessCreatedUtcTicks > 0 && current.ProcessId > 0 && current.SessionId > 0 &&
                        !current.Invalidated.IsCancellationRequested && current.Invalidated.CanBeCanceled, "missing or stale target");
                    previous = current!.TargetGeneration;
                    return current;
                }
                if (final == "exit")
                {
                    foreach (var bad in new[] { "time", "viewer-time", "no-window", "two", "desktop" })
                    {
                        await ChangeAsync(bad);
                        Check(client.Inspect("a") == null, "invalid initial evidence");
                    }
                    await ChangeAsync("reset");
                    var first = Open();
                    for (int i = 0; i < 32; i++) Check(client.Inspect("a") == first, "unstable window");
                    var checks = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => client.Inspect("a"), ct)));
                    Check(checks.All(w => w == first), "overlapping requests changed identity");
                    Check(client.Inspect("b") == null && !first.Invalidated.IsCancellationRequested, "changed channel");
                    client.Release(Guid.NewGuid());
                    Check(client.Inspect("a") == first, "wrong generation released");
                    client.Release(first.TargetGeneration);
                    Check(first.Invalidated.IsCancellationRequested, "release");
                    await ChangeAsync("other");
                    var other = Open("b");
                    client.Release(first.TargetGeneration);
                    Check(client.Inspect("b") == other, "late release");
                    client.Release(other.TargetGeneration);
                    await ChangeAsync("reset");
                    foreach (var change in new[] { "binding", "instance", "session", "agent", "version", "hwnd", "title", "pid",
                        "time", "viewer-time", "height", "width", "window-generation", "selection-generation", "desktop", "two", "no-window" })
                    {
                        var window = Open();
                        await ChangeAsync(change);
                        await InvalidatedAsync(window, ct);
                        await ChangeAsync("reset");
                        Check(client.Inspect("a") == null, "old recheck accepted a replacement");
                        client.Release(window.TargetGeneration);
                    }
                    var beforeCheck = Open();
                    await ChangeAsync("two");
                    Check(client.Inspect("a") == null && beforeCheck.Invalidated.IsCancellationRequested, "live recheck");
                    await ChangeAsync("reset");
                }
                var last = Open();
                await ChangeAsync(final);
                await InvalidatedAsync(last, ct);
                if (final != "quit") await ChangeAsync("quit");
                await process.WaitForExitAsync(ct);
                Check(process.ExitCode == 0, "fixture Host exit");
            }
            finally { await StopAsync(process); }
        }
    }

    private static async Task InvalidatedAsync(HostObservationWindow window, CancellationToken ct)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = window.Invalidated.Register(() => signal.TrySetResult());
        await signal.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Check(window.Invalidated.IsCancellationRequested, "missed revocation without frames");
    }
}
