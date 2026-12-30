using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Feedback;

internal static class RunLogFeedbackChecks
{
    public static Task Run()
    {
        foreach (var compact in new Func<string, bool>[] { BetterGIGrammar.LooksCompact, MaaEndGrammar.LooksCompact, MaaBbbGrammar.LooksCompact })
        {
            if (compact("   at stack") || compact("  ") || compact(" ▶x") || !compact("  detail") || !compact("✔ done"))
                throw new InvalidOperationException("Stack continuations must not look like panel entries");
        }
        if (!March7thGrammar.LooksCompact("   detail") || BetterGIGrammar.FileNameOf("  \"a/b\\c.txt\"  ") != "c.txt" ||
            MaaEndGrammar.CompressPaths(@"C:\Demo Folder\file.txt") != "file.txt" || MaaBbbGrammar.FileNameOf("a/b") != "b")
            throw new InvalidOperationException("Preserve adapter indentation and both path separators");

        var session = new RdpChannelSession(null, new PollFailureGateway());
        var pending = new Queue<Action>();
        var shown = new List<string>();
        var errors = new List<TaskLogFindings.Finding>();
        int rows = 0, summaries = 0, analyzed = 0, drains = 0;
        var feedback = new RunLogFeedback((action, _, _) => { pending.Enqueue(action); return true; },
            (owner, _, text) =>
            {
                if (ReferenceEquals(owner, session)) shown.Add(text);
                if (text == "2") throw new InvalidOperationException();
            },
            (_, _, row, complete, findings, _) =>
            {
                rows++;
                if (complete) analyzed++;
                errors.AddRange(findings);
                if (row.EndsWith("] 3", StringComparison.Ordinal)) throw new IOException();
            }, _ => summaries++, (id, generation) => id == "unavailable" ? throw new InvalidOperationException() : id == "model" && generation == 2,
            level => level != ExternalLogLevel.Trace);
        void Add(ExternalLogLine line) => feedback.OnExternalLogLine(session,
            new TaskExternalLogLine("task", line, "run") { CaptureModelErrors = true });
        for (var i = 0; i < 1001; i++) Add(new() { Text = "detail", Level = ExternalLogLevel.Trace });
        Add(new() { NodeText = "rule", AnalysisModelIdentity = "model", AnalysisModelGeneration = 1,
            AnalysisComplete = true, AnalysisErrors = [new("stale", "09:00:00")], ErrorCaptureId = "capture" });
        Add(new() { NodeText = "empty", AnalysisModelIdentity = "model", AnalysisModelGeneration = 2,
            AnalysisComplete = true, ErrorCaptureId = "fallback" });
        Add(new() { NodeText = "rule only", AnalysisModelIdentity = "unavailable", ErrorCaptureId = "offline" });
        Add(new() { AnalysisModelIdentity = "model", AnalysisModelGeneration = 1,
            AnalysisErrors = [new("stale", "09:00:00")] });
        feedback.ArchiveChannelLog("channel", "cmd", new RdpLiveLog(), true);
        feedback.ArchiveChannelLog("channel", "cmd", new RdpLiveLog { Message = "remote", RawCaptureId = "raw" }, true);
        if (pending.Count != 0 || rows != 4 || summaries != 2 || analyzed != 1 || errors.Count != 4 ||
            errors[0] is not { Error: "rule", RunId: "run", CaptureId: "capture" } ||
            errors[1].CaptureId != "fallback" || errors[2].CaptureId != "offline" || errors[3] is not { RunId: "cmd", CaptureId: "raw" })
            throw new InvalidOperationException("Archive-only rows, model generation and capture identity");
        for (var i = 0; i <= 4000; i++) Add(new() { Text = i.ToString(), Level = ExternalLogLevel.Unknown });
        if (pending.Count != 1 || rows != 4005) throw new InvalidOperationException("Unbounded archive, single display consumer");
        while (pending.TryDequeue(out var action)) { action(); drains++; }
        if (drains != 8 || shown.Count != 4000 || shown[0] != "1" || shown[^1] != "4000")
            throw new InvalidOperationException("Bounded display remains live across archive and subscriber errors");
        int attempts = 0;
        var retry = new RunLogFeedback((action, _, _) =>
        {
            if (++attempts == 1) return false;
            if (attempts == 2) throw new InvalidOperationException();
            pending.Enqueue(action);
            return true;
        }, (_, _, text) => shown.Add(text), (_, _, _, _, findings, _) => errors.AddRange(findings),
            _ => { }, (_, _) => false, _ => true);
        retry.ArchiveChannelLog("channel", "cmd", new RdpLiveLog { RawCaptureId = "capture-only" }, true);
        foreach (var text in new[] { "a", "b", "c" })
            retry.OnExternalLogLine(session, new TaskExternalLogLine("task", new() { Text = text }, "run") { CaptureModelErrors = true });
        if (attempts != 3 || pending.Count != 1 || errors[^1] is not { CaptureId: "capture-only", Error: "日志报错" })
            throw new InvalidOperationException("Posting failure must release the consumer and preserve rule-only findings");
        pending.Dequeue()();
        if (!shown.TakeLast(3).SequenceEqual(new[] { "a", "b", "c" }))
            throw new InvalidOperationException("The next event wakes the queued rows in order");
        return Task.CompletedTask;
    }
}
