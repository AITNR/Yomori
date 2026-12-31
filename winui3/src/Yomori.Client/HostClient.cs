using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using Yomori.Contracts;
using Yomori.Transport;

namespace Yomori.Client;

public sealed class HostClient(Guid workspace, string serverDirectory)
{
    private readonly string _pipe = LocalPipe.Name(workspace, serverDirectory);
    private readonly string _host = Path.Combine(serverDirectory, "Yomori.Host.exe");
    public async Task<Reply> SendAsync(Command command, Guid expectedEpoch = default, CancellationToken ct = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        using var pipe = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        // Verify the actual token user and integrity before sending even the hello. An elevated
        // process may have Administrators as its default object owner instead of its user SID.
        await pipe.ConnectAsync(2500, token).ConfigureAwait(false);
        var pid = LocalPipe.Verify(pipe, _host);
        await LocalPipe.WriteAsync(pipe, new Hello(workspace, Protocol.Major, Protocol.Minor, ["snapshot", "calendar-rules", "parallel-queues", "workspace-config", "steps", "activity", "ax-host", "embedded-host", "gpu-view", "run-notices", "script-logs", "packages", "workspace-policy", "history-findings", "manual-gesture", "script-arguments", "stats-page", "workspace-wizard"]), token).ConfigureAwait(false);
        var hello = await LocalPipe.ReadAsync<Welcome>(pipe, token).ConfigureAwait(false);
        if (hello.Workspace != workspace || hello.Pid != pid || hello.Major != Protocol.Major ||
            hello.Epoch == Guid.Empty || hello.Error != null || !hello.Capabilities.Contains("snapshot") ||
            !hello.Capabilities.Contains("calendar-rules") || !hello.Capabilities.Contains("parallel-queues") ||
            !hello.Capabilities.Contains("workspace-config") || !hello.Capabilities.Contains("steps") || !hello.Capabilities.Contains("activity") || !hello.Capabilities.Contains("ax-host") || !hello.Capabilities.Contains("embedded-host") || !hello.Capabilities.Contains("gpu-view") || !hello.Capabilities.Contains("run-notices") || !hello.Capabilities.Contains("script-logs") || !hello.Capabilities.Contains("packages") ||
            !hello.Capabilities.Contains("workspace-policy") || !hello.Capabilities.Contains("history-findings") || !hello.Capabilities.Contains("manual-gesture") ||
            !hello.Capabilities.Contains("script-arguments") || !hello.Capabilities.Contains("stats-page") || !hello.Capabilities.Contains("workspace-wizard"))
            throw new InvalidDataException("后端身份或协议不匹配，请使用同一套程序。");
        var request = new Request(Guid.NewGuid(), expectedEpoch == default ? hello.Epoch : expectedEpoch, command);
        // Deliberately no automatic replay. A write without a reply must be queried by Operation.
        await LocalPipe.WriteAsync(pipe, request, token).ConfigureAwait(false);
        var reply = await LocalPipe.ReadAsync<Reply>(pipe, token).ConfigureAwait(false);
        if (reply.Id != request.Id || reply.Position.Epoch != hello.Epoch)
            throw new InvalidDataException("响应与原请求不匹配。");
        return reply;
    }

    public async IAsyncEnumerable<Snapshot> WatchAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        Cursor? after = null;
        while (!ct.IsCancellationRequested)
        {
            var reply = await SendAsync(after == null ? new("snapshot") : new("changes", After: after), ct: ct);
            if (reply.Error?.Code == "resync" || reply.Changes is { Length: > 0 })
            {
                after = null; // Refresh one consistent projection for the whole batch of changes.
                continue;
            }
            if (reply.Error != null) throw new InvalidDataException(reply.Error.Message);
            if (reply.Snapshot != null)
            {
                after = reply.Snapshot.Position;
                yield return reply.Snapshot;
            }
            await Task.Delay(750, ct);
        }
    }
}
