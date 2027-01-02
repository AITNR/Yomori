using System.Diagnostics;
using System.Runtime.InteropServices;
using Yomori.Backend.Windows;
using Yomori.Models;
using Yomori.Transport;

namespace Yomori.Host;

internal sealed record WebInputSnapshot(WebInputEvidence Evidence, InputHostTarget Target)
{
    public override string ToString() => nameof(WebInputSnapshot);
}

internal sealed partial class HostState
{
    internal IWebInputEndpoint? WebInputEndpoint { private get; init; }
    private WebInputCoordinator? _webInput;
    private readonly HashSet<Guid> _webInputOperations = [];
    private readonly WebInputHold _webInputHold;
    private bool WebInputFrozen => _webInputHold.Frozen;
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();

    // Only Program's independent --allow-web-input path starts this listener. The
    // observation role cannot issue input calls, and the task pipe remains unchanged.
    internal Task ListenWebInputAsync(Guid workspace, CancellationToken closing)
    {
        if (!_allowGraphics || _agent == null || WebInputEndpoint == null || _webInput != null || WebInputFrozen ||
            ObservationSelection is not WebInputSelections selections || workspace == Guid.Empty ||
            Path.GetFileName(_workspace.Root) != workspace.ToString("N")) return Task.CompletedTask;
        _webInput = new(_gate, _clock, WebInputEndpoint, selections, ReadWebViewer, ReserveWebInput,
            _webInputHold.Mark, FinishWebInput);
        return WebInputHostPipe.ListenAsync(workspace, Epoch, _webInput, closing);
    }

    // Must be called with _gate held. The same operation slot blocks task admission,
    // automatic runs, repair, replay, navigation, live control and manual input.
    private bool ReserveWebInput(Guid operation)
    {
        if (WebInputFrozen || _inputOperation != null || _entries.ContainsKey(operation) ||
            !_webInputOperations.Add(operation)) return false;
        _inputOperation = operation;
        return true;
    }

    private bool FinishWebInput(Guid operation, bool released)
    {
        if (_inputOperation != operation || !_webInputOperations.Contains(operation)) return false;
        if (released)
        {
            if (!_webInputHold.Clear(operation)) return false;
            _inputOperation = null;
            if (_warning == WebInputHold.Warning) _warning = null;
        }
        else Warn(WebInputHold.Warning);
        Changed(released ? "web-input-released" : "web-input-unconfirmed", operation.ToString("N"));
        return true;
    }

