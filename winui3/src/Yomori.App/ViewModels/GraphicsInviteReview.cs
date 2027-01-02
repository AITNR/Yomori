using Yomori.Contracts;

namespace Yomori.ViewModels;

// A local review is bound to one snapshot. The review code only lives in the async call,
// never in the page model, a durable operation or an auto-generated record.ToString().
internal sealed class GraphicsInviteReview
{
    private readonly Snapshot _basis;
    internal ProfileChannel Channel { get; }
    internal SurfaceView? Original { get; }
    internal Guid Epoch => _basis.Position.Epoch;
    private string Version => _basis.Profile!.Version;
    private Guid Instance { get; }

    internal static bool Supports(string mode) => mode is "mstscax" or "mstscax_capture" or "embedded" or "direct_gpu";

    internal GraphicsInviteReview(Snapshot snapshot, string channel)
    {
        _basis = snapshot;
        Channel = snapshot.Profile?.Channels.SingleOrDefault(c => c.Id == channel && c.Enabled)
            ?? throw new InvalidOperationException("请先选择可用通道。");
        Original = Surface(snapshot);
        Instance = Original?.Instance ?? Guid.NewGuid();
        if (snapshot.Surfaces == null || string.IsNullOrWhiteSpace(channel) || string.IsNullOrWhiteSpace(Channel.Host) ||
            string.IsNullOrWhiteSpace(Channel.Account) || Channel.Width <= 0 || Channel.Height <= 0 ||
            Epoch == Guid.Empty || Instance == Guid.Empty || string.IsNullOrWhiteSpace(Version) ||
            Original != null && (!Supports(Original.Mode) || Original.Pid <= 0 || Original.Error != null ||
                Original.State is not ("ready" or "authorizing" or "connecting" or "connected" or "waiting-frame" or "presenting")))
            throw new InvalidOperationException("目标或原画面状态不完整，请重新核对。");
    }

    private SurfaceView? Surface(Snapshot snapshot) => snapshot.Surfaces?.SingleOrDefault(s => s.Channel == Channel.Id);

    private bool Allowed(Snapshot? now) => now is { AllowGraphics: true, Maintenance: false, Active: null, Unresolved: null, Surfaces: not null,
            Profile: { Policy: { Mcp: "write", HostPid: > 0, WizardPending: false, AgentEnabled: true, Pending: 0 } policy,
                Sky: { Enabled: true, Control: true, External: true } } profile } &&
        now.Position.Epoch == Epoch && now.Revision == _basis.Revision && profile.Version == Version &&
        _basis.Profile?.Policy is { } original && policy.HostPid == original.HostPid && policy.Started == original.Started &&
        policy.McpUntil == original.McpUntil && (policy.McpUntil == null || policy.McpUntil > DateTimeOffset.UtcNow) &&
        profile.Channels.Count(c => c.Id == Channel.Id) == 1 && profile.Channels.Contains(Channel) &&
        now.Surfaces.Count(s => s.Channel == Channel.Id) <= 1;

    internal bool Unchanged(Snapshot? now)
    {
        if (!Allowed(now)) return false;
        var current = Surface(now!);
        return Original == null ? current == null : current != null && current.Instance == Instance &&
            current.Mode == Original.Mode && current.Pid == Original.Pid && current.State == Original.State &&
            current.LoggedIn == Original.LoggedIn && current.Mounted == Original.Mounted && current.Error == null;
    }

    private static Guid ParseId(string? text) => Guid.TryParseExact(text, "N", out var id) && id != Guid.Empty &&
        id.ToString("N") == text ? id : throw new InvalidOperationException("后台确认编号无效，请重新核对。");

    private static (bool Disconnect, string Code) ParseClaim(string? value)
    {
        var parts = value?.Split(':');
        if (parts is not ["connect" or "disconnect", var code])
            throw new InvalidOperationException("申请格式无效，请重新核对。");
        ParseId(code);
        return (parts[0] == "disconnect", code);
    }

    internal enum Decision { Cancel, Decline, Accept }
    internal enum Outcome { Cancelled, Declined, ConnectRequested, DisconnectRequested, Unconfirmed }

