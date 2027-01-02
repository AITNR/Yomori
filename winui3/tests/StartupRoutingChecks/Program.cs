using Yomori;

var checks = 0;
void Check(bool ok, string scenario)
{
    if (!ok) throw new InvalidOperationException($"Failed check {checks + 1}: {scenario}");
    checks++;
}

var workspace = Guid.NewGuid();
var batch = Guid.NewGuid();
string id = workspace.ToString("N"), run = batch.ToString("N"), empty = Guid.Empty.ToString("N");
Check(StartupRouting.TryParseDesktop([], out var launch) && launch == default, "default window");
Check(StartupRouting.TryParseDesktop(["--legacy-ui"], out launch) && launch == new DesktopActivation(Legacy: true),
    "old shortcut requests the same window");
Check(StartupRouting.TryParseDesktop(["--host-workspace", workspace.ToString("D")], out launch) &&
    launch == new DesktopActivation(workspace), "tray link");
Check(StartupRouting.TryParseDesktop(["--host-workspace", id, "--show-run", run.ToUpperInvariant()], out launch)
    && launch == new DesktopActivation(workspace, batch), "notification deep link");

string[][] invalid =
[
    ["--unknown"], ["--host-workspace", " " + id], ["--host-workspace", workspace.ToString("B")],
    ["--legacy-ui", "--host-workspace", id], ["--host-workspace", id, "--embed-nod3d"], ["--show-run", run], ["--host-workspace"], ["--host-workspace", empty],
    ["--host-workspace", "bad"], ["--host-workspace", id, "--show-run"], ["--host-workspace", id, "--show-run", empty],
    ["--host-workspace", id, "--show-run", batch.ToString("D")], ["--host-workspace", id, "--show-run", " " + run],
    ["--host-workspace", id, "--other", run], ["--host-workspace", id, "--show-run", run, "--legacy-ui"],
    ["--rdp-host"], ["--rdp-host", ""], ["--rdp-host", "--deploy-agent"], ["--rdp-host", "ch", "--owner"],
    ["--rdp-host", "ch", "--unknown"], ["--rdp-host", "ch", "--parent-pid", "0"], ["--rdp-host", "ch", "--owner", "bad"],
    ["--rdp-host", "ch", "--geom", "1,2,3"], ["--rdp-host", "ch", "--geom", "1,2,3,-4"],
    ["--rdp-host", "ch", "--pipe", "--capture"], ["--rdp-host", "ch", "--pipe", "one", "--PIPE", "two"],
    ["--rdp-agent", "--deploy-agent"], ["--rdp-agent", "--bridge:"], ["--rdp-agent", "--legacy-ui"],
    ["--embed-nokeys"], ["--embed-vm"], ["--embed-vm", "host", "user"], ["--embed-vm", "host", "user", "--embed-nokeys"],
    ["--embed-vm", "host", "user", "value", "--legacy-ui"], ["--embed-vm", "host", "user", "value", "--deploy-agent"],
    ["--embed-vm", "host", "user", "value", "--embed-vm", "host", "user", "other"], ["--embed-nod3d", "--typo"],
    ["--legacy-ui", "--unknown"], ["--rdp-diagnose", "--deploy-agent"], ["--install-mcp-defaults", "extra"]
];
foreach (var call in invalid)
    Check(!StartupRouting.TryParseDesktop(call, out _) && !StartupRouting.IsLegacyAgent(call) &&
        !StartupRouting.IsRdpHost(call) && !StartupRouting.IsGraphicsProbe(call), "reject malformed or mixed options");

Check(StartupRouting.IsLegacyAgent(["--RDP-AGENT"]), "legacy agent");
Check(StartupRouting.IsLegacyAgent(["--rdp-agent", "--bridge:folder with spaces"]), "legacy bridge");
Check(StartupRouting.IsRdpHost(["--rdp-host", "ch"]), "standalone channel");
Check(StartupRouting.IsRdpHost(["--rdp-host", "ch", "--pipe", "pipe", "--parent-pid", "42", "--capture"]), "capture");
Check(StartupRouting.IsRdpHost(["--RDP-HOST", "ch", "--PIPE", "pipe", "--parent-pid", "42", "--owner", "51"]), "owned channel");
Check(StartupRouting.IsRdpHost(["--geom", "-1920,0,1920,1080", "--rdp-host", "ch"]), "channel position");
foreach (var option in new[] { "--mstscax-inproc", "--enable-direct-gpu", "--direct-gpu-no-present",
    "--embed-nod3d", "--embed-no-avc444-direct", "--embed-avc420-only" })
    Check(StartupRouting.IsGraphicsProbe([option]), "graphics option");
