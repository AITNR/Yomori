using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Skydive;

namespace Yomori
{
    internal sealed class DelegationFixture : ISkyDelegationHost
    {
        private readonly AppConfig _config;
        private CodexTarget _target = new("fixture");
        internal void ReplaceTarget() { _target.Current = false; _target = new("fixture"); }
        private string _prompt = "";
        internal SkyDelegation Delegation { get; }
        internal DelegationFixture(AppConfig config)
        {
            _config = config;
            Delegation = new(this, () => Environment.TickCount64);
        }
        public SkydiveConfig Settings => _config.Skydive;
        public IEnumerable<string> Channels => _config.Rdp.Channels.Select(c => c.Id);
        public CodexTarget? Resolve(string channel) => channel == _target.Channel ? _target : null;
        public Task<List<CodexWindow>> ListAsync(CodexTarget target, CancellationToken token) =>
            WindowGpuCapture.ListAsync(target, token);
        internal bool OtherWork { get; set; }
        public bool Occupied => OtherWork || Started;
        public bool Exiting => false;
        public bool Editing => _prompt.Length != 0;
        public bool Stopping => false;
        public bool Started => Control != null;
        public SkyRunControl? Control { get; private set; }
        public void Retain() { }
        public void Post(Action action) => action();
        public void ConfirmLocally(string text) => _prompt = text;
        public void Cancel(string reason)
        {
            Control?.Disconnect();
            Control = null;
            Delegation.Finish(Delegation.StopState, false);
            _prompt = "";
        }
        internal bool Pending => Delegation.Active != null && Control == null && _prompt.Length != 0;
        internal long LastContact => Delegation.Active?.LastContact ?? -1;
        internal bool Released => Delegation.Active == null && Control == null && _prompt.Length == 0;
        internal SkyRunControl ConfirmLocally(CancellationTokenSource segment)
        {
            if (!Pending || !Delegation.Current) throw new InvalidOperationException("missing pending operation");
            var active = Delegation.Active!;
            var control = Control = new SkyRunControl(null) { InstructionStatus = active.Instruction };
            control.Changed = () => active.Update(control.Paused ? "paused" : "running");
            control.Attach(segment);
            control.Ready();
            return control;
        }
        internal void PauseLocally() { Delegation.PausedLocally = true; Control!.Pause(); }
    }
}

namespace Yomori.Services
{
    // Connection facts only. Production SkyTargetSelection decides identity and eligibility.
    internal sealed record CodexTarget(string Channel, string Name = "", string Host = "", string User = "",
        RdpEmbeddedClient? Client = null, int NativeSession = 0, DirectGpuBridge? Bridge = null,
        AgentSessionServer? Server = null, string Generation = "", int Epoch = 0, int WindowsSession = 0)
    {
        internal bool Current { get; set; } = true;
    }
    internal sealed class DirectGpuBridge { internal bool WindowSessionActive { get; set; } = true; }
    internal sealed class RdpEmbeddedClient
    {
        internal RdpClientState State { get; set; } = RdpClientState.Connected;
        internal int Session => 11;
        internal DirectGpuBridge DirectBridge { get; } = new();
    }
    internal sealed class AgentSessionServer
    {
        internal string? CurrentGeneration { get; set; } = "first";
        internal int? CurrentWindowsSession(string? generation) => generation == CurrentGeneration ? 7 : null;
        internal int? CaptureEpoch(string generation) => generation == CurrentGeneration ? 3 : null;
        internal bool MatchesWindowSession(uint id) => id == 7;
    }
    internal sealed class SelectionFacts : ISkyTargetFacts
    {
        internal readonly RdpChannel Primary = new() { Id = "one", Host = "localhost", User = "alpha" };
        internal readonly RdpEmbeddedClient Surface = new();
        internal readonly AgentSessionServer Agent = new();
        internal RdpChannel? Alias;
        public bool Available => true;
        public int ControllerSession { get; set; } = 1;
        public IReadOnlyList<RdpChannel> Channels => Alias is { } other ? [Primary, other] : [Primary];
        public bool Occupied(RdpChannel channel) => ReferenceEquals(channel, Alias);
        public bool RunningAlias(CodexObservationGuard.Target target) => false;
        public AgentSessionServer? Server(RdpChannel channel) => ReferenceEquals(channel, Primary) ? Agent : null;
        public RdpEmbeddedClient? Client(string id) => id == Primary.Id ? Surface : null;
        internal CodexTarget? Resolve() => SkyTargetSelection.Resolve(this, Primary.Id);
    }
    internal static class WindowGpuCapture
    {
        internal static Action? BeforeReply;
        internal static Task<List<CodexWindow>> ListAsync(CodexTarget target, CancellationToken ct)
        {
            BeforeReply?.Invoke(); // A late response can race listener shutdown even when a token was passed.
            return Task.FromResult(new List<CodexWindow> { new(target, "demo.exe", "ref", "Demo", Environment.TickCount64, SkyScope.Window, true) });
        }
    }

