using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Yomori.Services;

PreviewStallChecks.Run();
{
    var routed = new McpCallFrame { Op = "window_input", Button = "drag", WindowInput = new WindowInputFrame {
        Action = "sky_step", ControlSource = "source", Binding = "bound", FrameSeq = 3, LeaseId = "lease",
        SkyGesture = new SkyGestureFrame { Button = "right", Cursor = [30, 40], Path = [[30, 40], [50, 60], [70, 80]] } } };
    var packet = AgentProtocol.Serialize(routed);
    Require(AgentProtocol.Deserialize(packet) is McpCallFrame { WindowInput.SkyGesture: { Button: "right", Count: 1, Cursor: [30, 40], Path.Length: 3 } },
        "Supervised gesture did not round-trip");
    routed.WindowInput = new WindowInputFrame { Action = "move" };
    Require(!AgentProtocol.Serialize(routed).Contains("skyGesture"), "Legacy input gained supervised fields");
}

{
    static System.Text.Json.JsonElement Fields(string extra) => System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
        "{\"channel_id\":\"a\",\"process_exe\":\"app.exe\"," + extra + "}");
    var observer = Fields("\"adapter_luid\":\"1\",\"access\":\"observe\"");
    var control = Fields("\"adapter_luid\":\"1\",\"access\":\"control\"");
    Require(WindowFrameOpen.TryParse(observer, out _) && !WindowFrameOpen.TryParse(control, out _), "Pipe access isolation");
    Require(WindowFrameOpen.TryParse(control, out _, "png") && WindowFrameOpen.TryParse(control, out _, "slot"), "Control negotiation");
    const string pngFields = "\"adapter_luid\":\"1\",\"access\":\"control\",\"lease_id\":\"x\",\"after_input_sequence\":";
    Require(WindowFrameOpen.TryParse(Fields(pngFields + "17"), out var fenced, "png") && fenced.AfterInputSequence == 17,
        "Control PNG lost input sequence");
    foreach (var invalidSeq in new[] { "0", "-1", "1.5", "null", "\"17\"", "1,\"after_input_sequence\":2" })
        Require(!WindowFrameOpen.TryParse(Fields(pngFields + invalidSeq), out _, "png"), "Invalid input sequence accepted");
    Require(!WindowFrameOpen.TryParse(Fields("\"adapter_luid\":\"1\",\"access\":\"observe\",\"lease_id\":\"x\""), out _, "png"), "Observation with lease");
    Require(WindowActivation.TryParse(Fields("\"x\":0,\"y\":0"), out _, "pick"), "Explicit pick");
    Require(WindowActivation.TryParse(Fields("\"method\":\"restore\""), out _), "Explicit restore");
    foreach (var extra in new[] { "\"method\":\"pointer\",\"x\":0,\"y\":0", "\"method\":\"restore\",\"x\":2", "\"window_ref\":\"0\"", "\"method\":\"restore\",\"method\":\"foreground\"" })
        Require(!WindowActivation.TryParse(Fields(extra), out _), "Unsafe action selector");
}

foreach (var invalid in new[] { "{}", "[]", """{"channel_id":"a","process_exe":"*.exe"}""",
    """{"channel_id":"a","process_exe":"dir/app.exe"}""", """{"channel_id":"a","channel_id":"b","process_exe":"app.exe"}""",
    """{"channel_id":"a","process_exe":"app.exe","x":0}""", """{"channel_id":" a","process_exe":"app.exe"}""" })
{
    using var doc = System.Text.Json.JsonDocument.Parse(invalid);
    Require(!WindowActivation.TryParse(doc.RootElement, out _), "Invalid activation selector accepted");
}
using (var valid = System.Text.Json.JsonDocument.Parse("""{"channel_id":"a","process_exe":"sample.exe"}"""))
    Require(WindowActivation.TryParse(valid.RootElement, out var parsed) && parsed == new WindowActivation("a", "sample.exe"), "Activation selector");

using (var argsDoc = System.Text.Json.JsonDocument.Parse("""{"channel_id":"a","process_exe":"app.exe","adapter_luid":"-123"}"""))
{
    Require(WindowFrameOpen.TryParse(argsDoc.RootElement, out var request) && request.Luid == -123 &&
        request.Channel == "a" && request.Exe == "app.exe", "Explicit window request rejected");
    foreach (var extra in new[] { "\"for_input\":true", "\"scope\":\"channel\"", "\"adapter_luid\":\"2\"", "\"format\":\"png\"" })
    {
        using var invalid = System.Text.Json.JsonDocument.Parse(argsDoc.RootElement.GetRawText()[..^1] + "," + extra + "}");
        Require(!WindowFrameOpen.TryParse(invalid.RootElement, out _), "Unexpected or duplicate open field");
    }
    foreach (var bad in new[] { "0", " 1", "01", "+1", "9223372036854775808", "" })
    {
        using var invalid = System.Text.Json.JsonDocument.Parse(argsDoc.RootElement.GetRawText().Replace("-123", bad));
        Require(!WindowFrameOpen.TryParse(invalid.RootElement, out _), "Noncanonical LUID");
    }
}
var traceLines = new List<string>();
var timing = new FrameTimings(traceLines.Add, true, false, false);
timing.Agent(null);
timing.Agent([1, 2]);
timing.Agent([7, 8000, 4000, null, -1]);
for (int sample = 0; sample < 1024; ++sample) timing.Add(FrameTimings.Stage.Submit, sample);
timing.Failed(new TimeoutException("sensitive"));
timing.Failed(new OperationCanceledException());
timing.Report();
timing.Report();
var trace = traceLines.Single();
Require(trace.Contains("Submit=1024:767/998/1018") && trace.Contains("AgentWork=1:8000/8000/8000") &&
    trace.Contains("failed=2 cancelled=1 timeouts=1") && !trace.Contains("sensitive") &&
    !trace.Contains("Export=") && !trace.Contains("Clock="), "Frame diagnostics bounds or redaction");
new FrameTimings(_ => throw new IOException(), false, false, true).Report();
var timingProbe = new McpCallFrame { Op = "gpu_read" };
Require(!AgentProtocol.Serialize(timingProbe).Contains("frameTiming"), "Unexpected timing by default");
Require(!AgentProtocol.Serialize(timingProbe).Contains("excludeCursor"), "Unexpected excludeCursor by default");
timingProbe.FrameTiming = true;
timingProbe.ExcludeCursor = true;
Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(timingProbe)) is McpCallFrame { FrameTiming: true, ExcludeCursor: true }, "Timing and excludeCursor flags");
var defaultStop = new StopFrame { Id = "stop-default", Emergency = false };
Require(!AgentProtocol.Serialize(defaultStop).Contains("stopScriptOnly"), "Unexpected stopScriptOnly by default");
var scriptOnlyStop = new StopFrame { Id = "stop-script", Emergency = false, StopScriptOnly = true };
Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(scriptOnlyStop)) is StopFrame { Id: "stop-script", Emergency: false, StopScriptOnly: true }, "StopFrame stopScriptOnly round-trip");
var relativeCall = new McpCallFrame { Op = "move_relative", X = -320, Y = 45, Delta = 4, HoldMs = 10, Button = "" };
Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(relativeCall)) is McpCallFrame
{ Op: "move_relative", X: -320, Y: 45, Delta: 4, HoldMs: 10, Button: "" }, "Relative mouse call round-trip");
var relStream = new RelMouseFrame { Dx = -18, Dy = 7 };
var relJson = AgentProtocol.Serialize(relStream);
Require(!relJson.Contains("wheel") && !relJson.Contains("down") && !relJson.Contains("releaseAll"),
    "RelMouseFrame serialized redundant zero fields");
Require(AgentProtocol.Deserialize(relJson) is RelMouseFrame { Dx: -18, Dy: 7, Wheel: 0, Down: 0, Up: 0, ReleaseAll: false },
    "RelMouseFrame move round-trip");
Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(new RelMouseFrame { ReleaseAll = true })) is RelMouseFrame { ReleaseAll: true },
    "RelMouseFrame releaseAll round-trip");
{
    var coalescer = new RelativeMouseCoalescer();
    coalescer.AddMove(12, -5);
    coalescer.AddMove(8, -10);
    coalescer.RecordButton(RelativeMouseButtons.Left, isDown: true);
    coalescer.AddMove(50_000, -50_000);
    coalescer.AddWheel(-120);
    coalescer.AddWheel(-120);
    Require(coalescer.HeldButtons == RelativeMouseButtons.Left, "Coalescer lost held button state");
    Require(coalescer.TryDequeue(out var p1) && p1 == new RelativeMousePacket(20, -15, 0, 0, 0, false),
        "Coalescer did not preserve move-before-click order");
    Require(coalescer.TryDequeue(out var p2) && p2 == new RelativeMousePacket(0, 0, RelativeMouseButtons.Left, 0, 0, false),
        "Coalescer did not emit button down packet");
    Require(coalescer.TryDequeue(out var p3) && p3 == new RelativeMousePacket(10_000, -10_000, 0, 0, -240, false),
        "Coalescer did not clamp delta or coalesce wheel");
    coalescer.AddMove(5, 5);
    coalescer.RequestReleaseAll();
    Require(coalescer.HeldButtons == 0 && coalescer.TryDequeue(out var p4) && p4 == new RelativeMousePacket(0, 0, 0, 0, 0, true),
        "RequestReleaseAll did not supersede pending moves");
    Require(!coalescer.TryDequeue(out _), "Coalescer left unexpected trailing packets");

    Require(System.Runtime.InteropServices.Marshal.SizeOf<RelativeMouseNativeLayout.RawMouse>() == 24,
        "RAWMOUSE ABI size mismatch");
    if (IntPtr.Size == 8)
    {
        Require(System.Runtime.InteropServices.Marshal.SizeOf<RelativeMouseNativeLayout.RawInputHeader>() == 24,
            "RAWINPUTHEADER x64 ABI size mismatch");
        Require(System.Runtime.InteropServices.Marshal.SizeOf<RelativeMouseNativeLayout.MsllHookStruct>() == 32,
            "MSLLHOOKSTRUCT x64 ABI size mismatch");
    }
    var rawMouse = new RelativeMouseNativeLayout.RawInputMouse
    {
        Header = new RelativeMouseNativeLayout.RawInputHeader { Type = RelativeMouseNativeLayout.RimTypeMouse },
        Mouse = new RelativeMouseNativeLayout.RawMouse { Flags = 0, LastX = -42, LastY = 19 },
    };
    var rawBytes = new byte[System.Runtime.InteropServices.Marshal.SizeOf<RelativeMouseNativeLayout.RawInputMouse>()];
    System.Runtime.InteropServices.MemoryMarshal.Write(rawBytes, in rawMouse);
    Require(RelativeMouseNativeLayout.TryParseRawMouse(rawBytes, out var parsedDx, out var parsedDy) &&
        parsedDx == -42 && parsedDy == 19, "TryParseRawMouse failed on relative packet");
    rawMouse.Mouse.Flags = RelativeMouseNativeLayout.MouseMoveAbsolute;
    System.Runtime.InteropServices.MemoryMarshal.Write(rawBytes, in rawMouse);
    Require(!RelativeMouseNativeLayout.TryParseRawMouse(rawBytes, out _, out _),
        "TryParseRawMouse accepted absolute mouse packet");
    Require(RelativeMouseNativeLayout.TryMapHookMouseMessage(RelativeMouseNativeLayout.WmMouseMove, 0, 0, out var dm, out var um, out var wh) &&
        dm == 0 && um == 0 && wh == 0, "WM_MOUSEMOVE hook mapping");
    Require(RelativeMouseNativeLayout.TryMapHookMouseMessage(RelativeMouseNativeLayout.WmRButtonDown, 0, 0, out dm, out um, out wh) &&
        dm == RelativeMouseButtons.Right && um == 0, "WM_RBUTTONDOWN hook mapping");
    Require(RelativeMouseNativeLayout.TryMapHookMouseMessage(RelativeMouseNativeLayout.WmXButtonUp, 2u << 16, 0, out dm, out um, out wh) &&
        dm == 0 && um == RelativeMouseButtons.X2, "WM_XBUTTONUP X2 hook mapping");
    Require(RelativeMouseNativeLayout.TryMapHookMouseMessage(RelativeMouseNativeLayout.WmMouseWheel, unchecked((uint)(-120 << 16)), 0, out dm, out um, out wh) &&
        wh == -120, "WM_MOUSEWHEEL negative delta mapping");
    Require(!RelativeMouseNativeLayout.TryMapHookMouseMessage(RelativeMouseNativeLayout.WmLButtonDown, 0, 1u, out _, out _, out _),
        "Injected hook event must be ignored");
}
Require(RdpResizePolicy.IsNoOp(true, false, false, 1920, 1080, 1920, 1080),
    "Duplicate size notification must not retire a direct-only presentation");