Check(StartupRouting.IsGraphicsProbe(["--MSTSCAX-INPROC", "--ENABLE-DIRECT-GPU", "--EMBED-AVC420-ONLY"]), "case-insensitive graphics options");
Check(StartupRouting.IsGraphicsProbe(["--embed-nod3d", "--embed-vm", "host", "user", "value", "--embed-nokeys"]), "embedded probe");

const string worker = "--task-log-model-worker";
var digest = new string('a', 64);
Check(StartupRouting.IsModelWorker([worker, "11", "22", digest], worker), "model worker");
Check(!StartupRouting.IsModelWorker([worker, "11", "11", digest], worker), "worker duplicate handles");
Check(!StartupRouting.IsModelWorker([worker, "11", "22", "--legacy-ui"], worker), "worker mixed options");
Check(!StartupRouting.IsModelWorker([worker, "11", "22", digest, "--deploy-agent"], worker), "worker trailing option");
foreach (var activation in new DesktopActivation[] { default, new(Legacy: true), new(workspace), new(workspace, batch) })
{
    var bytes = activation.Encode();
    Check(DesktopActivation.TryDecode(bytes, out var decoded) && decoded == activation, "activation roundtrip");
    Check(!DesktopActivation.TryDecode(bytes.AsSpan(1), out _), "truncated");
    Check(!DesktopActivation.TryDecode([.. bytes, 1], out _), "trailing byte");
    bytes[0]++;
    Check(!DesktopActivation.TryDecode(bytes, out _), "unsupported protocol");
    bytes[0] = 1;
    bytes[1] = 255;
    Check(!DesktopActivation.TryDecode(bytes, out _), "unknown intent");
}
foreach (var activation in new DesktopActivation[] { new(Batch: batch), new(Guid.Empty), new(workspace, Guid.Empty),
    new(workspace, Legacy: true) })
{
    bool rejected = false;
    try { activation.Encode(); } catch (ArgumentException) { rejected = true; }
    Check(rejected, "invalid activation");
}
var hidden = new DesktopActivation(workspace, batch).Encode();
hidden[1] = 0;
Check(!DesktopActivation.TryDecode(hidden, out _), "hidden target in plain wake-up");
var missing = new DesktopActivation(workspace).Encode();
missing[1] = 3;
Check(!DesktopActivation.TryDecode(missing, out _), "missing run in notification");
var wizard = new StartupWizard();
var epoch = Guid.NewGuid();
int offers = 0;
Task Cancel(Action _) { offers++; return Task.CompletedTask; }
Task Finish(Action complete) { offers++; complete(); return Task.CompletedTask; }
Check(await wizard.OfferAsync(epoch, false, Cancel) == false, "wizard cancelled before completion");
Check(await wizard.OfferAsync(epoch, false, Finish) == null && offers == 1, "no auto-repeat on snapshot");
try
{
    await wizard.OfferAsync(epoch, true, _ => throw new IOException());
    throw new InvalidOperationException("expected failed presentation");
}
catch (IOException) { }
var closing = new TaskCompletionSource();
var open = wizard.OfferAsync(epoch, true, _ => closing.Task);
Check(await wizard.OfferAsync(epoch, true, Finish) == null && offers == 1, "one in-flight wizard");
closing.SetResult();
Check(await open == false, "retry available after failed display");
Check(await wizard.OfferAsync(epoch, true, Finish) == true && offers == 2, "explicit retry accepts completion only");
Check(await wizard.OfferAsync(Guid.NewGuid(), false, Finish) == true && offers == 3, "new Host epoch rechecked");
Console.WriteLine($"StartupRoutingChecks PASS ({checks} checks)");
