using Yomori.Contracts;
using Yomori.ViewModels;
using Decision = Yomori.ViewModels.GraphicsInviteReview.Decision;
using Outcome = Yomori.ViewModels.GraphicsInviteReview.Outcome;

// Run only in Actions. This executable links the actual invitation workflow but never
// starts WinUI, an endpoint, a process, an input hook or a graphics worker.
internal static class Program
{
    private static void Require(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
    }

    private sealed class Scenario
    {
        private readonly Guid _review = Guid.NewGuid(), _prompt = Guid.NewGuid();
        private readonly CancellationTokenSource _page = new();
        private readonly GraphicsInviteReview _flow;
        private readonly bool _disconnect;
        private readonly string _mode;
        internal Snapshot Live;
        internal long Now;
        internal Decision Choice = Decision.Accept;
        internal string? ClaimOverride;
        internal Action<string>? After;
        internal readonly List<Command> Commands = [];
        internal bool Revoked;
        internal int Shown;
        internal string Methods => string.Join(",", Commands.Select(c => c.Method));
        internal SurfaceView Worker => Live.Surfaces!.Single();
        internal void Leave() => _page.Cancel();
        internal void Replace(SurfaceView worker) => Live = Live with { Surfaces = [worker] };

        internal Scenario(string? state = null, bool disconnect = false, string mode = "embedded")
        {
            _disconnect = disconnect;
            _mode = mode;
            ProfileChannel target = new("a", "A", true, "saved", "test.invalid", "test", 1280, 720);
            WorkspacePolicy policy = new("off", false, null, false, "write", 17, DateTimeOffset.UnixEpoch, 0, 0, true, false);
            ProfileView profile = new("v", "system", true, false, true, [target], Policy: policy,
                Sky: new(true, true, true, false, "", "", ""));
            Live = new(new(Guid.NewGuid(), 1), 42, false, new(1, false), [], [], null, null, 0, false, null,
                Profile: profile, Surfaces: [], AllowGraphics: true);
            if (state != null) Replace(new(Guid.NewGuid(), "a", mode, state, 23, null, false, false, null));
            _flow = new(Live, "a");
        }

        private Task<Reply> Send(Command c, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Commands.Add(c);
            if (c.Method is not ("decline-invite" or "dismiss-desktop"))
            {
                Require(c.Channel == "a" && c.Name == _mode && c.Version == "v" && c.Revision == 42, "wrong target");
                var instance = Commands[0].Instance;
                Require(instance != Guid.Empty && (c.Method == "surface-prepare" ? c.Operation : c.Instance) == instance, "wrong instance");
            }
            if (c.Method is "surface-close" or "surface-prompt" or "decline-invite")
                Require(c.Target == _review.ToString("N"), "review binding");
            else Require(c.Target == null, "code escaped its intended scope");
            Reply result = new(Guid.NewGuid(), Live.Position);
            switch (c.Method)
            {
                case "surface-invite":
                    Require(_flow.Original == null || c.Instance == Worker.Instance, "original worker");
                    result = result with { ObjectId = ClaimOverride ?? (_disconnect ? "disconnect:" : "connect:") + _review.ToString("N") };
                    break;
                case "surface-prompt":
                    Require(!_disconnect && Shown == 1 && Choice == Decision.Accept, "prompt without review");
                    result = result with { ObjectId = _prompt.ToString("N") };
                    break;
                case "surface-prepare":
                    Require(c.Enabled == true && _flow.Original == null, "duplicate preparation");
                    Replace(new(c.Operation, "a", _mode, "ready", 29, null, false, false, null));
                    result = result with { ObjectId = c.Operation.ToString("N") };
                    break;
                case "surface-connect":
                    Require(c.Enabled == true && c.Operation == _prompt && Worker.State == "ready", "missing prompt or ready");
                    Replace(Worker with { State = "connecting" });
                    result = result with { ObjectId = Worker.Instance.ToString("N") };
                    break;
                case "surface-close":
                    Require(c.Enabled == true && _disconnect && Revoked && Shown == 1, "unconfirmed close");
                    Replace(Worker with { State = "closing" });
                    result = result with { Surface = Worker };
                    break;
                case "decline-invite": break; // A no-op also succeeds on the real Host.
                case "dismiss-desktop": Require(c.Instance == _prompt, "wrong prompt dismissed"); break;
                default: throw new Exception("unexpected command");
            }
            After?.Invoke(c.Method);
            return Task.FromResult(result);
        }

        internal Task<Outcome> Run() => _flow.RunAsync(_mode, () => Live, Send,
            () => { After?.Invoke("refresh"); return Task.CompletedTask; },
            (disconnect, code, valid) =>
            {
                Require(valid() && disconnect == _disconnect && code == _review.ToString("N"), "wrong review");
                Shown++;
                After?.Invoke("review");
                return Task.FromResult(Choice);
            }, () => Revoked = true, _page.Token, () => Now);

