using Yomori.Contracts;
using Yomori.Backend.Windows;

// No OS, agent, disk or input access. Compile the actual host route and grammar in this assembly.
namespace Yomori.Services
{
    internal static class FailureLog { internal static void Write(string name, int code, bool localOnly) { } }
}
namespace Yomori.Backend.Windows
{
    internal sealed class WorkspaceAgent
    {
        internal sealed record LiveOutcome(string Delivery, bool Released, bool Evidence, int Completed, long ReleaseTicks, long FrameTicks);
        internal sealed class VideoPipe
        {
            internal bool Ended { get; set; }
            internal (long, long) Returned { get; set; }
            internal bool HasReturned(long sequence, long captured) => Returned == (sequence, captured);
            internal int DesktopCalls { get; private set; }
            internal Task<LiveOutcome> ControlDesktopAsync(ControlLiveRequest request, Func<bool> current, CancellationToken stop)
            {
                DesktopCalls++;
                return Task.FromResult(new LiveOutcome("delivered", true, current(), 1, request.Sequence + 1, request.Sequence + 2));
            }
        }
        internal string Channel => "test";
        internal string Generation { get; set; } = "g";
        internal string InspectionGeneration(object target) => Generation;
        internal static long CheckVideoReader(int peer) => 77;
        internal static (int[] Costs, int Requested, bool Pointer)? DescribeLiveBatch(ControlLiveRequest request) =>
            LiveWindowBatch.Read(request.Commands, request.Width, request.Height, request.Relative) is { } batch
                ? (batch.Costs, batch.Requested, batch.Pointer) : null;
        internal int Calls { get; private set; }
        internal Func<Func<bool>, CancellationToken, Task<LiveOutcome>> Respond { get; set; } = (_, _) =>
            Task.FromResult(new LiveOutcome("delivered", true, true, 1, 101, 102));
        internal Task<LiveOutcome> ControlLiveAsync(string generation, long adapter, SkyInspection target, string reference,
            string commands, int width, int height, bool relative, Func<bool> current, CancellationToken stop)
        {
            if (generation != Generation || adapter != 17 || reference != "ref" || !current()) throw new InvalidOperationException();
            Calls++;
            return Respond(current, stop);
        }
    }
}
namespace Yomori.Host
{
    internal sealed partial class HostState
    {
        private sealed record Entry(Command Intent, string State);
        private sealed record Target(string Mode = "direct_gpu", string Version = "v");
        private sealed record Surface(Target Target);
        private sealed record Gpu(Guid Lease, Guid Binding)
        {
            internal long ActiveAdapter => 17;
            internal bool Retiring => false;
            internal Gpu View => this;
        }
        private sealed class Config
        {
            internal string Version => "v";
            internal void CheckCurrent() { }
            internal string AgentReadiness(WorkspaceAgent agent) => "ready";
            internal Target Target(string? channel, string mode) => new();
            internal SkyPreferences SkyPreferences => new(true, true, true, false, "", "", "");
        }
        private static class ManualInput
        {
            internal static volatile bool Foreground = true;
            internal static bool Focused(long window, int peer) => window == 5 && peer == 7 && Foreground;
        }
        private sealed record SkyReview(Guid Code, Command Viewer, bool Delegated, bool Desktop, string? ControlMode)
        {
            internal int Peer => 7;
            internal int ReaderPid => 7;
            internal long ReaderStarted => 77;
            internal string Generation => "g";
            internal string? Reference => Desktop ? null : "ref";
            internal SkyInspection View { get; } = new("test", 800, 600);
            internal int Lifetime => 300000;
            internal long Started { get; } = Environment.TickCount64;
            internal bool LocalLive => true;
            internal bool Approved => true;
            internal bool Paused => false;
            internal long LiveAdapter => 17;
            internal LiveProgress Control { get; } = new();
            internal ReviewHeartbeat Contact { get; } = new(Environment.TickCount64);
            internal bool ContactLost() => Contact.Lost();
        }
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Dictionary<Guid, Entry> _entries = [];
        private readonly Dictionary<Guid, int> _viewers = [];
        private readonly Dictionary<Guid, Surface> _surfaces = [];
        private readonly Dictionary<string, Gpu> _gpu = [];
        private readonly HashSet<Guid> _inspecting = [];
        private readonly Config _config = new();
        private readonly WorkspaceDelegation _delegation;
        private readonly Agents _agent = new([new()]);
        private sealed record Agents(WorkspaceAgent[] All);
        private WorkspaceAgent Endpoint => _agent.All[0];
        private SkyReview? _skyReview;
        private WorkspaceAgent.VideoPipe? _videoPipe = new();
        private Guid? _inputOperation;
        private bool _blocked;
        private bool LocalLiveAvailable => !_blocked && LiveInputAvailable;
        private bool SkyConfigured => true;
        private bool AllowInput => true;
        private bool ShuttingDown => false;
        private string McpMode => "write";
        private Cursor Position => new(Guid.Empty, 1);
        private bool InputSurfaceReady(Surface view, Guid lease, Guid binding) => true;
        private void ExpireSkyReview() => _delegation.Expire();
        private void EndSkyReview(string phase) { if (_skyReview != null) EndLiveReview(_skyReview, phase); }
        private void StopVideoPipe() { if (_videoPipe != null) _videoPipe.Ended = true; _videoPipe = null; }
        private void Block() => _blocked = true;
        private void Save(Entry entry) { RejectLiveIntent(entry.Intent); _entries[entry.Intent.Operation] = entry; }
        private void Changed(string kind, string operation) { }
        private Reply Failure(Guid id, string code, string stage, string message, string action, bool uncertain) =>
            new(id, Position, new(code, stage, message, action, uncertain));
    }
}