    public sealed partial class YomoriMcpServer
    {
        // Nine inert placeholders and the production input schema. No desktop gateway here.
        private static readonly object[] ToolDefinitions = Enumerable.Range(0, 9).Select(i => (object)new { name = "base" + i })
            .Append(new { name = "yomori_input", inputSchema = JsonSerializer.Deserialize<JsonElement>(McpInputBatch.Schema()) }).ToArray();
        private static object Tool(string name, string title, string description, string schema, bool readOnly, bool destructive, bool idempotent, bool openWorld) =>
            new { name, inputSchema = JsonSerializer.Deserialize<JsonElement>(schema) };

        private McpSkyPort _sky = null!;
        internal static async Task CheckSkyAgentAsync()
        {
            var server = new YomoriMcpServer();
            var config = server._vm.Config;
            config.Rdp.Channels = [new() { Id = "fixture", User = "private-account" }];
            var window = new DelegationFixture(config);
            server._sky = new(() => window.Delegation.Enabled, window.Delegation.ExecuteAsync);
            try { await server.ExerciseSkyAgentAsync(window); }
            finally
            {
                server._listenerCts.Cancel();
                server._listenerCts.Dispose();
                Directory.Delete(server.PackageRoot, true);
            }
        }

        private async Task ExerciseSkyAgentAsync(DelegationFixture window)
        {
            var facts = new SelectionFacts();
            Check(facts.Resolve() is { Generation: "first", WindowsSession: 7, Epoch: 3, NativeSession: 11 }, "Original session facts");
            facts.Alias = new RdpChannel { Id = "ONE", User = "other" };
            Check(facts.Resolve() == null, "Ambiguous channel id");
            facts.Alias = new RdpChannel { Id = "alias", Host = "localhost", User = @"host\ALPHA" };
            Check(facts.Resolve() == null, "Occupied local account alias");
            facts.Alias = null;
            facts.ControllerSession = 7;
            Check(facts.Resolve() == null, "Cannot select the controller");
            facts.ControllerSession = 1;
            facts.Primary.AllInputLocked = true;
            Check(facts.Resolve() == null, "All input lock");
            facts.Primary.AllInputLocked = false;
            facts.Surface.DirectBridge.WindowSessionActive = false;
            Check(facts.Resolve() == null, "Window session retired");
            facts.Surface.DirectBridge.WindowSessionActive = true;
            facts.Agent.CurrentGeneration = null;
            Check(facts.Resolve() == null, "Agent retired");
            var original = new CodexTarget("choice");
            var front = new CodexWindow(original, "demo.exe", "ref", "Demo", Environment.TickCount64, Foreground: true);
            var probe = front with { Exe = "WindowInputProbe.exe" };
            var rows = SkyWindowChoices.Candidates([front with { Foreground = false }, front, probe], true, true).ToArray();
            Check(rows.Length == 4 && rows[0].Scope == SkyScope.Window && rows[1].Scope == SkyScope.SessionDesktop &&
                !rows[1].Monitor && rows[2] == probe && !rows[3].Foreground, "Window scope and stable foreground ordering");
            Check(SkyWindowChoices.Restriction(rows[3], false) != null && SkyWindowChoices.Restriction(probe, true) != null &&
                SkyWindowChoices.Restriction(rows[0], true) == null, "Control and probe locks are independent");
            var gates = new SkydiveConfig { Enabled = true, ControlEnabled = true, ExternalEnabled = true };
            Check(SkyWindowChoices.MayStart(rows[0], gates, true, false) && !SkyWindowChoices.MayStart(probe, gates, true, false) &&
                !SkyWindowChoices.MayStart(CodexWindow.Desktop(original), gates, true, false) &&
                !SkyWindowChoices.MayStart(rows[0], gates, true, true) && SkyWindowChoices.MayStart(rows[0], gates, false, true),
                "External consent does not inherit the local desktop or concurrent work exception");
            Check(!SkyWindowChoices.MayStart(rows[0] with { ListedAt = Environment.TickCount64 - CodexWindow.ReferenceLifetimeMs },
                gates, true, false), "Expired reference rejected");
            original.Current = false;
            Check(!SkyWindowChoices.MayStart(rows[0], gates, false, false), "Retired target rejected");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            using var listener = new HttpListener();
            string endpoint = $"http://127.0.0.1:{port}/{Guid.NewGuid():N}/";
            listener.Prefixes.Add(endpoint);
            listener.Start();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            string caller = Guid.NewGuid().ToString("N"), other = Guid.NewGuid().ToString("N");
            string credential = Guid.NewGuid().ToString("N");
            _access = new LocalMcpAccess(credential);
            using var obsolete = new CancellationTokenSource();
            var current = _listenerCts.Token;
            const string sentinel = "private-task";
            var ledger = new InputRequests(); int dispatches = 0;
            async Task<JsonElement> Send(object? args = null, string? owner = null, bool token = true, bool query = false,
                CancellationToken? accepted = null, bool omitClient = false, bool direct = false)
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, endpoint + (query ? "?token=forbidden" : ""));
                if (token) message.Headers.Authorization = new("Bearer", credential);
                if (!omitClient) message.Headers.Add("X-Yomori-Skydive-Client", owner ?? caller);
                message.Content = JsonContent.Create(args ?? new { });
                var pending = listener.GetContextAsync();
                var response = client.SendAsync(message, ct);
                var context = await pending.WaitAsync(ct);
                using (context.Response)
                {
                    var request = context.Request;
                    Check(LocalMcpAccess.Accept(request.LocalEndPoint, request.RemoteEndPoint, port,
                        request.Headers["Host"], request.Headers["Origin"]), "loopback rejected");
                    using var doc = await JsonDocument.ParseAsync(request.InputStream, cancellationToken: ct);
                    object result;
                    if (direct)
                    {
                        var batch = McpInputBatch.Parse(doc.RootElement);
                        result = batch == null ? Err(McpInputBatch.Migration) : await ledger.OnceAsync(batch, owner ?? caller,
                            accepted ?? current, "fixture", 1, () => Task.FromResult(Ok(new { dispatch = Interlocked.Increment(ref dispatches) })), Err);
                    }
                    else result = args == null
                        ? new { tools = await DiscoverSkyToolsAsync(request, accepted ?? current) }
                        : await SkyAgentAsync(doc.RootElement, request, accepted ?? current);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(result);
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes, ct);
                }
                using var reply = await response;
                var raw = await reply.Content.ReadAsStringAsync(ct);
                Check(!raw.Contains(sentinel) && !raw.Contains(credential) && !raw.Contains("private-account"), "private data returned");
                var json = JsonSerializer.Deserialize<JsonElement>(raw);
                return json.TryGetProperty("structuredContent", out var data) ? data : json;
            }
            static bool Denied(JsonElement r) => r.TryGetProperty("isError", out var v) && v.GetBoolean();
            static string Phase(JsonElement r) => r.GetProperty("phase").GetString()!;
            static int Count(JsonElement r) => r.GetProperty("tools").GetArrayLength();
            var schema = (await Send()).GetProperty("tools").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "yomori_input").GetProperty("inputSchema");
            Check(schema.GetProperty("required").GetArrayLength() == 4 && !schema.GetProperty("properties").TryGetProperty("action", out _), "duplicate input API");
            var directId = Guid.NewGuid().ToString("N");
            var single = new { channel_id = "fixture", target = new { scope = "desktop" }, request_id = directId,
                commands = new[] { new { type = "click", x = 2, y = 4 } } };
            Check(Denied(await Send(new { channel = "fixture", action = "click", x = 2, y = 4 }, direct: true)) && dispatches == 0, "legacy request dispatched");
            Check((await Send(single, direct: true)).GetProperty("dispatch").GetInt32() == 1, "single array");
            Check((await Send(single, direct: true)).GetProperty("dispatch").GetInt32() == 1 && Denied(await Send(single, other, direct: true)), "duplicate owner");
            var group = new { channel_id = "fixture", target = new { scope = "window", window_ref = new string('a',32) },
                request_id = Guid.NewGuid().ToString("N"), commands = new object[] { new { type = "hold", keys = new[] { "w", "d" } },
                    new { type = "wait", ms = 500 }, new { type = "release" } } };
            Check((await Send(group, direct: true)).GetProperty("dispatch").GetInt32() == 2 && dispatches == 2, "ordered command array");
            Check(Denied(await Send(single, accepted: obsolete.Token, direct: true)), "request crossed listener");
            Console.WriteLine("PASS unified input HTTP loopback: one schema, single and grouped arrays, no legacy or duplicate dispatch");
            var status = new { action = "status" };
            Check(Count(await Send()) == 10 && Denied(await Send(status)), "initial opt-in");
            _vm.Config.Skydive.ControlEnabled = _vm.Config.Skydive.ExternalEnabled = _vm.Config.Skydive.VoiceEnabled = true;
            Check(Count(await Send()) == 10 && Denied(await Send(status)), "Old permissions bypassed disabled feature");
            _vm.Config.Skydive.Enabled = true;
            _access = new LocalMcpAccess(null);
            _vm.Config.Skydive.ExternalEnabled = false;
            Check(Count(await Send(token: false)) == 10 && Denied(await Send(status, token: false)), "loopback ignored external opt-in");
            _vm.Config.Skydive.ExternalEnabled = true;
            Check(Count(await Send(token: false, omitClient: true)) == 11 &&
                (await Send(status, token: false)).GetProperty("available").GetBoolean(), "loopback discovery or status failed");
            Check(Denied(await Send(status, token: false, omitClient: true)) &&
                Count(await Send(token: false, query: true)) == 10 && Denied(await Send(status, token: false, query: true)),
                "loopback accepted missing client or query");
            _access = new LocalMcpAccess(credential);
            Check(Count(await Send(token: false)) == 10 && Count(await Send(query: true)) == 10 && Count(await Send()) == 11, "discovery");
            Check(Denied(await Send(status, omitClient: true)) && Denied(await Send(status, token: false)) && Denied(await Send(status, query: true)), "header required");
            Check(Count(await Send(accepted: obsolete.Token)) == 10 && Denied(await Send(status, accepted: obsolete.Token)), "wrong listener");
            obsolete.Cancel();
            Check(Denied(await Send(status, accepted: obsolete.Token)), "retired listener");
            Check(!(await Send(status)).GetProperty("voice").GetBoolean(), "voice leaked");
            Check((await Send(status)).GetProperty("fps").GetInt32() == 8, "wrong active video target");
            async Task<string> Target() => (await Send(new { action = "targets" })).GetProperty("targets")[0].GetProperty("target").GetString()!;
            object Start(string target, string scope = "window") => new { action = "start", target, scope, strategy = "auto",
                request = Guid.NewGuid().ToString("N"), channel = "fixture", text = sentinel };
            window.OtherWork = true;
            Check((await Send(status)).GetProperty("busy").GetBoolean(), "external inherited local parallelism");
            window.OtherWork = false;
            Check(Denied(await Send(new { channel_id = "fixture", target = new { scope = "desktop" },
                request_id = Guid.NewGuid().ToString("N"), commands = new[] { new { type = "press", keys = new[] { "w" }, ms = 25000 } } }, direct: true))
                && dispatches == 2, "MCP inherited local duration");
            Console.WriteLine("PASS Skydive local isolation: external busy and MCP duration");
            var replaced = await Target();
            window.ReplaceTarget();
            Check(Denied(await Send(Start(replaced))) && window.Released, "retired GPU target accepted");
            var stale = await Target();
            var disabled = _vm.Config.Skydive.Copy();
            disabled.Enabled = false;
            _vm.Config.Skydive = disabled;
            Check(Count(await Send()) == 10 && Denied(await Send(Start(stale))), "disabled ticket accepted");
            _vm.Config.Skydive = disabled.Copy();
            _vm.Config.Skydive.Enabled = true;
            Check(Denied(await Send(Start(stale))), "ticket survived disable/re-enable");
            Console.WriteLine("PASS Skydive access isolation: discovery, calls and retired tickets");
            var ticket = await Target();
            var start = Start(ticket);
            Check(Denied(await Send(start, other)) && Denied(await Send(Start(ticket, "desktop"))), "ticket caller or scope changed");
            var first = await Send(start);
            string operation = first.GetProperty("operation").GetString()!;
            object Op(string action) => new { action, operation };
            Check(window.Pending && Phase(first) == "pending_local_preview" && (await Send(start)).GetProperty("operation").GetString() == operation, "pending replay");
            long contact = window.LastContact;
            Check(Denied(await Send(Op("stop"), other)) && Denied(await Send(Op("resume"))) && window.LastContact == contact, "rejected call refreshed lifetime");
            using var segment = new CancellationTokenSource();
            var control = window.ConfirmLocally(segment);
            control.Hint("private-live-note");
            Check(control.LiveHint?.Contains("private-live-note") == true && !(await Send(Op("progress"))).GetRawText().Contains("private-live-note"),
                "AI note leaked through agent progress");
            var correction = new { action = "instruct", operation, request = Guid.NewGuid().ToString("N"), text = sentinel };
            Check(!control.VoiceAllowed && (await Send(correction)).GetProperty("instruction").GetString() == "queued" && Denied(await Send(correction)), "correction replay");
            Check(Phase(await Send(Op("pause"))) == "paused" && segment.IsCancellationRequested && control.TakeInstruction() == null, "pause cleanup");
            var resume = control.WaitForResumeAsync(ct);
            Check(control.LiveHint == null, "pause retained a private note");
            await Send(Op("resume"));
            await resume.WaitAsync(ct);
            using var next = new CancellationTokenSource();
            control.Attach(next); control.Ready();
            Check(Denied(await Send(correction)), "correction replay after resume");
            window.PauseLocally();
            var local = control.WaitForResumeAsync(ct);
            Check(Denied(await Send(Op("resume"))) && !local.IsCompleted, "local pause overridden");
            control.Resume(); await local.WaitAsync(ct);
            var ended = await Send(Op("handoff"));
            Check(Phase(ended) == "handed_off" && window.Released && Phase(await Send(Op("result"))) == "handed_off", "handoff");
            Check(Denied(await Send(Op("progress"), other)) && Denied(await Send(Start(ticket))), "stale owner or ticket");
            Check(Phase(await Send(Start(await Target()))) == "pending_local_preview", "new request");
            _listenerCts.Cancel();
            Check(window.Released && Count(await Send()) == 10 && Denied(await Send(status)), "listener shutdown");
            using var nextListener = new CancellationTokenSource();
            try
            {
                var result = SkyAgentRequest.Parse(JsonSerializer.SerializeToElement(Op("result")), caller)!;
                Check(await window.Delegation.ExecuteAsync(result, nextListener.Token) == null, "history crossed listener generation");
                WindowGpuCapture.BeforeReply = nextListener.Cancel;
                var list = SkyAgentRequest.Parse(JsonSerializer.SerializeToElement(new { action = "targets" }), caller)!;
                Check(await window.Delegation.ExecuteAsync(list, nextListener.Token) == null, "late target survived shutdown");
            }
            finally { WindowGpuCapture.BeforeReply = null; }
        }
    }
}