Require(!RdpResizePolicy.IsNoOp(true, false, false, 1920, 1080, 1280, 720),
    "Genuine direct-only size change still follows resize/rebind");
Require(RdpResizePolicy.IsNoOp(true, true, true, 1920, 1080, 1920, 1080),
    "Ordinary renderer with a valid buffer keeps its same-size swap chain");
Require(!RdpResizePolicy.IsNoOp(true, true, false, 1920, 1080, 1920, 1080),
    "Ordinary renderer must recover a missing back buffer even at the same size");
Require(RdpResizePolicy.IsNoOp(false, false, false, 1920, 1080, 1280, 720),
    "Uninitialized renderer must not touch resources");
var measured = new McpReplyFrame { FrameTimingUs = [1, 2, 3, 4, null] };
Require(AgentProtocol.Deserialize(AgentProtocol.Serialize(measured)) is McpReplyFrame { FrameTimingUs: [1, 2, 3, 4, null] }, "Timing reply");
Require(!AgentProtocol.Serialize(new McpReplyFrame()).Contains("frameTiming"), "Unexpected reply timing");
var failures = new FrameTimings(traceLines.Add, true, true, false);
failures.Agent([1, 2, 3, 4, 5], confirm: true);
failures.Agent([null, 60_000_001, null, null, null]);
try
{
    using var elapsed = new FrameTimings.Span(failures, FrameTimings.Stage.Acquire);
    throw new OperationCanceledException();
}
catch (OperationCanceledException ex) { failures.Failed(ex, deadline: true); }
failures.Invalidated(true);
failures.Invalidated(false);
failures.Discard();
failures.Report();
Require(traceLines.Last().Contains("failed=3 cancelled=0 timeouts=1 expired=1 changed=1 discarded=1") &&
    traceLines.Last().Contains("Acquire=1:") && traceLines.Last().Contains("ConfirmWork=1:2/2/2") &&
    !traceLines.Last().Contains("AgentWork=") && !traceLines.Last().Contains("NewFrame="), "Failed request timing");

var local = new IPEndPoint(IPAddress.Loopback, 23100);
var peer = new IPEndPoint(IPAddress.IPv6Loopback, 44000);
var external = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 23100);
const string host = "127.0.0.1:23100";
Require(LocalMcpAccess.Accept(local, peer, 23100, host, null) &&
    LocalMcpAccess.Accept(local, peer, 23100, "LOCALHOST:23100", null), "Local MCP rejected");
Require(!LocalMcpAccess.Accept(external, peer, 23100, host, null) &&
    !LocalMcpAccess.Accept(local, external, 23100, host, null) &&
    !LocalMcpAccess.Accept(local, peer, 23100, host, "null"), "External endpoint or browser accepted");
foreach (var invalidHost in new[] { "", "localhost", "localhost:1", "localhost.invalid:23100", "[::1]x:23100" })
    Require(!LocalMcpAccess.Accept(local, peer, 23100, invalidHost, null), "Invalid Host accepted");
var anonymous = new LocalMcpAccess(null);
var protectedAccess = new LocalMcpAccess("fixture");
Require(anonymous.AuthorizesSkydive(null, null, false) && !anonymous.AuthorizesSkydive(null, null, true)
    && new LocalMcpAccess("  ").AuthorizesSkydive(null, null, false), "Skydive loopback access");
Require(!protectedAccess.AuthorizesSkydive(null, null, false)
    && !protectedAccess.AuthorizesSkydive("Bearer wrong", null, false)
    && !protectedAccess.AuthorizesSkydive(null, "wrong", false)
    && !protectedAccess.AuthorizesSkydive("Bearer fixture", null, true)
    && protectedAccess.AuthorizesSkydive("Bearer fixture", null, false)
    && protectedAccess.AuthorizesSkydive(null, "fixture", false), "Skydive header gate");
Require(anonymous.FrameAccess == "loopback" && anonymous.Authorized(null), "Local frames required a token");
Require(protectedAccess.FrameAccess == "bearer" && !protectedAccess.Authorized(null) &&
    !protectedAccess.Authorized("Bearer wrong") && protectedAccess.Authorized("Bearer fixture") &&
    protectedAccess.Authorized(null, "fixture"), "Explicit token policy changed");
var corner = DirectFrameLayout.Create(1920, 1080, "png", [1600, 900, 320, 180]);
Require(corner == new DirectFrameLayout(1600, 900, 320, 180, 8524800) && corner.Scaled(160) == (160, 90), "ROI shape or budget");
Require(DirectFrameLayout.Create(1920, 1080, "png", [1919, 1079, 1, 1]).Scaled(64) == (1, 1), "Last pixel lost");
foreach (var fmt in new[] { "d3d11", "png", "bgra8" })
{
    var full = DirectFrameLayout.Create(1920, 1080, fmt, null);
    Require(full.Scaled(0) == (1920, 1080) && full.Budget == (fmt == "bgra8" ? 24883216 : 16588800), "Full frame budget");
    foreach (int[] bad in new int[][] { [0, 0], [-1, 0, 1, 1], [0, 0, 0, 1], [0, 1080, 1, 1], [1, 0, int.MaxValue, 1], [int.MaxValue, 1, 2, 3], [0, 0, 1, 1] })
    {
        if (fmt == "png" && bad is [0, 0, 1, 1]) continue;
        try { DirectFrameLayout.Create(1920, 1080, fmt, bad); }
        catch (InvalidOperationException) { continue; }
        throw new Exception("Invalid frame region accepted");
    }
}
Console.WriteLine("Local MCP access and GPU readback layout checks passed.");

var receipts = new FrameCloseReceipts();
var firstStream = Guid.NewGuid().ToString("N");
var otherStream = Guid.NewGuid().ToString("N");
Require(!receipts.Confirms("close", firstStream), "Unknown stream confirmed closed");
try { receipts.DisposeAndRemember(firstStream, () => throw new IOException("fixture")); }
catch (IOException) { }
Require(!receipts.Confirms("close", firstStream), "Failed disposal acknowledged");
receipts.DisposeAndRemember(firstStream, () =>
    Require(!receipts.Confirms("close", firstStream), "Premature close receipt"));
Require(receipts.Confirms("close", firstStream) && receipts.Confirms("close", firstStream), "Close not idempotent");
Require(!receipts.Confirms("close", otherStream) && !receipts.Confirms("acquire", firstStream) &&
    !receipts.Confirms("release", firstStream), "Close receipt escaped original stream/action");
for (var i = 0; i < FrameCloseReceipts.Capacity; i++)
    receipts.DisposeAndRemember(Guid.NewGuid().ToString("N"), () => { });
Require(!receipts.Confirms("close", firstStream), "Close receipt was not evicted");
Console.WriteLine("Frame close receipt checks passed.");

// Stop can arrive after the last validity check, before the owner exits.
using (var capacity = new SemaphoreSlim(8, 8))
{
    for (int pass = 0; pass < 2; pass++)
    {
        var gates = Enumerable.Range(0, 8).Select(_ => new FrameUseGate()).ToArray();
        foreach (var gate in gates)
            Require(capacity.Wait(0) && gate.TryEnter() && !gate.TryEnter(), "Concurrent slot use");
        foreach (var gate in gates)
        {
            Require(!gate.RequestRetirement(), "Stop disposed an active slot");
            Require(gate.Exit(false), "Busy frame skipped by stop was never retired");
            capacity.Release();
            Require(!gate.TryEnter() && !gate.RequestRetirement(), "Retired slot reopened or released twice");
        }
        Require(capacity.CurrentCount == 8, "Restart lost frame capacity");
    }
}
var reusable = new FrameUseGate();
Require(reusable.TryEnter() && !reusable.Exit(false) && reusable.TryEnter() && reusable.Exit(true), "Request retirement");
for (var i = 0; i < 256; i++)
{
    var gate = new FrameUseGate();
    Require(gate.TryEnter(), "Fresh gate rejected");
    var releases = 0;
    Parallel.Invoke(() => { if (gate.Exit(false)) Interlocked.Increment(ref releases); },
        () => { if (gate.RequestRetirement()) Interlocked.Increment(ref releases); });
    Require(releases == 1 && !gate.TryEnter(), "Concurrent retire must have exactly one owner");
}
Console.WriteLine("Frame stop and retirement checks passed.");
await ReadOnlyFrameChecks.Run();
await WindowFrameFanoutChecks.Run();
await LocalFramePipeChecks.Run();

