using System.Diagnostics;
using System.IO.Pipes;

internal static class ClientSession
{
    private static readonly string _client = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "..", "client", "HostSplitClient.exe"));

    internal static async Task<T> RunAsync<T>(string scenario, CancellationToken ct,
        Func<Process, NamedPipeServerStream, Task<string>, CancellationToken, Task<T>> exercise,
        Guid? operation = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        string name = $"yomori-test-{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(_client)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            ArgumentList = { name, Environment.ProcessId.ToString(), scenario }
        };
        if (operation != null) start.ArgumentList.Add(operation.Value.ToString("N"));
        using var client = Process.Start(start) ?? throw new InvalidOperationException("Cannot start test client");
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
            return await exercise(client, pipe, output, token);
        }
        finally
        {
            if (!client.HasExited)
            {
                client.Kill();
                await client.WaitForExitAsync();
            }
        }
    }
}
