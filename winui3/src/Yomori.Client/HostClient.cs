using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using Yomori.Contracts;
using Yomori.Transport;

namespace Yomori.Client;

public sealed class HostClient(Guid workspace, string serverDirectory, string role = "control", IReadOnlyList<string>? requiredCapabilities = null)
{
    private readonly string _pipe = LocalPipe.Name(workspace, serverDirectory);
    private readonly string _host = Path.Combine(serverDirectory, "Yomori.Host.exe");
    private readonly string _role = string.IsNullOrWhiteSpace(role) ? throw new ArgumentException("角色不能为空。", nameof(role)) : role;
    private readonly string[] _requiredCapabilities = requiredCapabilities?.Distinct(StringComparer.Ordinal).ToArray() ?? Protocol.Capabilities;

    internal async Task<Welcome> HandshakeAsync(Stream pipe, int pid, CancellationToken token)
    {
        await LocalPipe.WriteAsync(pipe, new Hello(workspace, Protocol.Major, Protocol.Minor,
            _requiredCapabilities, LocalPipe.Build, _role), token).ConfigureAwait(false);
        var hello = await LocalPipe.ReadAsync<Welcome>(pipe, token).ConfigureAwait(false);
        if (hello.Workspace != workspace || hello.Pid != pid || hello.Major != Protocol.Major ||
            hello.Minor != Protocol.Minor || hello.Build != LocalPipe.Build || hello.Epoch == Guid.Empty ||
            hello.Error != null || hello.Role != _role || hello.Capabilities == null || !_requiredCapabilities.All(hello.Capabilities.Contains))
            throw new InvalidDataException("后端身份或协议不匹配，请使用同一套程序。");
        return hello;
    }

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
        var hello = await HandshakeAsync(pipe, pid, token).ConfigureAwait(false);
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
    public async Task<Snapshot> ReadSnapshotAsync(CancellationToken ct = default) =>
        (await ReadObservedSnapshotAsync(ct)).View;

    // SendAsync verifies the request ID. Only page zero replaces the Host's
    // observation, including when the calendar forces another attempt.
    public async Task<(Snapshot View, Guid Observation)> ReadObservedSnapshotAsync(CancellationToken ct = default)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var reply = await SendAsync(new("snapshot"), ct: ct);
            if (reply.Error != null || reply.Id == Guid.Empty || reply.Snapshot is not { } basis ||
                basis.Position.Epoch != reply.Position.Epoch)
                throw new InvalidDataException(reply.Error?.Message ?? "快照缺失或后台身份不一致。");
            var observation = reply.Id;
            if (!reply.More) return (basis, observation);
            var tasks = new List<TaskInfo>(basis.Tasks);
            var archived = new List<ArchivedTask>(basis.Archived ?? []);
            var slots = new List<SlotInfo>(basis.Today);
            for (int offset = Protocol.PageSize; ; offset = checked(offset + Protocol.PageSize))
            {
                reply = await SendAsync(new("snapshot", Offset: offset), basis.Position.Epoch, ct);
                if (reply.Error != null || reply.Snapshot is not { } page || reply.Position.Epoch != basis.Position.Epoch ||
                    page.Position.Epoch != basis.Position.Epoch)
                    throw new InvalidDataException(reply.Error?.Message ?? "快照分页缺失或后台身份不一致。");
                if (page.Revision != basis.Revision || page.TodayKey != basis.TodayKey ||
                    page.TodayScope != basis.TodayScope || page.Profile?.Version != basis.Profile?.Version) break;
                if (page.Tasks.Length == 0 && page.Today.Length == 0 && page.Archived is not { Length: > 0 }) throw new InvalidDataException("快照分页没有数据。");
                tasks.AddRange(page.Tasks);
                archived.AddRange(page.Archived ?? []);
                slots.AddRange(page.Today);
                if (!reply.More)
                    return (basis with { Tasks = tasks.ToArray(), Archived = archived.ToArray(), Today = slots.ToArray() }, observation);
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
