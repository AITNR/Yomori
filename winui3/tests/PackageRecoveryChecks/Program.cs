using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Security.Cryptography;
using Yomori.Models;
using Yomori.Services;

// No external download or launch. The fixture apphost is only read as a known PE file.
var local = args is ["--local-fixture"];
var temp = local ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")) : Environment.GetEnvironmentVariable("RUNNER_TEMP");
if ((!local && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted") ||
    temp == null || !File.Exists(Path.Combine(temp, "worker", "HostWorker.exe"))) return 2;
var skyTarget = new { process_exe = "Sample.exe", visible = true, foreground = true, window_ref = new string('a', 32),
    client_bounds = new[] { 10, 12, 650, 372 }, title = "private caption" };
var visibleWindows = SkyWindowMetadata.Read(System.Text.Json.JsonSerializer.Serialize(new { windows = new[] {
    skyTarget, skyTarget with { visible = false }, skyTarget with { window_ref = "invalid" },
    skyTarget with { client_bounds = new[] { 0, 0, 9999, 100 } }, skyTarget with { process_exe = "../Sample.exe" } } })).ToArray();
if (visibleWindows is not [{ Exe: "Sample.exe", Width: 640, Height: 360, Foreground: true }])
    throw new InvalidDataException("sky foreground metadata");
{
    var monitor = new BackgroundPictureMonitor();
    var token = Guid.NewGuid();
    if (monitor.Advance(1000)) throw new InvalidDataException("observation must be opt-in");
    byte[] buffer = new byte[PreviewStallDetector.Side * PreviewStallDetector.Side];
    Array.Fill(buffer, (byte)90);
    for (int i = 0; i <= 12; ++i)
    {
        long now = 1000 + 5000 * i;
        monitor.Apply(token, now, now);
        if (!monitor.Advance(now) || monitor.Ticket == 0) throw new InvalidDataException("missing request");
        monitor.Accept(monitor.Ticket, now + 1, now + 10, 1280, 720, buffer);
        if (monitor.Quiet != (i == 12) || monitor.Sampled != now + 1) throw new InvalidDataException("observation threshold");
    }
    monitor.Apply(token, 66000, 66000);
    monitor.Advance(66000);
    Array.Fill(buffer, (byte)180);
    monitor.Accept(monitor.Ticket, 66001, 66010, 1280, 720, buffer);
    if (monitor.Quiet) throw new InvalidDataException("mutable baseline");
    monitor.Apply(token, 71000, 71000);
    monitor.Advance(71000);
    monitor.Accept(monitor.Ticket, 71001, 71010, 1280, 720, new byte[buffer.Length]);
    if (monitor.Sampled != 0) throw new InvalidDataException("black frame");
    monitor.Apply(token, 76000, 76000);
    monitor.Advance(76000);
    long staleTicket = monitor.Ticket;
    monitor.Reset();
    monitor.Advance(76200);
    monitor.Accept(staleTicket, 76201, 76250, 1280, 720, buffer);
    if (monitor.Sampled != 0 || monitor.Ticket == staleTicket) throw new InvalidDataException("previous viewer");
    monitor.Advance(79200);
    if (monitor.Ticket != 0 || monitor.Quiet || monitor.Advance(82000)) throw new InvalidDataException("request or lease timeout");
    var newer = Guid.NewGuid();
    monitor.Apply(newer, 83000, 83000);
    monitor.Stop(token);
    if (!monitor.Advance(83000)) throw new InvalidDataException("stale stop");
    monitor.Stop(newer);
    if (monitor.Advance(83001)) throw new InvalidDataException("explicit stop");
    Console.WriteLine("PASS background AVC444 sample demand, duration, black, viewer reset, stale result, expiry and stop");
}
{
    var status = new StatusFrame { Id = "command", SourceGeneration = "session", Phase = "running", AgentUser = "fixture",
        Machine = "local", CurrentTask = "same name", Progress = 2, Total = 3 };
    bool Match() => PictureTaskStatus.Matches(status, "command", "session", 3, 2, "same name", "FIXTURE", "LOCAL");
    if (!Match()) throw new InvalidDataException("missing picture task");
    foreach (var mutate in new Action<StatusFrame>[] { s => s.SourceGeneration = "old", s => s.Id = "other",
        s => s.Total = 4, s => s.Progress = 1, s => s.CurrentTask = "other", s => s.AgentUser = "other",
        s => s.Machine = "other", s => s.Phase = "paused", s => s.TerminalOutcome = "failed",
        s => s.Events.Add(new() { Index = 2, Kind = "task_done" }) })
    {
        var candidate = new StatusFrame { Id = status.Id, SourceGeneration = status.SourceGeneration, Phase = status.Phase,
            AgentUser = status.AgentUser, Machine = status.Machine, CurrentTask = status.CurrentTask, Progress = 2, Total = 3 };
        mutate(candidate);
        if (PictureTaskStatus.Matches(candidate, "command", "session", 3, 2, "same name", "fixture", "local"))
            throw new InvalidDataException("stale picture task");
    }
    var watch = new BackgroundPictureMonitor();
    var channel = Guid.NewGuid();
    var firstTask = Guid.NewGuid();
    var guard = new WorkspaceStall("command", 2, 3, 80, channel);
    var attempt = new string('a', 32);
    McpReplyFrame Frame(string id, string key) => new() { Ok = true, Data = System.Text.Json.JsonSerializer.Serialize(new {
        id, index = 2, total = 3, state = "ready", requestId = "", attemptId = key, ticket = new string('b', 32) }) };
    if (guard.Bind(Frame("other", attempt), 174000) != null || guard.Bind(Frame("command", ""), 174000) != null)
        throw new InvalidDataException("wrong stall target");
    var binding = guard.Bind(Frame("command", attempt), 174000)!;
    var secondTask = binding.Token;
    var pixels = Enumerable.Repeat((byte)65, 4096).ToArray();
    for (int n = 0; n <= 31; n++)
    {
        long now = 100000 + n * 5000;
        var task = n < 2 ? Guid.Empty : n < 15 ? firstTask : secondTask;
        watch.Apply(channel, now, now, task, n < 15 ? 60 : 80);
        watch.Advance(now);
        watch.Accept(watch.Ticket, now + 1, now + 2, 800, 600, pixels);
        if (watch.Quiet != (n >= 12) || watch.TaskQuiet != (n is 14 or 31)) throw new InvalidDataException($"task isolation {n}");
    }
    var evidence = watch.Evidence ?? throw new InvalidDataException("missing detector evidence");
    long clock = 255010;
    int deliveries = 0;
    bool live = true;
    Task<string> Deliver(TaskStallFailFrame message, Func<bool> valid)
    {
        if (!valid() || message.Id != "command" || message.Index != 2 || message.AttemptId != attempt ||
            message.Ticket != new string('b', 32) || message.ObservedMs != 80000 || message.StableTiles < 12)
            throw new InvalidDataException("stall payload");
        Interlocked.Increment(ref deliveries);
        return Task.FromResult("unknown");
    }
    Task<string> Verify(WorkspaceStallEvidence sample, Func<Task<McpReplyFrame>> confirm) =>
        guard.ConfirmAsync(binding, sample, () => clock, () => live, confirm, Deliver);
    foreach (var invalid in new[] { evidence with { Observation = Guid.NewGuid() }, evidence with { Task = firstTask },
        evidence with { Duration = 79999 }, evidence with { Stable = 11 }, evidence with { Source = clock + 1 },
        evidence with { Duration = 90000 } })
        if (await Verify(invalid, () => throw new InvalidDataException("invalid sample")) != "not_sent") throw new InvalidDataException();
    if (await Verify(evidence, () => Task.FromResult(Frame("command", new string('c', 32)))) != "invalid_attempt" ||
        await Verify(evidence, () => { live = false; return Task.FromResult(Frame("command", attempt)); }) != "not_sent")
        throw new InvalidDataException("replaced attempt or revoked observation");
    live = true;
    if (await Verify(evidence, () => { clock += 3500; return Task.FromResult(Frame("command", attempt)); }) != "not_sent")
        throw new InvalidDataException("late ticket");
    clock = 255010;
    var pending = new TaskCompletionSource<McpReplyFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
    var one = Verify(evidence, () => pending.Task);
    if (await Verify(evidence, () => throw new InvalidDataException("parallel confirmation")) != "not_sent") throw new InvalidDataException();
    pending.SetResult(Frame("command", attempt));
    if (await one != "unknown" || await Verify(evidence, () => throw new InvalidDataException("duplicate")) != "not_sent" || deliveries != 1)
        throw new InvalidDataException("duplicate delivery");
    Console.WriteLine("PASS stall detector evidence, identity, revocation, delay, concurrent confirmation and single uncertain delivery");
    watch.Apply(channel, 256000, 256000);
    if (watch.TaskQuiet || !watch.Quiet || watch.TaskToken != Guid.Empty) throw new InvalidDataException("completed task still observed");
    Console.WriteLine("PASS independent connection and task timers, adjacent tasks and completion");
}
var picture = new WorkspacePictureProgress();
for (int n = 0; n <= 12; n++)
{
    var now = 1000 + n * 5000;
    var sequence = (ulong)(4 + n * 4);
    picture.Observe(now, sequence, sequence, now, 60000, 12);
    if (picture.Quiet != (n == 12)) throw new InvalidDataException("picture independent duration");
    picture.Observe(now + 1000, sequence, sequence, now, 60000, 12);
}
if (!picture.Quiet || picture.Current(69001)) throw new InvalidDataException("picture expiry");
picture.Observe(66000, 56, 56, 66000, 65000, 11);
if (picture.Quiet) throw new InvalidDataException("picture changed");
for (int n = 1; n <= 14; n++) picture.Observe(66000 + n * 5000, 56, 56, 66000 + n * 5000, 60000, 16);
if (picture.Quiet) throw new InvalidDataException("frozen sequence counted as fresh frames");
picture.Observe(140000, 60, 61, 140000, 60000, 16);
if (picture.Current(140000)) throw new InvalidDataException("future sequence");
Console.WriteLine("PASS picture continuity, stale and frozen publication, changed tiles and future sequence");
var hostProgress = new WorkspaceProgress(15000);
var frameProgress = new WorkspaceProgress(20000);
for (int second = 0; second <= 25; second++)
{
    bool? change = hostProgress.Observe(second * 1000, 1);
    if (change != (second == 15 ? true : (bool?)null) || frameProgress.Observe(second * 1000, (ulong)second) != null)
        throw new InvalidDataException("independent progress signals");
}
if (hostProgress.Observe(26000, 2) != false || hostProgress.Observe(60000, 2) != null || hostProgress.Quiet ||
    frameProgress.Observe(27000, null) != null || frameProgress.Observe(97000, 25) != null || frameProgress.Quiet)
    throw new InvalidDataException("resume and detach reset");
var fixtureTask = AgentTaskInspection.WorkspacePrefix + Guid.NewGuid().ToString("N");
var xmlFixture = AgentTaskInspection.LogonXml("test&user", @"C:\A & B\Agent.exe",
    "--agent --connect:127.0.0.1:14001 --workspace-agent", @"C:\A & B", fixtureTask, "0123456789abcdef");
if (AgentTaskInspection.IsLocalRootAgentTask(fixtureTask) || !xmlFixture.Contains("test&amp;user") ||
    !xmlFixture.Contains("[owner:0123456789abcdef]") || !xmlFixture.Contains("HighestAvailable") ||
    !AgentTaskInspection.ReadLogonTask(xmlFixture, 14001, "127.0.0.1").Enabled ||
    AgentTaskInspection.ReadLogonTask(xmlFixture, 14002, "127.0.0.1").Enabled) throw new InvalidDataException("workspace task");
var root = Directory.CreateTempSubdirectory("yomori-recovery-").FullName;
var project = new LaunchProject { Id = "fixture", Entries = ["Worker.exe"] };
var library = new LaunchPresetLibrary { Projects = [project] };
var package = new ScriptPackageService.Package("2.0", "fixture.zip", "https://example.invalid/fixture.zip");
var folder = Directory.CreateDirectory(ScriptSetup.Folder(root, project)).FullName;
var installed = Path.Combine(folder, "Worker.exe");
var marker = Path.Combine(folder, ScriptInstalledVersion.Marker);
var user = Path.Combine(folder, "settings.json");
File.WriteAllText(installed, "old entry");
File.WriteAllText(marker, "original marker");
File.WriteAllText(user, "user settings");
var fixture = Path.Combine(root, "fixture.zip");
using (var archive = ZipFile.Open(fixture, ZipArchiveMode.Create))
{
    archive.CreateEntryFromFile(Path.Combine(temp, "worker", "HostWorker.exe"), "Worker.exe");
    using var output = new StreamWriter(archive.CreateEntry("added/file.txt").Open());
    output.Write("new file");
}
var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixture)));
void Check(bool ok, string stage)
{
    if (!ok) throw new InvalidOperationException(stage);
}
string AgentFixture(string slot)
{
    var dir = Directory.CreateDirectory(Path.Combine(root, slot)).FullName;
    var gui = Directory.CreateDirectory(Path.Combine(dir, "gui")).FullName;
    foreach (var file in new[] { "GuiReplay.ps1", "GuiLocatorMath.cs", "GuiTemplateMatch.cs" })
        File.WriteAllText(Path.Combine(gui, file), "fixture");
    var exe = Path.Combine(dir, "Yomori.Agent.exe");
    File.WriteAllText(exe, "payload");
    return exe;
}
var shippedAgent = AgentFixture("agent-rust");
var deployedAgent = AgentFixture("agent");
var alternateAgent = AgentFixture("agent_b");
Check(AgentPayloadIdentity.CompleteRustBundle(shippedAgent) && AgentPayloadIdentity.CompleteRustBundle(deployedAgent) &&
    AgentPayloadIdentity.Matches(shippedAgent, deployedAgent), "matching Rust agent");
