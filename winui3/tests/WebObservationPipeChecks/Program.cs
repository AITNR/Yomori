using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;

internal static partial class PipeChecks
{
    private const string Local = "192.168.10.5", Peer = "192.168.10.6";
    private static readonly string Server = Path.GetFullPath("../server", AppContext.BaseDirectory);
    private static readonly TimeSpan PromptStop = TimeSpan.FromSeconds(3);
    private static int _checks;

    private static async Task<int> Main(string[] args)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        try
        {
            if (args is ["--web", var workspace, var epoch, var parent])
                await WebAsync(Options(Guid.Parse(workspace), Guid.Parse(epoch)), int.Parse(parent), ct);
            else if (args is ["--disconnect", var id, var child])
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var pipe = LocalPipe.ListenForMediumClient(ObservationWire.Name(Guid.Parse(id), Server));
                await pipe.WaitForConnectionAsync(limit.Token);
                using var web = Process.GetProcessById(int.Parse(child));
                LocalPipe.VerifyWebClient(pipe, web, Path.GetFullPath("../web/Yomori.Web.exe", AppContext.BaseDirectory));
                var hello = await ObservationWire.ReadAsync<ObservationHello>(pipe, limit.Token);
                Check(hello.BridgePid == Environment.ProcessId && hello.WebPid == web.Id, "probe-hello");
                // Close after the verified client's hello, before sending a reply.
            }
            else if (args is ["--bridge"])
            {
                await BridgeAsync(ct);
                await BridgeAsync(ct, withInput: true);
            }
            else if (args.Length == 0)
            {
                MaskedShapes();
                await MaskedSessionAsync(ct);
                Console.WriteLine($"W4 masked shapes and owner: {_checks} checks");
                var path = Path.Combine(AppContext.BaseDirectory, "observation fixture/webbridge/Yomori.WebBridge.exe");
                using var bridge = Process.Start(new ProcessStartInfo(path)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                    RedirectStandardError = true, ArgumentList = { "--bridge" }
                })!;
                var output = bridge.StandardOutput.ReadToEndAsync(ct);
                var errors = bridge.StandardError.ReadToEndAsync(ct);
                await bridge.WaitForExitAsync(ct);
                Console.Write(await output);
                Console.Error.Write(await errors);
                Check(bridge.ExitCode == 0, "bridge-exit");
                Console.WriteLine("PASS WebObservationPipeChecks (in-memory WSS and local pipes)");
            }
            else return 2;
            return 0;
        }
        catch (Exception ex)
        {
            // Report only known rejection categories and fixture locations, never raw messages or arguments.
            var reason = ex switch
            {
                UnauthorizedAccessException { Message: "web-start-image" } => "launch-image",
                UnauthorizedAccessException { Message: "web-user-session" } => "user-or-session",
                UnauthorizedAccessException { Message: "web-integrity" } => "token-integrity",
                UnauthorizedAccessException { Message: "web-token" or "web-token-info" or "peer-token-size" or "peer-token-info" } => "token-query",
                UnauthorizedAccessException { Message: "web-image" or "web-pid" or "web-exited" or "bridge-handle" or "bridge-pid" } => "pipe-peer",
                System.ComponentModel.Win32Exception native => $"win32-{native.NativeErrorCode}",
                _ => "other"
            };
            var trace = new StackTrace(ex, true).GetFrames().Where(f => f.GetMethod()?.Module == typeof(PipeChecks).Module);
            Console.Error.WriteLine($"FAIL {ex.GetType().Name} after {_checks} checks reason={reason} " +
                string.Join(",", trace.Select(f => Path.GetFileName(f.GetFileName()) + ":" + f.GetFileLineNumber())));
            return 1;
        }
    }

    private static LanEndpointOptions Options(Guid workspace, Guid epoch) =>
        new(workspace, epoch, "fixture", Guid.Empty, Local, 24, 8443, "fixture");
    private static NamedPipeClientStream Connect(string name) => new(".", name, PipeDirection.InOut,
        PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
    private static void Check(bool passed, string name)
    {
        if (!passed) { Console.Error.WriteLine("FAIL " + name); throw new InvalidOperationException(); }
        Interlocked.Increment(ref _checks);
    }

    private sealed record Setup(string Cookie, string Pending, Guid DeviceId, bool WithInput)
    {
        public override string ToString() => nameof(Setup);
    }
    private sealed record Step(string Action, Guid ConnectionId = default, int ClientChecks = 0);

    private static async Task BridgeAsync(CancellationToken ct, bool withInput = false)
    {
        var options = Options(Guid.NewGuid(), Guid.NewGuid());
        using var sessions = new PairingSessionStore(options.Workspace);
        var paired = sessions.Exchange(sessions.IssueCode().Code!, "fixture")!;
        var device = sessions.State().Devices.Single().DeviceId;
        Check(sessions.Approve(device, ["", "local", "live", "hold", "wait-answer"]), "approve-fixture");
        var pending = sessions.Exchange(sessions.IssueCode().Code!, "pending")!;
        using var media = new Platform(options);
        var host = new InputHost(media, device);
        using var input = withInput ? new WebInputSession(host, host, host.Clock, enabled: true) : null;
        await using var owner = new WebObservationSession(sessions, options, media, media, input?.Lease, enabled: true,
            clock: withInput ? host.Clock : null);
        if (input != null) Check(input.Attach(owner), "attach-input");
        var name = ObservationWire.Name(options.Workspace, Server);
        Check(!name.Equals(WebBridgePipe.Name(options.Workspace, Server), StringComparison.Ordinal), "dedicated-name");
        using var control = LocalPipe.ListenForMediumClient(name + ".Fixture");
        var image = Path.GetFullPath("../web/Yomori.Web.exe", AppContext.BaseDirectory);
        using var web = WebLauncher.Start(new ProcessStartInfo(image)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(image)!,
            ArgumentList = { "--web", options.Workspace.ToString(), options.Epoch.ToString(), Environment.ProcessId.ToString() }
        });
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new ObservationPipeServer(owner, input).RunAsync(web, stopping.Token);
        try
        {
            var exited = web.WaitForExitAsync(ct);
            var connected = control.WaitForConnectionAsync(ct);
            Check(await Task.WhenAny(connected, exited, running) == connected, "fixture-connect");
            await connected;
            LocalPipe.VerifyWebClient(control, web, image);
            // Even another process under the same account cannot issue a hello.
            using (var other = Connect(name))
            {
                await other.ConnectAsync(ct);
                await ClosedAsync(other, ct);
            }
            // The test control pipe is verified separately. No cookie on disk or command line.
            await ObservationWire.WriteAsync(control, new Setup(paired.Token, pending.Token, device, withInput), ct);
            while (true)
            {
                var step = await ObservationWire.ReadAsync<Step>(control, ct);
                switch (step.Action)
                {
                    case var action when !withInput && action.StartsWith("masked-", StringComparison.Ordinal):
                        await MaskedStepAsync(media, action, ct);
                        break;
                    case "clean": Check(media.Prompts == 0 && media.Opens == 0, "no-unauthorized-prompt"); break;
                    case "pending":
                        await media.Pending.Task.WaitAsync(PromptStop, ct);
                        Check(media.Last?.ConnectionId == step.ConnectionId && media.Last.DeviceId == device &&
                            media.Last.Channel == "hold" && media.Opens == 0, "hold-identity");
                        break;
                    case "answering":
                        await media.Answering.Task.WaitAsync(PromptStop, ct);
                        Check(media.Last?.ConnectionId == step.ConnectionId && media.Last.Channel == "wait-answer", "answer-identity");
                        break;
                    case "answer-stopped":
                        Check(await media.AnswerStopped.Task.WaitAsync(PromptStop, ct), "answer-cancelled-at-media");
                        break;
                    case "released":
                        Check(await media.Completed.Reader.ReadAsync(ct).AsTask().WaitAsync(PromptStop, ct), "released");
                        Check(media.Releases == 2 * media.Opens && !owner.NeedsVerification, "ordered-release");
                        break;
                    case "streaming":
                        await media.Sent.Task.WaitAsync(PromptStop, ct);
                        Check(media.Answers == 1 && media.Last?.DeviceId == device && media.Last.Channel == "live",
                            "only-valid-answer");
                        break;
                    case "ack":
                    case "unknown":
                        var target = new WebObservationTarget(device, media.Last!.ConnectionId, options.Workspace,
                            options.Epoch, "live", media.Generation);
                        if (step.Action == "unknown")
                        {
                            Check(!owner.TryGetAcknowledgedFrame(target, out _), "no-unknown-frame-evidence");
                            break;
                        }
                        var until = Stopwatch.StartNew();
                        while (!owner.TryGetAcknowledgedFrame(target, out _) && until.Elapsed < TimeSpan.FromMilliseconds(600))
                            await Task.Delay(5, ct);
                        Check(owner.TryGetAcknowledgedFrame(target, out var frame) && frame?.Sequence == 7 &&
                            !owner.TryGetAcknowledgedFrame(target with { ConnectionId = Guid.NewGuid() }, out _), "bound-ack");
                        break;
                    case "revoke": Check(sessions.Revoke(device), "revoke"); break;
                    case "done":
                        Check(step.ClientChecks > 0, "web-checks");
                        Console.WriteLine($"Web: {step.ClientChecks} checks before shutdown");
                        break;
                    default:
                        if (input == null) throw new InvalidOperationException();
                        await host.StepAsync(step.Action, owner, input, ct);
                        break;
                }
                await ObservationWire.WriteAsync(control, step, ct);
                if (step.Action == "done") break;
            }
            await exited;
            await running.WaitAsync(PromptStop, ct);
            Check(web.ExitCode == 0 && (withInput ? media.Prompts == media.Opens && media.Answers == media.Opens :
                media.Prompts == media.Opens + 1 && media.Answers == 1), "child-complete");
            Console.WriteLine($"{(withInput ? "W5" : "W4")} Bridge: {_checks} cumulative checks, {media.Prompts} approvals, {media.Releases} resources released");
        }
        finally
        {
            stopping.Cancel();
            await running.WaitAsync(PromptStop);
        }
    }

    private static async Task ClosedAsync(Stream pipe, CancellationToken ct)
    {
        try { Check(await pipe.ReadAsync(new byte[1], ct).AsTask().WaitAsync(PromptStop, ct) == 0, "expected-eof"); }
        catch (IOException) { Check(true, "broken-pipe"); }
    }
}
