using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

internal sealed class ProbeHost(CalendarProbe calendar, MediaProbe media)
{
    private readonly Guid _epoch = Guid.NewGuid();
    private readonly DisplayProbe _display = new();
    private readonly string _client = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "..", "client", "HostSplitClient.exe"));

    internal async Task<Snapshot?> VisitAsync(string scenario, NoticeHistory history, CancellationToken ct)
    {
        if (!_display.ReleaseFailed) _display.AssertDetached();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        string name = $"yomori-test-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var client = Process.Start(new ProcessStartInfo(_client)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            ArgumentList = { name, Environment.ProcessId.ToString(), scenario }
        }) ?? throw new InvalidOperationException("Cannot start test client");
        try
        {
            var output = client.StandardOutput.ReadToEndAsync(token);
            await pipe.WaitForConnectionAsync(token);
            ProbeWire.CheckPeer(pipe, client, _client);
            using (var wrongPeer = Process.GetCurrentProcess())
            {
                try
                {
                    ProbeWire.CheckPeer(pipe, wrongPeer, Environment.ProcessPath!);
                    throw new InvalidOperationException("Accepted an unrelated process as the client");
                }
                catch (UnauthorizedAccessException) { }
            }
            var hello = await ProbeWire.ReadAsync<Hello>(pipe, token);
            Snapshot? sent = null;
            Observation? expected = null;
            if (hello.Version != ProbeWire.Version)
            {
                await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "incompatible"), token);
            }
            else if (_display.ReleaseFailed)
            {
                _display.AssertFailedRelease();
                await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "release-pending"), token);
            }
            else
            {
                if (hello.Action != "attach") throw new InvalidDataException("Unsupported request");
                await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "ready"), token);
                var mount = _display.Attach(client.Id);
                bool detached = false;
                bool observed = false;
                try
                {
                    sent = calendar.Read(_epoch, mount.Token, mount.Frame, history);
                    await ProbeWire.WriteAsync(pipe, sent, token);
                    var frame = await media.PublishAsync(sent.SimulatedFrame, token);
                    var pixel = frame.Frame switch
                    {
                        1 => "FFFF0000", 2 => "FF00FF00", 3 => "FFFFFF00", 4 => "FF0000FF",
                        _ => throw new InvalidDataException("Unexpected frame sequence")
                    };
                    expected = new Observation(sent, frame.Producer, pixel);
                    await ProbeWire.WriteAsync(pipe, frame, token);
                    var sample = await ProbeWire.ReadAsync<SampleReceipt>(pipe, token);
                    if (sample != new SampleReceipt(frame.Resource, frame.Frame, pixel))
                        throw new InvalidDataException("Wrong texture or pixel");
                    _display.ObserveSample(mount.Token, sample.Frame);
                    if (await ProbeWire.ReadAsync<Hello>(pipe, token) != new Hello(ProbeWire.Version, "simulate-input"))
                        throw new InvalidDataException("Missing separate input request");
                    await media.HoldSimulatedInputAsync(token);
                    _display.GrantSimulatedInput(mount.Token);
                    await ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "simulated"), token);
                    observed = true;
                    try
                    {
                        var request = await ProbeWire.ReadAsync<Hello>(pipe, token);
                        if (request != new Hello(ProbeWire.Version, "detach"))
                            throw new InvalidDataException("Expected an explicit detach");
                        detached = true;
                    }
                    catch (EndOfStreamException) when (scenario == "drop") { }
                }
                finally
                {
                    _display.Detach(mount.Token);
                    bool released = false;
                    try
                    {
                        if (observed)
                        {
                            if (!detached) await client.WaitForExitAsync(token);
                            bool lost = false;
                            try { await media.ReleaseSimulatedInputAsync(scenario == "media-exit", token); }
                            catch (EndOfStreamException) when (scenario == "media-exit")
                            {
                                await media.CheckEarlyExitAsync(token);
                                lost = true;
                            }
                            if (!lost)
                            {
                                if (!_display.ConfirmInputRelease(mount.Token))
                                    throw new InvalidOperationException("Wrong input release owner");
                                await media.RetireAsync(!detached, token);
                                released = true;
                            }
                        }
                    }
                    finally { _display.CompleteRelease(mount.Token, released); }
                }
                if (detached != (scenario is "detach" or "media-exit")) throw new InvalidOperationException("Wrong exit path");
                if (detached) await ProbeWire.WriteAsync(pipe,
                    new Hello(ProbeWire.Version, _display.ReleaseFailed ? "release-failed" : "released"), token);
            }
            await client.WaitForExitAsync(token);
            if (scenario is "media-exit" or "blocked") _display.AssertFailedRelease();
            else _display.AssertDetached();
            string received = (await output).Trim();
            if (client.ExitCode != (scenario == "drop" ? 17 : 0) ||
                (scenario is "wrong-version" or "blocked") != (sent is null) ||
                (expected is null ? received.Length != 0 : JsonSerializer.Deserialize<Observation>(received) != expected))
                throw new InvalidOperationException($"Invalid {scenario} response, exit={client.ExitCode}");
            Console.WriteLine($"{scenario} client={client.Id} {received}");
            if (scenario == "blocked") Console.WriteLine("PASS reattach denied after media exit, input pending, GPU ReleaseFailed");
            return sent;
        }
        finally
        {
            if (!client.HasExited) client.Kill();
        }
    }
}
