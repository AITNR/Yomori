using Yomori;
using static Yomori.StartupRouting.Answer;

var checks = 0;
void Check(bool ok, string scenario)
{
    if (!ok) throw new InvalidOperationException($"Failed check {checks + 1}: {scenario}");
    checks++;
}

var workspace = Guid.NewGuid();
var batch = Guid.NewGuid();
string id = workspace.ToString("N"), run = batch.ToString("N"), empty = Guid.Empty.ToString("N");
Check(StartupRouting.TryParseWorkspace(["--host-workspace", workspace.ToString("D")], out var parsed, out var selected)
    && parsed == workspace && selected == null, "explicit workspace");
Check(StartupRouting.TryParseWorkspace(["--host-workspace", id, "--show-run", run.ToUpperInvariant()], out parsed, out selected)
    && parsed == workspace && selected == run, "tray and notification deep link");

string[][] invalid =
[
    [], ["--unknown"], ["--show-run", run], ["--host-workspace"], ["--host-workspace", empty],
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
    Check(!StartupRouting.TryParseWorkspace(call, out _, out _) && !StartupRouting.IsLegacyAgent(call) &&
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

IReadOnlyList<Guid> UnexpectedList() => throw new InvalidOperationException("unexpected enumeration");
StartupRouting.Answer UnexpectedPrompt(string _) => throw new InvalidOperationException("unexpected prompt");
Check(StartupRouting.TryResolveDefault(() => workspace, UnexpectedList, UnexpectedPrompt, out parsed) && parsed == workspace,
    "normal launch skips prompts");
int reads = 0;
Check(StartupRouting.TryResolveDefault(() => ++reads == 1 ? throw new TimeoutException() : workspace,
    UnexpectedList, _ => Yes, out parsed) && reads == 2 && parsed == workspace, "retry after lock contention");
foreach (var error in new Exception[] { new InvalidDataException("hidden"), new UnauthorizedAccessException("hidden"),
    new IOException("hidden"), new TimeoutException("hidden") })
{
    int prompts = 0;
    Check(!StartupRouting.TryResolveDefault(() => throw error, UnexpectedList, prompt =>
    {
        Check(!prompt.Contains("hidden"), "sanitized error");
        prompts++;
        return Cancel;
    }, out parsed) && prompts == 1 && parsed == Guid.Empty, "cancel on store failure");
}

var responses = new Queue<StartupRouting.Answer>([No, No, Yes]);
reads = 0;
Check(StartupRouting.TryResolveDefault(() => { reads++; throw new InvalidDataException(); }, () => [workspace, batch],
    prompt =>
    {
        if (responses.Count == 2) Check(prompt.Contains(id), "first stored entry");
        if (responses.Count == 1) Check(prompt.Contains(run), "second stored entry");
        return responses.Dequeue();
    }, out parsed) && reads == 1 && parsed == batch && responses.Count == 0, "choose for this launch only");
foreach (Func<IReadOnlyList<Guid>> list in new Func<IReadOnlyList<Guid>>[]
    { () => throw new IOException("hidden"), () => [], () => [Guid.Empty], () => [workspace] })
{
    responses = new([No, Cancel]);
    Check(!StartupRouting.TryResolveDefault(() => Guid.Empty, list, prompt =>
    {
        Check(!prompt.Contains("hidden"), "sanitized list failure");
        return responses.Dequeue();
    }, out parsed) && parsed == Guid.Empty && responses.Count == 0, "no implicit selection");
}
Console.WriteLine($"StartupRoutingChecks PASS ({checks} checks)");