const string user = "window-check";
const string processExe = "sample.exe";
var keyPath = Path.GetTempFileName();
var windowJournal = Directory.CreateTempSubdirectory("yomori-window-check-").FullName;
var key = AgentKeyStore.DeriveKey("fixture-password", user);
// Includes a full six-second timeout followed by a late video binding receipt.
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
FailureLog.Configure(windowJournal, windowJournal);
try
{
    File.WriteAllText(keyPath, key);
    using var server = new AgentSessionServer(0, user, keyPath, Console.WriteLine);
    server.Start();
    using var legacy = await Connect();
    var legacyGeneration = server.CurrentGeneration;
    Require(legacyGeneration is not null, "Old agent must remain connected for ordinary commands");
    var oldProbe=server.ProbeTaskStallAsync(legacyGeneration!);
    legacy.Reply(legacy.Expect("task_stall_capabilities"),false,"","unknown op");
    Require(!await oldProbe && !await server.ProbeTaskStallAsync(legacyGeneration!),"Unsupported agents are reminder-only");
    Require(!AgentProtocol.Serialize(new CommandFrame()).Contains("stallGuards"),"Legacy wire command gained a guard");
    var absent = server.CaptureWindowAsync(processExe, deadline.Token);
    var capabilities = legacy.Expect("window_capabilities");
    Require(capabilities.ProcessExe is null, "Capability probe must use the old wire shape");
    legacy.Reply(capabilities, false, "", "unknown op");
    var (missing, missingGeneration) = await absent;
    Require(!missing.Ok && missingGeneration is null, "Missing capability must not yield a binding");
    var wrongMarker = server.CaptureWindowAsync(processExe, deadline.Token);
    var wrongMarkerCall = legacy.Expect("window_capabilities");
    legacy.Reply(wrongMarkerCall, true, "private-capability-marker");
    Require((await wrongMarker).Reply.Id == wrongMarkerCall.Id, "Invalid capability lost its request ID");

    var gpu = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_info", ProcessExe = processExe }, null, deadline.Token);
    var info = legacy.Expect("gpu_info");
    Require(info.ProcessExe == processExe, "GPU scope lost on wire");
    legacy.Reply(info, false, "", "unknown op");
    await ExpectRejection(gpu);
    var legacyTiming = new FrameTimings(traceLines.Add, false, false, false);
    var probe = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_info" }, null, deadline.Token, timings: legacyTiming);
    var legacyCall = legacy.Expect("gpu_info");
    Require(legacyCall.FrameTiming, "Missing diagnostic request");
    legacy.Reply(legacyCall, true, "123");
    var (_, pinned, epoch) = await probe;
    legacyTiming.Report();
    Require(traceLines.Last().Contains("CaptureRpc=1:") && !traceLines.Last().Contains("AgentWork="), "Legacy reply");
    await UnifiedInputChecks.RunAsync(server, legacy, pinned, epoch, deadline.Token);
    await CheckGpuReplies(server, legacy, pinned, epoch, windowJournal, deadline.Token);
    using (var stopObservation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
    {
        var observing = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_v2_png", ProcessExe = processExe },
            pinned, stopObservation.Token, epoch, drainObservation: true);
        var observation = legacy.Expect("gpu_v2_png");
        stopObservation.Cancel();
        Require(!observing.IsCompleted, "Cancelled observation must still drain the pending GPU reply");
        legacy.Reply(observation, true, "discard");
        try { await observing; throw new Exception("Revoked observation returned a frame"); }
        catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
    }
    using (var cancelSkyOpen = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
    {
        var bindings = new List<string?>();
        var skyOpening = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_v2_info", Button = "sky-window-v1",
            ProcessExe = processExe, Text = new string('a', 32), Key = "123" }, pinned, cancelSkyOpen.Token, epoch,
            validateReply: reply => bindings.Add(reply.WindowBinding), drainObservation: true);
        var skyProbe = legacy.Expect("gpu_v2_info");
        cancelSkyOpen.Cancel();
        Require(!skyOpening.IsCompleted, "Cancelled control probe must still drain the binding");
        legacy.Reply(skyProbe, true, "123", binding: new string('c', 32));
        try { await skyOpening; throw new Exception("Cancelled open published a slot"); }
        catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
        Require(bindings.Count == 1 && bindings[0] == new string('c', 32), "Original binding must reach cleanup once");
    }
    using (var cancelVideoProbe = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
    {
        int reservations = 0;
        string? reserved = null;
        var probeCall = new McpCallFrame { Op = "gpu_video_info", Button = "observe", ProcessExe = processExe,
            Text = new string('a', 32), Key = "123" };
        var openingVideo = server.CaptureGpuAsync(probeCall, pinned, cancelVideoProbe.Token, epoch,
            validateReply: reply => { reservations++; reserved = reply.WindowBinding; }, drainObservation: true);
        var videoProbe = legacy.Expect("gpu_video_info");
        Require(videoProbe.Button == "observe" && videoProbe.Text == probeCall.Text && videoProbe.WindowInput == null,
            "Subscription requested an input binding");
        cancelVideoProbe.Cancel();
        Require(!openingVideo.IsCompleted, "Released a pending video reservation early");
        legacy.Reply(videoProbe, true, "123", binding: new string('b', 32));
        try { await openingVideo; throw new Exception("Cancelled video probe published its binding"); }
        catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
        Require(reservations == 1 && reserved == new string('b', 32), "Lost or duplicated video reservation");
        var releasing = server.ReleaseWindowVideoAsync(pinned, processExe, reserved!);
        var releaseCall = legacy.Expect("gpu_video_release");
        Require(releaseCall.Key == reserved, "Released another video binding");
        legacy.Reply(releaseCall, true, "released");
        await releasing;
        await ExpectRejection(server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_video_info", Button = "control", Text = probeCall.Text },
            pinned, deadline.Token, epoch, validateReply: _ => reservations++, drainObservation: true));
        Require(reservations == 1, "Invalid video request reached the observer");
        Console.WriteLine("PASS Skydive: late observe-only video reservation drained and released");
    }
    await ExpectRejection(server.CaptureGpuAsync(new McpCallFrame { Op = "sky_window_check_v1", Button = "probe", ProcessExe = "game.exe" },
        pinned, deadline.Token, epoch, drainObservation: true));
    using (var stopCheck = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
    {
        var pendingCheck = server.CaptureGpuAsync(new McpCallFrame { Op = "sky_window_check_v1", ProcessExe = "WindowInputProbe.exe",
            Key = "observation", Text = "121", Button = "probe", X = 320, Y = 180, Width = 640, Height = 360 },
            pinned, stopCheck.Token, epoch, drainObservation: true);
        var readOnly = legacy.Expect("sky_window_check_v1");
        Require(readOnly.Key == "observation" && readOnly.Text == "121" && readOnly.WindowInput == null &&
            readOnly.AfterInputSequence == null && readOnly.X == 320 && readOnly.Y == 180, "Wrong Skydive observation request");
        stopCheck.Cancel();
        Require(!pendingCheck.IsCompleted, "Cancelled check released the gate before its reply");
        legacy.Reply(readOnly, true, "discard");
        try { await pendingCheck; throw new Exception("Revoked check returned input evidence"); }
        catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
    }
    const string ready = """{"active":true,"gpuShared":true,"adapterLuid":123,"sharedTexture":"present:123:a","fatal":false}""";
    const string settling = """{"active":true,"gpuShared":false,"adapterLuid":0,"sharedTexture":"present:123:a","fatal":false,"desktopState":"settling"}""";
    DirectGpuReadiness Binding() => new(server, pinned, "present:123:a", 123, 0);
    var binding = Binding();
    Require(!binding.TryBegin(799, false) && binding.TryBegin(800, false), "Initial diagnostic not scheduled");
    Require(!binding.TryBegin(801, true), "Overlapping GPU status requests");
    binding.Complete(850, settling);
    Require(binding.AdapterLuid == 0 && !binding.TryBegin(900, true), "Inactive or unthrottled GPU probe");
    Require(!binding.TryBegin(1150, false) && binding.TryBegin(1200, true), "No bounded retry after settling");
    binding.Complete(1250, ready);
    Require(binding.AdapterLuid == 123 && !binding.TryBegin(4000, true), "Healthy producer kept polling");
    foreach (var (data, expected) in new (string?, DirectGpuReadiness.StatusIssue)[]
    {
        (null, DirectGpuReadiness.StatusIssue.EmptyResponse),
        ("not-json", DirectGpuReadiness.StatusIssue.MalformedJson),
        ("[]", DirectGpuReadiness.StatusIssue.InvalidShape),
        ("{}", DirectGpuReadiness.StatusIssue.InvalidShape),
        ("""{"active":false}""", DirectGpuReadiness.StatusIssue.None),
        (settling, DirectGpuReadiness.StatusIssue.None),
        (ready.Replace(":a", ":b"), DirectGpuReadiness.StatusIssue.StaleTarget),
        (ready.Replace("123,", "0,"), DirectGpuReadiness.StatusIssue.MissingAdapter),
        (ready.Replace("123,", "456,"), DirectGpuReadiness.StatusIssue.AdapterMismatch),
        (ready.Replace("present:123:a", @"\uD800"), DirectGpuReadiness.StatusIssue.MalformedJson),
    })
    {
        var diagnosticBinding = Binding();
        Require(diagnosticBinding.TryBegin(800, true), "Missing initial diagnostic probe");
        diagnosticBinding.Complete(900, data, out var issue, out var parseError);
        Require(issue == expected && (parseError is not null) == (expected == DirectGpuReadiness.StatusIssue.MalformedJson),
            $"Expected GPU status issue {expected}, observed {issue}");
        Require(diagnosticBinding.AdapterLuid == 0, "A diagnostic status cannot authorize presentation");
    }
    foreach (var invalid in new[] { settling, "not-json", "{}", ready.Replace("123,", "456,"), ready.Replace("123,", "0,"),
        ready.Replace(":a", ":b"), ready.Replace("false", "true"), ready.Replace("true", "false") })
    {
        var b = Binding();
        Require(b.TryBegin(800, true), "Missing initial query");
        b.Complete(900, invalid);
        Require(b.AdapterLuid == 0, "Accepted invalid GPU status");
        Require(!b.TryBegin(26000, true), "Probe continued after deadline");
    }
    var zero = Binding();
    for (var now = 800; now < 25000; now += 400)
    {
        Require(zero.TryBegin(now, true), "A zero LUID must permit a later status probe");
        zero.Complete(now, ready.Replace("123,", "0,"));
    }
    Require(!zero.TryBegin(25000, true) && zero.AdapterLuid == 0, "Persistent zero LUID exceeded its budget");
    var cancelled = Binding();
    Require(cancelled.TryBegin(800, true), "Missing in-flight query");
    cancelled.Cancel();
    cancelled.Complete(900, ready);
    Require(cancelled.AdapterLuid == 0 && !cancelled.TryBegin(1400, true), "Disposed binding revived");
    var late = Binding();
    Require(late.TryBegin(800, true), "Missing delayed response test");
    late.Complete(26000, ready, out var lateIssue, out _);
    Require(lateIssue == DirectGpuReadiness.StatusIssue.DeadlineExpired && late.AdapterLuid == 0,
        "GPU status after the deadline must retain its diagnostic without accepting the adapter");
    var badReason = Binding();
    Require(badReason.TryBegin(800, true), "Missing fatal status probe");
    badReason.Complete(900, ready.Replace("\"fatal\":false", "\"fatal\":true,\"lastError\":\"\\uD800\""),
        out var badReasonIssue, out _);
    Require(badReasonIssue == DirectGpuReadiness.StatusIssue.MalformedJson && badReason.TryBegin(1200, true),
        "An undecodable fatal reason must be reported and allow another status probe");
    var fatal = Binding();
    Require(fatal.TryBegin(800, true) && fatal.Complete(900, ready.Replace("\"fatal\":false", "\"fatal\":true")) is not null &&
        fatal.IsCurrentGeneration && !fatal.Current, "A terminal probe must still be identifiable by connection generation");
    const string rebuilding = """{"active":true,"control":"control","sharedTexture":"present:123:a","desktopState":"rebuilding_after_error","lastError":"GPU 共享纹理写入超时"}""";
    Require(binding.IsLegacyWriteTimeout("control", rebuilding) &&
        !binding.IsLegacyWriteTimeout("other", rebuilding) &&
        !binding.IsLegacyWriteTimeout("control", rebuilding.Replace(":a", ":old")) &&
        !binding.IsLegacyWriteTimeout("control", rebuilding.Replace("GPU 共享纹理写入超时", "其他错误")),
        "Legacy recovery must match the active publisher and the write timeout");
    var recovery = new DirectGpuRecovery(Binding(), 1_000, 41);
    Require(recovery.TryBegin(1_010, 41) && !recovery.TryBegin(1_020, 41), "One recovery rebind may be in flight");
    var rebound = new DirectGpuReadiness(server, pinned, "present:123:b", 123, 1_010, recovering: true);
    Require(rebound.TryBegin(1_010, false) && !recovery.CanPresent(rebound, 42), "A rebind acknowledgment cannot authorize presentation");
    rebound.Complete(1_020, ready);
    Require(!recovery.CanPresent(rebound, 42), "Status from the previous texture must be ignored");
    Require(rebound.TryBegin(1_320, true), "Rebound producer should be checked again after a stale status");
    rebound.Complete(1_330, ready.Replace(":a", ":b"));
    Require(!recovery.CanPresent(rebound, 41) && recovery.CanPresent(rebound, 42), "Recovery requires a fresh frame from the confirmed binding");
    // A previously confirmed new frame can be checked once after hidden previews resume.
    recovery.RememberReadyBeforeHide(rebound, 41, 1_340);
    Require(!recovery.TakeReadyBeforeHide(rebound, 42), "A frame missing at hide cannot defer the deadline");
    recovery.RememberReadyBeforeHide(rebound, 42, 1_340);
    Require(recovery.TakeReadyBeforeHide(rebound, 42) && !recovery.TakeReadyBeforeHide(rebound, 42),
        "A ready hidden frame may be checked once only");
    recovery.RememberReadyBeforeHide(rebound, 42, 13_000);
    Require(!recovery.TakeReadyBeforeHide(rebound, 42), "Hiding after the recovery deadline cannot defer it");
    var otherBinding = new DirectGpuReadiness(server, pinned, "present:123:c", 123, 1_010, recovering: true);
    Require(otherBinding.TryBegin(1_010, true), "Missing replacement fixture");
    otherBinding.Complete(1_020, ready.Replace(":a", ":c"));
    Require(recovery.CanPresent(otherBinding, 42), "Replacement fixture did not confirm readiness");
    recovery.RememberReadyBeforeHide(rebound, 42, 1_340);
    Require(!recovery.TakeReadyBeforeHide(otherBinding, 42), "Hidden readiness must not transfer to a replacement binding");
    recovery.RememberReadyBeforeHide(rebound, 42, 1_340);
    rebound.Cancel();
    Require(!recovery.TakeReadyBeforeHide(rebound, 42), "A retired binding cannot use a deferred presentation");
    recovery.RequestRetry();
    Require(recovery.TryBegin(2_000, 42) && !recovery.CanPresent(rebound, 43), "Retired recovery binding survived a retry");
    recovery.RequestRetry();
    Require(!recovery.TryBegin(3_000, 43) && !recovery.Expired(12_999) && recovery.Expired(13_000),
        "Repeated failure reset the recovery budget");
    var uncertainRecovery = new DirectGpuRecovery(Binding(), 1_000, 41);
    Require(uncertainRecovery.TryBegin(1_000, 41), "Missing recovery attempt");
    uncertainRecovery.SetUncertain();
    uncertainRecovery.RequestRetry();
    Require(!uncertainRecovery.TryBegin(2_000, 41), "An uncertain rebind must not enqueue another one");
    uncertainRecovery.ReportFault("device lost", terminal: true);
    Require(uncertainRecovery.TerminalFault && uncertainRecovery.ReportedFault == "device lost", "Terminal recovery failure was lost");
    {
        Require(!DirectGpuDesktopWait.SupportsNativeFlags("3.2.20") && DirectGpuDesktopWait.SupportsNativeFlags("3.2.21"),
            "Desktop-wait native flag version gate drifted");
        Require(DirectGpuDesktopWait.KindFromFlags(0) == DirectGpuWaitKind.None &&
            DirectGpuDesktopWait.KindFromFlags(DirectGpuDesktopWait.FlagGpuDesktopWaiting) == DirectGpuWaitKind.Rebuild &&
            DirectGpuDesktopWait.KindFromFlags(DirectGpuDesktopWait.FlagGpuDesktopWaiting | DirectGpuDesktopWait.FlagGpuSecureDesktop) == DirectGpuWaitKind.SecureDesktop,
            "Desktop-wait control block flag mapping drifted");

        var wait = new DirectGpuDesktopWait();
        var secureFlags = DirectGpuDesktopWait.FlagGpuDesktopWaiting | DirectGpuDesktopWait.FlagGpuSecureDesktop;
        Require(wait.EvaluateNative(true, true, true, secureFlags, true, 1_000, 77, out var entered) == DirectGpuWaitDisposition.Wait &&
            entered && wait.Active && wait.Kind == DirectGpuWaitKind.SecureDesktop && wait.StatusMessage.Contains("UAC"),
            "Secure desktop wait did not enter with UAC hint");
        Require(wait.EvaluateNative(true, true, true, secureFlags, true, 1_200, 77, out var repeated) == DirectGpuWaitDisposition.Wait &&
            !repeated, "Repeated secure desktop ticks must not spam state transitions");
        Require(wait.EvaluateNative(true, true, true, DirectGpuDesktopWait.FlagGpuDesktopWaiting, true, 1_500, 77, out var shifted) == DirectGpuWaitDisposition.Wait &&
            shifted && wait.Kind == DirectGpuWaitKind.Rebuild, "Transition from secure desktop to WGC rebuild was not tracked");
        wait.MarkProducerReady();
        Require(wait.Active && wait.WaitingForFirstFrame && !wait.CanPresent(77), "Wait state must reject stale pre-switch sequence");
        Require(!wait.CompleteOnPresent(2_000, 77, out _, out _) && wait.Active, "Stale frame sequence must not clear desktop wait");
        Require(wait.CanPresent(78) && wait.CompleteOnPresent(2_350, 78, out var waitedMs, out var waitBaseline) &&
            waitedMs == 1_350 && waitBaseline == 77 && !wait.Active, "Wait completion did not report elapsed duration and baseline");
        Require(!wait.CompleteOnPresent(2_400, 79, out _, out _), "Inactive desktop wait completed twice");

        Require(wait.EvaluateNative(true, true, true, secureFlags, true, 3_000, 80, out _) == DirectGpuWaitDisposition.Wait,
            "Could not re-enter desktop wait");
        Require(wait.EvaluateNative(true, false, true, secureFlags, true, 9_000, 80, out _) == DirectGpuWaitDisposition.FailOffline &&
            !wait.Active, "Stale heartbeat during desktop wait must still fail offline");
        Require(wait.EvaluateNative(true, true, true, 0, nativeFlagsSupported: true, 9_100, 80, out _) == DirectGpuWaitDisposition.FailOffline,
            "New agent without desktop-wait bit must not be treated as waiting");
        Require(wait.EvaluateNative(true, true, true, 0, nativeFlagsSupported: false, 9_100, 80, out _) == DirectGpuWaitDisposition.ProbeLegacy,
            "Legacy agent without desktop-wait bit should probe gpu_direct_status");

        wait.RecordLegacyProbeResult(10_000, isWaiting: true, secureDesktop: true);
        Require(wait.HasValidLegacyConfirmation(12_499, out var legacyKind) && legacyKind == DirectGpuWaitKind.SecureDesktop &&
            !wait.HasValidLegacyConfirmation(12_500, out _) && !wait.ShouldProbeLegacy(10_999) && wait.ShouldProbeLegacy(11_000),
            "Legacy desktop-wait confirmation TTL or probe throttle drifted");

        const string legacyUac = """{"active":true,"fatal":false,"control":"control","sharedTexture":"present:123:a","desktopState":"waiting_desktop","lastError":""}""";
        Require(binding.TryClassifyTransientDesktopWait("control", legacyUac, out var isSecure) && isSecure,
            "Legacy waiting_desktop status was not recognized as secure desktop");
        Require(binding.TryClassifyTransientDesktopWait("control", legacyUac.Replace("waiting_desktop", "waiting_unlock"), out isSecure) && isSecure,
            "Legacy waiting_unlock status was not recognized as secure desktop");
        Require(binding.TryClassifyTransientDesktopWait("control", legacyUac.Replace("waiting_desktop", "rebuilding_monitor_changed"), out isSecure) && !isSecure,
            "Legacy monitor-change rebuild was not recognized");
        Require(binding.TryClassifyTransientDesktopWait("control", legacyUac.Replace("waiting_desktop", "rebuilding_after_error"), out isSecure) && !isSecure,
            "Legacy transient capture rebuild was not recognized");
        foreach (var rejectedWait in new[]
        {
            legacyUac.Replace("waiting_desktop", "capturing"),
            legacyUac.Replace("\"fatal\":false", "\"fatal\":true"),
            legacyUac.Replace("\"active\":true", "\"active\":false"),
            legacyUac.Replace("present:123:a", "present:123:other"),
            legacyUac.Replace("waiting_desktop", "rebuilding_after_error").Replace("\"lastError\":\"\"", "\"lastError\":\"GPU 共享纹理写入超时\""),
            "not-json",
        })
        {
            Require(!binding.TryClassifyTransientDesktopWait("control", rejectedWait, out _),
                $"Invalid legacy desktop-wait status accepted: {rejectedWait}");
        }
    }
    var replacedBinding = Binding();
    Require(replacedBinding.TryBegin(800, true), "Missing connection replacement test");
    var request = new McpCallFrame { Op = "gpu_read", Width = 1920, Height = 1080, Text = "slot", Key = "binding", ProcessExe = processExe };
    var pending = server.CaptureGpuAsync(request, pinned, deadline.Token, epoch);
    var wire = legacy.Expect("gpu_read");
    Require(wire is { Width: 1920, Height: 1080, Text: "slot", Key: "binding", ProcessExe: processExe }, "GPU slot lost on wire");
    // Keep both the normal capture gate and a long input RPC occupied. Video must
    // be dispatched and correlated independently, without an input authorization.
    var hold = server.CallMcpAsync(pinned, new McpCallFrame { Op = "key_press", HoldMs = 3000 },
        TimeSpan.FromSeconds(5), deadline.Token);
    var holdCall = legacy.Expect("key_press");
    Task StartVideo() => server.StartWindowVideoAsync(pinned, epoch, processExe,
        "observe-only", "video-slot", "other-slot", 1920, 1080, deadline.Token);
    var duringHold = StartVideo();
    var videoCall = legacy.Expect("gpu_video_start_v1");
    Require(videoCall is { Key: "observe-only", Text: "video-slot|other-slot", ProcessExe: processExe, Button: "",
        Width: 1920, Height: 1080, WindowInput: null, AfterInputSequence: null, Diagnostics: false }, "Video received control fields");
    legacy.Reply(videoCall, true, "window_publisher_v1");
    await duringHold;
    Require(!hold.IsCompleted && !pending.IsCompleted, "Video queued behind the hold or the normal capture gate");
    legacy.Reply(holdCall, true, "released");
    Require((await hold).Ok, "Video interrupted input");
    var wrongVersion = StartVideo();
    legacy.Reply(legacy.Expect("gpu_video_start_v1"), true, "video");
    await ExpectRejection(wrongVersion);
    var lateVideo = StartVideo();
    var lateCall = legacy.Expect("gpu_video_start_v1");
    int committedImages = 0;
    ValueTask CommitSample() { committedImages++; return ValueTask.CompletedTask; }
    await server.CommitObservation(pinned, epoch, CommitSample);
    Require(!server.TryRevokeCaptures("wrong-generation", epoch) && server.CaptureEpoch(pinned) == epoch,
        "Retired agent must not revoke the replacement");
    Require(server.TryRevokeCaptures(pinned, epoch) && !server.TryRevokeCaptures(pinned, epoch) &&
        server.CaptureEpoch(pinned) == epoch + 1, "One stop per captured agent epoch");
    try { await server.CommitObservation(pinned, epoch, CommitSample); throw new Exception("Stale image committed"); }
    catch (InvalidOperationException) { Require(committedImages == 1, "Revoked epoch reached the writer"); }
    await ExpectRejection(server.ReleaseWindowVideoAsync("wrong-generation", processExe, "observe-only", requireReceipt: true));
    await ExpectRejection(server.StopWindowVideoAsync("wrong-generation", processExe, "observe-only", "video-slot", requireReceipt: true));
    legacy.Reply(lateCall, true, "window_publisher_v1");
    await ExpectRejection(lateVideo);
    await ExpectRejection(StartVideo());
    var stopVideo = server.StopWindowVideoAsync(pinned, processExe, "observe-only", "video-slot");
    legacy.Reply(legacy.Expect("gpu_video_stop"), true, "stopped");
    await stopVideo;
    var unbind = server.ReleaseWindowVideoAsync(pinned, processExe, "observe-only");
    legacy.Reply(legacy.Expect("gpu_video_release"), true, "released");
    await unbind;
    legacy.Reply(wire, true, "1");
    await ExpectRejection(pending);
    await ExpectRejection(server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_confirm" }, pinned, deadline.Token, epoch));

    static async Task ExpectRejection(Task operation)
    {
        try { await operation; } catch (InvalidOperationException) { return; }
        throw new Exception("A rejected or revoked GPU request returned a frame");
    }

    var desktop = server.CallMcpAsync(new McpCallFrame { Op = "observe" }, TimeSpan.FromSeconds(5), deadline.Token);
    legacy.Reply(legacy.Expect("observe"), true, "desktop");
    Require((await desktop).Data == "desktop", "Legacy desktop calls must still work");

    using var first = await Connect();
    var stallGen=server.CurrentGeneration!;
    var modernProbe=server.ProbeTaskStallAsync(stallGen);
    first.Reply(first.Expect("task_stall_capabilities"),true,"task_stall_v1");
    Require(await modernProbe,"Fresh session must probe independently");
    var stallFrame=new TaskStallFailFrame { Id="stall-test", Index=2, RequestId=Guid.NewGuid().ToString("N"),
        AttemptId="second-item",Ticket="single-use",ObservedMs=60000,StableTiles=13 };
    Require(await server.RequestTaskStallAsync(legacyGeneration!,stallFrame,deadline.Token)=="not_sent","Stale generation may not write");
    var stallPending=server.RequestTaskStallAsync(stallGen,stallFrame,deadline.Token);
    Require(first.Read() is TaskStallFailFrame { Index:2,StableTiles:13,ObservedMs:60000 },"Expected scoped fail frame");
    first.Write(new TaskStallReplyFrame{ Id=stallFrame.Id,Index=1,AttemptId=stallFrame.AttemptId,RequestId=stallFrame.RequestId,Result="accepted"});
    first.Write(new TaskStallReplyFrame{ Id=stallFrame.Id,Index=2,AttemptId=stallFrame.AttemptId,RequestId=stallFrame.RequestId,Result="pending"});
    Require(await stallPending=="pending","Mismatched item reply must not settle the request");
    var originalGeneration = server.CurrentGeneration ?? throw new InvalidOperationException("Missing authenticated session");
    first.Write(new StatusFrame { Id = "round6-check", Phase = "stopped", TerminalOutcome = "cancelled",
        SourceGeneration = "client-cannot-assert-generation" });
    var originalStatus = await server.Statuses.ReadAsync(deadline.Token);
    Require(originalStatus.SourceGeneration == originalGeneration && originalStatus.TerminalOutcome == "cancelled", "Status source must be set by receiving socket");
    first.Write(new AckFrame { Id = "round6-check", Ok = false });
    first.ConfirmReady();
    Require(server.ReadConditionalAck(originalGeneration, "round6-check") is { Ok: false },
        "Negative ACK must remain available on its own session");
    replacedBinding.Complete(900, ready);
    Require(replacedBinding.AdapterLuid == 0 && binding.AdapterLuid == 0 && !fatal.IsCurrentGeneration,
        "GPU identity or a terminal probe survived reconnect");
    var retiredRebind = await server.CallMcpAsync(pinned, new McpCallFrame { Op = "gpu_direct_rebind" },
        TimeSpan.FromSeconds(1), deadline.Token);
    Require(!retiredRebind.Ok && !retiredRebind.DeliveryUncertain, "A stale rebind must never reach the replacement agent");
    var retiredGuard = await server.CallMcpAsync(pinned, new McpCallFrame { Op = "queue_guard", Text = "old-command" },
        TimeSpan.FromSeconds(1), deadline.Token);
    Require(!retiredGuard.Ok && !retiredGuard.DeliveryUncertain, "Do not acquire a recovery guard on a replacement connection");
    var inspection = server.CallMcpAsync(originalGeneration, new McpCallFrame { Op = "queue_inspect", Text = "old-command" },
        TimeSpan.FromSeconds(3), deadline.Token);
    var probeRequest = first.Expect("queue_inspect");
    Require(probeRequest.Text == "old-command" && string.IsNullOrEmpty(probeRequest.Key), "Inspection must not request an input lease");
    first.Reply(probeRequest, true, "{\"idle\":false,\"released\":false}");
    Require((await inspection).Data == "{\"idle\":false,\"released\":false}", "Preserve negative recovery evidence");
    Console.WriteLine("Direct GPU startup readiness checks passed.");
    var (frame1, generation1) = await Capture(first, negotiate: true, "first-binding");
    Require(frame1.Ok && frame1.WindowBinding == "first-binding" && server.IsCurrentGeneration(generation1), "First window frame lacked a current generation");

    var replaced = server.CaptureWindowAsync(processExe, deadline.Token);
    first.Expect("observe_window"); // The capability is cached only for this TCP connection.
    using var second = await Connect();
    Require(server.ReadConditionalAck(server.CurrentGeneration!, "round6-check") is null,
        "A new session must not inherit the previous socket's ACK");
    Require(!server.SendConditionalStop(originalGeneration, "previous-completed"),
        "Reconnect must not receive stop for an unrelated command");
    Require(server.SendConditionalStop(originalGeneration, "round6-check")
        && second.Read() is StopFrame { Id: "round6-check", Emergency: true },
        "Authenticated Rust reconnect reporting the same command must receive exact stop");
    var (discarded, discardedGeneration) = await replaced;
    Require(!discarded.Ok && discardedGeneration is null && !server.IsCurrentGeneration(generation1), "An interrupted connection retained its generation");

    var (frame2, generation2) = await Capture(second, negotiate: true, "second-binding");
    Require(frame2.Ok && frame2.WindowBinding == "second-binding" && generation2 != generation1
        && server.IsCurrentGeneration(generation2), "The new connection must negotiate and use a new generation");

    var replacementEpoch = server.CaptureEpoch(generation2!)!.Value;
    Require(!server.TryRevokeCaptures(generation1!, replacementEpoch) && server.CaptureEpoch(generation2!) == replacementEpoch,
        "A delayed stop cannot revoke a reconnected agent");
    var staleRelease = await server.CallMcpAsync(generation1!, new McpCallFrame { Op = "release_all" },
        TimeSpan.FromSeconds(2), deadline.Token, () => true);
    Require(!staleRelease.Ok, "A retired release must never be sent to the replacement agent");
    int retired = 0;
    bool authorized = true;
    Task<McpReplyFrame> Activate(uint session = 73) => server.ActivateWindowAsync(generation2!,
        server.CaptureEpoch(generation2!)!.Value, session, processExe, () => authorized, () => retired++, deadline.Token);
    Require(!(await Activate(72)).Ok, "Wrong Windows session");
    var unsupported = Activate();
    second.Reply(second.Expect("window_activate_capabilities"), false, "", "unknown");
    Require(!(await unsupported).Ok && retired == 0, "Legacy activation must not close streams");
    var revoked = Activate();
    var activationProbe = second.Expect("window_activate_capabilities");
    authorized = false;
    second.Reply(activationProbe, true, "window_activate_v1");
    Require(!(await revoked).Ok && retired == 0, "Control revoked during activation");
    authorized = true;
    var stopped = Activate();
    var paused = second.Expect("window_activate_capabilities");
    server.RevokeCaptures();
    second.Reply(paused, true, "window_activate_v1");
    Require(!(await stopped).Ok && retired == 0, "Activation survived stop");
    var oldEpoch = server.CaptureEpoch(generation2!);
    var activation = Activate();
    second.Reply(second.Expect("window_activate_capabilities"), true, "window_activate_v1");
    var focus = second.Expect("window_activate");
    Require(focus.ProcessExe == processExe && focus.WindowInput == null && retired == 1 &&
        oldEpoch != server.CaptureEpoch(generation2!) && !(await Activate()).Ok, "Activation isolation");
    second.Reply(focus, true, "activated");
    Require((await activation).Ok, "Activation status lost");
    var unknown = Activate();
    second.Reply(second.Expect("window_activate_capabilities"), true, "window_activate_v1");
    second.Reply(second.Expect("window_activate"), true, "invalid");
    Require((await unknown).DeliveryUncertain, "Unknown activation receipt accepted");
    Console.WriteLine("Window activation protocol checks passed.");

    McpCallFrame Press() => new() { Op = "window_input", Key = "W",
        WindowInput = new WindowInputFrame { Action = "key_down", Binding = "second-binding", FrameSeq = 2, LeaseId = "mock-lease" } };
    Require(!(await server.WindowInputAsync(generation1!, Press(), deadline.Token)).Ok, "Old generation must not dispatch on new connection");
    var unsupportedInput = server.WindowInputAsync(generation2!, Press(), deadline.Token);
    var inputProbe = second.Expect("window_input_capabilities");
    Require(inputProbe.WindowInput is null, "Capability probe must omit extension fields");
    second.Reply(inputProbe, false, "", "unsupported");
    Require(!(await unsupportedInput).Ok, "Old agents must not receive window inputs");

    var interrupted = server.WindowInputAsync(generation2!, Press(), deadline.Token);
    var pendingProbe = second.Expect("window_input_capabilities");
    Require(!(await server.WindowInputAsync(generation2!, new McpCallFrame { Op = "window_input_stop" }, deadline.Token)).Ok,
        "Stop must not send an unsupported command during negotiation");
    second.Reply(pendingProbe, true, "window_input_v1");
    Require(!(await interrupted).Ok, "Stop must fence the input waiting on negotiation");

    var noReply = server.WindowInputAsync(generation2!, Press(), deadline.Token);
    second.Reply(second.Expect("window_input_capabilities"), true, "window_input_v1");
    var down = second.Expect("window_input");
    Require(down.WindowInput is { Action: "key_down", FrameSeq: 2, LeaseId: "mock-lease" } && down.Key == "W", "Input fields lost on wire");
    // Lose the down reply. The next request must be a targeted stop, not another down.
    second.Reply(second.Expect("window_input_stop"), true, "");
    var uncertain = await noReply;
    Require(!uncertain.Ok && uncertain.DeliveryUncertain && uncertain.CleanupConfirmed == true,
        "Timeout must report failure and confirm cleanup separately");

    var acquire = server.WindowInputAsync(generation2!, new McpCallFrame { Op = "window_input",
        WindowInput = new WindowInputFrame { Action = "acquire", Binding = "second-binding", FrameSeq = 2 } }, deadline.Token);
    var acquireCall = second.Expect("window_input");
    second.Reply(acquireCall, true, "");
    second.Reply(second.Expect("window_input_stop"), false, "", "private-cleanup-detail");
    Require(await acquire is { Ok: false, DeliveryUncertain: true, CleanupConfirmed: false } failedAcquire &&
        failedAcquire.Id == acquireCall.Id, "Missing lease must preserve uncertainty and original request ID");

    var release = server.WindowInputAsync(generation2!, new McpCallFrame { Op = "window_input", Key = "W",
        WindowInput = new WindowInputFrame { Action = "key_up", LeaseId = "mock-lease" } }, deadline.Token);
    var up = second.Expect("window_input");
    Require(up.WindowInput is { Action: "key_up", FrameSeq: null }, "Up must not require a fresh frame");
    second.Reply(up, true, "");
    Require((await release).Ok, "Explicit up reply not relayed");

    McpCallFrame Click() => new() { Op = "window_input", Button = "left", X = 10, Y = 20, HoldMs = 60,
        WindowInput = new() { Action = "click", LeaseId = "lease", Binding = "other-binding", FrameSeq = 2 } };
    Require(!(await server.WindowInputAsync(generation2!, Click(), deadline.Token)).Ok, "v1 must reject click before dispatch");
    Require(InputExtensions.Parse(null) == InputExtensions.None &&
        InputExtensions.Parse(AgentSessionServer.InputDetails("""{"version":2,"move_frame_sync":true}""")) == InputExtensions.None,
        "Unknown extension versions must fail closed");
    using var otherServer = new AgentSessionServer(0, user, keyPath, Console.WriteLine);
    otherServer.Start();
    using var other = await Connect(otherServer);
    var (_, otherGeneration) = await Capture(other, negotiate: true, "other-binding", otherServer);
    var caps = otherServer.WindowInputAsync(otherGeneration!, new McpCallFrame { Op = "window_input",
        WindowInput = new() { Action = "capabilities" } }, deadline.Token);
    var probeV2 = other.Expect("window_input_capabilities");
    Require(probeV2.Text == "window_input_v2" && probeV2.WindowInput == null, "Missing explicit v2 probe");
    other.Reply(probeV2, true, "window_input_v2");
    var extensionProbe = other.Expect("window_input_capabilities");
    Require(extensionProbe.Text == InputExtensions.Probe && !extensionProbe.Diagnostics, "Extension probe must be read-only");
    other.Reply(extensionProbe, true, """{"version":1,"input_diagnostics":true,"move_frame_sync":true,"frame_diagnostics":true}""");
    Require((await caps) is { Data: "window_input_v2", Extensions: { InputDiagnostics: true, MoveSync: true, FrameDiagnostics: true } }, "Input version lost");
    var clickTask = otherServer.WindowInputAsync(otherGeneration!, Click(), deadline.Token);
    var clickCall = other.Expect("window_input");
    Require(clickCall.HoldMs == 60 && clickCall.WindowInput?.Action == "click", "Click wire fields");
    other.Reply(clickCall, true, """{"requested_position":[10,20],"actual_position":[10,20],"position_verified":true,"clock":"qpc_100ns","input_sequence":17,"pressed_at_us":1,"released_at_us":60001,"released_at_100ns":600010,"hold_us":60000,"interrupted":false}""");
    Require((await clickTask).Ok, "Valid click receipt rejected");
    async Task MoveWithFence(long sequence)
    {
        var pendingMove = otherServer.WindowInputAsync(otherGeneration!, new McpCallFrame { Op = "window_input", Diagnostics = true,
            X = 10, Y = 20, WindowInput = new() { Action = "move", LeaseId = "lease", Binding = "other-binding", FrameSeq = 2 } }, deadline.Token);
        var moveCall = other.Expect("window_input");
        Require(moveCall.Diagnostics && moveCall.Text == InputExtensions.Probe, "Move diagnostics missing on wire");
        other.Reply(moveCall, true, System.Text.Json.JsonSerializer.Serialize(new { input_sequence = sequence, moved_at_100ns = 700015,
            moved_at_us = 70001, clock = "qpc_100ns", move_sync_available = true, diagnostics = new { move_dispatched = true } }));
        Require((await pendingMove).Ok, "Move fence rejected");
    }
    await MoveWithFence(18);
    var timedRead = otherServer.CaptureGpuAsync(new McpCallFrame { Op = "gpu_v2_read", Diagnostics = true, AfterInputSequence = 18 }, otherGeneration, deadline.Token);
    var timedCall = other.Expect("gpu_v2_read");
    Require(timedCall is { Diagnostics: true, FrameTiming: true, AfterInputSequence: 18 }, "Timed read lost wire fields");
    other.Reply(timedCall, new McpReplyFrame { Ok = true, FrameSeq = 700045, FrameTimingUs = [1, 12, 5, 2, 3],
        Data = """{"source":"700045","source_to_dequeue_us":null}""" });
    var timedReply = (await timedRead).Reply;
    Require(timedReply.Data == "700045" && timedReply.FrameDiagnostics is { } spans && spans["input_to_source_us"] == 3 &&
        spans["capture_wait_us"] == 5 && spans["source_to_dequeue_us"] == null, "Clock or timing fields misinterpreted");
    await MoveWithFence(19);
    try
    {
        await otherServer.CaptureGpuAsync(new McpCallFrame { Op = "gpu_control", AfterInputSequence = 18 }, otherGeneration, deadline.Token);
        throw new Exception("Stale move accepted");
    }
    catch (InvalidOperationException e) when (e.Message == "WINDOW_INPUT_FENCE_INVALID") { }
    // A later move cannot invalidate the most recent successful click.
    foreach (var time in new[] { 600009, 600010, 600011 })
    {
        var read = otherServer.CaptureGpuAsync(new McpCallFrame { Op = "gpu_control", AfterInputSequence = 17 }, otherGeneration, deadline.Token);
        var capture = other.Expect("gpu_control");
        Require(capture.AfterInputSequence == 17, "Input fence lost on wire");
        other.Reply(capture, new McpReplyFrame { Ok = true, Data = time.ToString(), FrameSeq = time });
        try { await read; Require(time > 600010, "Pre-release frame accepted"); }
        catch (InvalidOperationException e) when (time <= 600010 && e.Message == "WINDOW_INPUT_FRAME_MISMATCH") { }
    }
    var incomplete = otherServer.WindowInputAsync(otherGeneration!, Click(), deadline.Token);
    other.Reply(other.Expect("window_input"), true, "{}");
    other.Reply(other.Expect("window_input_stop"), true, "");
    Require((await incomplete) is { Ok: false, DeliveryUncertain: true, CleanupConfirmed: true }, "Missing receipt replayed or accepted");
    var otherInput = otherServer.WindowInputAsync(otherGeneration!, Press(), deadline.Token);
    var otherDown = other.Expect("window_input");
    var stopSecond = server.WindowInputAsync(generation2!, new McpCallFrame { Op = "window_input_stop" }, deadline.Token);
    second.Reply(second.Expect("window_input_stop"), true, "");
    Require((await stopSecond).Ok, "Directed stop did not get the target connection's reply");
    other.Reply(otherDown, true, "");
    Require((await otherInput).Ok, "Directed stop must not invalidate input on another connection");

    // A stopped connection's pending monitor frame never gets attributed to a
    // healthy neighboring channel. These use the actual authenticated TCP dispatcher.
    var snapEpoch = server.CaptureEpoch(generation2!)!.Value;
    var beforeSkyVideo = server.VideoEpoch(generation2!);
    var missingSky = server.WindowInputAsync(generation2!, new McpCallFrame { Id = "0123456789ab", Op = "window_input",
        WindowInput = new WindowInputFrame { Action = "acquire", ControlSource = "source-A", Binding = "second-binding", FrameSeq = 2 } }, deadline.Token);
    var skyRequest = second.Expect("window_input");
    Require(skyRequest.WindowInput?.ControlSource == "source-A", "Supervised source lost");
    second.Reply(skyRequest, true, "");
    Require(await missingSky is { Ok: false, DeliveryUncertain: true }, "Incomplete acquisition succeeded");
    foreach (string? claimed in new string?[] { null, "lease-A" })
    {
        var cleanup = server.AbortSupervisedAsync(generation2!, snapEpoch, skyRequest.Id, "source-A", claimed);
        var skyAbort = second.Expect("sky_abort_v2");
        Require(skyAbort.Key == skyRequest.Id && skyAbort.Text == "source-A" && skyAbort.Button == (claimed ?? ""), "Cleanup was not scoped");
        second.Reply(skyAbort, true, claimed == null ? "wrong" : "released");
        Require(await cleanup == (claimed != null), "Release receipt not validated");
    }
    Require(server.CaptureEpoch(generation2!) == snapEpoch && server.VideoEpoch(generation2!) == beforeSkyVideo,
        "Supervised cleanup retired a shared stream");
    Require(!await server.AbortSupervisedAsync(generation2!, snapEpoch - 1, skyRequest.Id, "source-A", "lease-A"),
        "Old cleanup reached a new control epoch");
    Console.WriteLine("PASS Skydive: scoped lease abort, missing receipt and epoch isolation");
    var otherSnapEpoch = otherServer.CaptureEpoch(otherGeneration!)!.Value;
    McpCallFrame Snapshot() => new() { Op = "gpu_desktop_snapshot_png", Text = "fixture-private-slot", Key = "123", Width = 320, Height = 180 };
    var firstSnapshot = server.CaptureGpuAsync(Snapshot(), generation2, deadline.Token, snapEpoch);
    var firstSnapshotCall = second.Expect("gpu_desktop_snapshot_png");
    var otherSnapshot = otherServer.CaptureGpuAsync(Snapshot(), otherGeneration, deadline.Token, otherSnapEpoch,
        validateReply: r => FrameReplyValidation.CheckCapture(r, 320, 180, 0, null, false));
    var otherSnapshotCall = other.Expect("gpu_desktop_snapshot_png");
    Require(firstSnapshotCall.ProcessExe is null && otherSnapshotCall.ProcessExe is null
        && firstSnapshotCall.WindowInput is null && otherSnapshotCall.WindowInput is null,
        "Monitor snapshot must not contain a window or input operation");
    server.RevokeCaptures();
    McpReplyFrame Packet() => new() { Ok = true, Width = 320, Height = 180, SourceWidth = 320, SourceHeight = 180,
        FrameSeq = 19, Data = "19", CapturedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
    second.Reply(firstSnapshotCall, Packet());
    other.Reply(otherSnapshotCall, Packet());
    await ExpectRejection(firstSnapshot);
    Require((await otherSnapshot).Generation == otherGeneration, "Another channel's snapshot was retired with the stopped channel");

    var inFlight = server.WindowInputAsync(generation2!, Press(), deadline.Token);
    second.Expect("window_input");
    using var third = await Connect();
    var disconnected = await inFlight;
    Require(!disconnected.Ok && disconnected.DeliveryUncertain && disconnected.CleanupConfirmed == false,
        "Replacing a connection must report unconfirmed cleanup without retrying its input");
    var (frame3, _) = await Capture(third, negotiate: true, "third-binding");
    Require(frame3.Ok, "Old input or its cleanup leaked into the replacement connection");
    var journal = string.Join('\n', Directory.EnumerateFiles(Path.Combine(windowJournal, "failures"), "failures-*.log").Select(File.ReadAllText));
    RequireRecord(journal, "agent-server.window-capture-capability-mismatch", wrongMarkerCall.Id);
    RequireRecord(journal, "agent-server.window-capture-replaced", discarded.Id);
    RequireRecord(journal, "agent-server.window-input-cleanup-confirmed", down.Id);
    RequireRecord(journal, "agent-server.window-input-missing-lease", acquireCall.Id);
    RequireRecord(journal, "agent-server.window-input-cleanup-unconfirmed", acquireCall.Id);
    Require(!journal.Contains("private-capability-marker") && !journal.Contains("private-cleanup-detail") &&
        !journal.Contains("private-confirmation-binding") && !journal.Contains("private-capture-source"), "Private window data reached the failure journal");
    Require(!server.SupportsRelativeMouse, "Legacy agent version must not advertise relative mouse support");
    Require(!server.SendRelativeMouse(10, -5), "Legacy agent must reject relative mouse stream");
    using var fourth = await Connect(agentVersion: AgentSessionServer.MinimumRelativeMouseVersion);
    Require(server.SupportsRelativeMouse, "Agent 3.2.20+ must advertise relative mouse support");
    var relativeTask = server.CallMcpAsync(new McpCallFrame { Op = "move_relative", X = -180, Y = 24, Delta = 2, HoldMs = 10, Button = "" },
        TimeSpan.FromSeconds(5), deadline.Token);
    var sentRelative = fourth.Expect("move_relative");
    Require(sentRelative.X == -180 && sentRelative.Y == 24 && sentRelative.Delta == 2 && sentRelative.HoldMs == 10 && sentRelative.Button == "",
        "Relative mouse call payload changed in flight");
    fourth.Reply(sentRelative, true, "");
    Require((await relativeTask).Ok, "Relative mouse reply failed");
    Require(!server.SendRelativeMouse(12, 13, expectedGeneration: "stale"), "Relative movement accepted obsolete generation");
    Require(server.SendRelativeMouse(-25, 14, downMask: RelativeMouseButtons.Left, wheel: -120), "Agent 3.2.20+ rejected relative mouse stream");
    Require(fourth.Read() is RelMouseFrame { Dx: -25, Dy: 14, Down: RelativeMouseButtons.Left, Up: 0, Wheel: -120, ReleaseAll: false },
        "Relative mouse stream frame changed in flight");
    Require(server.SendRelativeMouse(0, 0, releaseAll: true), "Agent 3.2.20+ rejected releaseAll frame");
    Require(fourth.Read() is RelMouseFrame { ReleaseAll: true }, "Relative mouse releaseAll frame changed in flight");
    Require(!server.SupportsVideoActivation, "Old agent cannot promise video retention");
    using var videoPeer = await Connect(agentVersion: "3.2.25");
    var videoGeneration = server.CurrentGeneration!;
    Require(server.SupportsVideoActivation, "Missing video activation version gate");
    await WindowVideoRunChecks.Run(server, videoPeer, videoGeneration, deadline.Token);
    var candidates = new[] { new string('a', 32), new string('b', 32) };
    var selector = new string('c', 32);
    IReadOnlySet<string>? preserved = null;
    int retireCount = 0;
    Task<McpReplyFrame> ActivateVideo(McpCallFrame? command = null)
    {
        preserved = null;
        return server.ActivateWindowAsync(videoGeneration, server.CaptureEpoch(videoGeneration)!.Value,
            73, processExe, () => true, () => retireCount++, deadline.Token, command,
            _ => candidates, (_, kept) => preserved = kept);
    }
    McpCallFrame ExpectVideoActivation(bool explicitRef)
    {
        videoPeer.Reply(videoPeer.Expect(explicitRef ? "window_v2_capabilities" : "window_activate_capabilities"),
            true, explicitRef ? "window_v2" : "window_activate_v1");
        var call = videoPeer.Expect("window_video_activate_v1");
        Require(call.ProcessExe == processExe && call.Key == (explicitRef ? selector : "") &&
            call.Text == string.Join(",", candidates) && call.AfterInputSequence == null && call.WindowInput == null,
            "Activation must use the scoped video binding snapshot without input fields");
        return call;
    }
    var controlBefore = server.CaptureEpoch(videoGeneration);
    var videoBefore = server.VideoEpoch(videoGeneration);
    var already = ActivateVideo();
    videoPeer.Reply(ExpectVideoActivation(false), true, "already_foreground:1");
    Require((await already).Data == "already_foreground" && preserved!.SetEquals(candidates.Take(1)) &&
        server.CaptureEpoch(videoGeneration) != controlBefore && server.VideoEpoch(videoGeneration) == videoBefore &&
        retireCount == 1, "No-op focus must retire control but keep only verified video");
    var selected = ActivateVideo(new McpCallFrame { Op = "window_v2_action", Button = "foreground", Key = selector, ProcessExe = processExe });
    videoPeer.Reply(ExpectVideoActivation(true), true, "activated:2");
    var selectedResult = await selected;
    Require(selectedResult.Ok && JsonSerializer.Deserialize<JsonElement>(selectedResult.Data).GetProperty("dispatched").GetBoolean() &&
        preserved!.SetEquals(candidates.Skip(1)) && !selectedResult.Data.Contains(candidates[1]) &&
        server.VideoEpoch(videoGeneration) == videoBefore, "Explicit foreground lost the observe binding or leaked its token");
    // A reservation without a running publisher must still start using its original video epoch.
    var delayedStart = server.StartWindowVideoAsync(videoGeneration, videoBefore!.Value, processExe, candidates[1],
        "slot-a", "slot-b", 1920, 1080, deadline.Token);
    videoPeer.Reply(videoPeer.Expect("gpu_video_start_v1"), true, "window_publisher_v1");
    await delayedStart;
    var invalidMask = ActivateVideo();
    videoPeer.Reply(ExpectVideoActivation(false), true, "activated:4");
    Require((await invalidMask).DeliveryUncertain && preserved!.Count == 0 && server.VideoEpoch(videoGeneration) != videoBefore,
        "Invalid receipt must not preserve a stream");
    var closeTarget = ActivateVideo(new McpCallFrame { Op = "window_v2_action", Button = "close", Key = selector, ProcessExe = processExe });
    videoPeer.Reply(videoPeer.Expect("window_v2_capabilities"), true, "window_v2");
    videoPeer.Reply(videoPeer.Expect("window_v2_action"), true, "{}");
    Require((await closeTarget).Ok && preserved!.Count == 0, "Close must not keep a video");
    var racing = ActivateVideo();
    var racingWire = ExpectVideoActivation(false);
    server.RevokeCaptures();
    var stoppedEpoch = server.VideoEpoch(videoGeneration);
    videoPeer.Reply(racingWire, true, "already_foreground:3");
    Require(!(await racing).Ok && preserved!.Count == 0 && server.VideoEpoch(videoGeneration) == stoppedEpoch,
        "Late foreground receipt restored a stopped stream");
    var uncertainFocus = ActivateVideo();
    ExpectVideoActivation(false); // deliberately no reply: no replay and no retention
    Require(!(await uncertainFocus).Ok && preserved!.Count == 0, "Timeout preserved video");
    Console.WriteLine("Window video foreground retention checks passed.");
    Console.WriteLine("Window MCP session checks passed.");

    async Task<FakeAgent> Connect(AgentSessionServer? target = null, string agentVersion = "3.2.5")
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync("127.0.0.1", (target ?? server).ListeningPort, deadline.Token);
            tcp.ReceiveTimeout = 5000;
            tcp.SendTimeout = 5000;
            var fake = new FakeAgent(tcp, user, key, agentVersion);
            // hello_ok is flushed before publication. The next ping confirms read-loop entry.
            fake.ConfirmReady();
            return fake;
        }
        catch { tcp.Dispose(); throw; }
    }

    async Task<(McpReplyFrame, string?)> Capture(FakeAgent fake, bool negotiate, string binding, AgentSessionServer? target = null)
    {
        var capture = (target ?? server).CaptureWindowAsync(processExe, deadline.Token);
        if (negotiate) fake.Reply(fake.Expect("window_capabilities"), true, "window_capture_v1");
        var observe = fake.Expect("observe_window");
        Require(observe.ProcessExe == processExe, "Process selector changed in flight");
        fake.Reply(observe, true, "frame", binding: binding);
        return await capture;
    }
}
finally
{
    FailureLog.Configure(null);
    File.Delete(keyPath);
    Directory.Delete(windowJournal, recursive: true);
}