    // All controller-side evidence is sampled synchronously inside the Host gate.
    // The selector and GPU stream must still agree with the original W4 display.
    private WebInputViewer? ReadWebViewer(SelectedObservationWindow window, Guid? operation)
    {
        var d = window.Display;
        if (d.Epoch != Epoch || _inputOperation != operation || operation == null && WebInputFrozen || _manualGrant != null || _pointer != null ||
            _active != null || _owner.ActiveBatch != null || _maintenance || _blocked || ShuttingDown || _config.WizardPending ||
            _autoExit != null || _autoClosing != null || _repairOperation != null || _packages.Busy || _readingReplay ||
            _desktopPrompt != null || _connectionRequest != null || _navigationStop != null || _liveStop != null ||
            _skyReview != null || _inspecting.Count != 0 || _videoPipe != null || _videoOpening != null ||
            McpMode == "write" || _delegation.ActiveOperation != Guid.Empty || _config.Version != d.ProfileVersion ||
            _observationDisplay is not { } display || display.Instance != d.GraphicsInstance || display.Binding != d.Binding ||
            display.Lost.IsCancellationRequested || !_surfaces.TryGetValue(d.GraphicsInstance, out var surface) || surface.Ended ||
            surface.View is not { Mounted: true, Viewers: 1, State: "connected", Error: null } ||
            _viewers.GetValueOrDefault(d.GraphicsInstance) != d.ViewerPid || !_gpu.TryGetValue(d.Channel, out var gpu) ||
            !InputSurfaceReady(surface, gpu.Lease, d.Binding) || !gpu.OwnsGeneration(d.AgentGeneration) ||
            gpu.ActiveAdapter != d.Adapter || d.Adapter == 0 || gpu.View.Width != d.DisplayWidth || gpu.View.Height != d.DisplayHeight ||
            surface.Target is not { Mode: "direct_gpu", InputLocked: false } t || t.Workspace != d.Workspace ||
            t.Channel != d.Channel || t.Version != d.ProfileVersion || t.Width != d.DisplayWidth || t.Height != d.DisplayHeight ||
            _config.Target(d.Channel, t.Mode) != t || _agent?.Require(d.Channel) is not { } agent ||
            agent.ObservationIdentity(t) != (d.AgentGeneration, d.SessionId) || agent.InspectionGeneration(t) != d.AgentGeneration ||
            _config.AgentReadiness(agent) != "ready" || !Guid.TryParseExact(d.AgentGeneration, "N", out var generation) ||
            generation == Guid.Empty) return null;

        var account = WebInputViewer.AccountName(t.User);
        if (account.Length == 0 || _surfaces.Values.Any(other => other != surface &&
                (other.Target.Channel == d.Channel || RdpTargets.IsLocal(other.Target.Host) &&
                    WebInputViewer.Conflicts(account, d.SessionId, other.Target.User, null))) ||
            _agent.All.Any(other => other != agent && other.ObservationPeer is { } alias &&
                WebInputViewer.Conflicts(account, d.SessionId, alias.Account, alias.Session))) return null;

        // Never use the foreign HWND in controller user32 calls. Pin the local viewer
        // creation time and exact foreground HWND. WorkspaceDisplay can be a second
        // top-level window in the same process as the workspace's main window.
        using var viewer = Process.GetProcessById(d.ViewerPid);
        var hwnd = (long)GetForegroundWindow();
        if (viewer.HasExited || viewer.StartTime.ToUniversalTime().Ticks != window.ViewerCreatedUtcTicks ||
            !ManualInput.Focused(hwnd, d.ViewerPid) || viewer.HasExited) return null;
        return new(Environment.MachineName.ToUpperInvariant(), account, generation, hwnd, gpu.Lease);
    }
}

// Separate from task settlement. Only the operation ID survives a crash, and
// neither a fresh connection nor a generic interruption acknowledgement clears it.
internal sealed class WebInputHold
{
    internal const string Warning = "网页输入释放结果待核实，已暂停输入。仅原目标会话的键态核验回执可解除占用。";
    private readonly string _path;
    private readonly bool _inherited;
    internal WebInputHold(string root)
    {
        _path = Path.Combine(root, "web-input-hold.json");
        _inherited = File.Exists(_path) || Directory.Exists(_path);
    }
    private sealed record Marker(Guid Operation);
    private Guid? _marked;
    internal bool Frozen => _inherited || _marked.HasValue || File.Exists(_path) || Directory.Exists(_path);

    internal bool Mark(Guid operation)
    {
        if (operation == Guid.Empty || Frozen) return false;
        Workspace.Save(_path, new Marker(operation));
        _marked = operation;
        return true;
    }

    internal bool Clear(Guid operation)
    {
        if (_marked == null) return !Frozen;
        if (_marked != operation || Workspace.Load<Marker>(_path).Operation != operation) return false;
        File.Delete(_path);
        _marked = null;
        return true;
    }
}

internal sealed record WebInputViewer(string Host, string Account, Guid Generation, long Window, Guid Lease)
{
    internal static string AccountName(string user) => user[(user.LastIndexOf((char)92) + 1)..].Split('@')[0].Trim().ToUpperInvariant();
    internal static bool Conflicts(string account, int session, string other, int? otherSession) =>
        otherSession == session || AccountName(other) == account;
    public override string ToString() => nameof(WebInputViewer);
}
