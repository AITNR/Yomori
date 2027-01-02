using Yomori.Backend.Windows;
using Yomori.Contracts;
using Yomori.Host;

internal static class HostReadChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        await WithWorkspaceAsync(async (id, workspace) =>
        {
            using var host = new HostState(workspace, false, TimeProvider.System, null, false, false);
            var cursor = new Cursor(host.Epoch, 0);
            Task<Reply> Send(Command command, bool web = true) => host.DispatchAsync(
                new Request(Guid.NewGuid(), host.Epoch, command), Environment.ProcessId, default, web);

            check((await Send(new("health"))).Snapshot != null, "Web health denied");
            check((await Send(new("snapshot", Offset: Protocol.PageSize))).Snapshot != null, "Web snapshot page denied");
            check((await Send(new("changes", After: cursor))).Changes != null, "Web cursor denied");
            check((await Send(new("history", Offset: Protocol.PageSize))).History != null, "Web history page denied");
            check((await Send(new("activity", Target: "missing", Offset: Protocol.PageSize))).Error is
                { Code: "unknown", Stage: "activity" }, "Web activity did not reach the batch lookup");
            check((await Send(new("changes", After: new(Guid.NewGuid(), 0)))).Error?.Code == "resync",
                "a stale cursor did not request resynchronization");

            Command[] denied = [
                new("operation"), new("script-lines"), new("stats-page"), new("totals"), new("notices"), new("diagnostics"),
                new("manual-input"), new("mirror-credential-prompt"), new("mirror-credential"), new("control.live"),
                new("shutdown"), new("other"), new("HEALTH"), new("health", Offset: 1), new("health", After: cursor),
                new("snapshot", Offset: -1), new("snapshot", Target: "other"), new("snapshot", Operation: Guid.NewGuid()),
                new("snapshot", MirrorCredential: string.Empty), new("snapshot", Gesture: new(1, 1, "move", 0, 0)),
                new("snapshot", LiveControl: new("", 1, 1, false, 1, 1)), new("changes"),
                new("changes", After: new(Guid.Empty, 0)), new("changes", After: new(host.Epoch, -1)),
                new("changes", After: cursor, Offset: 1), new("history", Offset: -1), new("history", Channel: ""),
                new("history", Enabled: false), new("activity"), new("activity", Target: " "),
                new("activity", Target: new string('a', 161)), new("activity", Target: "batch", Offset: -1),
                new("activity", Target: "batch", Name: "extra"), new("activity", Target: "batch", Index: 0)
            ];
            foreach (var (command, index) in denied.Select((command, index) => (command, index)))
            {
                var reply = await Send(command);
                check(reply.Error is { Code: "denied", Stage: "web" } && reply.Snapshot == null && reply.Run == null,
                    $"Web role did not reject case {index} ({command.Method}) before dispatch");
            }
            check((await Send(null!)).Error is { Code: "denied", Stage: "web" }, "Web role accepted null command");
            await MediaBoundaryChecks.RunAsync(check, id, cursor, command => Send(command));
            check((await Send(new("diagnostics"), web: false)).Operations != null, "desktop diagnostics blocked by Web role");
        });
        await WithWorkspaceAsync((id, workspace) => HostRolloverChecks.RunAsync(id, workspace, check));
    }

    private static async Task WithWorkspaceAsync(Func<Guid, Workspace, Task> run)
    {
        // Use a fresh, empty Host workspace with no agent, desktop, input or execution rights.
        var id = Guid.NewGuid();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Yomori", "HostWorkspaces", id.ToString("N"));
        if (Directory.Exists(root)) throw new IOException("Test workspace already exists.");
        var workspace = new Workspace(id);
        try
        {
            if (!string.Equals(workspace.Root, root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Unexpected test workspace location.");
            await run(id, workspace);
        }
        finally
        {
            workspace.Dispose();
            if (string.Equals(workspace.Root, root, StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, recursive: true);
        }
    }
}