static async Task CheckGpuReplies(AgentSessionServer server, FakeAgent agent, string generation, int epoch,
    string journalDirectory, CancellationToken token)
{
    const int width = 320, height = 180;
    const long now = 50_000;
    var source = new McpReplyFrame { Id = "aaa111aaa111", Data = "17", FrameSeq = 17,
        Width = width, Height = height, SourceWidth = width, SourceHeight = height, CapturedAtMs = now };
    var reply = new McpReplyFrame { Ok = true, Data = "17", FrameSeq = 19, WindowBinding = "current-binding",
        Width = width, Height = height, SourceWidth = width, SourceHeight = height, CapturedAtMs = now };
    var first = Confirm();
    agent.Reply(agent.Expect("gpu_v2_confirm"), reply);
    await first;
    Require(server.IndependentInput(generation, "current-binding"), "Validated confirmation did not publish its binding");

    reply.WindowBinding = "private-confirmation-binding";
    reply.CapturedAtMs = now + 1;
    var second = Confirm();
    var confirmationCall = agent.Expect("gpu_v2_confirm");
    agent.Reply(confirmationCall, reply);
    await ExpectFailureAsync(second);
    Require(server.IndependentInput(generation, "current-binding") && !server.IndependentInput(generation, reply.WindowBinding),
        "Malformed confirmation replaced an existing binding");

    reply.WindowBinding = "verified-replacement";
    reply.CapturedAtMs = now;
    var third = Confirm();
    agent.Reply(agent.Expect("gpu_v2_confirm"), reply);
    await third;
    Require(server.IndependentInput(generation, "verified-replacement"), "Rejected confirmation blocked a later valid request");

    // The real TCP server must accept an empty no-write response only for a scoped live read.
    Task<(McpReplyFrame Reply, string Generation, int Epoch)> ReadLive(string mode, int phase = 0) => server.CaptureGpuAsync(
        new McpCallFrame { Op = "gpu_v2_png", Key = "synthetic", Text = "slot", ProcessExe = "fixture.exe", Button = mode, X = phase,
            Width = width, Height = height }, generation, token, epoch, drainObservation: true);
    var idle = ReadLive("sky-frame-v1");
    agent.Reply(agent.Expect("gpu_v2_png"), true, "sky_frame_idle_v1");
    var still = (await idle).Reply;
    Require(still.FrameSeq == 0 && still.WindowBinding == null && !server.IndependentInput(generation, "verified-replacement"),
        "Idle retained or minted a control binding");
    foreach (var mode in new[] { "", "sky-frame-v1", "sky-reopen-v1" })
    {
        var bad = ReadLive(mode);
        agent.Reply(agent.Expect("gpu_v2_png"), new McpReplyFrame { Ok = true, Data = "sky_frame_idle_v1",
            FrameSeq = mode == "sky-frame-v1" ? 1 : 0, WindowBinding = mode == "sky-reopen-v1" ? "invalid" : null });
        await ExpectFailureAsync(bad);
    }
    var copy = ReadLive("sky-reopen-v1");
    agent.Reply(agent.Expect("gpu_v2_png"), false, "", "SKY_COPY_FAILED");
    try { await copy; throw new Exception("Copy failure became idle"); }
    catch (AgentSessionServer.SkyCaptureException e) { Require(e.Copy, "Missing copy failure stage"); }
    var fresh = ReadLive("sky-frame-v1");
    agent.Reply(agent.Expect("gpu_v2_png"), new McpReplyFrame { Ok = true, Data = "18", FrameSeq = 18,
        Width = width, Height = height, SourceWidth = width, SourceHeight = height, CapturedAtMs = now + 1 });
    FrameReplyValidation.CheckCapture((await fresh).Reply, width, height, 17, null, false);
    Require(!server.IndependentInput(generation, "verified-replacement"), "Unconfirmed fresh frame granted input");
    Console.WriteLine("PASS Skydive idle TCP: no binding, invalid idle rejected, copy failure, fresh frame after idle");
    McpReplyFrame SampleReply(string data) => new() { Ok = true, Data = data, FrameSeq = 19, Width = width, Height = height,
        SourceWidth = width, SourceHeight = height, CapturedAtMs = now + 2 };
    foreach (var badSample in new[] { ("sky-frame-v1", 2, "sky_sample_v1:19"), ("sky-sample-v1", 1, "sky_sample_v1:19"),
        ("sky-sample-v1", 2, "sky_sample_v1:20"), ("sky-sample-v1", 2, "sky_frame_stale_v1") })
    {
        var rejected = ReadLive(badSample.Item1, badSample.Item2);
        agent.Reply(agent.Expect("gpu_v2_png"), SampleReply(badSample.Item3));
        await ExpectFailureAsync(rejected);
    }
    foreach (var wrong in new[] { ("sky3:fixture", 2, "sky_unwritten_v1:3"), ("sky3:fixture", 1, "sky_unwritten_v1:2"),
        ("old", 2, "sky_unwritten_v1:2"), ("sky3:fixture", 2, "sky_unwritten_v1:02") })
    {
        var malformedRead = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_v2_png", Key = wrong.Item1,
            Text = "slot", ProcessExe = "Yomori.SessionDesktop", Button = "sky-frame-v1", X = wrong.Item2, Delta = 2 },
            generation, token, epoch, drainObservation: true);
        agent.Reply(agent.Expect("gpu_v2_png"), true, wrong.Item3);
        await ExpectFailureAsync(malformedRead);
    }
    Console.WriteLine("PASS Skydive unwritten negative cases: source, phase, serial, format");
    foreach (var (flag, sequence, binding) in new[] { (0, 0, ""), (1, 1, ""), (1, 0, "forged"), (1, 0, "") })
    {
        var poll = server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_v2_png", Key = "synthetic", Text = "slot",
            ProcessExe = "fixture.exe", Button = "sky-sample-v1", X = 2, Y = 1, EndX = flag, Width = width, Height = height },
            generation, token, epoch, drainObservation: true);
        agent.Reply(agent.Expect("gpu_v2_png"), new McpReplyFrame { Ok = true, Data = "sky_poll_unwritten_v1",
            FrameSeq = sequence, WindowBinding = binding.Length == 0 ? null : binding });
        if (flag != 1 || sequence != 0 || binding.Length != 0) await ExpectFailureAsync(poll);
        else Require((await poll).Reply is { FrameSeq: 0, WindowBinding: null, SkySampled: false }, "Poll became a frame");
    }
    var quietRead = ReadLive("sky-sample-v1", 2);
    agent.Reply(agent.Expect("gpu_v2_png"), true, "sky_frame_stale_v1");
    Require((await quietRead).Reply.Data == "sky_frame_idle_v1", "Stale candidates must not mint a frame");
    var adaptiveRead = ReadLive("sky-sample-v1", 2);
    agent.Reply(agent.Expect("gpu_v2_png"), SampleReply("sky_sample_v1:19"));
    var sampledFrame = (await adaptiveRead).Reply;
    FrameReplyValidation.CheckCapture(sampledFrame, width, height, 18, null, false);
    Require(sampledFrame.SkySampled && sampledFrame.Data == "19" && sampledFrame.WindowBinding == null, "Sample provenance lost");
    Console.WriteLine("PASS Skydive adaptive TCP: negotiated provenance, no stale or cross-phase confirmation");

    var prior = new McpReplyFrame { FrameSeq = 18, WindowBinding = "previous" };
    Require(FrameReplyValidation.SupervisedFrame(prior, reply, true, false) &&
        !FrameReplyValidation.SupervisedFrame(prior, reply, false, false) &&
        !FrameReplyValidation.SupervisedFrame(prior, reply, true, true) &&
        !FrameReplyValidation.SupervisedFrame(reply, reply, true, false), "Foreground or frame fence lost");
    reply.WindowBinding = "monitor-only";
    Require(FrameReplyValidation.SupervisedFrame(prior, reply, true, false) &&
        !FrameReplyValidation.SupervisedFrame(prior, reply, true, true) &&
        !FrameReplyValidation.SupervisedFrame(null, reply, false, false), "Observation elevated to control");
    var observation = Confirm();
    agent.Reply(agent.Expect("gpu_v2_confirm"), reply);
    await observation;
    Require(!server.IndependentInput(generation, "monitor-only") && !server.IndependentInput(generation, "verified-replacement"),
        "Observation retained an input credential");

    FrameReplyValidation.CheckCapture(source, width, height, 16, "expected-binding", allowMissingBinding: true);
    source.Data = "private-capture-source";
    source.SourceWidth++;
    ExpectFailure(() => FrameReplyValidation.CheckCapture(source, width, height, 17, "expected-binding", allowMissingBinding: false));
    var probe = new McpReplyFrame { Id = "bbb222bbb222", Data = "123", Width = width, Height = height, SourceWidth = width, SourceHeight = height };
    Require(FrameReplyValidation.CheckProbe(probe, 123, false, width, height) == 123, "Valid GPU probe rejected");
    Require(FrameReplyValidation.CheckDesktopSnapshotProbe(probe) == 123, "Agent hardware snapshot probe rejected");
    probe.Data = "0123";
    ExpectFailure(() => FrameReplyValidation.CheckDesktopSnapshotProbe(probe));
    probe.Data = "123";
    probe.WindowBinding = "old-window";
    ExpectFailure(() => FrameReplyValidation.CheckDesktopSnapshotProbe(probe));
    probe.WindowBinding = null;
    probe.FrameSeq = 1;
    ExpectFailure(() => FrameReplyValidation.CheckDesktopSnapshotProbe(probe));
    probe.FrameSeq = 0;
    probe.Width = probe.SourceWidth = int.MaxValue;
    ExpectFailure(() => FrameReplyValidation.CheckProbe(probe, 456, true, 0, 0));

    source.Id = "ccc333ccc333";
    source.CapturedAtMs = now - 4999;
    FrameReplyValidation.CheckAge(source, now);
    foreach (var value in new[] { now - 5000, long.MaxValue, 0L, long.MinValue })
    {
        source.CapturedAtMs = value;
        ExpectFailure(() => FrameReplyValidation.CheckAge(source, now));
    }

    var journal = string.Join('\n', Directory.EnumerateFiles(Path.Combine(journalDirectory, "failures"), "failures-*.log")
        .Select(File.ReadAllText));
    RequireRecord(journal, "mcp-frame.invalid-confirmation-reply", confirmationCall.Id, "16");
    RequireRecord(journal, "mcp-frame.invalid-capture-reply", "aaa111aaa111", "15");
    RequireRecord(journal, "mcp-frame.invalid-probe-reply", probe.Id, "41");
    foreach (var stage in new[] { "timestamp-invalid", "timestamp-expired", "timestamp-future" })
        RequireRecord(journal, $"mcp-frame.{stage}", source.Id, "-");

    Task<(McpReplyFrame, string, int)> Confirm() => server.CaptureGpuAsync(new McpCallFrame { Op = "gpu_v2_confirm" }, generation, token, epoch,
        validateReply: candidate =>
        {
            FrameReplyValidation.CheckConfirmation(candidate, source, width, height);
            FrameReplyValidation.CheckAge(candidate, now);
        });

    static void ExpectFailure(Action action)
    {
        try { action(); } catch (InvalidOperationException) { return; }
        throw new Exception("Malformed GPU reply accepted");
    }

    static async Task ExpectFailureAsync(Task operation)
    {
        try { await operation; } catch (InvalidOperationException) { return; }
        throw new Exception("Malformed GPU reply accepted");
    }
}

