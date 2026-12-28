using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;

internal static class AgentSessionGatewayFaultOrderingChecks
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    internal static async Task CheckAsync(string baseDir)
    {
        Directory.CreateDirectory(baseDir);
        CheckCanonicalCaptureIdentityAndLifetime(baseDir);
        await CheckConfigureTasksFailureAfterTransportAsync(baseDir);
        await CheckResetStatusFailureAfterTransportAsync(baseDir);
    }

    private static void CheckCanonicalCaptureIdentityAndLifetime(string baseDir)
    {
        using var temp = new ScenarioDirectory(baseDir);
        var projector = new AgentLogProjector(baseDirectory: temp.Path);
        var source = SyntheticCaptureSource(1, "a50300000011", "[DEBUG] synthetic first ineligible row");
        source.Level = "debug";
        var ineligible = projector.Project(source);
        Assert(ineligible.All(row => row.RawCaptureId.Length == 0),
            "an ineligible source projection cannot consume the canonical rule identity");
        source.Message = "[ERROR] synthetic canonical first row";
        source.Level = "error";
        var first = projector.Project(source);
        Assert(first.Count(row => row.RawCaptureId == source.RawCaptureId) == 1,
            "the first eligible projection must claim the source's canonical identity");
        source.Message = "[ERROR] synthetic canonical second row";
        var second = projector.Project(source);
        Assert(second.Count > 0 && second.All(row => row.RawCaptureId.Length == 0),
            "a second nonempty projection of the same live source must not duplicate the capture identity");
        var other = SyntheticCaptureSource(2, "a50300000012", "[ERROR] synthetic independent source");
        Assert(projector.Project(other).Count(row => row.RawCaptureId == other.RawCaptureId) == 1,
            "a different source owns its own capture identity");

        var released = ProjectShortLivedCaptureSource(projector);
        // The source is created only in a non-inlined method; no queued model is used.
        // Keep the projector itself live so the test cannot pass by collecting its entire table.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        Assert(!released.TryGetTarget(out _), "completed capture source frames must not be retained by a long-lived projector");
        GC.KeepAlive(projector);
        projector.Reset();
        source.Message = "[ERROR] synthetic canonical after reset";
        Assert(projector.Project(source).Count(row => row.RawCaptureId == source.RawCaptureId) == 1,
            "reset clears the still-live source's capture identity before a new run");
    }

    private static LogFrame SyntheticCaptureSource(long seq, string captureId, string message) => new()
    {
        Id = "a50300000001", Seq = seq, TaskName = "capture-lifetime-fixture",
        Message = message, Level = "error", RawCaptureId = captureId,
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<LogFrame> ProjectShortLivedCaptureSource(AgentLogProjector projector)
    {
        var source = SyntheticCaptureSource(3, "a50300000013", "[ERROR] synthetic short lived source");
        Assert(projector.Project(source).Count(row => row.RawCaptureId == source.RawCaptureId) == 1,
            "the collectible source must actually have claimed a capture identity");
        return new WeakReference<LogFrame>(source);
    }

    private static async Task CheckConfigureTasksFailureAfterTransportAsync(string baseDir)
    {
        const string account = "synthetic-gateway-configure-failure";
        const string previousId = "a50100000001";
        const string nextId = "a50100000002";
        using var budget = new CancellationTokenSource(Budget);
        var token = budget.Token;
        using var temp = new ScenarioDirectory(baseDir);
        var key = Convert.ToBase64String(new byte[32]);
        var keyPath = Path.Combine(temp.Path, "agent.key");
        File.WriteAllText(keyPath, key);
        using var server = new AgentSessionServer(0, account, keyPath, _ => { }, "f50101");
        server.Start();
        var projector = new AgentLogProjector(baseDirectory: temp.Path);
        using var gateway = new AgentSessionGateway(server, "loopback", server.BoundPort, logProjector: projector);
        using var agent = new TcpClient();
        var (reader, writer) = await ConnectAgentAsync(agent, server.BoundPort, account, key, 15001, token);
        await WaitUntilAsync(() => gateway.IsOnline, token, "the configured-fault gateway did not become online");

        var previous = new RdpChannelSession(new RdpChannel { Id = "configure-old" }, gateway);
        var current = new RdpChannelSession(new RdpChannel { Id = "configure-new" }, gateway);
        var previousTask = MakeTask("configure-old-task", temp.Path);
        var nextTask = MakeTask("configure-new-task", temp.Path);
        var previousCommand = new RdpCommand { Id = previousId, Tasks = [previousTask] };
        var nextCommand = new RdpCommand { Id = nextId, Tasks = [nextTask], EnableModelLogErrorScreenshot = true };

        Assert(previous.TryWriteCommand(previousId, confirm => gateway.WriteCommand(previousCommand, confirm)),
            "the previous gateway owner must send its command before replacement");
        await ReadCommandAsync(reader, previousId, previousTask.DisplayName, token);

        var previousUpdated = DateTimeOffset.UtcNow;
        writer.Write(new StatusFrame
        {
            Id = previousId,
            Phase = "running",
            Progress = 1,
            Total = 2,
            StatusText = "old status",
            UpdatedAt = previousUpdated.ToString("O"),
        });
        await WaitUntilAsync(() => gateway.TryReadStatus() is { } status &&
            status.CommandId == previousId && status.Phase == "running",
            token, "the previous status did not reach the gateway");

        var originalLibrary = LaunchPresetStore.Library;
        var callbackCount = 0;
        var callbackObservedPreviousStatus = false;
        var gatewaySent = false;
        var sessionSent = true;
        var transportWritten = false;
        try
        {
            LaunchPresetStore.Activate(new LaunchPresetLibrary { Projects = null! });
            sessionSent = current.TryWriteCommand(nextId, confirm =>
            {
                gatewaySent = gateway.WriteCommand(nextCommand, () =>
                {
                    callbackCount++;
                    callbackObservedPreviousStatus = gateway.TryReadStatus() is
                        { CommandId: previousId, Phase: "running" };
                    confirm();
                });
                return gatewaySent;
            }, out transportWritten);
        }
        finally
        {
            LaunchPresetStore.Activate(originalLibrary);
        }

        Assert(callbackCount == 1 && callbackObservedPreviousStatus,
            "onTransportWritten must run before ResetStatus and ConfigureTasks while the previous status is current");
        Assert(!gatewaySent && !sessionSent && transportWritten,
            "a ConfigureTasks exception after transport confirmation must return false and report transportWritten");
        Assert(!string.IsNullOrWhiteSpace(gateway.LastError) &&
               gateway.LastError.Contains("下发指令失败", StringComparison.Ordinal),
            "the post-transport ConfigureTasks failure must be visible through LastError");
        Assert(gateway.TryReadStatus() is null,
            "ResetStatus must clear the previous command status after the transport callback");
        await ReadCommandAsync(reader, nextId, nextTask.DisplayName, token);

        Assert(!previous.ResetStatusIfOwned(previousId),
            "the retired owner must not reset the replacement command");
        previous.ReleaseGatewayOwnership(previousId);

        var lateUpdated = DateTimeOffset.UtcNow;
        writer.Write(new StatusFrame
        {
            Id = previousId,
            Phase = "error",
            StatusText = "late old status",
            UpdatedAt = lateUpdated.ToString("O"),
        });
        writer.Write(new StatusFrame
        {
            Id = nextId,
            Phase = "running",
            Progress = 1,
            Total = 1,
            StatusText = "late new status",
            UpdatedAt = lateUpdated.ToString("O"),
        });
        await WaitUntilAsync(() => gateway.TryReadStatus() is { } status &&
            status.CommandId == nextId && status.Phase == "running",
            token, "the late status for the new command did not reach the gateway");
        var lateStatus = gateway.TryReadStatus()!;
        Assert(lateStatus.CommandId == nextId,
            "a late status frame must be attributed to the new command, not the retired command");

        var tickNow = DateTimeOffset.UtcNow;
        current.Begin(nextId, 1, lateUpdated);
        var currentTick = current.Tick(lateStatus, tickNow, 30);
        previous.Begin(previousId, 1, lateUpdated);
        var previousTick = previous.Tick(lateStatus, tickNow, 30);
        Assert(!currentTick.AwaitingAgent && currentTick.Status?.CommandId == nextId && current.IsActive &&
               previousTick.AwaitingAgent && previousTick.Status?.CommandId == nextId && previous.Phase == "idle",
            "the late status applies only to the new session and cannot mutate the retired session");

        writer.Write(new AckFrame { Id = previousId, Ok = true });
        await WaitUntilAsync(() => server.LastAck is { } ack && ack.Id == previousId && ack.Ok,
            token, "the late ACK of the previous command did not reach the listener");
        Assert(gateway.TryReadAck(nextId) is null && gateway.TryReadAck(previousId) is { Ok: true },
            "the late ACK of the previous command must not satisfy the new command");
        Assert(!previous.ResetStatusIfOwned(previousId) && gateway.TryReadStatus()?.CommandId == nextId,
            "the previous command's late ACK must not reset the new owner");

        writer.Write(new AckFrame { Id = nextId, Ok = true });
        await WaitUntilAsync(() => server.LastAck is { } ack && ack.Id == nextId && ack.Ok,
            token, "the new command ACK did not reach the listener");
        Assert(gateway.TryReadAck(nextId) is { Ok: true } && gateway.TryReadAck(previousId) is null,
            "the replacement command keeps its own ACK state");

        await VerifyDegradedLogAsync(gateway, reader, writer, nextId, nextTask.DisplayName, token);
        Assert(current.ResetStatusIfOwned(nextId),
            "the replacement owner must retain reset ownership after the old reset and release attempts");
        current.ReleaseGatewayOwnership(nextId);
        await VerifyRecoveredLogAsync(current, gateway, reader, writer, "a50100000003", nextTask, token);
    }

    private static async Task CheckResetStatusFailureAfterTransportAsync(string baseDir)
    {
        const string account = "synthetic-gateway-reset-failure";
        const string previousId = "a50200000001";
        const string nextId = "a50200000002";
        const string sentinelKey = "__gateway_reset_fault__";
        using var budget = new CancellationTokenSource(Budget);
        var token = budget.Token;
        using var temp = new ScenarioDirectory(baseDir);
        var key = Convert.ToBase64String(new byte[32]);
        var keyPath = Path.Combine(temp.Path, "agent.key");
        File.WriteAllText(keyPath, key);
        using var server = new AgentSessionServer(0, account, keyPath, _ => { }, "f50201");
        server.Start();
        var projector = new AgentLogProjector(baseDirectory: temp.Path);
        using var gateway = new AgentSessionGateway(server, "loopback", server.BoundPort, logProjector: projector);
        using var agent = new TcpClient();
        var (reader, writer) = await ConnectAgentAsync(agent, server.BoundPort, account, key, 15002, token);
        await WaitUntilAsync(() => gateway.IsOnline, token, "the reset-fault gateway did not become online");

        var previous = new RdpChannelSession(new RdpChannel { Id = "reset-old" }, gateway);
        var current = new RdpChannelSession(new RdpChannel { Id = "reset-new" }, gateway);
        var previousTask = MakeTask("reset-old-task", temp.Path);
        var nextTask = MakeTask("reset-new-task", temp.Path);
        var previousCommand = new RdpCommand { Id = previousId, Tasks = [previousTask] };
        var nextCommand = new RdpCommand { Id = nextId, Tasks = [nextTask], EnableModelLogErrorScreenshot = true };

        Assert(previous.TryWriteCommand(previousId, confirm => gateway.WriteCommand(previousCommand, confirm)),
            "the previous gateway owner must send its command before the reset failure");
        await ReadCommandAsync(reader, previousId, previousTask.DisplayName, token);

        var previousUpdated = DateTimeOffset.UtcNow;
        writer.Write(new StatusFrame
        {
            Id = previousId,
            Phase = "running",
            Progress = 1,
            Total = 2,
            StatusText = "old status",
            UpdatedAt = previousUpdated.ToString("O"),
        });
        await WaitUntilAsync(() => gateway.TryReadStatus() is { } status &&
            status.CommandId == previousId && status.Phase == "running",
            token, "the previous status did not reach the reset-fault gateway");

        var taskPipelinesField = RequireProjectorField(
            "_taskPipelines",
            typeof(Dictionary<string, (ExternalLogPipeline, IReadOnlyList<string>)>));
        var capturedSourcesField = RequireProjectorField("_capturedSources", typeof(ConditionalWeakTable<LogFrame, object>));
        var taskPipelines = (Dictionary<string, (ExternalLogPipeline Pipeline, IReadOnlyList<string>? Keywords)>)
            (taskPipelinesField.GetValue(projector) ?? throw new InvalidOperationException(
                "AgentLogProjector._taskPipelines unexpectedly contained null"));
        var capturedSources = (ConditionalWeakTable<LogFrame, object>)
            (capturedSourcesField.GetValue(projector) ?? throw new InvalidOperationException(
                "AgentLogProjector._capturedSources unexpectedly contained null"));
        // Seed evidence through the real projection path, not by mutating the marker table.
        // The callback and post-reset assertion strongly hold this key, so GC cannot fake a reset.
        var markerFrame = new LogFrame
        {
            Id = previousId, Seq = 1, TaskName = previousTask.DisplayName,
            Message = "[ERROR] synthetic reset marker", Level = "error", RawCaptureId = "marker000001",
        };
        Assert(projector.Project(markerFrame).Any(row => row.RawCaptureId == markerFrame.RawCaptureId) &&
               capturedSources.TryGetValue(markerFrame, out _),
            "the previous live source must establish a real capture marker before injection");
        var resetFault = new OneShotResetFaultAdapter(taskPipelines, sentinelKey);
        var faultPipeline = new ExternalLogPipeline(view: null, maafw: null, adapter: resetFault);
        Assert(taskPipelines.ContainsKey(previousTask.DisplayName),
            "the previous command must configure its task pipeline before the reset fault is armed");
        taskPipelines[previousTask.DisplayName] = (faultPipeline, previousTask.ExternalLogKeywords);
        taskPipelines[sentinelKey] = (
            new ExternalLogPipeline(view: null, maafw: null, adapter: null),
            (IReadOnlyList<string>?)null);

        var callbackCount = 0;
        var callbackObservedPreviousStatus = false;
        var callbackObservedCapturedMarker = false;
        var gatewaySent = false;
        var sessionSent = true;
        var transportWritten = false;
        try
        {
            sessionSent = current.TryWriteCommand(nextId, confirm =>
            {
                gatewaySent = gateway.WriteCommand(nextCommand, () =>
                {
                    callbackCount++;
                    callbackObservedPreviousStatus = gateway.TryReadStatus() is
                        { CommandId: previousId, Phase: "running" };
                    callbackObservedCapturedMarker = capturedSources.TryGetValue(markerFrame, out _);
                    confirm();
                });
                return gatewaySent;
            }, out transportWritten);
        }
        finally
        {
            taskPipelines.Remove(sentinelKey);
        }

        Assert(callbackCount == 1 && callbackObservedPreviousStatus && callbackObservedCapturedMarker,
            "onTransportWritten must run before ResetStatus enters the projector reset");
        Assert(!gatewaySent && !sessionSent && transportWritten,
            "a ResetStatus exception after transport confirmation must return false and report transportWritten");
        Assert(resetFault.ResetCalls == 1 && resetFault.RemovedSentinelOnFirstReset &&
               resetFault.ReinsertedSentinelOnFirstReset && !taskPipelines.ContainsKey(sentinelKey),
            "the one-shot reset fault must trigger on the first projector reset and disarm itself");
        Assert(!string.IsNullOrWhiteSpace(gateway.LastError) &&
               gateway.LastError.Contains("下发指令失败", StringComparison.Ordinal),
            "the post-transport ResetStatus failure must be visible through LastError");
        Assert(!capturedSources.TryGetValue(markerFrame, out _),
            "ResetStatus must clear the strongly held previous source's capture marker before the injected reset failure");
        Assert(taskPipelines.TryGetValue(previousTask.DisplayName, out var retainedPipeline) &&
               ReferenceEquals(retainedPipeline.Pipeline, faultPipeline) &&
               !taskPipelines.ContainsKey(nextTask.DisplayName),
            "ConfigureTasks must not run or replace the previous task pipeline after ResetStatus fails");
        Assert(gateway.TryReadStatus() is null,
            "ResetStatus must clear the previous command status before the projector failure");
        await ReadCommandAsync(reader, nextId, nextTask.DisplayName, token);

        Assert(!previous.ResetStatusIfOwned(previousId),
            "the previous owner must not reset the replacement after ResetStatus failed");
        previous.ReleaseGatewayOwnership(previousId);
        // Deliberately use the retained previous pipeline's task name, with the new command ID.
        await VerifyDegradedLogAsync(gateway, reader, writer, nextId, previousTask.DisplayName, token);
        Assert(resetFault.ProjectCalls == 0, "the degraded command must not invoke a previous task adapter");
        Assert(current.ResetStatusIfOwned(nextId),
            "a post-transport ResetStatus failure must preserve the replacement owner");
        current.ReleaseGatewayOwnership(nextId);
        await VerifyRecoveredLogAsync(current, gateway, reader, writer, "a50200000003", nextTask, token);
    }

    private static async Task VerifyDegradedLogAsync(AgentSessionGateway gateway, AgentFrameReader reader,
        AgentFrameWriter writer, string commandId, string taskName, CancellationToken token)
    {
        long offset = 0;
        for (var sequence = 1; sequence <= 2; sequence++)
        {
            var original = $"[ERROR] synthetic degraded log {sequence}";
            writer.Write(new LogFrame
            {
                Id = commandId, Seq = sequence, TaskName = taskName, Message = original,
                Level = "error", CaptureTail = 7, RawCaptureId = sequence == 1 ? string.Empty : "da7020000001",
                Kind = "TaskDone", Compact = true, IsAbnormal = true,
            });
            RdpLiveLog? observed = null;
            while (observed is null)
            {
                gateway.TryReadLiveLogs(commandId, ref offset, out var rows);
                observed = rows.Find(row => row.ArchiveMessage == original || row.Message.Contains(original));
                if (observed is null) await Task.Delay(10, token);
            }
            Assert(observed.CommandId == commandId && observed.TaskName == taskName && observed.Level == "error" &&
                   observed.ArchiveMessage == original && observed.Message.Length == 0 &&
                   observed.Kind.Length == 0 && !observed.Compact && !observed.IsAbnormal &&
                   observed.AnalysisErrors.Count == 0 && !observed.AnalysisComplete &&
                   observed.AnalysisModelIdentity.Length == 0 && observed.AnalysisModelGeneration == 0 &&
                   observed.CaptureTail == 0 && observed.RawCaptureId.Length == 0 &&
                   observed.CaptureConnectionGeneration is null,
                "degraded logs must retain their source line only, without stale projection, analysis or capture");
        }
        writer.Write(new PingFrame { T = 67 });
        Assert(await reader.ReadFrameAsync(token) is PingFrame { Type: AgentMessageTypes.Pong, T: 67 },
            "the degraded command must not request a new screenshot");
    }

    private static async Task VerifyRecoveredLogAsync(RdpChannelSession owner, AgentSessionGateway gateway,
        AgentFrameReader reader, AgentFrameWriter writer, string commandId, TaskConfig task, CancellationToken token)
    {
        var command = new RdpCommand { Id = commandId, Tasks = [task], EnableModelLogErrorScreenshot = true };
        Assert(owner.TryWriteCommand(commandId, confirm => gateway.WriteCommand(command, confirm)),
            "a later command must reconfigure the projector and leave degraded mode");
        await ReadCommandAsync(reader, commandId, task.DisplayName, token);
        const string original = "[ERROR] synthetic recovered rule failure";
        writer.Write(new LogFrame
        {
            Id = commandId, Seq = 1, TaskName = task.DisplayName, Message = original,
            Level = "error", CaptureTail = 9,
        });
        var capture = await reader.ReadFrameAsync(token) as CaptureLogErrorFrame;
        Assert(capture is { TailToken: 9 } && capture.Id == commandId && capture.TaskName == task.DisplayName &&
               capture.CaptureId.Length != 0, "successful setup restores only the new command's rule capture");
        long offset = 0;
        RdpLiveLog? observed = null;
        while (observed is null)
        {
            gateway.TryReadLiveLogs(commandId, ref offset, out var rows);
            observed = rows.Find(row => row.Message.Contains("synthetic recovered rule failure"));
            if (observed is null) await Task.Delay(10, token);
        }
        Assert(observed.CommandId == commandId && observed.TaskName == task.DisplayName &&
               observed.CaptureTail == 0 && observed.RawCaptureId == capture!.CaptureId,
            "reconfigured projection must emit the fresh capture identity rather than a degraded or stale row");
        owner.ReleaseGatewayOwnership(commandId);
    }

    private sealed class OneShotResetFaultAdapter : IExternalLogAdapter
    {
        private readonly Dictionary<string, (ExternalLogPipeline Pipeline, IReadOnlyList<string>? Keywords)> _taskPipelines;
        private readonly string _sentinelKey;
        private int _resetCalls;
        private int _projectCalls;

        internal OneShotResetFaultAdapter(
            Dictionary<string, (ExternalLogPipeline Pipeline, IReadOnlyList<string>? Keywords)> taskPipelines,
            string sentinelKey)
        {
            _taskPipelines = taskPipelines;
            _sentinelKey = sentinelKey;
        }

        internal int ResetCalls => Volatile.Read(ref _resetCalls);
        internal int ProjectCalls => Volatile.Read(ref _projectCalls);

        internal bool RemovedSentinelOnFirstReset { get; private set; }
        internal bool ReinsertedSentinelOnFirstReset { get; private set; }

        public string Id => "gateway-reset-fault";

        public ExternalLogProjection Project(string rawLine, long nowMs)
        {
            Interlocked.Increment(ref _projectCalls);
            return ExternalLogProjection.Pass;
        }

        public ExternalLogProjection? Tick(long nowMs) => null;

        public void Reset()
        {
            if (Interlocked.Increment(ref _resetCalls) == 1 &&
                _taskPipelines.TryGetValue(_sentinelKey, out var sentinel) &&
                _taskPipelines.Remove(_sentinelKey))
            {
                RemovedSentinelOnFirstReset = true;
                // Removing a Dictionary entry does not invalidate active enumerators on
                // modern .NET. Re-inserting it genuinely changes the enumerator version.
                // The fixture removes this temporary key in its finally block.
                _taskPipelines.Add(_sentinelKey, sentinel);
                ReinsertedSentinelOnFirstReset = true;
            }
        }
    }

    private static FieldInfo RequireProjectorField(string name, Type expectedType)
    {
        var field = typeof(AgentLogProjector).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        if (field is null)
        {
            throw new InvalidOperationException(
                $"AgentLogProjector.{name} no longer exists; update this check to the current projector structure.");
        }
        if (field.FieldType != expectedType)
        {
            throw new InvalidOperationException(
                $"AgentLogProjector.{name} is {field.FieldType}, expected {expectedType}; update the check.");
        }
        return field;
    }

    private static TaskConfig MakeTask(string name, string directory) => new()
    {
        Name = name,
        Enabled = true,
        ScriptPath = Path.Combine(directory, name + ".exe"),
    };

    private static async Task<(AgentFrameReader Reader, AgentFrameWriter Writer)> ConnectAgentAsync(
        TcpClient client, int port, string account, string key, int pid, CancellationToken token)
    {
        await client.ConnectAsync(IPAddress.Loopback, port, token);
        client.SendTimeout = 5_000;
        var stream = client.GetStream();
        var reader = new AgentFrameReader(stream);
        var writer = new AgentFrameWriter(stream);
        var challenge = await reader.ReadFrameAsync(token) as ChallengeFrame
            ?? throw new InvalidOperationException("the fake agent did not receive a challenge");
        var nonce = new byte[32];
        var mac = AgentKeyStore.ComputeMac(key, Convert.FromBase64String(challenge.Nonce), nonce);
        writer.Write(new AuthFrame
        {
            AgentNonce = Convert.ToBase64String(nonce),
            Mac = Convert.ToBase64String(mac),
        });
        writer.Write(new HelloFrame
        {
            User = account,
            AgentVersion = "3.2.10",
            Impl = "rust",
            Pid = pid,
            SessionId = 0,
        });
        if (await reader.ReadFrameAsync(token) is not HelloOkFrame)
        {
            throw new InvalidOperationException("the fake agent did not complete the hello handshake");
        }
        return (reader, writer);
    }

    private static async Task<CommandFrame> ReadCommandAsync(
        AgentFrameReader reader, string expectedId, string expectedTask, CancellationToken token)
    {
        var frame = await reader.ReadFrameAsync(token);
        if (frame is not CommandFrame command || command.Id != expectedId)
        {
            throw new InvalidOperationException(
                $"expected command frame {expectedId}, received {frame?.GetType().Name ?? "EOF"}");
        }
        Assert(command.Tasks.Count == 1 && command.Tasks[0].DisplayName == expectedTask,
            $"the command frame {expectedId} did not carry the expected task");
        return command;
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition, CancellationToken token, string failureMessage)
    {
        while (!condition())
        {
            try
            {
                await Task.Delay(15, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw new TimeoutException(failureMessage);
            }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private sealed class ScenarioDirectory : IDisposable
    {
        public ScenarioDirectory(string baseDirectory)
        {
            Path = System.IO.Path.Combine(baseDirectory, "agent-gateway-fault-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
            }
        }
    }
}
