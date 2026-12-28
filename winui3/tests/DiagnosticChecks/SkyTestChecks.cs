using System.Text.Json;
using Yomori.Services;

internal static class SkyTestChecks
{
    private static void Check(bool ok) { if (!ok) throw new InvalidOperationException("Skydive receipt validation failed"); }
    internal static async Task RunAsync()
    {
        int seq = 0;
        string run = Guid.NewGuid().ToString("N");
        var target = new CodexObservationGuard.Target("probe", "test", 90);
        var alias = target with { Id = "alias" };
        using (var grant = CodexObservationGuard.TryObserve(target) ?? throw new Exception("Missing observation"))
        {
            Check(grant.TryControl() && !grant.TryControl());
            using var mixed = CodexObservationGuard.BeginWrite(alias, new CodexObservationGuard.Target("b", "other"));
            Check(mixed.Blocked && !mixed.Allows("alias") && mixed.Allows("b") && !grant.Token.IsCancellationRequested);
            using var manual = CodexObservationGuard.BeginManual(target);
            Check(manual.Blocked && !grant.Token.IsCancellationRequested && CodexObservationGuard.InControl(alias));
            Check(CodexObservationGuard.StopAutomation(alias) && grant.Token.IsCancellationRequested);
            grant.HoldUnconfirmed();
        }
        using (var competing = CodexObservationGuard.BeginWrite(alias)) Check(competing.Blocked);
        CodexObservationGuard.RecoveryVerified();
        Check(!CodexObservationGuard.InControl(target));
        CodexObservationGuard.RestoreUnconfirmed(new CodexObservationGuard.Target("", "TEST", 90));
        using (var restored = CodexObservationGuard.BeginWrite(new("alias", "test"), new("same", "", 90), new("b", "other")))
            Check(!restored.Allows("alias") && !restored.Allows("same") && restored.Allows("b"));
        CodexObservationGuard.RestoreUnconfirmed(null);
        using (var unknown = CodexObservationGuard.BeginWrite(alias, new("remote", "")))
            Check(!unknown.Allows("alias") && unknown.Allows("remote"));
        CodexObservationGuard.RecoveryVerified();
        var buttons = new List<uint>();
        var keys = new List<bool>();
        bool Mouse(uint flags) { buttons.Add(flags); return true; }
        bool Right(bool down) { keys.Add(down); return down; }
        Check(SkyWire.Enqueue(SkyStep.Open, false, Mouse, Right));
        Check(SkyWire.Enqueue(SkyStep.ScrollDown, false, Mouse, Right));
        Check(!SkyWire.Enqueue(SkyStep.Right, false, Mouse, Right));
        Check(!SkyWire.Enqueue((SkyStep)200, false, Mouse, Right));
        Check(buttons.SequenceEqual(new uint[] { 0x9000, 0x1000, 0x388 }) && keys.SequenceEqual(new[] { true, false, false }));
        SkyReceipt Receipt(int step, bool atPoint = true)
        {
            var id = (++seq).ToString();
            return SkyReceipt.Parse(JsonSerializer.Serialize(new { Seq = id, Width = 1280, Height = 720, Dpi = 144,
                X = 700, Y = 400, AtPoint = atPoint, Pending = false, State = new { Run = run, Window = 1234, Focus = 1, Step = step,
                    Events = new[] { 0, 2, 4, 5, 7, 9 }[step], Held = 0, X = 320, Y = 180, Invalid = false, Painted = step } }), id, 0);
        }
        Check(!(Receipt(0) with { Pending = true }).Complete(0, 320, 180));
        Check(!(Receipt(2) with { Pending = true }).Complete(2, 320, 180));
        SkyReceipt Challenge(int index)
        {
            var receipt = Receipt(index);
            return receipt with { State = receipt.State with { Pattern = "CWCRC", Events = new[] { 0, 2, 3, 5, 7, 9 }[index] } };
        }
        var drive = new SkyTestRun(Challenge(0), 320, 180);
        int actual = 0, receipts = 0;
        Task Step(SkyStep requested) => drive.DriveOnceAsync(requested, (index, _) => Task.FromResult(Challenge(index)),
            (_, _, move) => { Check(!move); actual++; }, () => receipts++, _ => { }, default);
        await Step(SkyStep.Open);
        Check(actual == 1 && receipts == 1 && drive.Confirmed == 1 && !drive.Pending);
        await Step(SkyStep.ScrollDown);
        Check(actual == 2 && receipts == 2 && drive.Confirmed == 2);
        try { await Step(SkyStep.Right); throw new Exception("Wrong model step dispatched"); }
        catch (CodexFailure) { Check(actual == 2 && !drive.Pending); }
        try { await Step(SkyStep.Open); throw new Exception("Failed session resumed"); }
        catch (CodexFailure) { Check(actual == 2); }
        Console.WriteLine("PASS Skydive Drive: one call per transition, randomized target, mismatch stops without replay");
        foreach (var scenario in new[] { "ok", "one", "stale", "wrong-window", "held", "duplicate", "miss", "cancel", "rejected", "moved", "lost" })
        {
            using var stop = new CancellationTokenSource();
            var initial = Receipt(0, false);
            var runner = new SkyTestRun(initial, 320, 180);
            int sent = 0, moves = 0, cleared = 0;
            Task<SkyReceipt> Inspect(int step, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                var r = Receipt(step, moves > 0);
                if (scenario == "stale") r = initial;
                if (scenario == "wrong-window") r = r with { State = r.State with { Window = 88 } };
                if (scenario == "held" && step == 1) r = r with { State = r.State with { Held = 1 } };
                if (scenario == "duplicate" && step == 1) r = r with { State = r.State with { Events = 3 } };
                if (scenario == "miss" && step == 2) r = r with { State = r.State with { X = 319 } };
                if (scenario == "moved" && moves > 0) r = r with { X = 701 };
                if (scenario == "lost" && sent > 0) throw SkyReceipt.Invalid();
                return Task.FromResult(r);
            }
            void Submit(SkyStep step, SkyReceipt receipt, bool move)
            {
                Check(!stop.IsCancellationRequested && (int)step == sent);
                if (move) { moves++; return; }
                if (scenario == "rejected") throw SkyReceipt.Invalid();
                Check(sent == 0 || receipt.AtPoint);
                sent++;
                if (scenario == "cancel") stop.Cancel();
            }
            try
            {
                await runner.RunAsync(scenario == "one", Inspect, Submit, () => cleared++, _ => { }, stop.Token);
                Check(scenario is "ok" or "one" && sent == (scenario == "ok" ? 5 : 1) && !runner.Pending && cleared == sent + moves);
            }
            catch (OperationCanceledException) when (scenario == "cancel") { Check(sent == 1 && cleared == 1 && !runner.Pending); }
            catch (CodexFailure) when (scenario is not ("ok" or "one" or "cancel"))
            {
                Check(sent == (scenario switch { "stale" or "wrong-window" or "rejected" => 0, "miss" => 2, _ => 1 }));
                if (sent > 0) Check(runner.Pending);
            }
            try { await runner.RunAsync(true, Inspect, Submit, () => { }, _ => { }, default); throw new Exception("Replay allowed"); }
            catch (CodexFailure) { }
        }
        Console.WriteLine("PASS Skydive local: verified events, fresh frames, single-use, stop and uncertain input");
    }
}