static void RequireRecord(string journal, string operation, string request, string? code = null) =>
    Require(journal.Split('\n').Any(line => line.Contains($"[failure-v1] {operation} ") &&
        line.Contains(code is null ? $" {request} " : $" {request} {code} ")), $"Missing {operation} for request {request}");

static void Require(bool valid, string message)
{
    if (!valid) throw new InvalidOperationException(message);
}

sealed class FakeAgent : IDisposable
{
    private readonly TcpClient _tcp;
    private readonly AgentFrameReader _reader;
    private readonly AgentFrameWriter _writer;

    public FakeAgent(TcpClient tcp, string user, string key, string agentVersion = "3.2.5")
    {
        _tcp = tcp;
        var stream = tcp.GetStream();
        _reader = new(stream);
        _writer = new(stream);
        var challenge = (ChallengeFrame)_reader.ReadFrame()!;
        var nonce = new byte[16];
        _writer.Write(new AuthFrame { Mac = Convert.ToBase64String(AgentKeyStore.ComputeMac(key, Convert.FromBase64String(challenge.Nonce), nonce)), AgentNonce = Convert.ToBase64String(nonce) });
        _writer.Write(new HelloFrame { AgentVersion = agentVersion, Impl = "rust", User = user, SessionId = 73,
            ConditionalQueueTerminal = true, LastCommandId = "previous-completed", ActiveCommandId = "round6-check" });
        if (_reader.ReadFrame() is not HelloOkFrame) throw new InvalidOperationException("Mock agent denied");
    }