    // The Host starts the only authoritative clock when the caller applies. Our ceiling
    // bounds an abandoned dialog. It cannot tell us how long the caller has already waited.
    internal async Task<Outcome> RunAsync(string mode, Func<Snapshot?> live,
        Func<Command, CancellationToken, Task<Reply>> send, Func<Task> refresh,
        Func<bool, string, Func<bool>, Task<Decision>> confirm, Action revokeInput,
        CancellationToken leave, Func<long> ticks)
    {
        var started = ticks();
        bool InTime() => ticks() - started is >= 0 and < 60_000;
        bool Valid() => !leave.IsCancellationRequested && InTime() && Unchanged(live());
        Snapshot Check(bool original = true)
        {
            leave.ThrowIfCancellationRequested();
            if (!InTime()) throw new TimeoutException();
            var now = live();
            if (now == null || !(original ? Unchanged(now) : Allowed(now)))
                throw new InvalidOperationException("授权、通道或当前连接已变化。");
            return now;
        }
        bool SameWorker(SurfaceView? surface, int pid) => surface != null && surface.Instance == Instance &&
            surface.Channel == Channel.Id && surface.Mode == mode && surface.Pid == pid && pid > 0 && surface.Error == null;

        if (!Supports(mode) || Original != null && Original.Mode != mode) throw new InvalidOperationException();
        Check();
        // Let a late claim return its code for cleanup, even if the page has gone away.
        var claim = await send(new("surface-invite", Revision: _basis.Revision, Channel: Channel.Id,
            Name: mode, Instance: Instance, Version: Version), CancellationToken.None);
        var (disconnect, code) = ParseClaim(claim.ObjectId);
        var completed = false;
        Guid operation = default;
        try
        {
            Check();
            if (disconnect ? Original == null : Original is { State: not "ready" })
                throw new InvalidOperationException("申请与原画面不匹配。");
            var decision = await confirm(disconnect, code, Valid);
            Check();
            if (decision != Decision.Accept)
                return decision == Decision.Decline ? Outcome.Declined : Outcome.Cancelled;

            await refresh();
            Check();
            if (disconnect)
            {
                revokeInput();
                Check();
                var closed = await send(new("surface-close", Revision: _basis.Revision, Target: code, Name: mode,
                    Channel: Channel.Id, Version: Version, Instance: Instance, Enabled: true), leave);
                completed = true;
                var remaining = Surface(Check(original: false));
                return SameWorker(closed.Surface, Original!.Pid) && closed.Surface!.State == "closing" &&
                    (remaining == null || SameWorker(remaining, Original.Pid) && remaining.State == "closing")
                    ? Outcome.DisconnectRequested : Outcome.Unconfirmed;
            }

            // Bind the normal prompt *after* local review so an invitation that expired or
            // was withdrawn during the dialog cannot even start a graphics worker.
            var prompt = await send(new("surface-prompt", Revision: _basis.Revision, Target: code, Instance: Instance,
                Channel: Channel.Id, Name: mode, Version: Version), leave);
            operation = ParseId(prompt.ObjectId);
            Check();
            if (Original == null)
            {
                var prepared = await send(new("surface-prepare", Instance, _basis.Revision, Name: mode,
                    Channel: Channel.Id, Version: Version, Enabled: true), leave);
                if (prepared.ObjectId != Instance.ToString("N")) return Outcome.Unconfirmed;
            }
            int? pid = Original?.Pid;
            for (int i = 0; i < 25; i++)
            {
                var worker = Surface(Check(original: Original != null));
                if (worker != null)
                {
                    pid ??= worker.Pid;
                    if (!SameWorker(worker, pid.Value)) return Outcome.Unconfirmed;
                    if (worker.State == "ready")
                    {
                        var connected = await send(new("surface-connect", operation, _basis.Revision, Name: mode,
                            Channel: Channel.Id, Version: Version, Instance: Instance, Enabled: true), leave);
                        completed = true;
                        var after = Surface(Check(original: false));
                        return connected.ObjectId == Instance.ToString("N") && SameWorker(after, pid.Value) &&
                            after!.State is "ready" or "authorizing" or "connecting" or "connected" or "waiting-frame" or "presenting"
                            ? Outcome.ConnectRequested : Outcome.Unconfirmed;
                    }
                    if (worker.State != "starting") return Outcome.Unconfirmed;
                }
                else if (pid.HasValue) return Outcome.Unconfirmed;
                await Task.Delay(250, leave);
                Check(original: false);
                await refresh();
            }
            Check(original: false);
            await send(new("operation", Instance), leave);
            return Outcome.Unconfirmed;
        }
        finally
        {
            // A successful decline is an idempotent acknowledgement, not proof that the
            // originating client saw it. Neither cleanup operation can close a surface.
            if (!completed)
            {
                try { await send(new("decline-invite", Target: code), CancellationToken.None); }
                finally
                {
                    if (operation != Guid.Empty)
                        await send(new("dismiss-desktop", Instance: operation), CancellationToken.None);
                }
            }
        }
    }
}
