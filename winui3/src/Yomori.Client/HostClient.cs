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
        await LocalPipe.WriteAsync(pipe, new Hello(workspace, Protocol.Major, Protocol.Minor, ["snapshot", "calendar-rules", "parallel-queues", "workspace-config", "steps", "activity", "ax-host", "embedded-host", "gpu-view", "run-notices", "script-logs", "packages", "workspace-policy", "history-findings", "manual-gesture", "script-arguments", "stats-page", "workspace-wizard", "slot-order", "calendar-copy", "dual-view", "pointer-hold", "channel-settings"]), token).ConfigureAwait(false);
        var hello = await LocalPipe.ReadAsync<Welcome>(pipe, token).ConfigureAwait(false);
        if (hello.Workspace != workspace || hello.Pid != pid || hello.Major != Protocol.Major ||
            hello.Epoch == Guid.Empty || hello.Error != null || !hello.Capabilities.Contains("snapshot") ||
            !hello.Capabilities.Contains("calendar-rules") || !hello.Capabilities.Contains("parallel-queues") ||
            !hello.Capabilities.Contains("workspace-config") || !hello.Capabilities.Contains("steps") || !hello.Capabilities.Contains("activity") || !hello.Capabilities.Contains("ax-host") || !hello.Capabilities.Contains("embedded-host") || !hello.Capabilities.Contains("gpu-view") || !hello.Capabilities.Contains("run-notices") || !hello.Capabilities.Contains("script-logs") || !hello.Capabilities.Contains("packages") ||
            !hello.Capabilities.Contains("workspace-policy") || !hello.Capabilities.Contains("history-findings") || !hello.Capabilities.Contains("manual-gesture") ||
            !hello.Capabilities.Contains("script-arguments") || !hello.Capabilities.Contains("stats-page") || !hello.Capabilities.Contains("workspace-wizard") ||
            !hello.Capabilities.Contains("slot-order") || !hello.Capabilities.Contains("calendar-copy") || !hello.Capabilities.Contains("dual-view") || !hello.Capabilities.Contains("pointer-hold") || !hello.Capabilities.Contains("channel-settings"))
            throw new InvalidDataException("后端身份或协议不匹配，请使用同一套程序。");
        var request = new Request(Guid.NewGuid(), expectedEpoch == default ? hello.Epoch : expectedEpoch, command);
        // Deliberately no automatic replay. A write without a reply must be queried by Operation.
        await LocalPipe.WriteAsync(pipe, request, token).ConfigureAwait(false);
        var reply = await LocalPipe.ReadAsync<Reply>(pipe, token).ConfigureAwait(false);
        if (reply.Id != request.Id || reply.Position.Epoch != hello.Epoch)
            throw new InvalidDataException("响应与原请求不匹配。");
        return reply;
    }

    // Both lists use the same offset but can have different lengths. A running task can
    // advance the event cursor without changing the calendar. Preserve the first cursor
    // so watch/changes still sees those events after the remaining pages arrive.
    public async Task<Snapshot> ReadSnapshotAsync(CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var reply = await SendAsync(new("snapshot"), ct: ct);
            var basis = reply.Snapshot ?? throw new InvalidDataException(reply.Error?.Message ?? "缺少快照。");
            if (!reply.More) return basis;
            var tasks = new List<TaskInfo>(basis.Tasks);
            var slots = new List<SlotInfo>(basis.Today);
            for (int offset = Protocol.PageSize; ; offset = checked(offset + Protocol.PageSize))
            {
                reply = await SendAsync(new("snapshot", Offset: offset), basis.Position.Epoch, ct);
                var page = reply.Snapshot ?? throw new InvalidDataException(reply.Error?.Message ?? "缺少快照分页。");
                if (page.Revision != basis.Revision || page.TodayKey != basis.TodayKey) break;
                if (page.Tasks.Length == 0 && page.Today.Length == 0) throw new InvalidDataException("快照分页没有数据。");
                tasks.AddRange(page.Tasks);
                slots.AddRange(page.Today);
                if (!reply.More) return basis with { Tasks = tasks.ToArray(), Today = slots.ToArray() };
            }
        }
        throw new InvalidDataException("读取时日历多次改变，请重新接入。");
    }

    public async IAsyncEnumerable<Snapshot> WatchAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        Cursor? after = null;
        while (!ct.IsCancellationRequested)
        {
            if (after == null)
            {
                var view = await ReadSnapshotAsync(ct);
                after = view.Position;
                yield return view;
                continue;
            }
            var reply = await SendAsync(new("changes", After: after), ct: ct);
            if (reply.Error?.Code == "resync" || reply.Changes is { Length: > 0 })
            {
                after = null; // Refresh one consistent projection for the whole batch of changes.
                continue;
            }
            if (reply.Error != null) throw new InvalidDataException(reply.Error.Message);
            await Task.Delay(750, ct);
        }
    }
}
