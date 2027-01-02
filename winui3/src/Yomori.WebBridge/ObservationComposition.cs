using System.Diagnostics;
using Yomori.Lan;

namespace Yomori.WebBridge;

// The sole observation owner for this authenticated desktop connection. The regular read and
// task listeners have independent lifetimes and do not confer any observation permission.
internal sealed class ObservationComposition : IAsyncDisposable
{
    internal const string StartupHint = "--observation";
    private readonly IObservationHost _host;
    private readonly LanObservationApproval _approval;
    private readonly InputHostPipe? _inputHost;
    private readonly LanInputApproval? _inputs;
    internal WebObservationSession Session { get; }
    internal WebInputSession? Input { get; }

    private ObservationComposition(IObservationHost host, LanObservationApproval approval, WebObservationSession session,
        InputHostPipe? inputHost = null, LanInputApproval? inputs = null, WebInputSession? input = null)
    {
        (_host, _approval, Session) = (host, approval, session);
        (_inputHost, _inputs, Input) = (inputHost, inputs, input);
        inputHost?.Lost.UnsafeRegister(static value => ((LanInputApproval)value!).Close(), inputs);
    }

    internal static async Task<ObservationComposition?> TryCreateAsync(LanControl control, string serverDirectory,
        CancellationToken stopping, bool realFramesVerified = false, bool inputVerified = false)
    {
        // The real-frame acceptance gate is closed in production. A CLI hint, a paired device
        // or an installed helper cannot override it. No target process is contacted here.
        if (!realFramesVerified || stopping.IsCancellationRequested) return null;
        var frames = TargetFrameSource.Factory(serverDirectory, control.Observations);
        if (ObservationComponents.ForTargetSession(frames) is not { } components) return null;
        var options = control.Options;
        var host = new LocalObservationHost(options.Workspace, options.Epoch, serverDirectory, stopping);
        InputHostPipe? inputHost = null;
        try
        {
            bool authorized = await host.IsAvailableAsync(stopping).ConfigureAwait(false);
            // Only a separate W5 acceptance decision may open this restricted Host pipe.
            if (authorized && inputVerified)
                inputHost = await InputHostPipe.ConnectAsync(options.Workspace, options.Epoch, serverDirectory, stopping)
                    .ConfigureAwait(false);
            return await BindAsync(control.Sessions, options, control.Observations, host, components,
                authorized && !stopping.IsCancellationRequested, realFramesVerified, TimeProvider.System,
                control.Inputs, inputHost, inputVerified).ConfigureAwait(false);
        }
        catch (Exception) { inputHost?.Dispose(); host.Dispose(); return null; }
    }

    // Takes ownership of the Host handle, including when the gate rejects this composition.
    internal static async Task<ObservationComposition?> BindAsync(IPairingSessionStore sessions, LanEndpointOptions options,
        LanObservationApproval approval, IObservationHost host, ObservationComponents? components, bool hostAuthorized,
        bool realFramesVerified, TimeProvider clock, LanInputApproval? inputs = null, InputHostPipe? inputHost = null,
        bool inputVerified = false)
    {
        if (!hostAuthorized || !realFramesVerified ||
            components is not { Frames: not null, Media: not null })
        {
            inputHost?.Dispose();
            host.Dispose();
            return null;
        }
        var platform = new ObservationPlatform(options, host, components, approval);
        var authorized = inputHost != null && inputHost.Workspace == options.Workspace &&
            inputHost.Epoch == options.Epoch && !inputHost.Lost.IsCancellationRequested;
        var adapter = authorized && inputVerified && inputs != null
            ? new LocalWebInputHost(inputHost!, inputs, platform, clock) : null;
        var input = adapter == null ? null : new WebInputSession(adapter, adapter, clock, enabled: true);
        var session = new WebObservationSession(sessions, options, platform, platform, input?.Lease, enabled: true, clock);
        if (!approval.Bind(session.StopAsync, hostAuthorized, trustedComponentsReady: true, realFramesVerified))
        {
            input?.Dispose();
            inputHost?.Dispose();
            await session.DisposeAsync().ConfigureAwait(false);
            host.Dispose();
            return null;
        }
        if (input != null && input.Attach(session))
        {
            adapter!.ReadFrame = session.TryGetAcknowledgedFrame;
            if (inputs!.Bind(input.StopAsync, authorized, trustedComponentsReady: true, inputVerified,
                    verifyReleasedLocally: input.VerifyReleasedLocallyAsync))
                return new(host, approval, session, inputHost, inputs, input);
        }
        // W5 is optional. A failed/late registration must not break an approved read-only W4 session.
        input?.Dispose();
        inputHost?.Dispose();
        return new(host, approval, session);
    }

    internal async Task RunAsync(Process web, CancellationToken stopping)
    {
        try { await new ObservationPipeServer(Session, Input).RunAsync(web, stopping).ConfigureAwait(false); }
        catch (Exception) { /* Losing this listener disables observation only. */ }
        finally { _inputs?.Close(); _approval.Close(); }
    }

    public async ValueTask DisposeAsync()
    {
        _inputs?.Close();
        _approval.Close();
        try { await Session.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            Input?.Dispose();
            _inputHost?.Dispose();
            _host.Dispose();
        }
    }
}
