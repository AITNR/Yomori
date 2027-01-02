using System.Text.Json;
using Yomori.Contracts;
using Yomori.Backend.Windows;

namespace Yomori.Host;

internal sealed partial class HostState
{
    private long _now = 100;
    private readonly Guid _caller = Guid.NewGuid();
    private readonly Guid _operation;
    private readonly Command _basis;
    private static int _checks;
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        _checks++;
    }
    private HostState(bool delegated = false, bool desktop = false, string? mode = "absolute")
    {
        _delegation = new(() => Volatile.Read(ref _now));
        var code = Guid.NewGuid();
        _basis = new("control.live", Target: code.ToString("N"), Channel: "test", Version: "v", Instance: Guid.NewGuid(),
            Lease: Guid.NewGuid(), Binding: Guid.NewGuid(), ViewerWindow: 5);
        _skyReview = new(code, _basis, delegated, desktop, mode);
        _gpu["test"] = new(_basis.Lease, _basis.Binding);
        _surfaces[_basis.Instance] = new(new());
        _viewers[_basis.Instance] = 7;
        if (!delegated) return;
        WorkspaceDelegation.Target[] targets = [new("test", "window", code, _now)];
        JsonElement Send(object args) => JsonSerializer.SerializeToElement(_delegation.Execute(_caller, JsonSerializer.SerializeToElement(args), targets, input: true));
        var ticket = Send(new { action = "targets" }).GetProperty("targets")[0].GetProperty("target").GetString();
        Send(new { action = "start", channel = "test", target = ticket, scope = "window", strategy = "auto",
            text = "test", request = Guid.NewGuid().ToString("N") });
        _operation = _delegation.ActiveOperation;
        Check(_delegation.Approve(_operation, code, mode), "delegation approval");
    }
    private bool Report(string phase, int steps)
    {
        var args = JsonSerializer.SerializeToElement(new { action = "progress", operation = _operation.ToString("N") });
        var result = JsonSerializer.SerializeToElement(_delegation.Execute(_caller, args,
            _delegation.ActiveTarget is { } target ? [target] : [], available: false, input: true));
        return result.GetProperty("steps").GetInt32() == steps && result.GetProperty("phase").GetString() == phase &&
            !result.GetProperty("effectVerified").GetBoolean();
    }
    private Command Next(long sequence = 100, string commands = """[{"type":"key","keys":["a"],"ms":10}]""", bool relative = false,
        long age = 0)
    {
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - age;
        _videoPipe!.Returned = (sequence, stamp);
        return _basis with { Operation = Guid.NewGuid(), LiveControl = new(commands, 800, 600, relative, sequence, stamp) };
    }
    private async Task<Reply> SendAsync(Command c, int peer = 7)
    {
        await _gate.WaitAsync();
        try { return await ControlLiveAsync(Guid.NewGuid(), c, peer, default); }
        finally { _gate.Release(); }
    }
    private static async Task Interrupt(string reason, Action<HostState> revoke)
    {
        var host = new HostState(delegated: true);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool revoked = false;
        host.Endpoint.Respond = async (current, stop) =>
        {
            writing.SetResult();
            try { await Task.Delay(Timeout.Infinite, stop); }
            catch (OperationCanceledException) { revoked = !current(); }
            return new("rejected", true, false, 0, 0, 0);
        };
        var pending = host.SendAsync(host.Next());
        await writing.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(host.LocalLiveAvailable && host.Report("running", 0), reason + " progress during write");
        Check((await host.SendAsync(host.Next())).LiveResult?.Delivery == "rejected" && host.Endpoint.Calls == 1, reason + " concurrent");
        await host._gate.WaitAsync();
        try { revoke(host); }
        finally { host._gate.Release(); }
        await pending.WaitAsync(TimeSpan.FromSeconds(2));
        ManualInput.Foreground = true;
        Check(revoked && host._inputOperation == null && host._skyReview == null && host._videoPipe == null && !host._blocked, reason);
    }
    private static async Task Main()
    {
        var host = new HostState();
        var c = host.Next();
        Check(ValidLiveEnvelope(c) && !ValidLiveEnvelope(c with { Method = "manual-input" }) &&
            !ValidLiveEnvelope(c with { Method = "profile" }) && !ValidLiveEnvelope(c with { MirrorCredential = "test" }) &&
            !ValidLiveEnvelope(c with { Name = "other" }) && !ValidLiveEnvelope(c with { LiveControl = null }), "cross-fields");
        try { RejectLiveIntent(c); throw new InvalidOperationException("journal"); } catch (InvalidDataException) { }
        Check((await host.SendAsync(c, 8)).LiveResult?.Delivery == "rejected", "wrong reader");
        foreach (var bad in new[] { c with { Binding = Guid.NewGuid() }, c with { Lease = Guid.NewGuid() }, c with { ViewerWindow = 6 },
            c with { Target = Guid.NewGuid().ToString("N") }, c with { LiveControl = c.LiveControl! with { Sequence = 101 } } })
            Check((await host.SendAsync(bad)).LiveResult?.Delivery == "rejected", "original reader or frame");
        Check((await host.SendAsync(host.Next(age: 1500))).LiveResult?.Delivery == "rejected" && host.Endpoint.Calls == 0, "stale frame");
        c = host.Next();
        Check((await host.SendAsync(c)).LiveResult?.Evidence == true && host._entries[c.Operation].Intent == LiveIntent(c), "window and journal");
        Check((await host.SendAsync(c)).Error?.Code == "conflict", "duplicate operation");
        Check((await host.SendAsync(host.Next(102))).LiveResult?.Delivery == "rejected", "no post-release frame");
        host._videoPipe = new();
        Check((await host.SendAsync(host.Next(200))).LiveResult?.Delivery == "rejected", "pipe swapped");
        host = new(desktop: true);
        Check((await host.SendAsync(host.Next())).LiveResult?.Evidence == true && host._videoPipe!.DesktopCalls == 1 && host.Endpoint.Calls == 0, "desktop");
        host = new(mode: null);
        Check((await host.SendAsync(host.Next())).LiveResult?.Delivery == "rejected", "observe only");
        host = new();
        host._skyReview = null;
        Check(await host.SendAsync(host.Next()) is { Error: null, LiveResult: { Delivery: "rejected", Completed: 0, Released: true } }
            && host._entries.Count == 0, "unapproved zero delivery");
        host = new();
        host._inputOperation = Guid.NewGuid();
        Check(!host.LocalLiveAvailable && (await host.SendAsync(host.Next())).LiveResult?.Delivery == "rejected" &&
            host.Endpoint.Calls == 0, "another input owner");
        host = new(mode: "relative");
        Check((await host.SendAsync(host.Next(commands: """[{"type":"move","x":2,"y":3}]"""))).LiveResult?.Delivery == "rejected", "absolute forbidden");
        Check((await host.SendAsync(host.Next(commands: """[{"type":"move_relative","dx":1,"dy":2}]""", relative: true))).LiveResult?.Evidence == true, "relative");
        host = new();
        host.Endpoint.Generation = "changed";
        Check((await host.SendAsync(host.Next())).LiveResult?.Delivery == "rejected" && host.Endpoint.Calls == 0, "generation");
        host = new(delegated: true);
        const string clicks = """{"type":"click","button":"left","count":5,"modifiers":[],"ms":1}""";
        host.Endpoint.Respond = (_, _) => Task.FromResult(new WorkspaceAgent.LiveOutcome("delivered", true, true, 11, 101, 102));
        Check((await host.SendAsync(host.Next(commands: "[" + string.Join(",", Enumerable.Repeat(clicks, 11)) + "]"))).LiveResult?.Evidence == true, "55 steps");
        await Task.Delay(30);
        Check((await host.SendAsync(host.Next(200, $"[{clicks},{clicks}]"))).LiveResult?.Delivery == "rejected", "over budget");
        host.Endpoint.Respond = (_, _) => Task.FromResult(new WorkspaceAgent.LiveOutcome("delivered", true, true, 1, 201, 202));
        Check((await host.SendAsync(host.Next(200, $"[{clicks}]"))).LiveResult?.Evidence == true, "60 steps");
        await Task.Delay(30);
        Check((await host.SendAsync(host.Next(300))).LiveResult?.Delivery == "rejected" && host.Endpoint.Calls == 2, "step 61");
        Check(host.Report("running", 60), "confirmed delegation progress");
        host = new(delegated: true);
        host.Endpoint.Respond = (_, _) => Task.FromResult(new WorkspaceAgent.LiveOutcome("partial", true, true, 1, 101, 102));
        Check((await host.SendAsync(host.Next(commands: $"[{clicks},{clicks}]"))).LiveResult?.Delivery == "partial" &&
            host._skyReview == null && host.Report("ended_unverified", 5), "partial prefix only then stop");
        await Interrupt("focus", _ => ManualInput.Foreground = false);
        await Interrupt("revoke", h => h._delegation.Revoke());
        await Interrupt("stop", h => h.EndSkyReview("handed_off"));
        await Interrupt("caller heartbeat", h => Volatile.Write(ref h._now, 15100));
        await Interrupt("viewer heartbeat", h => h._skyReview!.Contact.Begin(Environment.TickCount64 - 15000));
        await Interrupt("pipe ended", h => h._videoPipe!.Ended = true);
        host = new(delegated: true);
        host.Endpoint.Respond = (_, _) =>
        {
            Volatile.Write(ref host._now, 15100);
            return Task.FromResult(new WorkspaceAgent.LiveOutcome("delivered", true, true, 1, 101, 102));
        };
        Check((await host.SendAsync(host.Next())).LiveResult?.Evidence == false && host.Report("expired", 0), "late reply after expiry");
        foreach (var outcome in new WorkspaceAgent.LiveOutcome[] { new("unknown", true, false, 0, 0, 0),
            new("delivered", false, true, 1, 101, 102), new("delivered", true, true, 2, 101, 102) })
        {
            host = new(delegated: true);
            host.Endpoint.Respond = (_, _) => Task.FromResult(outcome);
            Check((await host.SendAsync(host.Next())).LiveResult?.Delivery == "unknown" && host._blocked &&
                host._skyReview == null && host._entries.Single().Value.State == "uncertain" && host.Report("uncertain", 0), "unknown hold");
        }
        host = new(delegated: true);
        host.Endpoint.Respond = (_, _) => Task.FromResult(new WorkspaceAgent.LiveOutcome("delivered", true, true, 1, 101, 101));
        Check((await host.SendAsync(host.Next())).LiveResult?.Evidence == false && host._skyReview == null &&
            host.Report("uncertain", 0) && !host._blocked, "missing evidence");
        Console.WriteLine($"HostLiveControlChecks PASS ({_checks})");
    }
}