File.WriteAllText(deployedAgent, "changed");
Check(!AgentPayloadIdentity.Matches(shippedAgent, deployedAgent), "same-size differing Rust agent");
var replay = Path.Combine(root, "agent_b", "gui", "GuiReplay.ps1");
File.WriteAllText(replay, "altered");
Check(!AgentPayloadIdentity.Matches(shippedAgent, alternateAgent), "changed replay");
File.Delete(replay);
Check(!AgentPayloadIdentity.CompleteRustBundle(alternateAgent), "missing replay");
File.WriteAllText(Path.ChangeExtension(shippedAgent, ".dll"), "unexpected");
Check(!AgentPayloadIdentity.CompleteRustBundle(shippedAgent), "mixed payload");
Console.WriteLine("PASS Rust agent and replay identity, same-size mismatch, missing and mixed bundles");
async Task<string> Stage(string mode)
{
    using var cancel = new CancellationTokenSource();
    return await ScriptPackageInstall.StageAsync(library, project, root, package, installed,
        mode == "mismatch" ? new string('0', 64) : digest, file =>
        {
            if (mode == "interrupted") { File.WriteAllText(file, "partial"); return Task.FromResult(false); }
            File.Copy(fixture, file);
            return Task.FromResult(true);
        }, () =>
        {
            if (mode == "cancel") cancel.Cancel();
            return Task.FromResult(mode != "stale");
        }, cancel.Token);
}
void VerifyOriginal(string stage)
{
    Check(File.ReadAllText(installed) == "old entry" && File.ReadAllText(marker) == "original marker" &&
        File.ReadAllText(user) == "user settings" && !Directory.Exists(Path.Combine(folder, "added")) &&
        !Directory.EnumerateDirectories(root, ".staging-*").Any(), stage);
    Console.WriteLine("PASS package recovery " + stage);
}
foreach (var (mode, expected) in new[] { ("interrupted", "download_failed"), ("mismatch", "hash_mismatch"), ("stale", "stale") })
{
    Check(await Stage(mode) == expected, mode);
    VerifyOriginal(mode);
}
try { await Stage("cancel"); throw new InvalidOperationException("cancel ignored"); }
catch (OperationCanceledException) { VerifyOriginal("cancel before publish"); }
// Version marker is replaced last, after the new directory, file and entry have been published.
using (File.Open(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
{
    try { await Stage("locked"); throw new InvalidOperationException("locked marker ignored"); }
    catch (IOException error) when ((error.HResult & 65535) == 32) { }
}
VerifyOriginal("locked final marker");
Check(await Stage("retry") == "updated" && ScriptPackageService.IsWindowsExecutable(installed) &&
    File.ReadAllLines(marker).SequenceEqual(new[] { project.Id, package.Version }) &&
    File.ReadAllText(user) == "user settings" && File.ReadAllText(Path.Combine(folder, "added", "file.txt")) == "new file" &&
    !Directory.EnumerateDirectories(root, ".staging-*").Any(), "retry");
Console.WriteLine("PASS package recovery retry");
// Only a loopback peer, no requests to an external service. Exercise the production streaming downloader.
var destination = Path.Combine(root, "download.bin");
File.WriteAllText(destination, "previous");
var content = Encoding.ASCII.GetBytes("fixture payload");
foreach (var mode in new[] { "truncated", "hash", "cancel", "locked", "success" })
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var transfer = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var response = Task.Run(async () =>
    {
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        using var stream = peer.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
        while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
        var length = mode is "truncated" or "cancel" ? content.Length + 10 : content.Length;
        var crlf = string.Concat((char)13, (char)10);
        var header = $"HTTP/1.1 200 OK{crlf}Content-Length: {length}{crlf}Connection: close{crlf}{crlf}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), deadline.Token);
        await stream.WriteAsync(content, deadline.Token);
        if (mode == "cancel")
        {
            while (!Directory.EnumerateFiles(root, "download.bin.*.part").Any()) await Task.Delay(10, deadline.Token);
            transfer.Cancel();
        }
    });
    using var locked = mode == "locked" ? File.Open(destination, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
    var expected = mode == "hash" ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(content));
    var outcome = await UpdateService.DownloadAsync($"http://127.0.0.1:{port}/fixture", destination, new("none", ""),
        cancellationToken: transfer.Token, expectedSha256: expected, correlation: Guid.NewGuid().ToString("N"),
        readIdleTimeout: TimeSpan.FromSeconds(5), mirrorDelivery: false);
    await response;
    Check(outcome.Ok == (mode == "success") && File.ReadAllText(destination) == (outcome.Ok ? "fixture payload" : "previous") &&
        !Directory.EnumerateFiles(root, "*.part").Any(), mode);
    Console.WriteLine("PASS application download " + mode);
}
return 0;
