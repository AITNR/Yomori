using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Yomori.Backend.Windows;
using Yomori.Services;
using static Yomori.Backend.Windows.WorkspaceAgent;

int checks = 0;
void Require(bool ok, string check)
{
    if (!ok) throw new InvalidOperationException(check);
    checks++;
}
static long Ticks() => (long)((Int128)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
const string key = """[{"type":"key","keys":["ctrl","a"],"ms":40}]""";
const string click = """[{"type":"click","x":639,"y":359,"button":"left","ms":30,"count":2,"modifiers":[]}]""";
const string relative = """[{"type":"move_relative","dx":-240,"dy":21}]""";
const string hold = """[{"type":"hold","keys":["w"]}]""";
const string release = """[{"type":"hold","keys":["w"]},{"type":"release"}]""";
const string pair = """[{"type":"key","keys":["a"],"ms":15},{"type":"key","keys":["d"],"ms":15}]""";
foreach (var bad in new[] { "", "[", "{}", "[]", relative, click.Replace("639", "640"), click.Replace("359", "360"),
    click.Replace("count", "unsupported"), key.Replace("40", "6001"), """[{"type":"hold","keys":[]}]""",
    """[{"type":"move","x":1,"x":2}]""", """[{"type":"move","x":{"relative":0,"relative":2}}]""",
    """[{"type":"release","button":"left","keys":["a"]}]""", """[{"type":"move","x":1.4}]""",
    """[{"type":"move","x":null}]""", """[{"type":"scroll","dx":0,"dy":0}]""",
    """[{"type":"desktop","x":0}]""", "[" + string.Join(',', Enumerable.Repeat(key[1..^1], 61)) + "]" })
    Require(LiveWindowBatch.Read(bad, 640, 360, false) == null, "shape or budget");
foreach (var bad in new[] { click, key, relative.Replace("-240", "241"), relative.Replace("-240", "0").Replace("21", "0") })
    Require(LiveWindowBatch.Read(bad, 640, 360, true) == null, "relative isolation");
foreach (var good in new[] { key, click, hold, release, """[{"type":"text","text":"测试"}]""",
    """[{"type":"drag","button":"left","ms":50,"points":[{"x":1,"y":3},{"x":5,"y":6}]}]""",
    """[{"type":"drag","button":"left","ms":50,"points":[{},{"x":5,"y":6}]}]""",
    """[{"type":"move","x":{"relative":-12},"y":10}]""", """[{"type":"scroll","dx":0,"dy":120}]""",
    """[{"type":"button_hold","button":"right"}]""" })
    Require(LiveWindowBatch.Read(good, 640, 360, false) != null, "supported operation");
Require(LiveWindowBatch.Read(key, 63, 360, false) == null && LiveWindowBatch.Read(key, 640, 1281, false) == null, "grid");
Require(DescribeLiveBatch(new(click, 640, 360, false, 1, 1)) is { Costs: [2], Requested: 1, Pointer: true }, "describe click cost");
Require(DescribeLiveBatch(new(hold, 640, 360, false, 1, 1)) is { Costs: [1, 0], Requested: 1, Pointer: false }, "describe automatic release");
Require(DescribeLiveBatch(new(release, 640, 360, false, 1, 1)) is { Costs: [1, 0], Requested: 2, Pointer: false }, "describe explicit release");
Require(DescribeLiveBatch(new(relative, 640, 360, true, 1, 1)) is { Costs: [1], Requested: 1, Pointer: true }, "describe camera move");
Require(DescribeLiveBatch(new(relative, 640, 360, false, 1, 1)) == null, "describe mode mismatch");

var folder = Directory.CreateTempSubdirectory("yomori-window-control-");
var path = Path.Combine(folder.FullName, "session");
try
{
    FailureLog.Configure(folder.FullName, folder.FullName);
    var ephemeral = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    File.WriteAllText(path, ephemeral);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    using var server = new AgentSessionServer(0, "window-check", path, _ => { });
    server.Start();
    using var tcp = new TcpClient { ReceiveTimeout = 3000, SendTimeout = 3000, NoDelay = true };
    await tcp.ConnectAsync("127.0.0.1", server.ListeningPort, deadline.Token);
    var read = new AgentFrameReader(tcp.GetStream());
    var write = new AgentFrameWriter(tcp.GetStream());
    var challenge = (ChallengeFrame)read.ReadFrame()!;
    var nonce = RandomNumberGenerator.GetBytes(16);
    write.Write(new AuthFrame { Mac = Convert.ToBase64String(AgentKeyStore.ComputeMac(ephemeral, Convert.FromBase64String(challenge.Nonce), nonce)), AgentNonce = Convert.ToBase64String(nonce) });
    write.Write(new HelloFrame { AgentVersion = "3.2.38", Impl = "rust", User = "window-check", SessionId = 73, ConditionalQueueTerminal = true });
    Require(read.ReadFrame() is HelloOkFrame, "handshake");
    write.Write(new PingFrame { Type = AgentMessageTypes.Ping, T = 1 });
    Require(read.ReadFrame() is PingFrame { Type: AgentMessageTypes.Pong }, "ready");
    var agent = new WorkspaceAgent(server);
    string generation = server.CurrentGeneration!;
    bool approved = false;
    Task<LiveOutcome> Submit(string commands) => agent.ControlLiveAsync(generation, 57, View, Ref, commands, 640, 360,
        commands == relative, () => Volatile.Read(ref approved), deadline.Token);
    Require(await Submit(key) is { Delivery: "rejected", Released: true, Evidence: false }, "independent authorization");
    bool negotiated = false;
    foreach (string scenario in new[] { "old-video", "only-view", "retired-video", "malformed-video", "video-epoch", "expired-video", "lost-view",
        "legacy", "no-receipt", "wrong-size", "wrong-scene", "relative-mismatch", "wrong-ref",
        "key", "click", "relative", "hold", "release", "partial", "attempted", "zero", "bad-serial", "bad-cost", "held",
        "revoked", "pipe-closed", "wrong-window", "same-sequence", "late-frame", "queued-frame", "bad-clock", "future", "changed", "not-released", "close-lost",
        "envelope", "generation", "final-revoke", "unconfirmed-release", "stale-frame", "invalid-source", "video-as-source", "scene-bounds", "unknown-mode", "disconnected" })
    {
        agent.CloseVideo();
        using var videoStop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        approved = true;
        agent.Retired = false;
        DirectFrameSlot.Returned = 0;
        var commands = scenario switch
        {
            "click" or "wrong-scene" or "unknown-mode" => click, "relative" or "relative-mismatch" => relative,
            "partial" or "attempted" => pair, "hold" or "unconfirmed-release" => hold, "release" => release, _ => key
        };
        McpCallFrame Expect(string op)
        {
            var call = read.ReadFrame() as McpCallFrame;
            Require(call?.Op == op, scenario + " expected " + op + " received " + call?.Op);
            return call!;
        }
        void Reply(McpCallFrame call, string data, string? binding = null, long seq = 0, long captured = 0, int w = 0)
        {
            int h = w == 0 ? 0 : 1080;
            write.Write(new McpReplyFrame { Id = call.Id, Ok = true, Data = data, Error = scenario == "envelope" && call.Op == "input_batch_v1" ? "conflict" : "",
                WindowBinding = binding, Width = w, SourceWidth = w,
                Height = h, SourceHeight = h, FrameSeq = seq, CapturedAtMs = captured });
        }
        void Capability(string expected, bool supported = true)
        {
            var probe = Expect("window_input_capabilities");
            Require(probe.Text == expected, scenario + " capability");
            Reply(probe, supported ? expected : "window_input_v2");
        }
        void Close()
        {
            var close = Expect("sky_close_v1");
            Require(close.Key == Source, scenario + " source identity");
            if (scenario == "final-revoke") Volatile.Write(ref approved, false);
            Reply(close, scenario == "close-lost" ? "invalid" : "closed");
        }
        const string live = "sky-live-window-v1";
        bool viewing = true;
        int remaining = scenario == "only-view" ? 120000 : 300000;
        var opening = agent.Reserve(generation, () => Volatile.Read(ref viewing), remaining, videoStop);
        Capability(live, scenario != "old-video");
        if (scenario == "old-video") { Require(!await opening, "no fallback to ordinary video"); continue; }
        var video = Expect("gpu_video_info");
        var parts = video.Key.Split(':');
        Require(video.Text == Ref && video.Button == "observe" && video.ProcessExe == View.Program && video.Delta == remaining &&
            parts.Length == 3 && parts[0] == live && Guid.TryParseExact(parts[1], "N", out _) && parts[2] == "57", "private reservation");
        Reply(video, "57", Video, w: 1920);
        var proof = $"{live}:{Video}:{parts[1]}";
        void Inspect(bool changed = false)
        {
            var check = Expect("sky_live_window_check_v1");
            Require(check.Text == $"{live}:{Video}" && check.Key == "57" && check.ProcessExe == View.Program && check.Button == "" &&
                check.Width == 1920 && check.Height == 1080 && check.WindowInput == null, scenario + " original identity");
            Reply(check, changed ? "changed" : live, scenario == "malformed-video" ? Binding : null);
        }
        Inspect();
        if (scenario == "malformed-video") { Require(!await opening && videoStop.IsCancellationRequested, "invalid acknowledgement closes pipe"); continue; }
        Require(await opening, scenario + " reserved");
        var frameCheck = agent.CheckVideo(generation, videoStop.Token);
        if (scenario == "disconnected")
        {
            Expect("sky_live_window_check_v1");
            tcp.Dispose();
            try { await frameCheck; } catch (Exception) when (videoStop.IsCancellationRequested) { }
            Require(videoStop.IsCancellationRequested && (await Submit(key)).Delivery == "rejected", "disconnect retires origin");
            continue;
        }
        Inspect(scenario == "retired-video");
        try { await frameCheck; } catch (InvalidOperationException) when (scenario == "retired-video") { }
        if (scenario == "lost-view")
        {
            Volatile.Write(ref viewing, false);
            Require((await Submit(key)).Delivery == "rejected" && videoStop.IsCancellationRequested, "withdrawal stops original source");
            Volatile.Write(ref viewing, true);
            Require((await Submit(key)).Delivery == "rejected", "cannot revive retired pipe");
            continue;
        }
        if (scenario is "only-view" or "retired-video" or "video-epoch" or "expired-video")
        {
            if (scenario == "only-view") approved = false;
            if (scenario == "video-epoch") server.RevokeCaptures();
            if (scenario == "expired-video") videoStop.Cancel();
            if (scenario == "retired-video") Require(videoStop.IsCancellationRequested, "original source retired");
            Require((await Submit(key)).Delivery == "rejected", scenario + " no control");
            continue;
        }
        Require((await agent.ControlLiveAsync(generation, 57, View, Video, key, 640, 360, false, () => true, deadline.Token)).Delivery == "rejected",
            scenario + " video binding is not a selector");
        var result = Submit(commands);
        Inspect();
        Capability("sky-bound-window-v1", scenario != "legacy");
        if (scenario != "legacy") Capability("sky-receipt-v2", scenario != "no-receipt");
        if (scenario is "legacy" or "no-receipt")
        {
            Require(await result is { Delivery: "rejected", Completed: 0, Released: true }, scenario);
            continue;
        }
        var info = Expect("gpu_v2_info");
        Require(info.Button == "sky-bound-window-v1" && info.Text == proof && info.Key == "57" && info.ProcessExe == View.Program &&
            info.Width == 1920 && info.Height == 1080, scenario + " independent control probe");
        Reply(info, "57", scenario == "invalid-source" ? null : scenario == "video-as-source" ? Video : Source, w: scenario == "wrong-size" ? 1919 : 1920);
        if (scenario is "invalid-source" or "video-as-source") { Require(await result is { Delivery: "rejected", Released: false }, scenario); continue; }
        if (scenario == "wrong-size") { Close(); Require((await result).Delivery == "rejected", scenario); continue; }
        long floor = 0;
        string? slot = null;
        void Frame(bool after)
        {
            var frame = Expect("gpu_v2_png");
            slot ??= frame.Text;
            Require(frame.Text == slot && frame.Key == Source && frame.X == (after ? 2 : 1) && frame.Button == "sky-frame-v1" &&
                frame.Width == 1920 && frame.Height == 1080 && frame.ProcessExe == View.Program, scenario + " source");
            long ticks = after && scenario == "queued-frame" ? floor : Ticks();
            long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (scenario == "stale-frame") time -= 7000;
            string stamp = ticks.ToString(CultureInfo.InvariantCulture);
            Reply(frame, stamp, seq: ticks, captured: time, w: 1920);
            if (after && scenario == "queued-frame" || scenario == "stale-frame") return;
            var confirm = Expect("gpu_v2_confirm");
            Require(confirm.Text == slot && confirm.Key == stamp, scenario + " confirm");
            Reply(confirm, after && scenario == "late-frame" ? "1" : stamp, after && scenario == "wrong-window" ? Ref : Binding,
                after && scenario != "same-sequence" ? 11 : 10, time, 1920);
            if (after && scenario is not ("late-frame" or "wrong-window" or "same-sequence")) Inspect(scenario == "changed");
        }
        Frame(false);
        if (scenario == "stale-frame") { Close(); Require((await result).Delivery == "rejected", scenario); continue; }
        if (!negotiated) { Capability("window_input_v2"); negotiated = true; }
        var scene = Expect("window_input");
        Require(scene.WindowInput is { ControlSource: Source, Binding: Binding, FrameSeq: 10, Action: "sky_scene" }, scenario + " scene");
        string mode = scenario is "wrong-scene" or "relative" ? "relative" : scenario == "unknown-mode" ? "unknown" : "absolute";
        Reply(scene, JsonSerializer.Serialize(new { mode, cursor = (int[]?)null, client = new[] { 0, 0, scenario == "scene-bounds" ? 100 : 1920, 1080 } }));
        if (scenario is "wrong-scene" or "relative-mismatch" or "scene-bounds" or "unknown-mode") { Close(); Require((await result).Delivery == "rejected", scenario); continue; }
        Capability("unified_input_v1");
        var open = Expect("input_open_v1");
        Require(open.Button == "sky-r2" && open.Text == Source, scenario + " exclusive scope");
        Reply(open, "unified_input_v1");
        Inspect(scenario == "wrong-ref");
        bool evidence = scenario is "key" or "click" or "relative" or "hold" or "release" or "partial";
        bool post = evidence || scenario is "changed" or "same-sequence" or "late-frame" or "queued-frame" or "wrong-window" or "not-released" or "close-lost" or "final-revoke";
        if (scenario != "wrong-ref")
        {
            var batch = Expect("input_batch_v1");
            Require(batch.Key == open.Key && batch.Button == Binding && batch.Delta == 1 && batch.Width == 640 && batch.Height == 360 &&
                batch.EndX == 1920 && batch.EndY == 1080 && batch.X == (commands == relative ? 1 : 0) && batch.Text == (commands == hold ? release : commands), scenario + " dispatch");
            Require((await Submit(key)).Delivery == "rejected", scenario + " overlap");
            bool partial = commands == pair || scenario == "unconfirmed-release";
            string[] statuses = partial ? ["succeeded", "interrupted"] : commands == hold || commands == release ? ["succeeded", "succeeded"] : ["succeeded"];
            floor = scenario switch { "future" => long.MaxValue, "bad-clock" => 1L, _ => Ticks() };
            if (scenario == "revoked") Volatile.Write(ref approved, false);
            else if (scenario == "pipe-closed") agent.CloseVideo();
            else if (scenario == "generation") agent.Retired = true;
            else if (scenario == "zero") Reply(batch, "sky_zero_v1:1:2");
            else Reply(batch, JsonSerializer.Serialize(new { serial = scenario == "bad-serial" ? 2 : 1, statuses,
                dispatched = scenario is "click" or "bad-cost" ? 2 : 1, held = scenario == "held" ? 1 : 0,
                ticks = floor, first_us = 1, elapsed_us = 2, reason = partial ? 3 : 0, attempted = scenario == "attempted" }));
            if (post) Frame(true);
        }
        var end = Expect("input_end_v1");
        Require(end.Key == open.Key, scenario + " bound end");
        Reply(end, scenario == "not-released" ? "invalid" : "released");
        Close();
        var outcome = await result;
        string expected = scenario switch
        {
            "zero" or "wrong-ref" => "rejected", "partial" => "partial", _ when post => "delivered", _ => "unknown"
        };
        Require(outcome.Delivery == expected && outcome.Evidence == evidence && outcome.Released == (scenario is not ("not-released" or "close-lost")), scenario + " outcome");
        if (evidence) Require(outcome.ReleaseTicks == floor && outcome.FrameTicks > floor && outcome.Completed == (scenario == "release" ? 2 : 1) &&
            DirectFrameSlot.Returned == 2, scenario + " proof and row count");
    }
    Console.WriteLine($"PASS workspace window control, {checks} assertions");
}
finally { File.Delete(path); folder.Delete(recursive: true); }
