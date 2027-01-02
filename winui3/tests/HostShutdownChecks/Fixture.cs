using Yomori.Contracts;

namespace Yomori.Host;

// Only the countdown partial is linked. The production Host's process/OS delegates,
// journal, desktop, script runner and IPC listener are not wired into this executable.
internal sealed partial class HostState
{
    private sealed class Clock : TimeProvider
    {
        internal long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private sealed class Config
    {
        internal bool WizardPending { get; set; }
        internal bool Local { get; set; } = true;
        internal string Version { get; set; } = "original";
        internal bool Pinned { get; set; } = true;
        internal (bool ShutdownAfterDone, int ShutdownDelaySeconds) Preferences { get; set; } = (true, 5);
        internal IDisposable PinCurrent() => Pinned ? new MemoryStream() : throw new IOException();
    }

    private readonly Clock _clock = new();
    private readonly Config _config = new();
    private readonly Dictionary<int, long?> _processes = new() { [1] = 100, [2] = 200 };
    private readonly Dictionary<Guid, (RunInfo? Run, string State)> _entries = [];
    private readonly List<string> _changes = [];
    private readonly TaskCompletionSource<int?> _receipt = new();
    private int _requests;
    private string? _warning;
    private long? ReadFrontend(int peer) => _processes.GetValueOrDefault(peer, 0L);
    private Task<int?> RequestPowerOff() { _requests++; return _receipt.Task; }
    private Cursor Position => new(Guid.Empty, _changes.Count);
    private Reply Failure(Guid id, string code, string stage, string message, string action) =>
        new(id, Position, new(code, stage, message, action));
    private void Changed(string kind, string? id) => _changes.Add(kind);
    private void Warn(string message) => _warning = message;
    private (Guid Operation, long Started)? _autoExit;
    private void CancelAutoExit() => _autoExit = null;

    private sealed class Inputs
    {
        internal bool Occupied { get; set; }
        internal bool Busy { get; set; }
        internal string? ActiveBatch { get; set; }
        internal Guid ActiveOperation { get; set; }
    }
    private Inputs _webInput { get; } = new();
    private Inputs _owner { get; } = new();
    private Inputs _packages { get; } = new();
    private Inputs _delegation { get; } = new();
    private bool _allowLocal { get; set; } = true;
    private bool ShuttingDown { get; set; }
    private bool _maintenance { get; set; }
    private bool _blocked { get; set; }
    private bool WebInputFrozen { get; set; }
    private bool _readingReplay { get; set; }
    private Guid? FirstUnresolved { get; set; }
    private Guid? _active { get; set; }
    private Guid? _inputOperation { get; set; }
    private Guid? _repairOperation { get; set; }
    private Guid? _modelImport { get; set; }
    private object? _manualGrant { get; set; }
    private object? _pointer { get; set; }
    private object? _desktopPrompt { get; set; }
    private object? _connectionRequest { get; set; }
    private object? _navigationStop { get; set; }
    private object? _liveStop { get; set; }
    private object? _skyReview { get; set; }
    private object? _videoPipe { get; set; }
    private object? _videoOpening { get; set; }
    private object? _window { get; set; }
    private List<object> _surfaces { get; } = [];
    private List<object> _inspecting { get; } = [];

    private const string Batch = "current";
    private static readonly Guid Operation = Guid.NewGuid();
    private void Settle(string state = "completed", string channel = "", int peer = 1, bool automatic = false,
        bool web = false, string other = "completed")
    {
        _shutdownAuthorization = ShutdownAuthorization(Operation, automatic, web, peer);
        RunInfo run = new(Operation, Batch, "slot", state, DateTimeOffset.UnixEpoch, Channels:
            [new(channel, null, null, null, state), new("second", null, null, null, other)]);
        _entries[Operation] = (run, state);
        BeginShutdownCountdown(run);
    }
    private void Tick(long ms) { _clock.Now = ms; CheckShutdown(); }
    private Reply Confirm(int peer, Guid observation, string batch = Batch) =>
        ConfirmIdle(Guid.NewGuid(), new("confirm-idle", Target: batch, Instance: observation), peer);
    private Guid Ready(int peer)
    {
        var observation = Guid.NewGuid();
        ObserveFrontend(peer, observation);
        Check(Confirm(peer, observation).Error == null, "eligible frontend confirmation");
        return observation;
    }
    private static HostState Pending(int seconds = 5)
    {
        var state = new HostState();
        state._config.Preferences = (true, seconds);
        state.Settle();
        return state;
    }
}
