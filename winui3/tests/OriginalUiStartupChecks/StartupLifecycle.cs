using Yomori.Contracts;

namespace Yomori.ViewModels;

// Instrument the seven refresh points independently of WinUI. All construction, binding,
// event delivery and shutdown below use the production HostPageModels and HostSession.
internal sealed partial class HostPageModels
{
    internal List<(string Page, Guid Workspace, Snapshot? Snapshot)> Observations { get; } = [];
    private void Observe(string page) => Observations.Add((page, _session.WorkspaceId, Current));
    partial void RefreshShell() => Observe("Shell");
    partial void RefreshTasks() => Observe("Tasks");
    partial void RefreshChannels() => Observe("Channels");
    partial void RefreshSettings() => Observe("Settings");
    partial void RefreshGraphics() => Observe("Graphics");
    partial void RefreshHistory() => Observe("History");
    partial void RefreshSky() => Observe("Sky");
}

internal static class StartupLifecycle
{
    private sealed class NoTraffic : HostSession.IEndpoint
    {
        public HostSession.PendingStore Journal => throw new InvalidOperationException("unexpected journal read");
        public Task<HostSession.Attachment> AttachAsync(bool allowLaunch, string[] grants, HostSession.McpGrant? mcp,
            CancellationToken ct) => throw new InvalidOperationException("unexpected Host launch");
        public Task<(Snapshot View, Guid Observation)> ReadAsync(CancellationToken ct) => throw new InvalidOperationException("unexpected snapshot");
        public Task<Reply> SendAsync(Command command, Guid epoch, CancellationToken ct) =>
            throw new InvalidOperationException("unexpected command");
        public HostSession.IExitWitness Track(Snapshot view) => throw new InvalidOperationException("unexpected tracking");
    }

    internal static async Task CheckUnboundAsync(Action<bool, string> check)
    {
        var calls = 0;
        var dispatcher = new Queue<Action>();
        await using var session = new HostSession(Guid.Empty, dispatcher.Enqueue, _ => { calls++; return new NoTraffic(); });
        var pages = new HostPageModels(session);
        string[] order = ["Shell", "Tasks", "Channels", "Settings", "Graphics", "History", "Sky"];
        check(calls == 0 && !session.Connected && session.Current == null && dispatcher.Count == 0,
            "creating the frontend must not connect, provision data or dispatch work");
        check(pages.Observations.Select(o => o.Page).SequenceEqual(order) &&
            pages.Observations.All(o => o.Workspace == Guid.Empty && o.Snapshot == null), "initial unbound projection");
        var changed = new List<string?>();
        pages.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        pages.ShowMessage("retry");
        pages.ShowMessage("retry");
        check(pages.FrontendMessage == "retry" && changed.SequenceEqual([nameof(pages.FrontendMessage)]), "observable status");
        var id = Guid.NewGuid();
        session.Bind(id);
        check(calls == 1 && dispatcher.Count == 1 && pages.Observations.Count == 7, "binding publishes only on dispatcher");
        dispatcher.Dequeue()();
        check(pages.Observations.Skip(7).Select(o => o.Page).SequenceEqual(order) &&
            pages.Observations.Skip(7).All(o => o.Workspace == id && o.Snapshot == null), "one refresh on binding");
        pages.DetachSession();
        pages.ShowMessage("late update");
        check(changed.Count == 1 && pages.FrontendMessage == "retry", "detached projections ignore callbacks");
        await session.DisposeAsync();
    }
}