    public void ConfirmReady()
    {
        _writer.Write(new PingFrame { Type = AgentMessageTypes.Ping, T = 42 });
        if (_reader.ReadFrame() is not PingFrame { Type: AgentMessageTypes.Pong, T: 42 })
            throw new InvalidOperationException("Mock agent handshake incomplete");
    }

    public void Write(AgentFrame frame) => _writer.Write(frame);
    public AgentFrame? Read() => _reader.ReadFrame();

    public McpCallFrame Expect(string op) => _reader.ReadFrame() is McpCallFrame call && call.Op == op
        ? call : throw new InvalidOperationException($"Expected {op}");

    public void Reply(McpCallFrame call, bool ok, string data, string error = "", string? binding = null) => _writer.Write(
        new McpReplyFrame { Id = call.Id, Ok = ok, Data = data, Error = error, WindowBinding = binding });

    public void Reply(McpCallFrame call, McpReplyFrame reply)
    {
        reply.Id = call.Id;
        _writer.Write(reply);
    }

    public void Dispose() => _tcp.Dispose();
}

namespace Yomori.Models
{
    // This check links the production TCP protocol but does not submit task commands.
    public sealed class TaskConfig
    {
        public bool HasEnabledSubtasks => false;
        public bool ExternalLogActive => false;
        public string? MasProfileJson { get; set; }
        public string ScriptPath { get; set; } = "";
        public bool UseArgs { get; set; }
        public string Args { get; set; } = "";
        public string WaitMode { get; set; } = "";
        public TaskConfig Clone() => (TaskConfig)MemberwiseClone();
    }
    public sealed class RdpTaskEvent { }
    public sealed class RdpCandidateProcess { }
    internal sealed class AnalyzedTaskError { }
}

namespace Yomori.Services
{
    public sealed class RuntimeRecord { }
    public sealed class RuntimeHistoryItem
    {
        public int Count { get; set; }
        public long TotalSeconds { get; set; }
        public double AverageSeconds { get; set; }
        public string AverageText { get; set; } = "";
        public long LastSeconds { get; set; }
        public string LastText { get; set; } = "";
        public string LastTime { get; set; } = "";
    }
}
