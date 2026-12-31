using System.IO.Compression;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

internal static class TaskLogModelChecks
{
    private sealed record Golden(string Name, TaskLogModelInput Input, int[] Mini, string Int8Sha);
    private sealed record GpuReference(float[][] Mini, float[][] Int8);
    private sealed record MiniYuanYuanCase(
        string Name,
        TaskLogModelInput Input,
        int[] Tokens,
        int CurrentOffset,
        float[] Sequence,
        float[] KeywordLogits,
        int Label,
        int Scope,
        int Phase,
        int Outcome,
        int[][] Keywords);

    internal static async Task Run()
    {
        var cases = ReadFixture<Golden[]>("Yomori.TaskLogModelGolden.json");
        foreach (var row in cases)
        {
            var encoded = TaskLogInt8Features.Encode(row.Input);
            Check(encoded.Length == 1152 && Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(encoded.AsSpan())))
                .Equals(row.Int8Sha, StringComparison.OrdinalIgnoreCase), $"INT8 feature contract changed: {row.Name}");
        }
        Check(TaskLogModelWire.SelectLabel([0, 0, 0, 0, 0, 0]) == 0, "Unconfident results must abstain.");
        Check(TaskLogModelWire.SelectLabel([0, 0, 3, 0, 0, 0]) == 2, "The progress logit was lost.");
        Reject<InvalidDataException>(() => TaskLogModelWire.SelectLabel([0, float.NaN, 1, 2, 3, 4]), "Non-finite logits");
        CheckRequestHeader();
        CheckNativeMiniYuanYuanWire();
        CheckJudgmentContract();
        await CheckStructuredProjection();
        await CheckProjection();

        var root = Directory.CreateTempSubdirectory("Yomori-model-checks-").FullName;
        try
        {
            await CheckLateWorkerDiagnostics(root);
            await CheckWorkerStartupDiagnostics(root);
            CheckMiniYuanYuanFixture(root);
            CheckZipRules(root);
            if (Environment.GetEnvironmentVariable("YOMORI_TASK_LOG_PACKAGE_TEST_DIR") is { Length: > 0 } packages)
                CheckPublishedPackages(root, packages, cases);
            else Console.WriteLine("Published ZIP/Tokenizer parity requires YOMORI_TASK_LOG_PACKAGE_TEST_DIR.");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static async Task CheckLateWorkerDiagnostics(string root)
    {
        const string correlation = "56a40e891fca456685bbc320646ad0d9";
        const string privateText = "model-input-private-fixture";
        const int brokenPipe = unchecked((int)0x8007006D);
        var logDir = Directory.CreateDirectory(Path.Combine(root, "worker-logs")).FullName;
        FailureLog.Configure(logDir, Path.Combine(logDir, "emergency"));
        try
        {
            var request = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var timestamp = Stopwatch.GetTimestamp();
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try
            {
                _ = await request.Task.WaitAsync(canceled.Token);
                throw new InvalidOperationException("Canceled wait completed without a response.");
            }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }

            var observe = TaskLogModelProcess.ObserveLateFaultAsync(request.Task, "log-model.exchange-after-cancel",
                correlation, 17, timestamp);
            request.SetException(new IOException(privateText, brokenPipe));
            await observe;
            await TaskLogModelProcess.ObserveLateFaultAsync(Task.FromCanceled(canceled.Token), "log-model.worker-ready-after-cancel",
                correlation, 321, timestamp);

            using var stderr = new BrokenStatusWriter(privateText, brokenPipe);
            TaskLogModelWorker.WriteStatus(stderr, privateText, correlation, 17);
            var journal = File.ReadAllText(Directory.GetFiles(Path.Combine(logDir, "failures"), "failures-*.log").Single());
            Check(journal.Contains("log-model.exchange-after-cancel") && journal.Contains($" {correlation} 17 warning hresult=0x8007006D"),
                "Late pipe failure must retain the session, request and original HRESULT.");
            Check(journal.Contains("log-model.worker-write-stderr"), "Broken stderr must be recorded without taking the worker down.");
            Check(!journal.Contains("log-model.worker-ready-after-cancel"), "Cancellation of the underlying operation needs no failure entry.");
            Check(!journal.Contains(privateText), "Model input and failure messages must stay out of the journal.");
        }
        finally { FailureLog.Configure(null); }
    }

    private sealed class BrokenStatusWriter(string message, int hresult) : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException(message, hresult);
    }

    private static async Task CheckWorkerStartupDiagnostics(string root)
    {
        if (!OperatingSystem.IsWindows()) return;
        const string beforeStart = "73125c8cd701";
        const string failedStart = "73125c8cd702";
        const string earlyExit = "73125c8cd703";
        const string cancelledReady = "73125c8cd704";
        const string privateText = "worker-startup-private-fixture";
        var manifest = new TaskLogModelPackage.Manifest("test", "test", "test", new string('a', 64), new(), new());
        var logDir = Directory.CreateDirectory(Path.Combine(root, "worker-startup-logs")).FullName;
        FailureLog.Configure(logDir, Path.Combine(logDir, "emergency"));
        try
        {
            var attemptedStart = false;
            using var stopBeforeLaunch = new CancellationTokenSource();
            stopBeforeLaunch.Cancel();
            try
            {
                using var unexpected = await TaskLogModelProcess.StartAsync(manifest, beforeStart, stopBeforeLaunch.Token,
                    _ => { attemptedStart = true; return null; });
                throw new InvalidOperationException("The worker started after cancellation.");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == stopBeforeLaunch.Token) { }
            Check(!attemptedStart, "A pre-canceled startup must not create a child process.");

            var launchError = new Win32Exception(2, privateText);
            try
            {
                using var unexpected = await TaskLogModelProcess.StartAsync(manifest, failedStart, default, _ => throw launchError);
                throw new InvalidOperationException("The worker launch failure was lost.");
            }
            catch (Win32Exception error) when (ReferenceEquals(error, launchError)) { }

            int earlyPid = 0;
            try
            {
                using var unexpected = await TaskLogModelProcess.StartAsync(manifest, earlyExit, default, _ =>
                {
                    var child = LaunchStubWorker($"[Console]::Error.WriteLine('{privateText}'); exit 17", out earlyPid);
                    if (child.WaitForExit(60000)) return child;
                    using (child) child.Kill();
                    throw new TimeoutException("The synthetic worker did not exit.");
                });
                throw new InvalidOperationException("A process that exits without a ready marker was accepted.");
            }
            catch (EndOfStreamException) { }

            int cancelledPid = 0;
            using var stopDuringStartup = new CancellationTokenSource();
            try
            {
                using var unexpected = await TaskLogModelProcess.StartAsync(manifest, cancelledReady, stopDuringStartup.Token, _ =>
                {
                    var child = LaunchStubWorker("Start-Sleep -Seconds 20", out cancelledPid);
                    stopDuringStartup.Cancel();
                    return child;
                });
                throw new InvalidOperationException("Canceling readiness was not reported to the caller.");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == stopDuringStartup.Token) { }

            var journal = Directory.EnumerateFiles(Path.Combine(logDir, "failures"), "failures-*.log")
                .SelectMany(File.ReadAllLines).ToArray();
            bool Has(string stage, string fields) => journal.Any(row => row.Contains($" log-model.{stage} ") && row.Contains(fields));
            Check(Has("worker-cancelled-before-start", $" {beforeStart} ") && Has("worker-start", $" {failedStart} ") &&
                journal.Any(row => row.Contains($" {failedStart} ") && row.Contains("native=2")), "Pre-start cancel and original launch error are retained.");
            Check(Has("worker-read-ready", $" {earlyExit} {earlyPid} error ") &&
                Has("worker-unexpected-exit", $" {earlyExit} 17 error count={earlyPid}"), "Early exit retains the readiness stage, PID and exit code.");
            Check(Has("worker-stderr-unrecognized", $" {earlyExit} {earlyPid} warning count=1"), "Unexpected stderr is counted on exit.");
            Check(Has("worker-ready-cancelled", $" {cancelledReady} {cancelledPid} info ") &&
                journal.Any(row => row.Contains(" log-model.worker-stopped ") && row.Contains($" {cancelledReady} ") &&
                    row.Contains($" count={cancelledPid}")), "Readiness cancellation preserves the PID and the confirmed shutdown result.");
            Check(journal.All(row => !row.Contains(privateText)), "Unexpected stderr and exception messages must stay private.");
        }
        finally { FailureLog.Configure(null); }
    }

    private static Process LaunchStubWorker(string command, out int pid)
    {
        var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", command }) start.ArgumentList.Add(argument);
        var child = Process.Start(start) ?? throw new InvalidOperationException("The synthetic worker did not start.");
        pid = child.Id;
        return child;
    }

    private static void CheckRequestHeader()
    {
        using var empty = new MemoryStream();
        Check(!TaskLogModelWire.TryReadRequestId(empty, out _), "EOF between requests must close the worker normally.");
        for (var count = 1; count < sizeof(int); count++)
        {
            using var truncated = new MemoryStream(new byte[count]);
            Reject<EndOfStreamException>(() => TaskLogModelWire.TryReadRequestId(truncated, out _), "Partial request ID");
        }

        using var complete = new MemoryStream([0x78, 0x56, 0x34, 0x12, 3, 0, 0, 0]);
        Check(TaskLogModelWire.TryReadRequestId(complete, out var request) && request == 0x12345678,
            "The request ID must retain its original wire encoding.");
        using var reader = new BinaryReader(complete);
        Check(reader.ReadInt32() == 3, "Reading the request ID must leave the next field intact.");
    }

    private static void CheckNativeMiniYuanYuanWire()
    {
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, leaveOpen: true))
            TaskLogMiniYuanYuanWire.WriteRequest(writer, 42, [1, 2, 3]);
        request.Position = 0;
        using (var reader = new BinaryReader(request, Encoding.UTF8, leaveOpen: true))
        {
            Check(reader.ReadInt32() == 42, "Native worker request ID changed.");
            Check(reader.ReadInt32() == 3, "Native worker token count changed.");
            Check(reader.ReadInt32() == 1 && reader.ReadInt32() == 2 && reader.ReadInt32() == 3,
                "Native worker token values changed.");
        }

        using var invalid = new MemoryStream();
        using (var writer = new BinaryWriter(invalid, Encoding.UTF8, leaveOpen: true))
        {
            Reject<InvalidDataException>(() => TaskLogMiniYuanYuanWire.WriteRequest(writer, 1, Array.Empty<int>()),
                "Native worker empty request");
            Reject<InvalidDataException>(() => TaskLogMiniYuanYuanWire.WriteRequest(writer, 0, [1]),
                "Native worker zero request sequence");
            Reject<InvalidDataException>(() => TaskLogMiniYuanYuanWire.WriteRequest(writer, 1, new int[769]),
                "Native worker oversized request");
        }

        var sequence = Enumerable.Range(0, TaskLogMiniYuanYuanWire.SequenceWidth)
            .Select(index => index * 0.5f).ToArray();
        var keywords = Enumerable.Range(0, 6).Select(index => index + 0.25f).ToArray();
        using var response = new MemoryStream();
        using (var writer = new BinaryWriter(response, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(7);
            writer.Write(0);
            foreach (var value in sequence) writer.Write(value);
            foreach (var value in keywords) writer.Write(value);
            writer.Flush();
        }
        response.Position = 0;
        using (var reader = new BinaryReader(response, Encoding.UTF8, leaveOpen: true))
        {
            var logits = TaskLogMiniYuanYuanWire.ReadResponse(reader, 7, 2);
            Check(logits.Sequence.SequenceEqual(sequence) && logits.Keywords.SequenceEqual(keywords),
                "Native worker response logits changed.");
        }

        using var wrongId = new MemoryStream();
        using (var writer = new BinaryWriter(wrongId, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(8);
            writer.Write(0);
        }
        wrongId.Position = 0;
        using (var reader = new BinaryReader(wrongId, Encoding.UTF8, leaveOpen: true))
            Reject<InvalidDataException>(() => TaskLogMiniYuanYuanWire.ReadResponse(reader, 7, 1),
                "Native worker mismatched sequence");

        using var failed = new MemoryStream();
        using (var writer = new BinaryWriter(failed, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(7);
            writer.Write(5);
        }
        failed.Position = 0;
        using (var reader = new BinaryReader(failed, Encoding.UTF8, leaveOpen: true))
            Reject<InvalidDataException>(() => TaskLogMiniYuanYuanWire.ReadResponse(reader, 7, 1),
                "Native worker failed status");
    }

    private static void CheckJudgmentContract()
    {
        static TaskLogBoundaryResult Boundary(TaskLogBoundaryScope scope, TaskLogBoundaryPhase phase,
            TaskLogBoundaryOutcome outcome, params (int Start, int Length)[] spans) =>
            new(scope, phase, outcome, spans.Select(span => new TaskLogModelKeyword(span.Start, span.Length)).ToArray());

        var start = Boundary(TaskLogBoundaryScope.Script, TaskLogBoundaryPhase.Start, TaskLogBoundaryOutcome.None, (0, 4));
        Check(start.IsVerified("开始任务"), "A complete start boundary must verify against its source text.");
        Check(!Boundary(TaskLogBoundaryScope.Script, TaskLogBoundaryPhase.Start,
            TaskLogBoundaryOutcome.Success, (0, 4)).IsVerified("开始任务"), "A start boundary must not carry an outcome.");
        Check(!Boundary(TaskLogBoundaryScope.Script, TaskLogBoundaryPhase.End,
            TaskLogBoundaryOutcome.None, (0, 2)).IsVerified("完成"), "An end boundary must carry an outcome.");
        Check(!Boundary(TaskLogBoundaryScope.Subtask, TaskLogBoundaryPhase.Start,
            TaskLogBoundaryOutcome.None).IsVerified("开始任务"), "A boundary without keywords must be rejected.");
        Check(!Boundary(TaskLogBoundaryScope.Subtask, TaskLogBoundaryPhase.Start,
            TaskLogBoundaryOutcome.None, (4, 1)).IsVerified("abc "), "Whitespace-only keyword spans must be rejected.");
        Check(!Boundary(TaskLogBoundaryScope.Subtask, TaskLogBoundaryPhase.Start,
            TaskLogBoundaryOutcome.None, (2, 2)).IsVerified("abc"), "Out-of-range keyword spans must be rejected.");
        Check(!Boundary(TaskLogBoundaryScope.Subtask, TaskLogBoundaryPhase.Start,
            TaskLogBoundaryOutcome.None, (-1, 2)).IsVerified("abc"), "Negative keyword spans must be rejected.");

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            TaskLogModelWire.WriteResponse(writer, 17, new TaskLogModelJudgment(1, start));
        stream.Position = 0;
        using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
        {
            var value = TaskLogModelWire.ReadResponse(reader, 17, "开始任务");
            var verified = value.VerifiedBoundary("开始任务");
            Check(value.Label == 1 && verified is not null &&
                verified.Scope == start.Scope && verified.Phase == start.Phase &&
                verified.Outcome == start.Outcome && verified.Keywords.SequenceEqual(start.Keywords),
                "Structured judgment round-trip lost its boundary.");
        }

        using var flat = new MemoryStream();
        using (var writer = new BinaryWriter(flat, Encoding.UTF8, leaveOpen: true))
            TaskLogModelWire.WriteResponse(writer, 18, TaskLogModelJudgment.FromLabel(2));
        flat.Position = 0;
        using (var reader = new BinaryReader(flat, Encoding.UTF8, leaveOpen: true))
        {
            var value = TaskLogModelWire.ReadResponse(reader, 18, "正在执行");
            Check(value.Label == 2 && value.Boundary is null, "A legacy backend must return no structured boundary.");
        }

        using var payloadStream = new MemoryStream();
        using (var writer = new BinaryWriter(payloadStream, Encoding.UTF8, leaveOpen: true))
            TaskLogModelWire.WriteResponse(writer, 19,
                new TaskLogModelJudgment(4, Boundary(TaskLogBoundaryScope.Script,
                    TaskLogBoundaryPhase.End, TaskLogBoundaryOutcome.Failure, (0, 2))));
        payloadStream.Position = sizeof(int);
        using (var reader = new BinaryReader(payloadStream, Encoding.UTF8, leaveOpen: true))
        {
            var value = TaskLogModelWire.ReadResponsePayload(reader, "任务失败");
            Check(value.Label == 4 && value.Boundary?.Outcome == TaskLogBoundaryOutcome.Failure &&
                value.Boundary.IsVerified("任务失败"), "After the request id is consumed, the payload must still decode.");
        }

        using var emptyBoundary = new MemoryStream();
        using (var writer = new BinaryWriter(emptyBoundary, Encoding.UTF8, leaveOpen: true))
        Reject<InvalidDataException>(() => TaskLogModelWire.WriteResponse(writer, 20,
            new TaskLogModelJudgment(1, Boundary(TaskLogBoundaryScope.Script, TaskLogBoundaryPhase.Start,
                TaskLogBoundaryOutcome.None))), "The worker must not write a boundary without keywords.");

        using var whitespace = new MemoryStream();
        using (var writer = new BinaryWriter(whitespace, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(0);
            writer.Write((byte)1);
            writer.Write((byte)1);
            writer.Write((byte)1);
            writer.Write((byte)0);
            writer.Write(1);
            writer.Write(3);
            writer.Write(1);
        }
        whitespace.Position = 0;
        using (var reader = new BinaryReader(whitespace, Encoding.UTF8, leaveOpen: true))
            Reject<InvalidDataException>(() => TaskLogModelWire.ReadResponsePayload(reader, "abc "),
                "A whitespace keyword from the worker must be rejected.");
    }

    private static async Task CheckStructuredProjection()
    {
        var exception = "执行脚本时发生异常";
        var boundary = new TaskLogBoundaryResult(TaskLogBoundaryScope.Script, TaskLogBoundaryPhase.End,
            TaskLogBoundaryOutcome.Exception, new[] { new TaskLogModelKeyword(0, 4) });
        var panel = new TaskLogPanel(_ => Task.FromResult<TaskLogModelJudgment?>(
            new TaskLogModelJudgment(5, boundary)));
        var line = await panel.Prepare(new ExternalLogLine { Text = exception, Level = ExternalLogLevel.Info }, "体力");
        Check(line.Text == "⚠ " + exception && line.Kind == ExternalLogKind.Warn && line.ModelBoundary == boundary,
            "A verified model boundary must reach the panel with its script-end marker.");

        var startPanel = new TaskLogPanel(_ => Task.FromResult<TaskLogModelJudgment?>(
            new TaskLogModelJudgment(1, new TaskLogBoundaryResult(TaskLogBoundaryScope.Script,
                TaskLogBoundaryPhase.Start, TaskLogBoundaryOutcome.None, new[] { new TaskLogModelKeyword(0, 4) }))));
        var start = await startPanel.Prepare(new ExternalLogLine { Text = "开始任务", Level = ExternalLogLevel.Info }, "体力");
        Check(start.Text == "▶ 开始任务" && start.Kind == ExternalLogKind.TaskStart,
            "A verified script-start boundary must use the existing TaskStart marker.");

        var nodePanel = new TaskLogPanel((Func<TaskLogModelInput, Task<TaskLogModelJudgment?>>)(_ =>
            throw new InvalidOperationException("Adapted node lines must not reach the model.")));
        var node = await nodePanel.Prepare(new ExternalLogLine
        {
            Text = "配置组任务执行: 1/4", Level = ExternalLogLevel.Info, Kind = ExternalLogKind.Node,
        }, "体力");
        Check(node.ModelBoundary is null && node.Text == "配置组任务执行: 1/4",
            "An adapted node line must keep its deterministic display and not be overwritten by the model.");

        var modeSeen = new List<string>();
        var modePanel = new TaskLogPanel(input =>
        {
            modeSeen.Add(input.DocMode);
            return Task.FromResult<TaskLogModelJudgment?>(TaskLogModelJudgment.FromLabel(2));
        });
        await modePanel.Prepare(new ExternalLogLine
        {
            Text = "一条龙任务执行 1/9", Level = ExternalLogLevel.Info, Kind = ExternalLogKind.TaskStart,
        }, "体力");
        await modePanel.Prepare(new ExternalLogLine
        {
            Text = "正在执行当前步骤", Level = ExternalLogLevel.Info,
        }, "体力");
        Check(modeSeen.SequenceEqual(new[] { "一条龙" }),
            "A BetterGI one-dragon stream must carry its document structure to the model.");

        var configModeSeen = string.Empty;
        var configPanel = new TaskLogPanel(input =>
        {
            configModeSeen = input.DocMode;
            return Task.FromResult<TaskLogModelJudgment?>(TaskLogModelJudgment.FromLabel(2));
        });
        await configPanel.Prepare(new ExternalLogLine
        {
            Text = "▸ 配置组「boss」加载完成，共 1 个脚本", Level = ExternalLogLevel.Info,
            Kind = ExternalLogKind.Node,
        }, "体力");
        await configPanel.Prepare(new ExternalLogLine
        {
            Text = "正在执行当前步骤", Level = ExternalLogLevel.Info,
        }, "体力");
        Check(configModeSeen == "配置组",
            "A BetterGI standalone config-group stream must carry its document structure to the model.");
    }

    private static void CheckMiniYuanYuanFixture(string root)
    {
        var cases = ReadFixture<MiniYuanYuanCase[]>("Yomori.TaskLogMiniYuanYuan.json");
        var directory = Directory.CreateDirectory(Path.Combine(root, "miniyuanyuan-vocab")).FullName;
        using (var resource = typeof(TaskLogModelChecks).Assembly
            .GetManifestResourceStream("Yomori.TaskLogMiniYuanYuanVocab") ?? throw new InvalidDataException("MiniYuanYuan vocab"))
        using (var file = File.Create(Path.Combine(directory, "miniyuanyuan-vocab.bin")))
            resource.CopyTo(file);
        var prompt = new TaskLogMiniYuanYuanPrompt(directory);
        foreach (var item in cases)
        {
            var encoded = prompt.Encode(item.Input);
            Check(encoded.Tokens.SequenceEqual(item.Tokens), $"MiniYuanYuan tokenizer changed: {item.Name}");
            Check(encoded.CurrentOffset == item.CurrentOffset, $"MiniYuanYuan current offset changed: {item.Name}");
            Check(encoded.Tokens.Length <= TaskLogMiniYuanYuanPrompt.MaxTokens, $"MiniYuanYuan token budget exceeded: {item.Name}");
            var judgment = TaskLogMiniYuanYuanOutput.Decode(item.Sequence, item.KeywordLogits, encoded, item.Input.Text ?? string.Empty);
            var boundary = judgment.VerifiedBoundary(item.Input.Text ?? string.Empty);
            var hasBoundary = item.Scope != 0 || item.Phase != 0 || item.Outcome != 0 || item.Keywords.Length > 0;
            Check(judgment.Label == item.Label &&
                (hasBoundary
                    ? boundary is not null &&
                        boundary.Scope == (TaskLogBoundaryScope)item.Scope &&
                        boundary.Phase == (TaskLogBoundaryPhase)item.Phase &&
                        boundary.Outcome == (TaskLogBoundaryOutcome)item.Outcome
                    : judgment.Boundary is null),
                $"MiniYuanYuan output changed: {item.Name}");
            if (boundary is not null)
            {
                Check(boundary.Keywords.Count == item.Keywords.Length, $"MiniYuanYuan keyword count changed: {item.Name}");
                for (var index = 0; index < item.Keywords.Length; index++)
                {
                    Check(boundary.Keywords[index].Start == item.Keywords[index][0] &&
                        boundary.Keywords[index].Length == item.Keywords[index][1],
                        $"MiniYuanYuan keyword span changed: {item.Name} #{index}");
                }
            }
        }
        Console.WriteLine($"MiniYuanYuan tokenizer and output fixtures: {cases.Length}");
    }

    private static T ReadFixture<T>(string name) where T : class
    {
        using var stream = typeof(TaskLogModelChecks).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException(name);
    }

    // Opt-in on real GPU hardware; generic Windows cloud runners do not run this entry point.
    internal static void RunGpuParity(string assets, string backend)
    {
        if (backend is not ("minimind3-q4_0" or "vulkan-int8" or "miniyuanyuan-15f-vulkan" or "miniyuanyuan-16e-vulkan"))
            throw new ArgumentException("Unsupported backend.", nameof(backend));
        var root = Directory.CreateTempSubdirectory("Yomori-model-gpu-checks-").FullName;
        try
        {
            var archive = Path.Combine(assets, backend switch
            {
                "miniyuanyuan-15f-vulkan" => "yomori-miniyuanyuan-15f-vulkan-20261225.zip",
                "miniyuanyuan-16e-vulkan" => "yomori-miniyuanyuan-16e-vulkan-20261226.zip",
                _ => $"yomori-{backend}-preview-20261213.zip",
            });
            Check(TaskLogModelPackage.ExtractVerified(archive, root).Backend == backend, "Wrong model archive.");
            if (backend is "miniyuanyuan-15f-vulkan" or "miniyuanyuan-16e-vulkan")
            {
                var cases = ReadFixture<MiniYuanYuanCase[]>("Yomori.TaskLogMiniYuanYuan.json");
                using var mini = new MiniYuanYuanTaskLogRuntime(root);
                var maxMini = 0f;
                var quantized = backend == "miniyuanyuan-16e-vulkan";
                foreach (var item in cases)
                {
                    var raw = mini.EvaluateRaw(item.Input);
                    Check(raw.Prompt.Tokens.SequenceEqual(item.Tokens), $"MiniYuanYuan native tokenizer changed: {item.Name}");
                    Check(raw.Sequence.Length == item.Sequence.Length && raw.Keywords.Length == item.KeywordLogits.Length,
                        $"MiniYuanYuan native output shape changed: {item.Name}");
                    if (!quantized)
                    {
                        maxMini = Math.Max(maxMini, raw.Sequence.Zip(item.Sequence, (a, b) => Math.Abs(a - b)).Max());
                        maxMini = Math.Max(maxMini, raw.Keywords.Zip(item.KeywordLogits, (a, b) => Math.Abs(a - b)).Max());
                    }
                    var actual = TaskLogMiniYuanYuanOutput.Decode(raw.Sequence, raw.Keywords, raw.Prompt, item.Input.Text ?? string.Empty);
                    var actualBoundary = actual.VerifiedBoundary(item.Input.Text ?? string.Empty);
                    var expectedBoundary = item.Scope != 0 || item.Phase != 0 || item.Outcome != 0 || item.Keywords.Length > 0;
                    Check(actual.Label == item.Label && (actualBoundary is not null) == expectedBoundary,
                        $"MiniYuanYuan native decision changed: {item.Name}");
                }
                if (!quantized)
                    Check(maxMini < .02f, $"MiniYuanYuan Vulkan logits differ (max delta {maxMini}).");
                Console.WriteLine($"PASS {backend}, {mini.Device}, {cases.Length} fixtures" +
                    (quantized ? " (quantized decision parity)" : $", max delta {maxMini}"));
                return;
            }
            var fixtures = ReadFixture<Golden[]>("Yomori.TaskLogModelGolden.json");
            var reference = ReadFixture<GpuReference>("Yomori.TaskLogModelGpuReference.json");
            using ITaskLogGpuRuntime runtime = backend == "vulkan-int8" ? new VulkanInt8TaskLogRuntime(root) : new MiniMindTaskLogRuntime(root);
            var expected = backend == "vulkan-int8" ? reference.Int8 : reference.Mini;
            Check(expected.Length == (backend == "vulkan-int8" ? 64 : fixtures.Length), "Incomplete GPU reference.");
            var max = 0f;
            for (var i = 0; i < expected.Length; i++)
            {
                var actual = i < fixtures.Length ? runtime switch
                {
                    VulkanInt8TaskLogRuntime int8 => int8.EvaluateLogits(fixtures[i].Input),
                    MiniMindTaskLogRuntime mini => mini.EvaluateLogits(fixtures[i].Input),
                    _ => throw new InvalidOperationException("Unexpected GPU runtime."),
                }
                    : ((VulkanInt8TaskLogRuntime)runtime).ScorePacked(SyntheticFeatures(i));
                max = Math.Max(max, actual.Zip(expected[i], (a, b) => Math.Abs(a - b)).Max());
                Check(TaskLogModelWire.SelectLabel(actual) == TaskLogModelWire.SelectLabel(expected[i]), $"GPU decision changed at sample {i}.");
            }
            Check(max < (backend == "vulkan-int8" ? .005f : .06f), $"GPU logits differ (max delta {max}).");
            Console.WriteLine($"PASS {backend}, {runtime.Device}, {expected.Length} logits vectors, max delta {max}");
        }
        finally
        {
            // The pinned llama.cpp DLL loader retains DLL mappings until process exit.
            if (backend == "vulkan-int8") Directory.Delete(root, recursive: true);
            else Console.WriteLine($"After this smoke process exits, remove its temporary directory: {root}");
        }
    }

    private static uint[] SyntheticFeatures(int index)
    {
        var x = (uint)index + 1;
        var ids = new uint[1152];
        for (var group = 0; group < 3; group++)
            for (var j = 0; j < (index * 17 + group * 29) % 385; j++)
            {
                x ^= x << 13; x ^= x >> 17; x ^= x << 5;
                ids[group * 384 + j] = 1 + x % 16383;
            }
        return ids;
    }

    private static async Task CheckProjection()
    {
        var seen = new List<TaskLogModelInput>();
        var panel = new TaskLogPanel(input => { seen.Add(input); return Task.FromResult<int?>(2); });
        const string readout = "info_set current_stamina 128";
        const string click = "点击「选择装箱货物类型后下一步」 (1225, 665)";
        var first = await panel.Prepare(new() { Text = readout, Level = ExternalLogLevel.Info }, "体力");
        var action = await panel.Prepare(new() { Text = click, Level = ExternalLogLevel.Info }, "体力");
        var bare = await panel.Prepare(new() { Text = "点击 (1225, 665)", Level = ExternalLogLevel.Info }, "体力");
        var raw = await panel.Prepare(new() { Text = "窗口句柄无效，截图重试", Level = ExternalLogLevel.Error }, "体力");
        Check(first.Text == readout && action.Text == click && bare.Text.Length == 0 && raw.Text.Length == 0,
            "The panel must consider meaningful actions and readouts, not naked inputs and diagnostics.");
        Check(seen.Count == 2 && seen[1].Context.SequenceEqual(new[] { "<time> INFO | " + readout }),
            "Log level or previous action context was lost.");
        await panel.Prepare(new() { Text = "已领取另一项奖励" }, "另一项任务");
        Check(seen[^1].Context.Length == 0, "Context leaked across tasks.");
        var fallback = new TaskLogPanel(_ => Task.FromResult<int?>(null));
        var unconfirmed = await fallback.Prepare(new() { Text = readout, ModelOnly = true }, "体力");
        Check(unconfirmed.Text.Length == 0 && unconfirmed.ArchiveText == readout,
            "A model-only input must not override the existing panel when scoring is unavailable.");

        var stackCalls = 0;
        var stackPanel = new TaskLogPanel(_ => { stackCalls++; return Task.FromResult<int?>(2); });
        var frame = await stackPanel.Prepare(new()
        {
            Text = "at BetterGenshinImpact.GameTask.AutoTrackPath.TpTask.TpOnce(Double tpX) in D:\\a\\TpTask.cs:line 420",
        }, "体力");
        var exception = await stackPanel.Prepare(new() { Text = "System.InvalidOperationException: 传送失败" }, "体力");
        Check(frame.Text.Length == 0 && stackCalls == 1 && exception.Text == "传送失败",
            "Stack frames must be filtered and exception type names stripped before classification.");
    }

    private static void CheckZipRules(string root)
    {
        var digest = Convert.ToHexString(SHA256.HashData(new byte[] { 1 }));
        var manifest = new TaskLogModelPackage.Manifest("test", "test", "test", new string('a', 64),
            new() { ["runtime/file.bin"] = digest, ["script.py"] = digest }, new() { ["runtime/file.bin"] = "file.bin" });
        using (var stream = CreateArchive("runtime/file.bin", "script.py"))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            var output = Path.Combine(root, "valid");
            TaskLogModelPackage.ExtractEntries(archive, output, manifest);
            Check(File.Exists(Path.Combine(output, "file.bin")) && !File.Exists(Path.Combine(output, "script.py")),
                "The verified extractor installed a non-runtime entry.");
        }
        foreach (var names in new[] { new[] { "runtime/file.bin", "runtime/file.bin" }, new[] { "runtime/file.bin", "../script.py" } })
        {
            using var stream = CreateArchive(names);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            Reject<InvalidDataException>(() => TaskLogModelPackage.ExtractEntries(archive, Path.Combine(root, "invalid"), manifest),
                "Ambiguous ZIP contents");
        }
        var wrongHash = Path.Combine(root, "unsupported.zip");
        using (var stream = CreateArchive("runtime/file.bin", "script.py")) File.WriteAllBytes(wrongHash, stream.ToArray());
        Reject<InvalidDataException>(() => TaskLogModelPackage.ExtractVerified(wrongHash, Path.Combine(root, "untrusted")), "Unlisted ZIP");
    }

    private static MemoryStream CreateArchive(params string[] names)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in names)
            {
                using var file = archive.CreateEntry(name).Open();
                file.WriteByte(1);
            }
        stream.Position = 0;
        return stream;
    }

    private static void CheckPublishedPackages(string root, string packages, Golden[] cases)
    {
        var target = Path.Combine(root, "installed");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "imported-package.sha256"), "5d84f6ef702bd55dc1dfd2ff02c165eb492e0cac1c10c41d58e1de27d5e7e5df");
        Check(TaskLogModelPackage.ReadInstalled(target) is null, "V33 is not a supported backend.");
        foreach (var backend in new[] { "minimind3-q4_0", "vulkan-int8", "minimind3-q4_0", "minimind3-q4_0" })
        {
            var stage = Path.Combine(root, "staged");
            var previous = Path.Combine(root, "previous-" + Guid.NewGuid().ToString("N"));
            var zip = Path.Combine(packages, $"yomori-{backend}-preview-20261213.zip");
            var manifest = TaskLogModelPackage.ExtractVerified(zip, stage);
            Check(manifest.Backend == backend && Directory.GetFiles(stage).Length == manifest.Extract.Count + 1 &&
                !Directory.GetFiles(stage).Any(file => file.EndsWith(".py") || file.EndsWith(".whl")), "Incorrect package type or extraction.");
            TaskLogModelPackage.ReplaceDirectory(target, stage, previous);
            Check(TaskLogModelPackage.ReadInstalled(target)?.Identity == manifest.Identity, "Wrong installed identity after replacement.");
            Check(!File.Exists(Path.Combine(target, backend == "vulkan-int8" ? "model-q4_0.gguf" : "classifier-int8.bin")),
                "Found a file from the previous backend.");
            if (backend == "minimind3-q4_0")
            {
                using var vocab = File.OpenRead(Path.Combine(target, "tokenizer.json"));
                var prompt = new TaskLogMiniMindPrompt(new TaskLogTokenizer(vocab));
                foreach (var row in cases)
                    Check(prompt.Encode(row.Input).SequenceEqual(row.Mini), $"MiniMind3 prompt changed: {row.Name}");
            }
        }
        var q8 = Path.Combine(packages, "yomori-miniyuanyuan-16e-vulkan-20261226.zip");
        if (File.Exists(q8))
        {
            var stage = Path.Combine(root, "staged-q8");
            var manifest = TaskLogModelPackage.ExtractVerified(q8, stage);
            Check(manifest.Backend == "miniyuanyuan-16e-vulkan" &&
                File.Exists(Path.Combine(stage, "model.gguf")) &&
                File.Exists(Path.Combine(stage, "miniyuanyuan-vocab.bin")) &&
                File.Exists(Path.Combine(stage, "minibicross-tasklog.dll")),
                "Incorrect MiniYuanYuan 16e Q8 package.");
        }
        var identity = TaskLogModelPackage.ReadInstalled(target)?.Identity;
        Reject<IOException>(() => TaskLogModelPackage.ReplaceDirectory(target, Path.Combine(root, "missing-stage"),
            Path.Combine(root, "rollback")), "Missing staged package");
        Check(identity is not null && TaskLogModelPackage.ReadInstalled(target)?.Identity == identity,
            "Failed replacement did not roll back to the previous model.");
    }

    private static void Reject<T>(Action action, string name) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException($"{name} should have been rejected.");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