        internal async Task Fails<T>(string expected) where T : Exception
        {
            try { await Run(); }
            catch (T) { Require(Methods == expected, "unexpected sequence after failure"); return; }
            throw new Exception("expected rejection");
        }
    }

    private static async Task Main()
    {
        foreach (var mode in new[] { "embedded", "mstscax", "mstscax_capture", "direct_gpu" })
        {
            var fresh = new Scenario(mode: mode);
            Require(await fresh.Run() == Outcome.ConnectRequested && fresh.Methods ==
                "surface-invite,surface-prompt,surface-prepare,surface-connect", "new worker");
            var ready = new Scenario("ready", mode: mode);
            Require(await ready.Run() == Outcome.ConnectRequested && ready.Methods ==
                "surface-invite,surface-prompt,surface-connect", "reuse");
            var close = new Scenario("connected", true, mode);
            Require(await close.Run() == Outcome.DisconnectRequested && close.Methods == "surface-invite,surface-close", "close");
        }

        const string declined = "surface-invite,decline-invite";
        foreach (var decision in new[] { Decision.Cancel, Decision.Decline })
        foreach (var disconnect in new[] { false, true })
        {
            var denied = new Scenario(disconnect ? "connected" : "ready", disconnect) { Choice = decision };
            var before = denied.Worker;
            Require(await denied.Run() == (decision == Decision.Cancel ? Outcome.Cancelled : Outcome.Declined) &&
                denied.Methods == declined && !denied.Revoked && denied.Worker == before, "refusal changed worker");
        }
        foreach (var bad in new[] { "garbage", "connect:", "connect:" + Guid.Empty.ToString("N"),
            "connect:" + new string('A', 32), "disconnect:" + Guid.NewGuid().ToString("N") + ":extra" })
        {
            var malformed = new Scenario { ClaimOverride = bad };
            await malformed.Fails<InvalidOperationException>("surface-invite");
            Require(malformed.Shown == 0, "malformed review shown");
        }
        await new Scenario(mode: "mstsc").Fails<InvalidOperationException>("");
        await new Scenario(null, true).Fails<InvalidOperationException>(declined);
        await new Scenario("connected").Fails<InvalidOperationException>(declined);

        foreach (var stage in new[] { "surface-invite", "review", "refresh" })
        {
            var left = new Scenario("connected", true);
            left.After = step => { if (step == stage) left.Leave(); };
            await left.Fails<OperationCanceledException>(declined);
            var late = new Scenario();
            late.After = step => { if (step == stage) late.Now = 60_000; };
            await late.Fails<TimeoutException>(declined);
        }
        foreach (var change in new Func<Snapshot, Snapshot>[]
        {
            s => s with { Position = new(Guid.NewGuid(), 1) }, s => s with { Revision = 43 },
            s => s with { AllowGraphics = false }, s => s with { Maintenance = true },
            s => s with { Profile = s.Profile! with { Version = "v2" } },
            s => s with { Profile = s.Profile! with { Policy = s.Profile.Policy! with { Mcp = "read" } } },
            s => s with { Profile = s.Profile! with { Sky = s.Profile.Sky! with { External = false } } },
            s => s with { Profile = s.Profile! with { Channels = [s.Profile.Channels[0] with { Account = "other" }] } },
            s => s with { Surfaces = null }, s => s with { Surfaces = [] },
            s => s with { Surfaces = [s.Surfaces![0] with { Instance = Guid.NewGuid() }] },
            s => s with { Surfaces = [s.Surfaces![0] with { Mode = "direct_gpu" }] },
            s => s with { Surfaces = [s.Surfaces![0] with { Pid = 30 }] }
        })
        {
            var changed = new Scenario("connected", true);
            changed.After = step => { if (step == "refresh") changed.Live = change(changed.Live); };
            await changed.Fails<InvalidOperationException>(declined);
            Require(!changed.Revoked, "touched replacement");
        }
        var cancelled = new Scenario();
        cancelled.After = step => { if (step == "surface-prompt") cancelled.Leave(); };
        await cancelled.Fails<OperationCanceledException>("surface-invite,surface-prompt,decline-invite,dismiss-desktop");
        var swapped = new Scenario();
        swapped.After = step => { if (step == "surface-prepare") swapped.Replace(swapped.Worker with { Instance = Guid.NewGuid() }); };
        Require(await swapped.Run() == Outcome.Unconfirmed && swapped.Methods ==
            "surface-invite,surface-prompt,surface-prepare,decline-invite,dismiss-desktop", "connected replacement");
        var lateReply = new Scenario();
        lateReply.After = step => { if (step == "surface-connect") lateReply.Leave(); };
        await lateReply.Fails<OperationCanceledException>("surface-invite,surface-prompt,surface-prepare,surface-connect");
        Console.WriteLine("Graphics invitation offline checks passed.");
    }
}
