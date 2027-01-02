using Yomori.Client;
using Yomori.Contracts;
using Yomori.Lan;

namespace Yomori.WebBridge;

public sealed class HostReadBridge : IDisposable
{
    private readonly HostClient _client;
    public HostReadBridge(Guid workspace, string serverDirectory)
    {
        _client = new HostClient(workspace, serverDirectory, "web-readonly", WebReadCapabilities.Required);
    }

    public async Task<WebSnapshot> ReadSnapshotAsync(DeviceGrant grant, CancellationToken ct)
    {
        var snapshot = await _client.ReadSnapshotAsync(ct).ConfigureAwait(false);
        return WebProjection.Snapshot(snapshot, grant, DateTimeOffset.UtcNow);
    }

    public async Task<bool> IsHostReadyAsync(Guid expectedEpoch, CancellationToken ct)
    {
        var reply = await _client.SendAsync(new Command("health"), expectedEpoch, ct).ConfigureAwait(false);
        return reply.Error == null && reply.Position.Epoch == expectedEpoch;
    }

    public async Task<BridgeResponse> ReadAsync(BridgeRequest request, DeviceGrant grant, CancellationToken ct)
    {
        // Keep the paged API shape, but never fetch script text until redaction is verified.
        if (request.Method == "logs") return new(request.Id, "ok", Lines: []);
        if (grant.Channels.Length == 0 && request.Method == "history") return new(request.Id, "ok", History: []);
        if (grant.Channels.Length == 0 && request.Method == "activity") return new(request.Id, "ok", Activity: []);
        if (request.Method == "snapshot")
        {
            // Task and slot pages may reference one another. Project only the complete snapshot.
            WebSnapshot snapshot;
            try { snapshot = await ReadSnapshotAsync(grant, ct).ConfigureAwait(false); }
            catch (InvalidDataException) { return new(request.Id, "error", "无法读取完整的工作区快照。"); }
            if (request.Epoch != Guid.Empty && snapshot.Position.Epoch != request.Epoch)
                return new(request.Id, "resync", "工作区后端已重新启动。");
            return new(request.Id, "ok", Snapshot: snapshot);
        }
        var reply = request.Method switch
        {
            "changes" => await _client.SendAsync(new Command("changes", After: new Cursor(request.Epoch, request.Sequence)), request.Epoch, ct).ConfigureAwait(false),
            "history" => await _client.SendAsync(new Command("history", Offset: request.Offset), request.Epoch, ct).ConfigureAwait(false),
            "activity" => await _client.SendAsync(new Command("activity", Target: request.Batch, Offset: request.Offset), request.Epoch, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException("不支持的 Web 读取操作。")
        };
        return ProjectReply(request, grant, reply);
    }

    internal static BridgeResponse ProjectReply(BridgeRequest request, DeviceGrant grant, Reply reply)
    {
        if (reply.Error?.Code == "resync") return new(request.Id, "resync", "工作区状态已改变，请重新读取快照。");
        if (request.Method == "activity" && reply.Error?.Code == "unknown") return new(request.Id, "ok", Activity: []);
        if (reply.Error != null) return new(request.Id, "error", "暂时无法读取工作区。");
        return request.Method switch
        {
            // Only signal invalidation. The next authorized snapshot supplies the cursor.
            "changes" => new(request.Id, "ok", Changes: reply.Changes is { Length: > 0 } ? [new(0, "refresh", null)] : []),
            "history" => new(request.Id, "ok", History: WebProjection.History(reply.History ?? [], grant), More: reply.More),
            "activity" => ProjectActivity(request, grant, reply),
            _ => new(request.Id, "error", "不支持的 Web 读取操作。")
        };
    }

    private static BridgeResponse ProjectActivity(BridgeRequest request, DeviceGrant grant, Reply reply)
    {
        if (string.IsNullOrWhiteSpace(request.Batch) || reply.Run?.Batch != request.Batch || reply.ObjectId != request.Batch)
            return new(request.Id, "ok", Activity: []);
        var allowed = grant.Channels.ToHashSet(StringComparer.Ordinal);
        var run = WebProjection.Run(reply.Run, allowed.Contains);
        if (run == null) return new(request.Id, "ok", Activity: []);
        var visible = run.Channels.Select(c => c.Channel).ToHashSet(StringComparer.Ordinal);
        var events = (reply.Activity ?? []).Where(a => visible.Contains(a.Channel))
            .Select(a => new WebActivity(a.Channel, a.Index, a.Name, WebProjection.State(a.State), a.At, a.DurationMs, a.ExitCode)).ToArray();
        return new(request.Id, "ok", Activity: events, More: reply.More);
    }

    public void Dispose() { }
}
