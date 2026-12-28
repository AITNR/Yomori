using System.Collections.ObjectModel;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Yomori.Models;
using Yomori.Modules.ScriptAdapters;
using Yomori.Modules.ScriptAdapters.Contracts;
using Yomori.Services;

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

if (args.Length > 0 && string.Equals(args[0], "--write-log", StringComparison.OrdinalIgnoreCase))
{
    return WriteSyntheticLog(args);
}

if (args.Length > 0 && string.Equals(args[0], "--observe", StringComparison.OrdinalIgnoreCase))
{
    return ObserveBridge(args);
}

if (args.Length > 0 && string.Equals(args[0], "--replay", StringComparison.OrdinalIgnoreCase))
{
    return ReplayExternalLog(args);
}

using var failureLogs = new TempDirectory();
FailureLog.Configure(failureLogs.Path, Path.Combine(failureLogs.Path, "emergency"));
// One failed load for all differential tests. Keep the real default catalog untouched.
var catalogCause = new InvalidOperationException("password=catalog-private-credential");
var catalogAttempts = 0;
var failedCatalog = ExternalLogAdapterRegistry.CreateCatalogSource(() =>
{
    Interlocked.Increment(ref catalogAttempts);
    throw new TypeInitializationException("catalog-private-type", catalogCause);
});
var tests = new (string Name, Action Run)[]
{
    ("Agent payload identity checks current files and logs an unreadable payload", () => TestAgentPayloadIdentity(failureLogs.Path)),
    ("Agent capability placeholder and takeover", TestAgentCapabilities),
    ("Agent session replacement, pending replies and diagnostic redaction",
        () => TestAgentSessionReplacement(failureLogs.Path).GetAwaiter().GetResult()),
    ("Rule error screenshots keep their live command and connection",
        () => TestModelLogErrorCapture().GetAwaiter().GetResult()),
    ("Legacy MAS tasks keep ordinary protocol and relative mouse",
        TestLegacyMasProtocolCompatibility),
    ("Legacy MAS tasks are rejected by the file bridge before dispatch",
        TestLegacyMasFileBridgeRejection),
    ("Legacy MAS tasks are rejected by the session gateway before dispatch",
        () => TestLegacyMasGatewayRejection().GetAwaiter().GetResult()),
    ("Agent listener startup isolates credential and log callback faults", () => TestAgentManagerStartup(failureLogs.Path)),
    ("Agent gateway continues processing after a statistics sink failure",
        () => TestAgentGatewaySinkFailure(failureLogs.Path).GetAwaiter().GetResult()),
    ("Agent session gateway post-transport faults preserve callback and ownership",
        () => AgentSessionGatewayFaultOrderingChecks.CheckAsync(failureLogs.Path).GetAwaiter().GetResult()),
    ("Agent statistics publication preserves partial results and earlier artifacts", () => TestAgentStatsArtifacts(failureLogs.Path)),
    ("Statistics refresh correlates bridge retries, fallback and malformed history", () => TestStatsRefreshDiagnostics(failureLogs.Path)),
    ("Agent screenshot validation and atomic publication", () => TestAgentShotArtifacts(failureLogs.Path)),
    ("Agent framing distinguishes truncation, invalid UTF-8 and size limits", TestAgentFrameBoundaries),
    ("Mstscax readiness and following events share a bounded pipe reader",
        () => TestMstscaxHostPipe(failureLogs.Path).GetAwaiter().GetResult()),
    ("Frame timing reports isolate and journal a failed callback", () => TestFrameTimingReportFailure(failureLogs.Path)),
    ("Working-set trim waits 18 seconds and coalesces successful connections", WorkingSetTrimChecks.CheckConnectionTiming),
    ("Working-set trim ignores stale connection events and uses their original time", WorkingSetTrimChecks.CheckQueuedConnections),
    ("Working-set trim cancels on disable or exit without reviving queued work", WorkingSetTrimChecks.CheckCancellationAndDisposal),
    ("Working-set trim preserves the legacy setting and default", WorkingSetTrimChecks.CheckConfigCompatibility),
    ("RdpBridge normalized For cache and bounded BOM status", TestRdpBridgeCacheAndStatus),
    ("RDP local address lookup retains DNS failures, repeated count and recovery", () => TestLocalAddressFailureLogs(failureLogs.Path)),
    ("RdpBridge live-log NDJSON protocol", TestRdpBridgeLiveLogs),
    ("RdpBridge reports polling failures, recovery and malformed rows", TestRdpBridgeFailureLogs),
    ("RdpChannelSession isolation and bounded collections", TestRdpChannelSession),
    ("ExternalLogFilter normalization and classification", TestExternalLogFilter),
    ("Catalog initialization failure preserves both registry paths and logs once without private data",
        () => TestCatalogInitializationFailure(failureLogs.Path, failedCatalog)),
    ("External log adapter selection preserves legacy family precedence", () => TestExternalLogSelection(failedCatalog)),
    ("BetterGI catalog reports matching rules and creates independent adapters", TestBetterGICatalog),
    ("March7th, MaaEnd and MAA_bbb catalogs preserve explicit routing and factories", TestRemainingAdapterCatalog),
    ("Catalog freezes input and orders rules across descriptors", TestAdapterCatalogOrder),
    ("Catalog validation rejects conflicting or incomplete descriptors", TestAdapterConflicts),
    ("Extension manifests enforce host compatibility, capabilities and built-in IDs", ExtensionManifestChecks.CheckContract),
    ("Extension resources reject unsafe paths and reparse points", ExtensionManifestChecks.CheckPaths),
    ("Extension package validation preserves the last confirmed snapshot", ExtensionManifestChecks.CheckUpdates),
    ("Raw external log archives preserve byte ranges and reject sequence gaps", RawLogArchiveChecks.Check),
    ("Test-only descriptor and projection, tick and reset failure recovery", TestFixtureAdapter),
    ("External log content probe respects line 32, binding and raw view", () => TestExternalLogProbe(failedCatalog)),
    ("All adapter streams match legacy projections across ticks and resets", () => TestAdapterReplay(failedCatalog)),
    ("BetterGI projects matching panel, node and archive events", TestBetterGIProjection),
    ("BetterGI clock boundaries, explicit reset and stream isolation", TestBetterGILifecycle),
    ("Local tail and agent projection retain their distinct entry hints", TestAdapterEntryPoints),
    ("External log screenshot timing and incremental boundary", TestExternalLogErrorScreenshot),
    ("Rule-owned failures and warnings bypass model rewriting", TaskLogPanelRuleChecks.Check),
    ("Model summaries and history fallback keep rule capture boundaries", TestExternalLogModelSummaryFallback),
    ("Final queue drain clears pending and completed capture state", TestExternalLogFinalQueueDrain),
    ("ExternalLogTail incremental, rotation, partial lines and encoding", TestExternalLogTail),
    ("ExternalLogTail large backlog drains in order across polls", TestExternalLogTailLargeBacklog),
    ("ExternalLogTail oversized lines and bytewise UTF-16/UTF-32", TestExternalLogTailOversizeAndUtf16Utf32),
    ("ExternalLogTail multi-pattern, recursion and carriage-return progress",
        TestExternalLogTailPatternsRecursionAndCarriageReturn),
    ("ExternalLogTail keeps other matches when a pattern fails", TestExternalLogTailInvalidPattern),
    ("ExternalLogTail reports a locked final probe once and records recovery", TestExternalLogUnreadProbe),
    ("ExternalLogProjector panel projection and label map", TestExternalLogProjector),
    ("ExternalLogTail projects real lines end to end", TestExternalLogTailProjectsRealLines),
    ("Log projection filters and restores the full bounded queue", PerformanceRegressionChecks.CheckLogWindow),
    ("History run matching preserves identity, ambiguity and time tolerances", PerformanceRegressionChecks.CheckRunMatching),
    ("History snapshots load only on demand and preserve trend counts", () => PerformanceRegressionChecks.CheckLazyTimeline(failureLogs.Path)),
    ("Archive framing preserves byte offsets and partial records", PerformanceRegressionChecks.CheckArchiveReader),
    ("Log format probe honors block and prefix boundaries", PerformanceRegressionChecks.CheckProbe),
};

var failures = new List<string>();
foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failures.Add($"{test.Name}: {ex.Message}");
        Console.WriteLine($"FAIL {test.Name}: {ex.Message}");
    }
}

Console.WriteLine($"{tests.Length - failures.Count}/{tests.Length} test groups passed.");
if (failures.Count > 0)
{
    Console.Error.WriteLine(string.Join(Environment.NewLine, failures));
    return 1;
}

return 0;

// Fixed results from 6d5a2f8e. A family's path used to win even over the next family's preset.
static void TestExternalLogSelection(Lazy<BuiltInCatalog?> failed)
{
    void Check(string? expected, ExternalLogAdapterHint? hint)
    {
        var current = ExternalLogAdapterRegistry.Select(hint);
        var legacy = ExternalLogAdapterRegistry.Select(hint, failed);
        var label = $"{hint?.PresetId}/{hint?.EntryName}/{hint?.LogPath}/{hint?.LogPattern}";
        Same($"{label} legacy", expected, legacy?.Id);
        Same($"{label} catalog", expected, current?.Id);
        Same($"{label} parser", legacy?.GetType(), current?.GetType());
    }

    const string marchPath = @"D:\March7thAssistant_v2.7\logs\today.log";
    const string bgiPath = "D:/BetterGI_1.2/log/renamed.log";
    Check(null, null);
    Check(null, new());
    Check(null, new() { PresetId = null!, EntryName = null!, LogPath = null!, LogPattern = null! });
    Check(null, new() { PresetId = "  ", EntryName = "  ", LogPath = "  ", LogPattern = "  " });
    Check("m7a", new() { PresetId = " M7A :main" });
    Check("m7a", new() { EntryName = "D:/bin/March7th Launcher.exe" });
    Check("m7a", new() { EntryName = "march7th assistant.EXE" });
    Check("m7a", new() { LogPath = marchPath });
    Check("m7a", new() { LogPath = marchPath, LogPattern = " 20??-??-??.LOG " });
    Check(null, new() { LogPath = marchPath, LogPattern = "*.log" });
    Check(null, new() { PresetId = "m7a2:main", EntryName = "March7th.exe", LogPattern = "20??-??-??.log" });

    Check("bgi", new() { PresetId = " BGI :oneDragon:more " });
    Check("bgi", new() { PresetId = "bgi" });
    Check("bgi", new() { EntryName = @" D:\bin\bEtTeRgI.EXE " });
    Check("bgi", new() { EntryName = "D:/bin/ BetterGI.exe" });
    Check("bgi", new() { LogPath = bgiPath });
    Check("bgi", new() { LogPath = "logs/BETTER-GENSHIN-IMPACT20260202.log" });
    Check("bgi", new() { LogPattern = "custom-Better-Genshin-Impact*.log" });
    Check(null, new() { PresetId = "bgi2:start", EntryName = "BetterGI.exe.bak", LogPath = "Better-GI/log", LogPattern = "BetterGI*.log" });
    Check(null, new() { PresetId = "other:bgi", EntryName = "BetterGI/Launcher.exe" });

    Check("maaend", new() { PresetId = " MaaEnd :autostart" });
    Check("maaend", new() { EntryName = "bin/MAAEND.exe" });
    Check("maaend", new() { LogPath = "MaaEnd-2/debug/maafw.log" });
    Check(null, new() { PresetId = "maaend2", EntryName = "MaaEnd-beta.exe", LogPath = "debug/maafw.log" });
    Check("maabbb", new() { PresetId = " MaaBBB :direct" });
    Check("maabbb", new() { EntryName = "MAB.exe" });
    Check("maabbb", new() { EntryName = "bin/Maa_bbb.exe" });
    Check("maabbb", new() { LogPath = "MAA_bbb_v1/debug/gui.log" });
    Check(null, new() { PresetId = "maabbb2", EntryName = "MFW.exe", LogPath = "debug/gui.log" });
    Check("maaend", new() { PresetId = "maabbb:direct", LogPath = "debug/MAAFW.log", LogPattern = "gui.log" });
    Check("maaend", new() { EntryName = "mab.exe", LogPattern = "maa.log" });
    Check("maabbb", new() { EntryName = "mab.exe", LogPattern = "gui.log;maafw.log" });
    Check("maabbb", new() { LogPath = "Maa_bbb/debug", LogPattern = "MAA.LOG; GUI.log" });
    Check("maaend", new() { LogPath = @"D:\Maa_bbb\debug\Maa.log", LogPattern = "gui.log;maafw.log" });
    Check("maaend", new() { PresetId = "maabbb", LogPath = "debug/gui.log", LogPattern = "maafw.log" });
    Check("maabbb", new() { PresetId = "maabbb", LogPath = "debug/maafw.log.bak" });
    Check(null, new() { EntryName = "MFW.exe", LogPath = "debug/maafw.log", LogPattern = "maa.log" });

    Check("m7a", new() { PresetId = "bgi:start", LogPath = marchPath });
    Check("m7a", new() { PresetId = "m7a:main", LogPath = bgiPath });
    Check("m7a", new() { EntryName = "BetterGI.exe", LogPath = marchPath });
    Check("m7a", new() { EntryName = "March7th Launcher.exe", LogPattern = "better-genshin-impact*.log" });
    Check("bgi", new() { PresetId = "bgi:start", LogPath = marchPath, LogPattern = "*.log" });
    Check("bgi", new() { PresetId = "bgi:start", EntryName = "BetterGI.exe", LogPath = bgiPath });
    Check("bgi", new() { PresetId = "maaend:autostart", EntryName = "Maa_bbb.exe", LogPath = bgiPath });
    Check("bgi", new() { PresetId = "maabbb:direct", EntryName = "BetterGI.exe", LogPath = "MaaEnd/maa.log" });
    Check("maaend", new() { PresetId = "maabbb:direct", LogPath = "MaaEnd/gui.log" });
    Check("maaend", new() { PresetId = "maaend", EntryName = "Maa_bbb.exe", LogPattern = "gui.log" });
    Check("maaend", new() { PresetId = "maabbb", EntryName = "MaaEnd.exe", LogPattern = "gui.log" });
    Check("bgi", new() { PresetId = "maabbb", LogPath = "BetterGI/maafw.log" });
    Check("m7a", new() { PresetId = "maaend", EntryName = "mab.exe", LogPath = marchPath });

    // Cross each real preset, entry and directory with both log filenames, including absent hints.
    string[] ids = ["m7a", "bgi", "maaend", "maabbb", ""];
    string[] entries = ["March7th Assistant.exe", "BetterGI.exe", "MaaEnd.exe", "mab.exe", ""];
    string[] folders = ["March7thAssistant_v2", "BetterGI", "MaaEnd", "Maa_bbb", "unknown"];
    for (var preset = 0; preset < ids.Length; preset++)
    for (var entry = 0; entry < entries.Length; entry++)
    for (var folder = 0; folder < folders.Length; folder++)
    foreach (var file in new[] { "gui.log", "maafw.log" })
    {
        var winner = ids[Math.Min(preset, Math.Min(entry, folder))];
        if (winner == "maabbb" && file == "maafw.log") winner = "maaend";
        Check(winner.Length == 0 ? null : winner, new()
        {
            PresetId = ids[preset], EntryName = entries[entry], LogPath = $"{folders[folder]}/debug/{file}",
        });
    }
}

static int WriteSyntheticLog(string[] args)
{
    if (args.Length != 3 || string.IsNullOrWhiteSpace(args[1]) || string.IsNullOrWhiteSpace(args[2]))
    {
        Console.Error.WriteLine("Usage: --write-log <path> <label>");
        return 2;
    }

    var path = Path.GetFullPath(args[1]);
    var label = args[2];
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);

    using var writer = new StreamWriter(
        new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
        new UTF8Encoding(false));
    for (var i = 1; i <= 15; i++)
    {
        writer.WriteLine($"[INFO] {label}-{i} 中文正文");
        writer.Flush();
        Thread.Sleep(200);
    }

    writer.WriteLine($"[INFO] {label}-FINAL");
    writer.Flush();
    Console.WriteLine($"WROTE path={path} label={label} rows=16");
    return 0;
}

static int ObserveBridge(string[] args)
{
    if (args.Length != 4 || !int.TryParse(args[3], out var expectedTaskCount) || expectedTaskCount < 0)
    {
        Console.Error.WriteLine("Usage: --observe <bridgeDir> <commandId> <expected task count>");
        return 2;
    }

    var bridge = new RdpBridge(args[1]);
    var session = new RdpChannelSession(null, bridge);
    session.Begin(args[2], expectedTaskCount, DateTimeOffset.Now);
    var observed = new List<RdpLiveLog>();
    var taskDoneCount = 0;
    var finishedCount = 0;
    var extLogEventCount = 0;
    var seenEventSeq = new HashSet<long>();
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
    var completed = false;

    while (DateTime.UtcNow < deadline)
    {
        var status = bridge.TryReadStatus();
        if (status is not null && string.Equals(status.CommandId, args[2], StringComparison.Ordinal))
        {
            var tick = session.Tick(status, DateTimeOffset.Now, 90);
            foreach (var ev in tick.NewEvents)
            {
                if (ev.Kind == RdpEventKinds.TaskDone)
                {
                    taskDoneCount++;
                }
                else if (ev.Kind == RdpEventKinds.Finished)
                {
                    finishedCount++;
                }
            }

            foreach (var ev in status.Events)
            {
                if (ev.Kind == RdpEventKinds.ExternalLog && seenEventSeq.Add(ev.Seq))
                {
                    extLogEventCount++;
                }
            }

            if (tick.SawFinished || status.Phase is "done" or "stopped" or "error")
            {
                completed = true;
            }
        }

        observed.AddRange(session.ConsumeLiveLogs());
        if (completed)
        {
            break;
        }

        Thread.Sleep(200);
    }

    var finalSeen = observed.Any(log => log.Message.Contains("FINAL", StringComparison.Ordinal));
    var ordinaryEventsOk = taskDoneCount == expectedTaskCount && finishedCount == 1;
    var success = completed && observed.Count > 0 && finalSeen && ordinaryEventsOk && extLogEventCount == 0;
    Console.WriteLine(
        $"OBSERVE completed={completed} observed={observed.Count} final={finalSeen} " +
        $"task_done={taskDoneCount}/{expectedTaskCount} finished={finishedCount}/1 ext_log={extLogEventCount} " +
        $"result={(success ? "PASS" : "FAIL")}");
    return success ? 0 : 1;
}

static void TestRdpBridgeLiveLogs()
{
    using var temp = new TempDirectory();
    var bridge = new RdpBridge(temp.Path);
    const string commandId = "cmd-中文-1";
    var first = new RdpLiveLog
    {
        Seq = 1,
        Time = "12:00:01",
        TaskName = "BetterGI",
        Message = "中文第一行\n第二行",
        Level = "info",
    };
    var second = new RdpLiveLog
    {
        Seq = 2,
        Time = "12:00:02",
        TaskName = "MaaEnd",
        Message = "任务完成",
        Level = "warn",
        IsAbnormal = true,
    };

    Assert(bridge.AppendLiveLogBatch(commandId, new[] { first, second }), "append initial batch");
    var offset = 0L;
    Assert(bridge.TryReadLiveLogs(commandId, ref offset, out var read), "read initial batch");
    Equal(2, read.Count, "initial row count");
    Equal(commandId, read[0].CommandId, "command id is assigned on append");
    Equal(first.Message, read[0].Message, "newline-containing message survives JSON round trip");
    Equal(second.Message, read[1].Message, "Chinese message survives JSON round trip");

    Assert(bridge.TryReadLiveLogs(commandId, ref offset, out var duplicateRead), "repeat read");
    Equal(0, duplicateRead.Count, "incremental read does not duplicate rows");

    var path = bridge.LiveLogPath(commandId);
    var half = new RdpLiveLog { CommandId = commandId, Seq = 3, Message = "半行恢复" };
    var halfJson = JsonSerializer.Serialize(half);
    File.AppendAllText(path, halfJson[..(halfJson.Length / 2)], new UTF8Encoding(false));
    Assert(bridge.TryReadLiveLogs(commandId, ref offset, out var incomplete), "read incomplete row");
    Equal(0, incomplete.Count, "incomplete JSON row is held at the byte offset");
    File.AppendAllText(path, halfJson[(halfJson.Length / 2)..] + "\n", new UTF8Encoding(false));
    Assert(bridge.TryReadLiveLogs(commandId, ref offset, out var recovered), "read completed row");
    Equal(1, recovered.Count, "completed half row is recovered");
    Equal("半行恢复", recovered[0].Message, "recovered message");

    File.AppendAllText(path, "{not-json}\n", new UTF8Encoding(false));
    var wrongCommand = JsonSerializer.Serialize(new RdpLiveLog
    {
        CommandId = "other-command",
        Seq = 99,
        Message = "不应出现",
    });
    File.AppendAllText(path, wrongCommand + "\n", new UTF8Encoding(false));
    File.AppendAllText(path, JsonSerializer.Serialize(new RdpLiveLog
    {
        CommandId = commandId,
        Seq = 4,
        Message = "坏行之后仍可读",
    }) + "\n", new UTF8Encoding(false));
    Assert(bridge.TryReadLiveLogs(commandId, ref offset, out var afterBadRows), "read after malformed rows");
    Equal(1, afterBadRows.Count, "malformed and wrong-command rows are filtered without blocking");
    Equal("坏行之后仍可读", afterBadRows[0].Message, "valid row after malformed rows");

    File.WriteAllText(path, JsonSerializer.Serialize(new RdpLiveLog
    {
        CommandId = commandId,
        Seq = 5,
        Message = "截断后重新开始",
    }) + "\n", new UTF8Encoding(false));
    Assert(bridge.TryReadLiveLogs(commandId, ref offset, out var afterTruncate), "read after truncation");
    Equal(1, afterTruncate.Count, "file truncation resets the byte cursor");
    Equal("截断后重新开始", afterTruncate[0].Message, "row after truncation");

    Assert(!bridge.TryReadLiveLogs("missing", ref offset, out var missing), "missing command file reports unavailable input");
    Equal(0, missing.Count, "missing command file yields no rows");
}

static void TestLocalAddressFailureLogs(string logDirectory)
{
    const string id = "18db25c092e1";
    const string privateHost = "private-dns-fixture-host";
    IPAddress[] Fail(string name)
    {
        Equal(privateHost, name, "the lookup receives the local machine name");
        throw new SocketException(11001);
    }

    for (var attempt = 0; attempt < 2; attempt++)
        Assert(RdpTargets.EnumerateLocalAddresses(() => privateHost, Fail, id).Count == 0, "a failed lookup yields an empty address list");
    var addresses = RdpTargets.EnumerateLocalAddresses(() => privateHost, _ => [IPAddress.Parse("192.0.2.27")], id);
    Assert(RdpTargets.IsLocal("127.0.0.2:3390", privateHost, Array.Empty<string>()), "loopback remains local without a DNS result");
    Assert(RdpTargets.IsLocal("192.0.2.27:3390", privateHost, addresses), "a recovered lookup supplies verified local addresses");
    var journal = ReadFailureJournal(logDirectory);
    Equal(1, journal.Count(line => line.Contains($"rdp-target.local-addresses ") && line.Contains($" {id} ") &&
        line.Contains("native=11001")), "the first failed DNS call logs the original Winsock error");
    Assert(journal.Any(line => line.Contains("rdp-target.local-addresses-recovered ") && line.Contains($" {id} ") &&
        line.Contains("native=11001 count=2")), "recovery preserves the original code and repeat count");
    Assert(journal.All(line => !line.Contains(privateHost)), "the DNS name is excluded from the failure log");
}

static void TestRdpBridgeCacheAndStatus()
{
    using var temp = new TempDirectory();
    var equivalentPath = Path.Combine(temp.Path, "bridge", "..", "bridge") + "   ";
    var first = RdpBridge.For(equivalentPath);
    var second = RdpBridge.For(Path.GetFullPath(Path.Combine(temp.Path, "bridge")));
    Assert(ReferenceEquals(first, second), "normalized equivalent bridge paths reuse the active cached instance");
    Directory.CreateDirectory(first.BridgeDir);

    var statusJson = JsonSerializer.Serialize(new RdpStatus
    {
        CommandId = "bom-status",
        Phase = "running",
        StatusText = "BOM 可读",
    });
    File.WriteAllText(first.StatusPath, statusJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    var status = first.TryReadStatus();
    Assert(status is not null, "UTF-8 BOM status is readable");
    Equal("bom-status", status!.CommandId, "BOM status command id survives read");
    Equal("BOM 可读", status.StatusText, "BOM status text survives read");

    File.WriteAllBytes(first.StatusPath, Encoding.UTF8.GetBytes("{\"CommandId\":\"oversized\",\"Padding\":\"" +
        new string('x', 1024 * 1024) + "\"}"));
    Assert(new FileInfo(first.StatusPath).Length > 1024 * 1024, "oversized status fixture exceeds the one MiB boundary");
    Assert(first.TryReadStatus() is null, "status over one MiB is rejected");
}

void TestRdpBridgeFailureLogs()
{
    using var temp = new TempDirectory();
    var bridge = new RdpBridge(temp.Path);
    const string commandId = "102030405060";
    const string privatePayload = "private-bridge-payload";
    const string wrongCommandId = "foreign-command-private";
    IRdpChannelGateway gateway = bridge;
    string Journal() => string.Concat(Directory.EnumerateFiles(Path.Combine(failureLogs.Path, "failures"), "*.log")
        .Select(path => File.ReadAllText(path)));

    Assert(gateway.TryReadStatus(commandId) is null, "a missing status file is idle");
    bridge.ResetStatus(commandId);
    using (File.Open(bridge.StatusPath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        Assert(gateway.TryReadStatus(commandId) is null, "locked status cannot be read");
        Assert(gateway.TryReadStatus(commandId) is null, "a second locked read remains unavailable");
    }
    Equal(commandId, gateway.TryReadStatus(commandId)?.CommandId, "status read resumes after unlocking");

    var livePath = bridge.LiveLogPath(commandId);
    using (var stream = File.Create(livePath))
    {
        stream.Write(Encoding.UTF8.GetBytes(
            $"{{{privatePayload}}}\n\nnull\n{{\"CommandId\":\"{wrongCommandId}\",\"Message\":\"foreign\"}}\n"));
        stream.Write(Encoding.UTF8.GetBytes($"{{\"CommandId\":\"{commandId}\",\"Message\":\""));
        stream.WriteByte(0xFF);
        stream.Write("\"}\n"u8);
    }
    Assert(bridge.AppendLiveLogBatch(commandId, new[] { new RdpLiveLog { Seq = 1, Message = privatePayload } }),
        "append to fixture after the malformed line");
    var offset = 0L;
    Assert(bridge.TryReadLiveLogs(commandId, ref offset, out var rows), "malformed row does not block reading");
    Equal(privatePayload, rows.Single().Message, "valid row is delivered after the malformed line");
    Equal(new FileInfo(livePath).Length, offset, "rejected complete rows do not block the read cursor");
    File.WriteAllText(livePath, string.Empty);
    Assert(bridge.TryReadLiveLogs(commandId, ref offset, out rows) && offset == 0 && rows.Count == 0,
        "a truncated file resets the cursor and produces no lines");

    var journal = Journal();
    var ownRows = journal.Split('\n').Where(line => line.Contains($" {commandId} ", StringComparison.Ordinal)).ToArray();
    Equal(1, ownRows.Count(line => line.Contains(" rdp-bridge.read-status ")), "one first failure is recorded across repeated status attempts");
    Assert(ownRows.Any(line => line.Contains(" rdp-bridge.read-status-recovered ") &&
        line.Contains("hresult=0x80070020") && line.Contains(" count=10 ")), "status recovery counts all ten failed reads and keeps the original code");
    foreach (var stage in new[] { "invalid-live-log-rows", "invalid-live-log-encoding", "empty-live-log-records", "live-log-command-mismatch" })
        Assert(ownRows.Any(line => line.Contains($" rdp-bridge.{stage} ") && line.Contains(" count=1")), $"{stage} keeps the command ID and count");
    Assert(ownRows.Any(line => line.Contains(" rdp-bridge.live-log-offset-reset ") && line.Contains($" {commandId} 2 warning")),
        "the diagnostic distinguishes an offset beyond current file length");
    Assert(!journal.Contains(privatePayload, StringComparison.Ordinal) && !journal.Contains(wrongCommandId, StringComparison.Ordinal) &&
        !journal.Contains(temp.Path, StringComparison.OrdinalIgnoreCase),
        "fault journal excludes payload and bridge path");
}

void TestExternalLogUnreadProbe()
{
    using var temp = new TempDirectory();
    var file = Path.Combine(temp.Path, "private-probe-name.log");
    File.WriteAllText(file, "private-probe-payload\n");
    using var tail = new ExternalLogTail(file, null, ExternalLogEncodings.Utf8,
        followTail: false, view: ExternalLogViews.Raw);
    Equal(1, tail.Poll(null).Count, "consume the complete line");
    Assert(!tail.HasUnreadData, "initial probe is at end of file");
    using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        Assert(tail.HasUnreadData && tail.HasUnreadData, "locked probes conservatively request another bounded drain");
    }
    Assert(!tail.HasUnreadData, "the probe recovers when the lock goes away");
    var journal = Directory.EnumerateFiles(Path.Combine(failureLogs.Path, "failures"), "*.log")
        .SelectMany(File.ReadLines).ToArray();
    Equal(1, journal.Count(line => line.Contains("[failure-v1] external-log-tail.probe-unread ")), "first probe failure only");
    var recovered = journal.Single(line => line.Contains("[failure-v1] external-log-tail.probe-unread-recovered "));
    Assert(recovered.Contains(" count=2 "), "recovery summarizes both attempts");
    Assert(!journal.Any(line => line.Contains("private-probe-") || line.Contains(temp.Path, StringComparison.OrdinalIgnoreCase)),
        "diagnostics exclude file name, directory and original text");
}

void TestExternalLogTailInvalidPattern()
{
    using var temp = new TempDirectory();
    File.WriteAllText(Path.Combine(temp.Path, "valid.log"), "retained line\n");
    const string privatePattern = "private-pattern-\0*.bad";
    using var tail = new ExternalLogTail(temp.Path, privatePattern + ";*.log", ExternalLogEncodings.Utf8,
        followTail: false, view: ExternalLogViews.Raw);
    Equal("retained line", tail.Poll(null).Single().Text, "a valid pattern still produces rows");
    var journal = string.Concat(Directory.EnumerateFiles(Path.Combine(failureLogs.Path, "failures"), "*.log")
        .Select(path => File.ReadAllText(path)));
    Assert(journal.Contains("external-log-tail.enumerate", StringComparison.Ordinal), "failed pattern is logged");
    Assert(!journal.Contains("private-pattern", StringComparison.Ordinal), "fault journal excludes the pattern");
}

static void TestRdpChannelSession()
{
    using var temp = new TempDirectory();
    var bridge = new RdpBridge(temp.Path);
    var session = new RdpChannelSession(null, bridge);
    session.Begin("session-a", total: 1, DateTimeOffset.UtcNow);
    session.SetEventLineLimit(20);

    for (var i = 1; i <= RdpChannelSession.MaxExternalLogLines + 20; i++)
    {
        Assert(bridge.AppendLiveLogBatch("session-a", new[]
        {
            new RdpLiveLog { CommandId = "session-a", Seq = i, Message = $"日志-{i}" },
        }), $"append live row {i}");
    }

    var ordinaryEvents = new List<RdpTaskEvent>();
    for (var i = 1; i <= 23; i++)
    {
        ordinaryEvents.Add(new RdpTaskEvent
        {
            Seq = i,
            Kind = RdpEventKinds.Log,
            Message = $"ordinary-{i}",
        });
    }

    ordinaryEvents.Add(new RdpTaskEvent { Seq = 24, Kind = RdpEventKinds.TaskDone, Message = "task_done" });
    ordinaryEvents.Add(new RdpTaskEvent { Seq = 25, Kind = RdpEventKinds.Finished, Message = "finished" });
    var ordinary = new RdpStatus
    {
        CommandId = "session-a",
        Phase = "done",
        UpdatedAt = DateTimeOffset.UtcNow.ToString("o"),
        Events = ordinaryEvents,
    };
    var tick = session.Tick(ordinary, DateTimeOffset.UtcNow, 30);
    var consumed = session.ConsumeLiveLogs();
    Equal(RdpChannelSession.MaxExternalLogLines, session.ExternalLogs.Count, "live-log collection is bounded");
    Equal(20, session.Events.Count, "ordinary event collection has its independent capacity");
    Equal(25, tick.NewEvents.Count, "ordinary events remain independent of live-log volume");
    Equal(RdpEventKinds.TaskDone, tick.NewEvents[^2].Kind, "task_done remains an ordinary event");
    Equal(RdpEventKinds.Finished, tick.NewEvents[^1].Kind, "finished event survives live-log volume");
    Equal(220, consumed.Count, "all new live rows are consumed in one pass");
    Equal("日志-21", session.ExternalLogs[0].Message, "old live rows are evicted only from live collection");
    Equal("日志-220", session.ExternalLogs[^1].Message, "newest live row is retained");
    Equal(0, session.ConsumeLiveLogs().Count, "session incremental consumption does not duplicate rows");

    session.Begin("session-b", total: 1, DateTimeOffset.UtcNow);
    Assert(bridge.AppendLiveLogBatch("session-a", new[]
    {
        new RdpLiveLog { CommandId = "session-a", Seq = 220, Message = "旧指令日志" },
    }), "append old command after reset");
    Assert(bridge.AppendLiveLogBatch("session-b", new[]
    {
        new RdpLiveLog { CommandId = "session-b", Seq = 1, Message = "新指令日志" },
    }), "append new command after reset");
    var isolated = session.ConsumeLiveLogs();
    Equal(1, isolated.Count, "new command consumes only its own stream");
    Equal("新指令日志", isolated[0].Message, "command reset prevents old stream leakage");
}

static void TestExternalLogFilter()
{
    var parsed = ExternalLogFilter.Parse("2026-10-17 12:00:00 [ERROR] 中文\u001b[31m故障\u001b[0m", new[] { "故障" });
    Equal("2026-10-17 12:00:00 [ERROR] 中文故障", parsed.Text, "ANSI/control characters are removed");
    Equal(ExternalLogLevel.Error, parsed.Level, "bracket error level is classified");
    Assert(parsed.KeywordHit, "keyword hit is detected");

    var warning = ExternalLogFilter.Parse("12:00:01 | WARN | 连接超时", Array.Empty<string>());
    Equal(ExternalLogLevel.Warn, warning.Level, "pipe warning level is classified");
    var info = ExternalLogFilter.Parse("2026-10-17 12:00:02 INFO ready", Array.Empty<string>());
    Equal(ExternalLogLevel.Info, info.Level, "timestamp bare info level is classified");
    var bodyOnlyError = ExternalLogFilter.Parse("normal message: error-like text", Array.Empty<string>());
    Equal(ExternalLogLevel.Unknown, bodyOnlyError.Level, "body text does not become a level");
    Assert(ExternalLogFilter.NormalizeLine("a\n\r  b") == "a b", "line breaks and whitespace are normalized");
}

static void TestExternalLogErrorScreenshot()
{
    static void AssertNoCaptureState(ExternalLogTail current, IEnumerable<ExternalLogLine> rows, string message)
    {
        var settled = rows.ToArray();
        Assert(current.RawErrorCaptureId.Length == 0 &&
            settled.All(line => !line.CanCaptureError && line.ErrorCaptureId.Length == 0) &&
            settled.All(line => line.CanCaptureError == (line.ErrorCaptureId.Length != 0)),
            message);
    }

    long? previous = null;
    foreach (var second in new[] { 0, 5, 10, 16 })
    {
        var now = second * 1000L;
        Equal(second is 0 or 16, ExternalLogFilter.StartsScreenshotErrorGroup(previous, now), "adjacent error grouping");
        previous = now;
    }

    var path = Path.GetTempFileName();
    try
    {
        foreach (var followTail in new[] { false, true })
        {
            File.WriteAllText(path, "[ERROR] 历史错误\n历史半行");
            using var tail = new ExternalLogTail(path, null, ExternalLogEncodings.Utf8, followTail,
                trackCaptureBaseline: true);
            File.AppendAllText(path, "[ERROR] 历史续行\n");
            var lines = tail.Poll(null);
            if (!followTail) { Assert(lines.Any(line => line.Text.Contains("历史错误")), "history remains visible"); }
            Assert(tail.RawErrorCaptureId.Length == 0 && lines.All(line =>
                    !line.CanCaptureError && line.ErrorCaptureId.Length == 0),
                "old bytes and old half-line are ineligible and carry no rule capture id");
            File.AppendAllText(path, "[INFO] 本轮半行");
            var incompleteRows = tail.Poll(null);
            Assert(incompleteRows.Count == 0 && tail.RawErrorCaptureId.Length == 0,
                "incomplete new line is held without capture eligibility");
            File.AppendAllText(path, "\n");
            var infoRows = tail.Poll(null);
            Assert(tail.RawErrorCaptureId.Length == 0 &&
                infoRows.Any(line => line.Text.Contains("本轮半行", StringComparison.Ordinal)) &&
                infoRows.All(line => !line.CanCaptureError && line.ErrorCaptureId.Length == 0),
                "a complete INFO row is visible but the raw rule does not capture it");
            File.AppendAllText(path, "[INFO] talk about ERROR\n");
            var ordinaryRows = tail.Poll(null);
            Equal(string.Empty, tail.RawErrorCaptureId, "a severity word in ordinary text is not an error header");
            Assert(ordinaryRows.Any(line => line.Text.Contains("talk about ERROR", StringComparison.Ordinal)) &&
                ordinaryRows.All(line => !line.CanCaptureError && line.ErrorCaptureId.Length == 0),
                "ordinary text does not inherit screenshot eligibility");
            File.AppendAllText(path, "[ERROR] 本轮错误\n");
            var errorRows = tail.Poll(null);
            var rawError = errorRows.Single(line => line.Text.Contains("本轮错误", StringComparison.Ordinal));
            Assert(tail.RawErrorCaptureId.Length == 12 && rawError.CanCaptureError &&
                rawError.ErrorCaptureId == tail.RawErrorCaptureId,
                "a fresh rule error supplies the mandatory screenshot identifier");
            File.WriteAllText(path, "[ERR] 轮转\n");
            var rotated = tail.Poll(null);
            Assert(tail.RawErrorCaptureId.Length == 12 && rotated.Any(line => line.CanCaptureError &&
                line.ErrorCaptureId == tail.RawErrorCaptureId), "the rotated raw error keeps its screenshot identifier");
            File.AppendAllText(path, "[ERROR] 收尾");
            var final = tail.Drain(null);
            Assert(final.Any(line => line.Text.Contains("收尾")), "final drain emits an incomplete line");
            AssertNoCaptureState(tail, final,
                "final drain clears the raw capture id and every row capture flag and identifier together");
        }

        File.WriteAllText(path, "[ERROR] 历史错误\n");
        using var modelTail = new ExternalLogTail(path, null, ExternalLogEncodings.Utf8, followTail: false,
            trackCaptureBaseline: true, captureModelErrors: true);
        File.AppendAllText(path, "[WARN] 本轮普通行\n");
        var ordinaryModelRows = modelTail.Poll(null);
        Assert(modelTail.RawErrorCaptureId.Length == 0 && ordinaryModelRows.All(line =>
                !line.CanCaptureError && line.ErrorCaptureId.Length == 0),
            "legacy captureModelErrors mode does not make ordinary rows eligible");
        File.AppendAllText(path, "[ERROR] 本轮错误\n");
        var modelRows = modelTail.Poll(null);
        var modelError = modelRows.Single(line => line.Text.Contains("本轮错误", StringComparison.Ordinal));
        Assert(modelTail.RawErrorCaptureId.Length == 12 && modelError.CanCaptureError &&
            modelError.ErrorCaptureId == modelTail.RawErrorCaptureId,
            "legacy captureModelErrors mode still uses the raw rule and its capture id");
    }
    finally { File.Delete(path); }
}

static void TestExternalLogModelSummaryFallback()
{
    var panel = new TaskLogPanel(_ => Task.FromResult<int?>(5));
    var modelPlain = panel.Prepare(new ExternalLogLine
    {
        Text = "[WARN] 连接超时",
        Raw = "[WARN] 连接超时",
        Level = ExternalLogLevel.Warn,
    }, "model-summary").GetAwaiter().GetResult();
    Assert(modelPlain.Text == "⚠ 连接超时" && modelPlain.AnalysisComplete &&
        !modelPlain.CanCaptureError && modelPlain.ErrorCaptureId.Length == 0,
        "a model summary cannot mint a screenshot token on an ordinary row");

    var modelRule = panel.Prepare(new ExternalLogLine
    {
        Text = "[ERROR] 连接超时",
        Raw = "[ERROR] 连接超时",
        Level = ExternalLogLevel.Error,
        CanCaptureError = true,
        ErrorCaptureId = "rule-1234567",
    }, "model-rule").GetAwaiter().GetResult();
    Assert(modelRule.Text == "⚠ 连接超时" && modelRule.AnalysisComplete &&
        modelRule.CanCaptureError && modelRule.ErrorCaptureId == "rule-1234567",
        "a model summary preserves only the existing rule screenshot identity");

    var original = new ExternalLogLine
    {
        Text = "规则行",
        NodeText = "规则归档",
        Raw = "[ERROR] 规则错误",
        Level = ExternalLogLevel.Error,
        CanCaptureError = true,
        ErrorCaptureId = "rule-1234567",
    };
    var summary = new ExternalLogLine
    {
        Text = "模型摘要",
        NodeText = "历史归档",
        Raw = original.Raw,
        Level = original.Level,
        AnalysisErrors = [new AnalyzedTaskError("模型确认异常", "12:00:00")],
        AnalysisComplete = true,
    };
    var queue = new TaskLogQueue<ExternalLogLine>();
    queue.Add("summary", original, Task.FromResult(summary), "model-summary");
    ExternalLogLine? emitted = null;
    queue.Drain((_, line) => { emitted = line; });
    Assert(emitted is not null && emitted.Text == summary.Text && emitted.ArchiveText == summary.ArchiveText &&
        emitted.AnalysisErrors.Count == 1 && emitted.AnalysisComplete &&
        !emitted.CanCaptureError && emitted.ErrorCaptureId.Length == 0,
        "model summaries and historical archive text stay visible without setting a screenshot token");

    var stale = new ExternalLogLine
    {
        Text = "过时模型摘要",
        NodeText = "过时归档",
        Raw = original.Raw,
        Level = original.Level,
        AnalysisModelIdentity = "old-model",
        AnalysisModelGeneration = 1,
        AnalysisComplete = true,
        CanCaptureError = false,
    };
    var staleQueue = new TaskLogQueue<ExternalLogLine>();
    staleQueue.Add("stale", original, Task.FromResult(stale), "stale-model");
    emitted = null;
    staleQueue.Drain((_, line) => { emitted = line; });
    Assert(ReferenceEquals(original, emitted) && emitted!.CanCaptureError &&
        emitted.ErrorCaptureId == original.ErrorCaptureId,
        "a stale model result falls back to the rule row without changing its capture identity");

    var failedQueue = new TaskLogQueue<ExternalLogLine>();
    failedQueue.Add("failed", original,
        Task.FromException<ExternalLogLine>(new InvalidOperationException("model failed")), "failed-model");
    emitted = null;
    failedQueue.Drain((_, line) => { emitted = line; });
    Assert(ReferenceEquals(original, emitted) && emitted!.ArchiveText == original.ArchiveText &&
        emitted.CanCaptureError == original.CanCaptureError && emitted.ErrorCaptureId == original.ErrorCaptureId,
        "a failed model call falls back to the rule row without minting a screenshot token");
}

static void TestExternalLogFinalQueueDrain()
{
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
    var panel = new TaskLogPanel(_ =>
    {
        started.TrySetResult();
        return release.Task;
    });
    var pendingOriginal = new ExternalLogLine
    {
        Text = "规则错误待分类",
        NodeText = "规则错误归档",
        Raw = "[ERROR] 规则错误待分类",
        Level = ExternalLogLevel.Error,
        CanCaptureError = true,
        ErrorCaptureId = "pending-1234",
    };
    var pending = panel.Prepare(pendingOriginal, "pending-final");
    started.Task.GetAwaiter().GetResult();
    Assert(!pending.IsCompleted, "the real panel classifier is still pending before the final drain");

    var completedOriginal = new ExternalLogLine
    {
        Text = "已完成模型原始行",
        NodeText = "已完成模型原始归档",
        Raw = "[ERROR] 已完成模型错误",
        Level = ExternalLogLevel.Error,
        CanCaptureError = true,
        ErrorCaptureId = "completed-original-1234",
    };
    var completed = new ExternalLogLine
    {
        Text = "已完成模型摘要",
        NodeText = "已完成模型归档",
        Raw = completedOriginal.Raw,
        Level = completedOriginal.Level,
        AnalysisErrors = [new AnalyzedTaskError("模型确认异常", "12:00:01")],
        AnalysisComplete = true,
        CanCaptureError = true,
        ErrorCaptureId = "completed-result-1234",
    };
    var direct = new ExternalLogLine
    {
        Text = "普通直接行",
        NodeText = "普通直接归档",
        Raw = "[ERROR] 直接错误",
        Level = ExternalLogLevel.Error,
        CanCaptureError = true,
        ErrorCaptureId = "direct-123456",
    };
    var analyzePanel = new TaskLogQueue<ExternalLogLine>();
    analyzePanel.Add("pending", pendingOriginal, pending, "pending-model");
    analyzePanel.Add("completed", completedOriginal, Task.FromResult(completed), "completed-model");
    analyzePanel.Add("direct", direct, Task.FromResult(direct), "direct-line");

    var waiting = new List<ExternalLogLine>();
    analyzePanel.Drain((_, line) => waiting.Add(line));
    Assert(waiting.Count == 0 && !pending.IsCompleted,
        "the unfinished classification holds all later rows in the analyze panel queue");

    var settled = new List<ExternalLogLine>();
    analyzePanel.Drain((_, line) => settled.Add(line), final: true);
    Assert(settled.Count == 3 && !pending.IsCompleted,
        "final drain emits fallback, completed model and direct rows without waiting for analysis");
    Assert(settled[0].Text == pendingOriginal.Text && settled[0].ArchiveText == pendingOriginal.ArchiveText &&
        settled[1].Text == completed.Text && settled[1].ArchiveText == completed.ArchiveText &&
        settled[1].AnalysisErrors.Count == 1 &&
        settled[2].Text == direct.Text && settled[2].ArchiveText == direct.ArchiveText,
        "final drain preserves pending raw text, completed model summaries and direct archive text");
    Assert(settled.All(line => !line.CanCaptureError && line.ErrorCaptureId.Length == 0 &&
            line.CanCaptureError == (line.ErrorCaptureId.Length != 0)),
        "every final output clears CanCaptureError and ErrorCaptureId so late rows cannot request screenshots");

    release.TrySetResult(null);
    pending.GetAwaiter().GetResult();
}

static void TestExternalLogTail()
{
    using var temp = new TempDirectory();
    var failures = new List<string>();

    void Check(string name, Action assertion)
    {
        try
        {
            assertion();
        }
        catch (Exception ex)
        {
            failures.Add($"{name}: {ex.Message}");
        }
    }

    var tailDirectory = Path.Combine(temp.Path, "tail");
    Directory.CreateDirectory(tailDirectory);
    var file = Path.Combine(tailDirectory, "current.log");
    File.WriteAllText(file, "旧内容\n", new UTF8Encoding(false));

    using var tail = new ExternalLogTail(tailDirectory, "*.log", ExternalLogEncodings.Utf8, followTail: true);
    Check("follow-tail starts at current end", () => Equal(0, tail.Poll(Array.Empty<string>()).Count, "follow-tail starts at current end"));

    AppendUtf8InChunks(file, "第一条中文\n第二条\n", chunkSize: 2);
    Check("UTF-8 byte chunks produce complete incremental lines", () =>
    {
        var first = tail.Poll(Array.Empty<string>());
        Equal(2, first.Count, "UTF-8 byte chunks produce complete incremental lines");
        Equal("第一条中文", first[0].Text, "UTF-8 Chinese text is decoded");
    });

    var bytewiseFile = Path.Combine(temp.Path, "bytewise.log");
    File.WriteAllText(bytewiseFile, string.Empty, new UTF8Encoding(false));
    using var bytewiseTail = new ExternalLogTail(bytewiseFile, "*.log", ExternalLogEncodings.Utf8, followTail: false);
    var bytewiseText = Encoding.UTF8.GetBytes("跨Poll中文\n");
    for (var i = 0; i < bytewiseText.Length; i++)
    {
        using (var stream = new FileStream(bytewiseFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.WriteByte(bytewiseText[i]);
            stream.Flush();
        }

        var rows = bytewiseTail.Poll(Array.Empty<string>());
        if (i < bytewiseText.Length - 1)
        {
            Equal(0, rows.Count, $"bytewise UTF-8 poll {i + 1} waits for newline");
        }
        else
        {
            Equal(1, rows.Count, "bytewise UTF-8 polling emits one complete line");
            Equal("跨Poll中文", rows[0].Text, "UTF-8 decoder preserves characters across Poll calls");
        }
    }

    var halfFile = Path.Combine(temp.Path, "half.log");
    File.WriteAllText(halfFile, "半行", new UTF8Encoding(false));
    using var halfTail = new ExternalLogTail(halfFile, "*.log", ExternalLogEncodings.Utf8, followTail: false);
    Check("tail waits for a complete line", () => Equal(0, halfTail.Poll(Array.Empty<string>()).Count, "tail waits for a complete line"));
    File.AppendAllText(halfFile, "完成\n", new UTF8Encoding(false));
    Check("half line is emitted after newline arrives", () =>
    {
        var completed = halfTail.Poll(Array.Empty<string>());
        Equal(1, completed.Count, "half line is emitted after newline arrives");
        Equal("半行完成", completed[0].Text, "half-line text is preserved");
    });

    var rotationDir = Path.Combine(temp.Path, "rotation");
    Directory.CreateDirectory(rotationDir);
    var oldRotated = Path.Combine(rotationDir, "old.log");
    File.WriteAllText(oldRotated, "旧轮转内容\n", new UTF8Encoding(false));
    using var rotationTail = new ExternalLogTail(rotationDir, "*.log", ExternalLogEncodings.Utf8, followTail: true);
    var rotated = Path.Combine(rotationDir, "rotated.log");
    File.WriteAllText(rotated, "轮转后\n", new UTF8Encoding(false));
    Touch(rotated, DateTime.UtcNow.AddMinutes(1));
    Check("newest matching file is followed after rotation", () =>
    {
        var afterRotation = rotationTail.Poll(Array.Empty<string>());
        Equal(1, afterRotation.Count, "newest matching file is followed after rotation");
        Equal("轮转后", afterRotation[0].Text, "rotated file content is read");
    });

    File.WriteAllText(rotated, "重写\n", new UTF8Encoding(false));
    Touch(rotated, DateTime.UtcNow.AddMinutes(2));
    Check("truncated/recreated content is reread", () =>
    {
        var afterRewrite = rotationTail.Poll(Array.Empty<string>());
        Equal(1, afterRewrite.Count, "truncated/recreated content is reread");
        Equal("重写", afterRewrite[0].Text, "rewritten file content is read");
    });

    var gbkFile = Path.Combine(temp.Path, "gbk.log");
    File.WriteAllText(gbkFile, "启动中文\n", Encoding.GetEncoding("GBK"));
    using var gbkTail = new ExternalLogTail(gbkFile, "*.log", ExternalLogEncodings.Gbk, followTail: false);
    Check("explicit GBK file is read", () =>
    {
        var gbk = gbkTail.Poll(Array.Empty<string>());
        Equal(1, gbk.Count, "explicit GBK file is read");
        Equal("启动中文", gbk[0].Text, "GBK Chinese text is decoded");
    });

    if (failures.Count > 0)
    {
        throw new InvalidOperationException(string.Join(" | ", failures));
    }
}

static void TestExternalLogTailPatternsRecursionAndCarriageReturn()
{
    using var temp = new TempDirectory();
    var failures = new List<string>();

    void Check(string name, Action assertion)
    {
        try
        {
            assertion();
        }
        catch (Exception ex)
        {
            failures.Add($"{name}: {ex.Message}");
        }
    }

    var root = Path.Combine(temp.Path, "logs");
    var runDir = Path.Combine(root, "20261029_120000");
    var deepDir = Path.Combine(root, "a", "b", "c", "d");
    Directory.CreateDirectory(runDir);
    Directory.CreateDirectory(deepDir);

    var utf8 = new UTF8Encoding(false);
    File.WriteAllText(Path.Combine(root, "top.log"), "顶层一行\n", utf8);
    File.WriteAllText(Path.Combine(runDir, "run.log"), "子目录一行\n", utf8);
    File.WriteAllText(Path.Combine(deepDir, "deep.log"), "太深的一行\n", utf8);
    File.WriteAllText(Path.Combine(root, "progress.log"), "10%\r20%\r30%\n完成\r\n", utf8);

    // 多模式：分号分隔逐个匹配；不存在的模式不该让整次采集失败
    using (var multi = new ExternalLogTail(root, "top.log;missing.log", ExternalLogEncodings.Utf8, followTail: false))
    {
        var lines = multi.Poll(Array.Empty<string>());
        Check("multi-pattern collects matched file", () => Equal(1, lines.Count, "multi-pattern count"));
        Check("multi-pattern content", () => Equal("顶层一行", lines[0].Text, "multi-pattern text"));
    }

    // 递归关（默认）：子目录里的 run.log 采不到
    using (var flat = new ExternalLogTail(root, "run.log", ExternalLogEncodings.Utf8, followTail: false))
    {
        Check("recursive off skips subdirectories", () => Equal(0, flat.Poll(Array.Empty<string>()).Count, "flat"));
    }

    // 递归开：进一层能找到；超过 3 层的丢掉
    using (var recursed = new ExternalLogTail(root, "run.log;deep.log", ExternalLogEncodings.Utf8,
               followTail: false, baseDirectory: null, recursive: true))
    {
        var lines = recursed.Poll(Array.Empty<string>());
        Check("recursive on finds nested file", () => Equal(1, lines.Count, "recursive count"));
        Check("recursive on content", () => Equal("子目录一行", lines[0].Text, "recursive text"));
    }

    // \r 进度行：只保留最后一段；\r\n 当普通换行
    using (var progress = new ExternalLogTail(Path.Combine(root, "progress.log"), null,
               ExternalLogEncodings.Utf8, followTail: false))
    {
        var lines = progress.Poll(Array.Empty<string>());
        Check("progress segments collapse", () =>
            Equal(2, lines.Count, "progress count: " + string.Join("|", lines.Select(l => l.Text))));
        Check("progress keeps last segment", () => Equal("30%", lines[0].Text, "progress first"));
        Check("crlf line stays intact", () => Equal("完成", lines[1].Text, "progress second"));
    }

    // 收尾时还没换行的进度段要补出来（否则最后一步的进度永远看不到）
    var tailFile = Path.Combine(root, "tailprogress.log");
    File.WriteAllText(tailFile, "building\r50%", utf8);
    using (var partial = new ExternalLogTail(tailFile, null, ExternalLogEncodings.Utf8, followTail: false))
    {
        partial.Poll(Array.Empty<string>());
        var drained = partial.Drain(Array.Empty<string>());
        Check("pending progress flushed on drain",
            () => Assert(drained.Any(l => l.Text == "50%"),
                "drain: " + string.Join("|", drained.Select(l => l.Text))));
    }

    if (failures.Count > 0)
    {
        throw new InvalidOperationException(string.Join(" | ", failures));
    }
}

static void AppendUtf8InChunks(string path, string text, int chunkSize)
{
    var bytes = Encoding.UTF8.GetBytes(text);
    using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
    for (var offset = 0; offset < bytes.Length; offset += chunkSize)
    {
        var count = Math.Min(chunkSize, bytes.Length - offset);
        stream.Write(bytes, offset, count);
        stream.Flush();
    }
}

static void Touch(string path, DateTime utc)
{
    File.SetLastWriteTimeUtc(path, utc);
}

// ------------------------------------------------------------------ 投影器（面板档）

/// <summary>项目资源（含注释的任务文件 + i18n 词条）→ entry 中文名的解析。</summary>
const string InterfaceJson = """
{
  "name": "Demo",
  // 顶层的 task 直接写在这里，import 指向的再补充
  "task": [ { "entry": "GameLauncherWakeMain", "name": "GameLauncherWakeMain" } ],
  "import": [ "tasks/visit.json" ]
}
""";

/// <summary>实测 MAA_bbb 的 tasks/游戏启动.json 里就有这种 `//` 注释与尾逗号。</summary>
const string TaskJsonWithComments = """
{
  "task": [
    {
      "name": "VisitFriends",
      "label": "$task.VisitFriends.label",
      "entry": "VisitFriendsMain",   // 尾逗号 + 行内注释
    }
  ]
}
""";

const string LocaleJson = """{ "task.VisitFriends.label": "🤝拜访好友" }""";

/// <summary>
/// `resource/pipeline/*.json`：节点名是英文，中文只在 `desc` 里。
/// 实测 MaaEnd 6,561 个节点里 5,776 个带 `desc`，这是面板上唯一的节点中文来源。
/// </summary>
const string PipelineJson = """
{
  "VisitFriendsMenuAssistControlNexus": { "desc": "点开好友菜单", "next": [] },
  "SceneEnterMenuFriendsList": { "desc": "进入好友列表", "next": [] },
  "AncientTreeQuickTeleport": { "desc": "在古树任务地图中点击传送", "next": [] },
  "NoDescNode": { "action": "Click", "next": [] }
}
""";

/// <summary>agent 动态注册的节点：pipeline 里没有、名字无中文 —— 面板上不该出现。</summary>
const string DynamicNodeName = "Stack.AutoCollectRouteValleyWukinddoTask1Assertion1";

const string TaskStartLine =
    "[13:17:13] [2026-10-29 13:17:13.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
    "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Tasker.Task.Starting] " +
    "[details={\"entry\":\"VisitFriendsMain\",\"task_id\":200000001}]";

const string TaskDoneLine =
    "[13:19:44] [2026-10-29 13:19:44.100][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
    "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Tasker.Task.Succeeded] " +
    "[details={\"entry\":\"VisitFriendsMain\",\"task_id\":200000001}]";

/// <summary>focus 的键等于当前事件 —— 唯一会显示的那种。</summary>
const string FocusLine =
    "[13:18:00] [2026-10-29 13:18:00.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
    "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.Action.Succeeded] " +
    "[details={\"focus\":{\"Node.Action.Succeeded\":\"<div style=\\\"color:#00bfff\\\">获得</div>\"}," +
    "\"name\":\"VisitFriendsQuickVisitNext\"}]";

/// <summary>同一行换个事件名：focus 的键不匹配，一个字符都不该输出。</summary>
const string FocusMismatchedLine =
    "[13:18:00] [2026-10-29 13:18:00.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
    "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.Recognition.Starting] " +
    "[details={\"focus\":{\"Node.Action.Succeeded\":\"获得\"},\"name\":\"VisitFriendsQuickVisitNext\"}]";

const string NodeLine =
    "[13:18:22] [2026-10-29 13:18:22.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
    "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.PipelineNode.Starting] " +
    "[details={\"focus\":null,\"name\":\"VisitFriendsMenuAssistControlNexus\",\"node_id\":300000001}]";

/// <summary>`Succeeded` 的 payload 以 action_details 打头：首个 name 是动作名，不是节点名。</summary>
const string NodeSucceededLine =
    "[13:19:44] [2026-10-29 13:19:44.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
    "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.PipelineNode.Succeeded] " +
    "[details={\"action_details\":{\"action\":\"DoNothing\",\"name\":\"DoNothing\"}," +
    "\"focus\":null,\"name\":\"VisitFriendsMain\"}]";

const string InternalWarnLine =
    "[13:22:41] [2026-10-29 13:22:41.190][WRN][Px82844][Tx54350][PipelineTask.cpp][L155]" +
    "[MaaNS::TaskNS::PipelineTask::run_next] node not completed, handle error " +
    "[node_name=DeliveryJobsContinueFillWulingAfterPriority1]";

const string NoiseLine =
    "[13:04:40] [2026-10-29 13:04:40.190][WRN][Px82844][Tx8661][OCRer.cpp][L139]" +
    "[MaaNS::VisionNS::OCRer::handle_cached] cache is empty [name=x]";

/// <summary>同一份归档里混进来的别的进程的行：只有类名、没有消息体。</summary>
const string ForeignLine =
    "[13:12:47] [13:12:46.935] [INF] [Primary:S3:P75124:T1793250766610] BetterGenshinImpact.Service.Instance";

/// <summary>外壳告警：带 Yomori 自己的 `[警告]` 前缀，剥完才是消息。</summary>
const string ShellWarnLine =
    "[13:03:56] [警告] [2026-10-29 13:03:56,142][WARNING][i18n_service.py][L80]" +
    "[load_translations_from_interface] | 未找到语言 zh_cn 的翻译文件配置";

/// <summary>三月七那种"本来就是人话"的日志：一条都不许投影掉。</summary>
const string March7thLine = "[13:04:50] 当前界面：手机菜单";

// The archive fixture has a Yomori timestamp in front of the actual Serilog header.
static string BetterGIHeader(string level = "INF") =>
    ForeignLine["[13:12:47] ".Length..].Replace("[INF]", $"[{level}]", StringComparison.Ordinal);

static List<ExternalLogLine> ProjectLine(ExternalLogPipeline pipeline, string raw)
{
    var result = new List<ExternalLogLine>();
    pipeline.Append(ExternalLogFilter.Parse(raw, null), raw, null, result);
    return result;
}

// Check the catalog directly too. A registry fallback must not hide a broken descriptor.
static void TestBetterGICatalog()
{
    var catalog = BuiltInCatalog.Default;
    void Check(MatchInput input, string rule, int order)
    {
        Assert(catalog.Select(input, out var match), $"catalog did not select {rule}");
        Same("selection reason", new Selection("bgi", rule, order), match);
        Assert(catalog.Create(match, out var first) && first is BetterGILogAdapter, $"factory for {rule}");
        Assert(catalog.Create(match, out var second) && second is BetterGILogAdapter &&
            !ReferenceEquals(first, second), "factory must not cache parser state");
    }

    Check(new(" BGI :oneDragon", "BetterGI.exe", "BetterGI/log", []), "preset", 0);
    Check(new(null, @"D:\bin\BETTERGI.exe ", "BetterGI/log", []), "entry", 1);
    Check(new(null, null, "BetterGI_v1/log", []), "log-path", 2);
    Check(new(null, null, "log", ["better-genshin-impact*.log"]), "log-path", 2);
    Assert(!catalog.Select(new(null, null, null, []), out _), "empty catalog hints");
    Assert(!catalog.Select(new("bgi2", "BetterGI.exe.bak", "log", ["BetterGI*.log"]), out _),
        "near matches must not select BetterGI");
    var header = BetterGIHeader();
    Assert(catalog.Probe([header, "读取失败", header], out var probe), "valid BGI content");
    Same("content selection", new Selection("bgi", "content-probe", int.MaxValue), probe);
    Assert(catalog.Create(probe, out var adapter) && adapter is BetterGILogAdapter, "factory after BGI probe");
    Assert(!catalog.Probe([header, "---", header], out _), "missing BGI body");
    Assert(!catalog.Probe([header, TaskStartLine, header], out _), "MaaFW marker excludes BGI");
    Assert(!catalog.Probe([header, "2026-11-05 21:32:05,502 | INFO | 当前界面", header], out _),
        "March7th standard line excludes BGI");
}

static void TestRemainingAdapterCatalog()
{
    var catalog = BuiltInCatalog.Default;
    Same("built-in descriptor count", 4, catalog.Descriptions.Count);
    Assert(catalog.Descriptions.Select(item => item.AdapterId).SequenceEqual(new[] { "m7a", "bgi", "maaend", "maabbb" }),
        "built-in descriptor order");

    void Check(MatchInput input, Selection expected, Type adapterType)
    {
        Assert(catalog.Select(input, out var selected), $"catalog did not select {expected.AdapterId}/{expected.RuleId}");
        Same("selection reason", expected, selected);
        Assert(catalog.Create(selected, out var first) && first?.GetType() == adapterType,
            $"factory for {expected.AdapterId}/{expected.RuleId}");
        Assert(catalog.Create(selected, out var second) && second?.GetType() == adapterType &&
            !ReferenceEquals(first, second), $"factory isolation for {expected.AdapterId}/{expected.RuleId}");
    }

    Check(new("m7a:main", null, null, []), new("m7a", "preset", -30), typeof(March7thLogAdapter));
    Check(new(null, "bin/March7th Assistant.exe", null, []), new("m7a", "entry", -29), typeof(March7thLogAdapter));
    Check(new(null, null, "March7thAssistant_v2/logs", ["20??-??-??.log"]),
        new("m7a", "log-path", -28), typeof(March7thLogAdapter));

    Check(new("maaend:auto-on-launch", null, null, []), new("maaend", "preset", 100), typeof(MaaEndLogAdapter));
    Check(new(null, "MaaEnd.exe", null, []), new("maaend", "entry", 101), typeof(MaaEndLogAdapter));
    Check(new(null, null, "MaaEnd/debug", []), new("maaend", "log-path", 102), typeof(MaaEndLogAdapter));

    Check(new("maabbb:direct", null, null, ["maafw.log"]),
        new("maaend", "maabbb-preset-kernel", 200), typeof(MaaEndLogAdapter));
    Check(new(null, "mab.exe", null, ["maa.log"]),
        new("maaend", "maabbb-entry-kernel", 201), typeof(MaaEndLogAdapter));
    Check(new(null, null, "Maa_bbb/debug/MAAFW.log", ["gui.log;maafw.log"]),
        new("maaend", "maabbb-log-path-kernel", 202), typeof(MaaEndLogAdapter));
    Check(new(null, "Maa_bbb.exe", null, ["maafw.log;gui.log"]),
        new("maabbb", "entry", 211), typeof(MaaBbbLogAdapter));
    Check(new(null, null, "MAA_bbb_v1/debug/gui.log", ["gui.log;maafw.log"]),
        new("maabbb", "log-path", 212), typeof(MaaBbbLogAdapter));
    Check(new("maabbb:direct", null, null, ["gui.log"]),
        new("maabbb", "preset", 210), typeof(MaaBbbLogAdapter));

    var marchLine = "2026-11-05 21:32:05,502 | INFO | 当前界面：手机菜单";
    var marchFrame = "+----------------------+";
    Assert(catalog.Probe([marchLine, marchFrame], out var marchProbe), "March7th content probe");
    Same("March7th probe selection", new Selection("m7a", "content-probe", int.MaxValue), marchProbe);
    Assert(catalog.Create(marchProbe, out var marchAdapter) && marchAdapter is March7thLogAdapter,
        "March7th probe factory");
    Assert(!catalog.Probe([TaskStartLine, TaskDoneLine], out _),
        "MaaFW and MAA_bbb families remain explicit-only");
}

void TestCatalogInitializationFailure(string logDirectory, Lazy<BuiltInCatalog?> failed)
{
    var production = BuiltInCatalog.Default;
    var hint = new ExternalLogAdapterHint { PresetId = "bgi:catalog-private-account", LogPath = @"D:\catalog-private-path\today.log" };
    var header = BetterGIHeader();
    string[] lines = [header, "catalog-private-raw-line", header];
    Parallel.For(0, 64, i =>
    {
        var adapter = i % 2 == 0 ? ExternalLogAdapterRegistry.Select(hint, failed)
            : ExternalLogAdapterRegistry.DetectByContent(lines, failed);
        Assert(adapter is BetterGILogAdapter, "both paths must retain BetterGI after initialization failure");
    });
    Same("fallback entry before later family", "bgi",
        ExternalLogAdapterRegistry.Select(new() { PresetId = "maaend", EntryName = "BetterGI.exe" }, failed)?.Id);
    Same("fallback path", "bgi", ExternalLogAdapterRegistry.Select(new() { LogPath = "BetterGI/log" }, failed)?.Id);
    Same("fallback to MaaEnd", "maaend", ExternalLogAdapterRegistry.Select(new() { PresetId = "maaend" }, failed)?.Id);
    Same("fallback to MAA_bbb", "maabbb", ExternalLogAdapterRegistry.Select(new() { EntryName = "mab.exe" }, failed)?.Id);
    Same("unknown hints remain unbound", null, ExternalLogAdapterRegistry.Select(new(), failed));
    Same("missing body remains unbound", null, ExternalLogAdapterRegistry.DetectByContent([header, "---", header], failed));
    Same("March7th probe survives catalog failure", "m7a", ExternalLogAdapterRegistry.DetectByContent(
        ["2026-11-05 21:32:05,502 | INFO | 当前界面", "+-----------+"], failed)?.Id);
    Assert(failed.IsValueCreated && failed.Value is null, "failed catalog must stay unavailable");
    Equal(1, catalogAttempts, "all calls must share one initialization attempt");

    var healthy = ExternalLogAdapterRegistry.CreateCatalogSource(() => new BuiltInCatalog([FixtureLogAdapter.Description]));
    Assert(ExternalLogAdapterRegistry.Select(hint, healthy) is null &&
        ExternalLogAdapterRegistry.DetectByContent(lines, healthy) is null, "a healthy catalog miss must not run legacy rules");
    Assert(ExternalLogAdapterRegistry.DetectByContent([TaskStartLine, "fixture-line"], healthy) is FixtureLogAdapter,
        "a healthy probe owns its foreign-line policy and must see the unfiltered input");
    Assert(ReferenceEquals(production, BuiltInCatalog.Default) && ExternalLogAdapterRegistry.Select(hint) is BetterGILogAdapter &&
        ExternalLogAdapterRegistry.DetectByContent(lines) is BetterGILogAdapter, "production catalog remains independent");

    var journal = ReadFailureJournal(logDirectory);
    var warning = journal.Single(line => line.Contains("[failure-v1] external-log-adapter.catalog-init ", StringComparison.Ordinal));
    Assert(warning.EndsWith(FormattableString.Invariant($" - {catalogCause.HResult} warning"), StringComparison.Ordinal),
        "record only the numeric root cause without an exception or correlation");
    Assert(journal.All(line => !line.Contains("catalog-private-", StringComparison.Ordinal)),
        "omit raw lines, paths, accounts, exception text and credentials from the entire journal");
}

static void TestAdapterCatalogOrder()
{
    var fixture = FixtureLogAdapter.Description;
    var bgi = BuiltInCatalog.Default.Descriptions.Single(item => item.AdapterId == "bgi");
    // Interleave BGI (20) between two fixture rules registered backwards (30, 10).
    // Sorting only the descriptors, or sorting each one's rules separately, cannot satisfy both winners.
    var rules = new List<MatchRule>
    {
        new("fixture-path", 30, input => input.LogPath == "fixture.log"),
        fixture.Rules.Single() with { LegacyOrder = 10 },
    };
    var entry = bgi.Rules.Single(rule => rule.RuleId == "entry") with { LegacyOrder = 20 };
    var source = new List<AdapterDescriptor> { fixture with { Rules = rules }, bgi with { Rules = [entry] } };
    var catalog = new BuiltInCatalog(source);
    source.Clear();
    rules.Clear();
    Same("snapshot retains both descriptors", 2, catalog.Descriptions.Count);
    var frozen = catalog.Descriptions.Single(item => item.AdapterId == fixture.AdapterId);
    Same("snapshot retains both fixture rules", 2, frozen.Rules.Count);
    CheckReadOnly(catalog.Descriptions, fixture);
    CheckReadOnly(frozen.Rules, entry);

    var hints = new MatchInput(null, "BetterGI.exe", "fixture.log", []);
    CheckWinner(hints, new Selection("bgi", "entry", 20));
    CheckWinner(hints with { PresetId = fixture.AdapterId }, new Selection(fixture.AdapterId, "fixture-preset", 10));
    CheckWinner(hints with { Entry = null }, new Selection(fixture.AdapterId, "fixture-path", 30));

    void CheckWinner(MatchInput input, Selection expected)
    {
        Assert(catalog.Select(input, out var selected), $"missing match for {expected.RuleId}");
        Same("global rule order", expected, selected);
    }

    static void CheckReadOnly<T>(IReadOnlyList<T> items, T replacement)
    {
        if (items is not IList<T> list) return;
        try { list[0] = replacement; }
        catch (NotSupportedException) { return; }
        throw new InvalidOperationException($"Published {typeof(T).Name} collection is writable");
    }
}

static void TestAdapterConflicts()
{
    var bgi = BuiltInCatalog.Default.Descriptions.Single(item => item.AdapterId == "bgi");
    var fixture = FixtureLogAdapter.Description;
    var rule = fixture.Rules.Single();

    void Reject(string label, AdapterDescriptor candidate)
    {
        try { _ = new BuiltInCatalog([bgi, candidate]); }
        catch (InvalidOperationException) { return; }
        throw new InvalidOperationException($"Catalog accepted {label}");
    }

    Reject("blank ID", fixture with { AdapterId = " " });
    Reject("duplicate ID", fixture with { AdapterId = bgi.AdapterId });
    Reject("duplicate order", fixture with { Rules = [rule with { LegacyOrder = bgi.Rules[0].LegacyOrder }] });
    Reject("duplicate order within descriptor", fixture with { Rules = [rule, rule with { RuleId = "other" }] });
    Reject("missing factory", fixture with { Create = null! });
    Reject("missing rules", fixture with { Rules = null! });
    Reject("no rules", fixture with { Rules = [] });
    Reject("null rule", fixture with { Rules = [null!] });
    Reject("blank rule ID", fixture with { Rules = [rule with { RuleId = "" }] });
    Reject("missing predicate", fixture with { Rules = [rule with { Accept = null! }] });
    Reject("reserved content probe ID", fixture with { Rules = [rule with { RuleId = "content-probe" }] });
    Reject("reserved content probe order", fixture with { Rules = [rule with { LegacyOrder = int.MaxValue }] });
}

static void TestFixtureAdapter()
{
    var descriptor = FixtureLogAdapter.Description;
    var hints = new MatchInput(descriptor.AdapterId, null, null, []);
    var production = BuiltInCatalog.Default;
    var created = 0;
    AdapterDescriptor Counted(AdapterDescriptor item) => item with
    {
        Create = () => { created++; return item.Create(); },
    };
    var catalog = new BuiltInCatalog([.. production.Descriptions.Select(Counted), Counted(descriptor)]);
    Assert(catalog.Select(hints, out var selected), "isolated catalog matches fixture hints");
    Same("fixture selection", new Selection(descriptor.AdapterId, "fixture-preset", FixtureLogAdapter.Order), selected);
    Assert(!catalog.Probe(["unrelated"], out _), "fixture probe rejects unrelated content");
    Assert(catalog.Probe(["fixture-line"], out var probed), "isolated catalog detects fixture content");
    Same("fixture content selection", new Selection(descriptor.AdapterId, "content-probe", int.MaxValue), probed);
    Assert(catalog.Select(new("bgi:start", null, null, []), out var other) && other.AdapterId == "bgi",
        "obtain a valid rule belonging to another descriptor");
    var explicitOnly = new BuiltInCatalog([Counted(descriptor with { Probe = null })]);
    Assert(explicitOnly.Select(hints, out var sameRule) && sameRule == selected,
        "the catalog without a probe still recognizes the same explicit rule");
    Same("registration, selection and probing never create parsers", 0, created);

    void Reject(BuiltInCatalog target, Selection invalid, string reason)
    {
        var accepted = target.Create(invalid, out var result);
        Same(reason, (false, true, 0), (accepted, result is null, created));
    }

    Reject(catalog, selected with { RuleId = "unknown-rule" }, "unknown rule ID");
    Reject(catalog, selected with { Order = selected.Order + 1 }, "incorrect explicit order");
    Reject(catalog, other with { AdapterId = selected.AdapterId }, "rule and order belong to another descriptor");
    Reject(catalog, probed with { Order = selected.Order }, "incorrect content probe order");
    Reject(explicitOnly, probed, "descriptor has no content probe");

    void RejectFactory(string reason, Func<IExternalLogAdapter> factory)
    {
        var calls = 0;
        var invalid = new BuiltInCatalog([descriptor with { Create = () => { calls++; return factory(); } }]);
        foreach (var selection in new[] { selected, probed })
        {
            var before = calls;
            var accepted = invalid.Create(selection, out var result);
            Same($"{reason} after {selection.RuleId}", (false, true, 1), (accepted, result is null, calls - before));
        }
    }

    RejectFactory("null factory result", () => null!);
    RejectFactory("wrong adapter ID", () => new BetterGILogAdapter());

    Assert(catalog.Create(selected, out var adapter) && adapter is FixtureLogAdapter, "fixture factory after selection");
    Assert(catalog.Create(probed, out var detected) && detected is FixtureLogAdapter, "fixture factory after probe");
    Assert(created == 2 && !ReferenceEquals(adapter, detected), "each stream starts with an independent fixture");
    var contentPipeline = new ExternalLogPipeline(ExternalLogViews.Panel, null, detected);
    var projected = ProjectLine(contentPipeline, "fixture-line").Single();
    Same("probed adapter projects and preserves the original", ("fixture:fixture-line", "fixture-line", true),
        (projected.Text, projected.ArchiveText, projected.Compact));

    var pipeline = new ExternalLogPipeline(ExternalLogViews.Panel, null, adapter);
    var original = ExternalLogFilter.Parse("fault", ["fault"]);
    var rows = new List<ExternalLogLine>();
    pipeline.Append(original, "fault", ["fault"], rows);
    Assert(ReferenceEquals(original, rows.Single()) && rows[0].KeywordHit, "projection failure preserves original row");
    Same("projection resumes on the next row", "fixture:ok", ProjectLine(pipeline, "ok").Single().Text);
    Same("tick retains rows produced before an exception", "queued", pipeline.Tick().Single().Text);
    Same("tick recovers without duplicating rows", 0, pipeline.Tick().Count);
    pipeline.Reset();
    Same("adapter that throws on reset is detached", null, pipeline.Adapter);
    foreach (var raw in new[] { BetterGIHeader(), "读取失败", BetterGIHeader() }) ProjectLine(pipeline, raw);
    Same("probe resumes after failed reset", "bgi", pipeline.Adapter?.Id);
    Same("other stream still works after failure", "fixture:ok", ProjectLine(contentPipeline, "ok").Single().Text);

    Assert(production.Descriptions.All(item => item.AdapterId != descriptor.AdapterId), "fixture leaked into default catalog");
    Assert(!production.Select(hints, out _) && !production.Probe(["fixture-line"], out _) &&
        !production.Create(selected, out var foreign) && foreign is null, "production cannot use isolated registration");
    Same("fixture hints absent from registry", null, ExternalLogAdapterRegistry.Select(new() { PresetId = descriptor.AdapterId }));
    Same("fixture content absent from registry", null, ExternalLogAdapterRegistry.DetectByContent(["fixture-line"]));
}

static void TestExternalLogProbe(Lazy<BuiltInCatalog?> failed)
{
    Same("the probe budget is part of the compatibility contract", 32, ExternalLogPipeline.AdapterProbeLimit);
    const string standard = "2026-11-05 21:32:05,502 | INFO | 当前界面：手机菜单";
    const string frame = "+-----------+";
    const string body = "配置组任务执行: 1/4";
    const string separator = "----------";
    var header = BetterGIHeader();
    string[] bgi = [header, body, header];
    string[] march = [standard, frame];
    string? Detect(params string[] lines)
    {
        var current = ExternalLogAdapterRegistry.DetectByContent(lines);
        var legacy = ExternalLogAdapterRegistry.DetectByContent(lines, failed);
        Same($"probe at {lines.Length} lines", legacy?.GetType(), current?.GetType());
        return current?.Id;
    }

    Same("no content", null, Detect());
    Same("no lines", null, ExternalLogAdapterRegistry.DetectByContent(null!, failed));
    Same("standard line alone is insufficient", null, Detect(standard));
    Same("title alone is insufficient", null, Detect("| 开始 |"));
    Same("a title can precede the standard line", "m7a", Detect("| 开始 |", standard));
    Same("a completion rule also qualifies", "m7a", Detect(standard, "--- 完成 ---"));
    Same("partial frame is not a frame", null, Detect(standard, "+---"));
    Same("one header is insufficient", null, Detect(header, body));
    Same("separator is not a body", null, Detect(header, separator, header));
    Same("archive timestamps are not Serilog headers", null, Detect(ForeignLine, body, ForeignLine));
    Same("skip null lines", "bgi", Detect(null!, header, body, header));
    Same("standard line excludes BGI", null, Detect(standard, header, body, header));
    Same("standard and frame still select March7th", "m7a", Detect(standard, frame, header, body, header));
    Same("MaaFW marker excludes BGI", null, Detect(TaskStartLine, header, body, header));
    Same("late foreign marker excludes BGI", null, Detect(header, body, header, "][TRC][Px"));
    Same("late foreign marker excludes March7th", null, Detect(standard, frame, "][DBG][Px"));
    Same("MaaFW marker excludes March7th", null, Detect(standard, frame, NodeLine));
    Same("MaaFW has no content adapter", null, Detect(TaskStartLine, FocusLine, TaskDoneLine));
    const string gui = "[2026-11-06 07:46:51,123][INFO][logoutput_widget.py][L1234][_append_log] | [INFO] 开始加载资源……";
    Same("MFW GUI has no content adapter", null, Detect(gui, gui, ShellWarnLine));

    foreach (var (id, sample, other) in new[] { ("bgi", bgi, march), ("m7a", march, bgi) })
    {
        // Neither family can bind on just one line. Start at 1/32/33, then also place
        // the last required marker at 32/33. Padding cannot satisfy the BGI body rule.
        foreach (var last in new[] { sample.Length, 31 + sample.Length, 32 + sample.Length, 32, 33 }.Distinct())
        {
            var pipeline = new ExternalLogPipeline(ExternalLogViews.Panel, false, null);
            var input = Enumerable.Repeat(separator, last - sample.Length).Concat(sample).ToArray();
            Same($"{id} whole sample is detectable even at {last}", id, Detect(input));
            var history = new List<ExternalLogLine>();
            for (var index = 0; index < input.Length; index++)
            {
                var raw = input[index];
                pipeline.Append(ExternalLogFilter.Parse(raw, null), raw, null, history);
                var bound = index + 1 == last && last <= 32;
                if (index < 32)
                    Same($"{id} prefix {index + 1} of {last}", bound ? id : null, Detect(input[..(index + 1)]));
                Same($"{id} marker at {last}, line {index + 1}", bound ? id : null, pipeline.Adapter?.Id);
            }
            // Both the matching Serilog header and the matching box rule are hidden.
            var emitted = last <= 32 ? last - 1 : last;
            Assert(history.Select(line => line.Text).SequenceEqual(input.Take(emitted)),
                $"{id} at {last}: no retroactive rewrite or loss of pre-probe rows");
            var selected = pipeline.Adapter;
            foreach (var raw in other) ProjectLine(pipeline, raw);
            Assert(ReferenceEquals(selected, pipeline.Adapter), $"{id} at {last}: binding or exhaustion is final");

            pipeline.Reset();
            Same("reset drops the content binding", null, pipeline.Adapter);
            foreach (var raw in other) ProjectLine(pipeline, raw);
            Same("reset renews the probe budget", id == "bgi" ? "m7a" : "bgi", pipeline.Adapter?.Id);
        }

        var explicitAdapter = ExternalLogAdapterRegistry.Select(new() { PresetId = id });
        var configured = new ExternalLogPipeline(ExternalLogViews.Panel, false, explicitAdapter);
        foreach (var raw in other) ProjectLine(configured, raw);
        Assert(ReferenceEquals(explicitAdapter, configured.Adapter), "content cannot replace an explicit selection");

        foreach (var adapter in new[] { null, explicitAdapter })
        {
            var rawView = new ExternalLogPipeline(ExternalLogViews.Raw, false, adapter);
            foreach (var raw in sample)
            {
                var row = ProjectLine(rawView, raw).Single();
                Same("raw view keeps text", raw, row.Text);
                Same("raw view keeps archive", raw, row.ArchiveText);
                Assert(!row.Compact && ReferenceEquals(adapter, rawView.Adapter), "raw view bypasses probing and projection");
            }
        }
    }
}

// The MaaFW samples above are archive rows. The dedicated parser receives the original file lines.
static string KernelInput(string archive) => archive["[13:17:13] ".Length..];

static string GuiInput(string body) =>
    "[2026-11-06 07:46:51,123][INFO][logoutput_widget.py][L1234][_append_log] | " + body;

static void TestAdapterReplay(Lazy<BuiltInCatalog?> failed)
{
    const string info = "2026-11-05 21:32:05,502 | INFO | ";
    Check(new() { PresetId = "m7a:main" }, "m7a", [info + "当前界面：手机菜单"],
        ["| 开始运行 |", info + "任务列表："], ExternalLogKind.Notice,
        ["2026-11-05 21:32:05,503 | ERROR | 读取失败", "--- 完成 ---"]);
    Check(new() { PresetId = "bgi:start" }, "bgi", [BetterGIHeader(), "奖励已领取"],
        [BetterGIHeader("ERR")], ExternalLogKind.Plain,
        [BetterGIHeader(), "配置组任务执行: 1/4", BetterGIHeader("ERR"), "读取失败", BetterGIHeader(), "→ \"任务结束\""]);
    Check(new() { PresetId = "maabbb:direct", LogPattern = "gui.log;maafw.log" }, "maabbb",
        [GuiInput("[INFO] 设备连接成功")], [GuiInput("[INFO] 执行任务: 登录")], ExternalLogKind.Heartbeat,
        [GuiInput("[ERROR] 读取失败"), GuiInput("[INFO] 所有任务都已完成")]);
    foreach (var preset in new[] { "maaend", "maabbb" })
        Check(new() { PresetId = preset, LogPath = "debug/maafw.log" }, "maaend",
            [KernelInput(TaskStartLine)], [KernelInput(FocusLine)], ExternalLogKind.Heartbeat,
            [KernelInput(InternalWarnLine), KernelInput(TaskDoneLine)]);

    void Check(ExternalLogAdapterHint hint, string id, string[] repeated, string[] pending,
        ExternalLogKind tickKind, string[] finish)
    {
        var current = ExternalLogAdapterRegistry.Select(hint) ?? throw new InvalidOperationException(id);
        var legacy = ExternalLogAdapterRegistry.Select(hint, failed) ?? throw new InvalidOperationException(id);
        var peer = ExternalLogAdapterRegistry.Select(hint) ?? throw new InvalidOperationException(id);
        Same("replay parser IDs", (id, id, id), (current.Id, legacy.Id, peer.Id));
        Assert(!ReferenceEquals(current, legacy) && !ReferenceEquals(current, peer), $"{id} shares state");

        // Compare every public projection field, including metadata-only drops, archive text and null ticks.
        ExternalLogProjection? Compare(long at, string? raw = null)
        {
            ExternalLogProjection? Step(IExternalLogAdapter parser) =>
                raw is null ? parser.Tick(at) : parser.Project(raw, at);
            var expected = Step(legacy);
            var actual = Step(current);
            Same($"{id} at {at}", JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
            return actual;
        }

        ExternalLogProjection? Repeat(long at, bool other = false)
        {
            ExternalLogProjection? last = null;
            foreach (var raw in repeated)
            {
                last = other ? peer.Project(raw, at) : Compare(at, raw);
                at++;
            }
            return last;
        }

        var first = Repeat(100);
        Assert(first is { Emit: true, Compact: true } && first.NodeText == repeated[^1], $"{id} first projection");
        Same($"{id} peer starts independently", JsonSerializer.Serialize(first), JsonSerializer.Serialize(Repeat(100, true)));
        Assert(Repeat(200) is { Emit: false }, $"{id} duplicate was not suppressed");
        current.Reset();
        legacy.Reset();
        Assert(Repeat(300, true) is { Emit: false }, $"{id} reset leaked to the other stream");
        Assert(Compare(310, "unrelated") is { UseRaw: true }, $"{id} must pass unknown input");
        Same($"{id} reset restores first projection", JsonSerializer.Serialize(first), JsonSerializer.Serialize(Repeat(400)));

        long now = 500;
        foreach (var raw in pending) Compare(now++, raw);
        Same($"{id} pending output", tickKind, Compare(61_000)?.Kind);
        Same($"{id} flushes once", null, Compare(61_001));
        now = 62_000;
        ExternalLogProjection? last = null;
        foreach (var raw in finish) last = Compare(now++, raw);
        Same($"{id} final event", ExternalLogKind.TaskDone, last?.Kind);
        current.Reset();
        legacy.Reset();
        Same($"{id} no stale events", null, Compare(400_000));
    }
}

static IExternalLogAdapter SelectBetterGI() =>
    ExternalLogAdapterRegistry.Select(new() { PresetId = "bgi:oneDragon" })
    ?? throw new InvalidOperationException("BetterGI selection failed");

static void TestBetterGIProjection()
{
    var events = new[]
    {
        ("INF", "→ \"任务启动！\"", "▶ 任务启动", ExternalLogKind.TaskStart, ExternalLogLevel.Info),
        ("INF", "配置组任务执行: 1/4", "▸ 配置组任务执行 1/4", ExternalLogKind.Node, ExternalLogLevel.Info),
        ("WRN", "重试中", "⚠ 重试中", ExternalLogKind.Warn, ExternalLogLevel.Warn),
        ("ERR", "读取失败", "✗ 读取失败", ExternalLogKind.TaskFail, ExternalLogLevel.Error),
        ("INF", "→ \"任务结束\"", "✔ 任务结束", ExternalLogKind.TaskDone, ExternalLogLevel.Info),
    };
    foreach (var view in new[] { ExternalLogViews.Panel, ExternalLogViews.Node })
    {
        var pipeline = new ExternalLogPipeline(view, null, SelectBetterGI());
        var unknown = ProjectLine(pipeline, March7thLine).Single();
        Same("orphan line passes through", (March7thLine, false), (unknown.Text, unknown.Compact));
        foreach (var (tag, body, panel, kind, level) in events)
        {
            Same($"{tag} metadata stays hidden", 0, ProjectLine(pipeline, BetterGIHeader(tag)).Count);
            var row = ProjectLine(pipeline, body).Single();
            Same($"{view} {tag} display", view == ExternalLogViews.Node ? body : panel, row.Text);
            Same($"{view} {tag} raw and archive", (body, body, body), (row.Raw, row.NodeText, row.ArchiveText));
            Same($"{view} {tag} metadata", (kind, level, "13:12:46", true, false),
                (row.Kind, row.Level, row.SourceTime, row.Compact, row.KeywordHit));
            Same("dedicated parser does not update MaaFW counters", ("", 0, 0),
                (pipeline.Projector.CurrentTaskLabel, pipeline.Projector.NodeCount, pipeline.Projector.FailedTasks));
        }
        Same("no pending output", 0, pipeline.Tick().Count);
    }
}

static void TestBetterGILifecycle()
{
    const string notice = "奖励已领取";
    var header = BetterGIHeader();
    var error = BetterGIHeader("ERR");
    var adapter = SelectBetterGI();
    Assert(adapter.Project(error, 100).MetaOnly, "error header waits for body");
    Same("header remains pending at 1999 ms", null, adapter.Tick(2099));
    var expired = adapter.Tick(2100) ?? throw new InvalidOperationException("pending header lost");
    Same("unpaired header at 2000 ms", (error, error, ExternalLogKind.Plain, "13:12:46"),
        (expired.PanelText, expired.NodeText, expired.Kind, expired.SourceTime));
    Same("expired header level", ExternalLogLevel.Error, expired.Level);
    Same("header flushed only once", null, adapter.Tick(2101));

    adapter.Project(header, 3000);
    Same("first notice", "  " + notice, adapter.Project(notice, 3001).PanelText);
    adapter.Project(header, 5000);
    Assert(!adapter.Project(notice, 5001).Emit, "duplicate at 2000 ms is suppressed");
    adapter.Project(header, 5002);
    Same("notice after window", "  " + notice, adapter.Project(notice, 5003).PanelText);
    adapter.Reset();
    adapter.Project(header, 5004);
    Same("reset clears duplicate history", "  " + notice, adapter.Project(notice, 5005).PanelText);
    adapter.Project(error, 5100);
    Same("error before continuation", "✗ 读取失败", adapter.Project("读取失败", 5101).PanelText);
    const string continuation = "   at Example.Read()";
    var trace = adapter.Project(continuation, 5102);
    Same("continuation is archive only", ("", continuation), (trace.PanelText, trace.NodeText));
    Same("continuation pending", null, adapter.Tick(7101));
    var summary = adapter.Tick(7102) ?? throw new InvalidOperationException("missing continuation summary");
    Same("continuation summary", ("⋯ 后续 1 行（原文见归档）", ExternalLogKind.Heartbeat),
        (summary.PanelText, summary.Kind));
    Same("summary is not repeated", null, adapter.Tick(7103));

    var a = new ExternalLogPipeline(ExternalLogViews.Panel, null, SelectBetterGI());
    var b = new ExternalLogPipeline(ExternalLogViews.Panel, null, SelectBetterGI());
    Assert(!ReferenceEquals(a.Adapter, b.Adapter), "separate streams need separate adapters");
    ProjectLine(a, header);
    ProjectLine(b, error);
    Same("A has its own level", ExternalLogLevel.Info, ProjectLine(a, notice).Single().Level);
    ProjectLine(a, error);
    var bound = a.Adapter;
    a.Reset();
    Assert(ReferenceEquals(bound, a.Adapter), "explicit binding survives reset");
    Same("A discards its pending header", notice, ProjectLine(a, notice).Single().Text);
    Same("B preserves pending error across A reset", "✗ " + notice, ProjectLine(b, notice).Single().Text);
}

static void TestAdapterEntryPoints()
{
    using var temp = new TempDirectory();
    const string progress = "配置组任务执行: 1/4";
    const string failure = "读取失败";
    const string march = "2026-11-05 21:32:05,502 | INFO | 当前界面：手机菜单";
    var gui = GuiInput("[INFO] 执行任务: 登录");
    var kernel = KernelInput(TaskStartLine);
    foreach (var view in new[] { ExternalLogViews.Panel, ExternalLogViews.Node })
    {
        Check(view, "March7th Launcher.exe", "m7a:main", [march],
            [("  当前界面：手机菜单", march, ExternalLogKind.Notice)]);
        Check(view, "BetterGI.exe", "bgi:start", [BetterGIHeader(), progress, BetterGIHeader("ERR"), failure],
            [("▸ 配置组任务执行 1/4", progress, ExternalLogKind.Node), ("✗ 读取失败", failure, ExternalLogKind.TaskFail)]);
        Check(view, "MaaEnd.exe", "maaend:direct", [kernel],
            [("▶ 任务开始：VisitFriendsMain", kernel, ExternalLogKind.TaskStart)]);
        Check(view, "mab.exe", "maabbb:direct", [gui], [("▸ 执行任务：登录", gui, ExternalLogKind.Node)]);
    }

    void Check(string view, string entry, string preset, string[] input,
        (string Panel, string Archive, ExternalLogKind Kind)[] expected)
    {
        var path = Path.Combine(temp.Path, "trace.log");
        File.WriteAllLines(path, input, new UTF8Encoding(false));
        var task = new TaskConfig
        {
            Name = "fixture", ScriptPath = Path.Combine(temp.Path, entry),
            ExternalLogEnabled = true, ExternalLogPath = path, ExternalLogPattern = "*.log",
            ExternalLogEncoding = ExternalLogEncodings.Utf8, ExternalLogFollowTail = false,
            ExternalLogRecursive = false, ExternalLogView = view,
        };
        Assert(task.ExternalLogActive, "fixture must pass the local log collection gate");
        // Mirror ScriptRunner.StartExternalLogTail. AgentLogProjector.ConfigureTasks
        // deliberately omits the executable even though the task has a ScriptPath.
        var hint = new ExternalLogAdapterHint
        {
            PresetId = task.LaunchPresetId, EntryName = Path.GetFileName(task.ScriptPath),
            LogPath = task.ExternalLogPath, LogPattern = task.ExternalLogPattern,
        };
        using var tail = new ExternalLogTail(task.ExternalLogPath, task.ExternalLogPattern,
            task.ExternalLogEncoding, task.ExternalLogFollowTail, temp.Path,
            task.ExternalLogRecursive, task.ExternalLogView, hint);
        var local = tail.Drain(task.ExternalLogKeywords);
        var node = view == ExternalLogViews.Node;
        Same($"{entry} local entry selects immediately", expected.Length, local.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            var (panel, archive, kind) = expected[i];
            Same($"{entry} local {view} row {i}", (node ? archive : panel, archive, kind, true),
                (local[i].Text, local[i].ArchiveText, local[i].Kind, local[i].Compact));
        }

        // A temporary directory can itself contain a family name. Agent frames need only a neutral log hint.
        task.ExternalLogPath = @"C:\fixtures\trace.log";
        var agent = new AgentLogProjector(baseDirectory: temp.Path);
        LogFrame[] Replay()
        {
            agent.ConfigureTasks([task], captureModelErrors: false, correlation: "adapter-fixture");
            return input.SelectMany((raw, index) => agent.Project(new LogFrame
            {
                TaskName = task.DisplayName, Id = "fixture-command", Seq = index + 1,
                Message = raw, Time = "01:02:03", CaptureTail = 42,
            })).ToArray();
        }

        var remote = Replay();
        if (entry == "BetterGI.exe")
        {
            Same("remote without preset has two pre-probe rows", 3, remote.Length);
            Same("remote retains initial text", (input[0], progress, local[1].Text),
                (remote[0].Message, remote[1].Message, remote[2].Message));
            Same("remote switches only after probe", (false, false, true),
                (remote[0].Compact, remote[1].Compact, remote[2].Compact));
            Same("remote preserves source sequence", (1L, 2L, 4L), (remote[0].Seq, remote[1].Seq, remote[2].Seq));
            Same("remote error", (failure, "TaskFail", "error", true, "13:12:46"),
                (remote[2].ArchiveMessage, remote[2].Kind, remote[2].Level, remote[2].IsAbnormal, remote[2].Time));
        }
        else
        {
            var row = remote.Single();
            Assert(!row.Compact, $"{entry} remote must not select by executable alone");
            // The generic MaaFW projector still emits a task start, without dedicated formatting.
            if (entry == "MaaEnd.exe") Same("generic kernel event", "TaskStart", row.Kind);
            else Same($"{entry} remote keeps original", input[0], row.Message);
        }
        Assert(remote.All(row => row.Id == "fixture-command" && row.TaskName == task.DisplayName &&
            row.CaptureTail == 0 && row.RawCaptureId.Length == 0 && row.AnalysisErrors.Count == 0),
            "projection retains routing without minting capture events");

        task.LaunchPresetId = preset;
        remote = Replay();
        Same($"{entry} remote explicit preset selects immediately", local.Count, remote.Length);
        for (var i = 0; i < local.Count; i++)
            Same($"{entry} remote {view} row {i}", (local[i].Text, local[i].ArchiveText, local[i].Kind.ToString(), true),
                (remote[i].Message, remote[i].ArchiveMessage, remote[i].Kind, remote[i].Compact));
        agent.EndDiagnostics();
    }
}

/// <summary>断言辅助（参数顺序：说明在前）。本地函数套一层，避免和上面的 Equal 混淆。</summary>
static void Same(string message, object? expected, object? actual)
{
    if (!Equals(expected, actual))
    {
        throw new InvalidOperationException($"{message}; expected '{expected}', actual '{actual}'");
    }
}

void TestExternalLogProjector()
{
    // ---- 1. 项目资源：注释 / 尾逗号 / i18n 键
    var labels = LogLabelMap.Build(InterfaceJson, new[] { TaskJsonWithComments }, new[] { LocaleJson },
        new[] { PipelineJson });
    Same("label：i18n 键被解析成中文", "🤝拜访好友", labels.Resolve("VisitFriendsMain"));
    Same("label：无 label 时用 name", "GameLauncherWakeMain", labels.Resolve("GameLauncherWakeMain"));
    Same("label：查不到就原样返回 entry", "UnknownEntry", labels.Resolve("UnknownEntry"));
    Same("label：注释与尾逗号不影响解析", 2, labels.Count);
    Same("node：desc 当中文名", "点开好友菜单", labels.ResolveNode("VisitFriendsMenuAssistControlNexus"));
    Same("node：无 desc 返回空串（不能 fail-open）", "", labels.ResolveNode("NoDescNode"));
    Same("node：可读 = 有 desc", true, labels.IsNodeReadable("VisitFriendsMenuAssistControlNexus"));
    Same("node：无 desc 的英文名不可读", false, labels.IsNodeReadable("NoDescNode"));
    Same("node：中文名本身就可读", true, labels.IsNodeReadable("舰团每日委托-可以做委托"));

    // ---- 2. 任务边界
    var projector = new ExternalLogProjector(labels, maafw: true);
    long now = 1_000_000;
    var start = projector.Project(TaskStartLine, now);
    Assert(start.Emit, "任务开始：不该被丢弃");
    Same("任务开始：面板用中文名", "▶ 任务开始：🤝拜访好友", start.PanelText);
    Same("任务开始：节点档用 entry", "▶ 任务 VisitFriendsMain", start.NodeText);
    Same("任务开始：类型", ExternalLogKind.TaskStart, start.Kind);

    // 同一 entry 未结束就重发（MaaFW 会重发 Starting）→ 丢弃
    var duplicate = projector.Project(TaskStartLine, now + 200);
    Assert(!duplicate.Emit, "任务开始：未结束的重发应丢弃");

    // ---- 3. focus 只有"键等于当前事件"才显示
    Assert(!projector.Project(FocusMismatchedLine, now + 300).Emit, "focus：键不匹配时不该输出");
    var focus = projector.Project(FocusLine, now + 400);
    Assert(focus.Emit, "focus：命中时应输出");
    Same("focus：剥掉 HTML 标签", "获得", focus.PanelText);
    Same("focus：类型", ExternalLogKind.Notice, focus.Kind);

    // 连续同一条 focus（双线程各打一遍）→ 只留一条
    Assert(!projector.Project(FocusLine, now + 500).Emit, "focus：连续重复应丢弃");

    // ---- 4. 已经有 focus 的任务里，节点名不再上屏（否则行数翻倍）
    var nodeInFocusTask = projector.Project(NodeLine, now + 600);
    Assert(nodeInFocusTask.Emit, "节点：节点档必须保留");
    Same("节点：面板档在有 focus 后不显示", "", nodeInFocusTask.PanelText);
    Same("节点：节点档缩进两格", "  ▸ VisitFriendsMenuAssistControlNexus", nodeInFocusTask.NodeText);

    // ---- 5. `Succeeded` 按 key 取节点名，不能取首个 name
    var succeeded = projector.Project(NodeSucceededLine, now + 700);
    Assert(!succeeded.Emit, "节点完成：当前实现只计数，不上屏");

    // ---- 6. 中间层 WRN：不单独出，作为失败原因
    var internalWarn = projector.Project(InternalWarnLine, now + 800);
    Assert(!internalWarn.Emit, "中间层 WRN：不该单独出行");
    var failed = new ExternalLogProjector(labels, maafw: true);
    failed.Project(TaskStartLine, now);
    failed.Project(InternalWarnLine, now + 10);
    var failLine =
        "[13:22:42] [2026-10-29 13:22:42.100][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
        "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Tasker.Task.Failed] " +
        "[details={\"entry\":\"VisitFriendsMain\"}]";
    var failure = failed.Project(failLine, now + 1000);
    Same("任务失败：带原因", "✘ 任务失败：🤝拜访好友（1s） · node not completed, handle error",
        failure.PanelText);
    Same("任务失败：类型", ExternalLogKind.TaskFail, failure.Kind);

    // ---- 7. 噪声与异种进程行直接丢
    Assert(!projector.Project(NoiseLine, now + 900).Emit, "噪声：cache is empty 应丢弃");
    Assert(!projector.Project(ForeignLine, now + 910).Emit, "异种进程行：应丢弃");

    // ---- 8. 外壳告警：剥掉 Yomori 的级别前缀，只留消息
    var shell = projector.Project(ShellWarnLine, now + 920);
    Assert(shell.Emit, "外壳告警：应保留");
    Same("外壳告警：去掉前缀", "未找到语言 zh_cn 的翻译文件配置", shell.PanelText);

    // ---- 9. 没有任何 focus 的任务里，节点按 30 秒节流上屏，且只显示中文 desc
    var flat = new ExternalLogProjector(labels, maafw: true);
    flat.Project(TaskStartLine, now);
    var firstNode = flat.Project(NodeLine, now + 1000);
    Same("节点（无 focus）：面板显示 desc 而不是英文节点名", "▸ 点开好友菜单", firstNode.PanelText);
    Same("节点（无 focus）：节点档仍是原名", "  ▸ VisitFriendsMenuAssistControlNexus", firstNode.NodeText);
    var nextNode =
        "[13:18:40] [2026-10-29 13:18:40.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
        "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.PipelineNode.Starting] " +
        "[details={\"focus\":null,\"name\":\"SceneEnterMenuFriendsList\"}]";
    var throttled = flat.Project(nextNode, now + 2000);
    Same("节点（无 focus）：30 秒内的第二个节点不再上屏", "", throttled.PanelText);
    Assert(throttled.Emit, "节点（无 focus）：节流只影响面板档，节点档仍保留");
    var reopened = flat.Project(nextNode, now + 40_000);
    Same("节点（无 focus）：过了节流窗口再出一行", "▸ 进入好友列表", reopened.PanelText);

    // ---- 9b. 无 desc 的英文节点名（agent 动态注册）不进面板 —— 面板不能又变回一堆代码
    var dynamicNode =
        "[13:18:45] [2026-10-29 13:18:45.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
        "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.PipelineNode.Starting] " +
        "[details={\"focus\":null,\"name\":\"" + DynamicNodeName + "\"}]";
    var dynamicProjection = flat.Project(dynamicNode, now + 90_000);
    Same("动态节点（无 desc）：面板不显示", "", dynamicProjection.PanelText);
    Assert(dynamicProjection.Emit, "动态节点（无 desc）：节点档仍保留");
    Same("动态节点（无 desc）：节点档是原名", "  ▸ " + DynamicNodeName, dynamicProjection.NodeText);

    // ---- 9c. 节点失败：用 desc，且同一节点 2 秒内只出一次（双线程各打一遍）
    var nodeFailLine =
        "[13:18:50] [2026-10-29 13:18:50.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
        "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.PipelineNode.Failed] " +
        "[details={\"focus\":null,\"name\":\"VisitFriendsMenuAssistControlNexus\"}]";
    var failedNode = flat.Project(nodeFailLine, now + 100_000);
    Same("节点失败：用 desc", "✗ 节点失败：点开好友菜单", failedNode.PanelText);
    Same("节点失败：类型", ExternalLogKind.NodeFail, failedNode.Kind);
    Assert(!flat.Project(nodeFailLine, now + 100_500).Emit, "节点失败：同一节点 2 秒内的重复应丢弃");

    // 无 desc 的失败节点必须可见（失败是少数，宁可英文也不能丢）
    var failNoDesc =
        "[13:18:55] [2026-10-29 13:18:55.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
        "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.PipelineNode.Failed] " +
        "[details={\"focus\":null,\"name\":\"NoDescNode\"}]";
    Same("节点失败（无 desc）：退回原名而不是丢掉", "✗ 节点失败：NoDescNode",
        flat.Project(failNoDesc, now + 110_000).PanelText);

    // ---- 10. 内部节点（`__` 开头）不进面板
    var internalNode =
        "[13:18:50] [2026-10-29 13:18:50.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
        "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.PipelineNode.Starting] " +
        "[details={\"focus\":null,\"name\":\"__ScenePrivateMapTeleportConfirm\"}]";
    var internalProjection = flat.Project(internalNode, now + 80_000);
    Same("内部节点：面板档不显示", "", internalProjection.PanelText);
    Assert(internalProjection.Emit, "内部节点：节点档仍保留");

    // ---- 11. 心跳：60 秒起跳，最多 6 条
    var beating = new ExternalLogProjector(labels, maafw: true);
    beating.Project(TaskStartLine, now);
    Assert(beating.Tick(now + 30_000) is null, "心跳：不足 60 秒不该出");
    var beat = beating.Tick(now + 61_000);
    Assert(beat is not null, "心跳：超过 60 秒应出一条");
    Same("心跳：类型", ExternalLogKind.Heartbeat, beat!.Kind);
    for (var i = 0; i < 20; i++) { beating.Tick(now + 62_000 + i * 40_000); }
    Assert(beating.Tick(now + 3_000_000) is null, "心跳：单任务最多 6 条，之后保持安静");

    // ---- 12. 非 MaaFW 日志：一条都不许丢（三月七 / BetterGI / AUTO-MAS 全靠这条）
    var passthrough = new ExternalLogProjector(labels);
    var plain = passthrough.Project(March7thLine, now);
    Assert(plain.Emit, "非 MaaFW：不能丢行");
    Assert(plain.UseRaw, "非 MaaFW：原样放行");
    Assert(!passthrough.IsMaafw, "非 MaaFW：判定为不认识");

    // ---- 13. 幂等：把面板档的输出再喂一次，必须原样放行（主控端二次投影的前提）
    var again = new ExternalLogProjector(labels, maafw: true);
    var twice = again.Project(start.PanelText, now + 2000);
    Assert(twice.Emit && twice.UseRaw, "幂等：已投影的行再投影应原样放行");

    // ---- 14. 视图取值归一
    Same("视图：非法值回落面板", ExternalLogViews.Panel, ExternalLogViews.Normalize("nonsense"));
    Same("视图：大小写无关", ExternalLogViews.Node, ExternalLogViews.Normalize("NODE"));
}

/// <summary>
/// 采集器接线检查：真实文件 → <see cref="ExternalLogTail"/> → 投影 → 行。
///
/// <para>投影器自身的断言在上一组；这里要钉的是"它到底有没有被接进去"——
/// 单元测试全绿但 Tail 忘了调投影，界面照样是一堆英文，这类缺口只能靠端到端用例抓。</para>
/// </summary>
void TestExternalLogTailProjectsRealLines()
{
    using var temp = new TempDirectory();
    var path = Path.Combine(temp.Path, "maafw.log");

    // ⚠ 这三行是**源文件形状**（没有 [HH:mm:ss] 前缀）。实时采集读到的就是它；
    // 加上前缀反而是归档形状。早期版本只认带前缀的那种，于是线上一条都没投影。
    const string startLine =
        "[2026-10-29 13:17:13.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
        "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Tasker.Task.Starting] " +
        "[details={\"entry\":\"VisitFriendsMain\"}]";
    const string noiseLine =
        "[2026-10-29 13:17:14.190][WRN][Px82844][Tx8661][OCRer.cpp][L139]" +
        "[MaaNS::VisionNS::OCRer::handle_cached] cache is empty [name=x]";
    const string focusLine =
        "[2026-10-29 13:17:15.190][INF][Px82844][Tx54350][Utils/EventDispatcher.hpp][L65]" +
        "[MaaNS::EventDispatcher::notify] !!!OnEventNotify!!! [handle=true] [msg=Node.Action.Succeeded] " +
        "[details={\"focus\":{\"Node.Action.Succeeded\":\"画面检查通过\"},\"name\":\"X\"}]";

    File.WriteAllLines(path, new[] { startLine, noiseLine, focusLine }, new UTF8Encoding(false));

    using var tail = new ExternalLogTail(path, "*.log", ExternalLogEncodings.Utf8, followTail: false,
        baseDirectory: temp.Path);
    var lines = tail.Poll(Array.Empty<string>());

    Same("接线：两行有效（任务开始 + 提示），噪声被丢", 2, lines.Count);
    // 本用例的临时目录里没有 interface.json，所以任务名只能是 entry —— 这里钉"投影确实生效"
    Same("接线：任务开始被投影", "▶ 任务开始：VisitFriendsMain", lines[0].Text);
    Same("接线：focus 变成人话", "画面检查通过", lines[1].Text);
    Same("接线：类型", ExternalLogKind.Notice, lines[1].Kind);
    // 归档按设计写**节点档**（"跑到哪一步断了"），所以这里必须是 entry 而不是中文任务名
    Same("接线：归档走节点档", "▶ 任务 VisitFriendsMain", lines[0].ArchiveText);
}

/// <summary>
/// 拿真实归档重放一遍投影（P0 验收判据 1 / 3 的可执行版本）。
///
/// <para>用法：<c>--replay &lt;日志&gt; &lt;项目目录|-&gt; [输出]</c>。
/// 时间取每行自带的 `[HH:mm:ss]` 前缀 —— 节流与心跳都按真实时间推进，
/// 而不是"每行加 1 秒"那种假时钟。</para>
/// </summary>
static int ReplayExternalLog(string[] args)
{
    if (args.Length < 3)
    {
        Console.Error.WriteLine("Usage: --replay <logPath> <projectDir|-> [outPath]");
        return 2;
    }

    var logPath = args[1];
    var projectDir = args[2];
    var outPath = args.Length > 3 ? args[3] : logPath + ".panel.log";
    if (!File.Exists(logPath))
    {
        Console.Error.WriteLine($"log not found: {logPath}");
        return 2;
    }

    var labels = projectDir == "-" ? LogLabelMap.Empty : LogLabelStore.Get(projectDir);

    // 与采集器同一套判定：先看文件开头，再逐行兜底
    using var head = File.OpenRead(logPath);
    var probe = new byte[512 * 1024];
    var read = head.Read(probe, 0, probe.Length);
    var maafw = ExternalLogGrammar.DetectMaafw(Encoding.Latin1.GetString(probe, 0, read));
    Console.WriteLine($"labels={labels.Count} maafw={maafw}");

    var projector = new ExternalLogProjector(labels, maafw);
    var output = new List<string>(4096);
    long lastHms = 0;
    var dropped = 0;
    var raw = 0;
    var panel = 0;

    // 两种输入都要能喂：归档行（带 [HH:mm:ss] 前缀）与源文件行（MaaFW 原生形状）。
    // 源文件行的形状是 `[2026-10-29 18:31:45.556][INF]…`，时间从行首的日期时间里取。
    var sourceShape = false;
    foreach (var line in File.ReadLines(logPath))
    {
        var match = ExternalLogGrammar.ArchivePrefix.Match(line);
        if (!match.Success)
        {
            if (!sourceShape) { sourceShape = true; }
            var stamp = System.Text.RegularExpressions.Regex.Match(line,
                @"^\[\d{4}-\d{2}-\d{2} (\d{2}):(\d{2}):(\d{2})");
            if (!stamp.Success) { dropped++; continue; }

            var sourceNow = long.Parse(stamp.Groups[1].Value) * 3600_000 +
                            long.Parse(stamp.Groups[2].Value) * 60_000 +
                            long.Parse(stamp.Groups[3].Value) * 1000;
            if (sourceNow < lastHms) { sourceNow += 24 * 3600_000; }
            lastHms = sourceNow;

            var projected = projector.Project(line, sourceNow);
            if (!projected.Emit) { dropped++; continue; }
            if (projected.UseRaw) { raw++; output.Add(line); continue; }
            if (projected.PanelText.Length == 0) { dropped++; continue; }
            panel++;
            output.Add($"{stamp.Groups[1].Value}:{stamp.Groups[2].Value}:{stamp.Groups[3].Value}  {projected.PanelText}");
            continue;
        }

        var hms = match.Groups["hms"].Value;
        var now = hms.Length == 8
            ? long.Parse(hms[..2]) * 3600_000 +
              long.Parse(hms.Substring(3, 2)) * 60_000 + long.Parse(hms.Substring(6, 2)) * 1000
            : lastHms + 1000;
        if (now < lastHms) { now += 24 * 3600_000; }   // 跨零点
        lastHms = now;

        var projection = projector.Project(line, now);
        if (!projection.Emit) { dropped++; continue; }
        if (projection.UseRaw)
        {
            raw++;
            output.Add(line);
            continue;
        }

        if (projection.PanelText.Length == 0) { dropped++; continue; }
        panel++;
        output.Add($"{hms}  {projection.PanelText}");

        // 心跳 / 空档判定：采集器每拍都会调，重放时按行时间补上
        var beat = projector.Tick(now);
        if (beat is not null && beat.PanelText.Length > 0)
        {
            panel++;
            output.Add($"{hms}  {beat.PanelText}");
        }
    }

    File.WriteAllLines(outPath, output, new UTF8Encoding(false));
    Console.WriteLine($"shape={(sourceShape ? "source" : "archive")} lines={File.ReadLines(logPath).Count()} " +
                      $"panel={panel} raw={raw} dropped={dropped} out={output.Count}");
    Console.WriteLine($"written: {outPath}");
    return 0;
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static void Equal<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"{message}; expected '{expected}', actual '{actual}'");
    }
}

static void TestExternalLogTailLargeBacklog()
{
    using var temp = new TempDirectory();
    var path = Path.Combine(temp.Path, "backlog.log");
    const int lineCount = 4501;
    using (var writer = new StreamWriter(path, append: false, new UTF8Encoding(false)))
    {
        for (var i = 0; i < lineCount; i++)
        {
            writer.WriteLine($"[INFO] backlog-{i:D4}");
        }
    }

    using var tail = new ExternalLogTail(path, "*.log", ExternalLogEncodings.Utf8, followTail: false);
    var seen = new List<string>(lineCount);
    for (var poll = 0; poll < 100 && seen.Count < lineCount; poll++)
    {
        var rows = tail.Poll(Array.Empty<string>());
        Assert(rows.Count <= 200, $"poll {poll + 1} respects the bounded output batch");
        seen.AddRange(rows.Select(row => row.Text));
    }

    Equal(lineCount, seen.Count, "large backlog is completely drained across multiple polls");
    for (var i = 0; i < lineCount; i++)
    {
        Equal($"[INFO] backlog-{i:D4}", seen[i], $"backlog row {i} remains ordered and is not duplicated");
    }

    Equal(0, tail.Poll(Array.Empty<string>()).Count, "poll after complete backlog drain does not duplicate rows");
}
static void TestExternalLogTailOversizeAndUtf16Utf32()
{
    using var temp = new TempDirectory();
    var oversizePath = Path.Combine(temp.Path, "oversize.log");
    var prefix = "[ERROR] " + new string('x', 120_000);
    File.WriteAllText(oversizePath, prefix, new UTF8Encoding(false));
    using var oversizeTail = new ExternalLogTail(oversizePath, "*.log", ExternalLogEncodings.Utf8, followTail: false);
    var first = oversizeTail.Poll(Array.Empty<string>());
    Equal(0, first.Count, "an incomplete oversized line remains pending until its newline");
    Assert(prefix.Length > 64 * 1024, "oversized line fixture exceeds the pending bound");

    File.AppendAllText(oversizePath, "\n[INFO] after-oversize\n", new UTF8Encoding(false));
    var recovered = oversizeTail.Poll(Array.Empty<string>());
    Equal(2, recovered.Count, "oversized line and its following normal line are both recovered");
    Assert(recovered[0].Text.Contains("日志行原始字节超限", StringComparison.Ordinal), "oversized line is explicitly marked as truncated");
    Equal("[INFO] after-oversize", recovered[1].Text, "normal line after oversized input is not swallowed");

    AssertEncodingInSingleByteChunks(temp.Path, "utf16le.log", new UnicodeEncoding(false, true), "utf16le-一", "utf16le-二");
    AssertEncodingInSingleByteChunks(temp.Path, "utf16be.log", new UnicodeEncoding(true, true), "utf16be-一", "utf16be-二");
    AssertEncodingInSingleByteChunks(temp.Path, "utf32le.log", new UTF32Encoding(false, true), "utf32le-一", "utf32le-二");
    AssertEncodingInSingleByteChunks(temp.Path, "utf32be.log", new UTF32Encoding(true, true), "utf32be-一", "utf32be-二");
}

static void AssertEncodingInSingleByteChunks(string directory, string fileName, Encoding encoding,
    string firstExpected, string secondExpected)
{
    var path = Path.Combine(directory, fileName);
    var bytes = encoding.GetPreamble().Concat(encoding.GetBytes(firstExpected + "\n" + secondExpected + "\n")).ToArray();
    File.WriteAllBytes(path, Array.Empty<byte>());
    using var tail = new ExternalLogTail(path, "*.log", ExternalLogEncodings.Auto, followTail: false);
    var seen = new List<string>();
    for (var i = 0; i < bytes.Length; i++)
    {
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.WriteByte(bytes[i]);
            stream.Flush();
        }
        var rows = tail.Poll(Array.Empty<string>());
        seen.AddRange(rows.Select(row => row.Text));
    }

    Equal(2, seen.Count, $"{fileName} emits both complete lines from bytewise chunks");
    Equal(firstExpected, seen[0], $"{fileName} decodes first line");
    Equal(secondExpected, seen[1], $"{fileName} decodes second line");
}
static void TestAgentPayloadIdentity(string logDirectory)
{
    using var temp = new TempDirectory();
    var source = Path.Combine(temp.Path, "source");
    var target = Path.Combine(temp.Path, "target");
    Directory.CreateDirectory(source);
    Directory.CreateDirectory(target);
    var sourceExe = Path.Combine(source, "Yomori.exe");
    var targetExe = Path.Combine(target, "Yomori.exe");
    File.WriteAllText(sourceExe, "original manifest");
    File.WriteAllText(targetExe, "asInvoker patched manifest");
    File.SetLastWriteTimeUtc(targetExe, DateTime.UtcNow.AddDays(1));
    foreach (var file in new[] { "Yomori.dll", "Yomori.deps.json", "Yomori.runtimeconfig.json", "Yomori.pri" })
    {
        File.WriteAllText(Path.Combine(source, file), "new build");
        File.WriteAllText(Path.Combine(target, file), "new build");
    }
    Assert(AgentPayloadIdentity.Matches(sourceExe, targetExe), "manifest differences do not prevent reuse of identical managed payload");
    File.WriteAllText(Path.Combine(target, "Yomori.dll"), "old build");
    Assert(!AgentPayloadIdentity.Matches(sourceExe, targetExe), "newer patched EXE cannot hide same-size stale DLL");
    File.WriteAllText(Path.Combine(target, "Yomori.dll"), "new build");
    File.WriteAllText(Path.Combine(target, "Yomori.pri"), "old build");
    Assert(!AgentPayloadIdentity.Matches(sourceExe, targetExe), "stale PRI prevents reuse");
    File.Delete(Path.Combine(target, "Yomori.pri"));
    Assert(!AgentPayloadIdentity.Matches(sourceExe, targetExe), "missing payload prevents reuse");
    if (!OperatingSystem.IsWindows()) return;

    const string id = "56a1ac004293";
    const string privateName = "PrivateAgentPayloadPathFixture";
    var requiredSource = Path.Combine(source, "Yomori.pri");
    var requiredTarget = Path.Combine(target, "Yomori.pri");
    File.WriteAllText(requiredSource, privateName);
    File.WriteAllText(requiredTarget, privateName);
    using (File.Open(requiredTarget, FileMode.Open, FileAccess.Read, FileShare.None))
        Assert(!AgentPayloadIdentity.Matches(sourceExe, targetExe, id), "a locked file prevents reuse");
    Assert(AgentPayloadIdentity.Matches(sourceExe, targetExe, id), "a released file can be verified again");
    var journal = ReadFailureJournal(logDirectory);
    Assert(journal.Any(line => line.Contains("agent-payload.compare-identity ") && line.Contains($" {id} ") &&
        line.Contains("hresult=0x80070020")), "the sharing violation keeps the original HRESULT and deployment ID");
    Assert(journal.All(line => !line.Contains(privateName)), "the payload contents stay private");
}

static void TestAgentCapabilities()
{
    using var temp = new TempDirectory();
    var bridge = new RdpBridge(temp.Path);
    var session = new RdpChannelSession(null, bridge);
    var now = DateTimeOffset.Now;
    session.Begin("capability", 1, now);
    bridge.ResetStatus("capability");
    session.Tick(bridge.TryReadStatus()!, now, 90);
    Assert(session.LiveLogStatusText.Contains("等待代理"), "controller placeholder is not an old-agent verdict");
    var status = bridge.TryReadStatus()!;
    status.AgentUser = "test-agent";
    status.LiveLogProtocol = RdpLiveLogProtocol.Current;
    session.Tick(status, now, 90);
    Assert(session.LiveLogStatusText.Contains("正在接收"), "new agent capability is accepted in idle state");
    status.LiveLogProtocol = 0;
    session.Tick(status, now, 90);
    Assert(session.LiveLogStatusText.Contains("未声明"), "legacy agent remains distinguishable");
}

static void TestAgentManagerStartup(string logDirectory)
{
    const string firstId = "17a9c001";
    const string secondId = "17a9c002";
    const string privateText = "synthetic-credential-reader-private-data";
    var first = new RdpChannel { Id = firstId, AgentPort = RdpConfig.AgentPortStart, User = "synthetic-first" };
    var second = new RdpChannel { Id = secondId, AgentPort = RdpConfig.AgentPortStart + 1, User = "synthetic-second" };
    var attempts = new List<string?>();
    RdpSessionService.CredentialReader = (_, user) =>
    {
        attempts.Add(user);
        if (user == first.User) throw new IOException(privateText);
        return null;
    };
    try
    {
        using var manager = new AgentSessionManager(_ => throw new InvalidOperationException(privateText));
        manager.StartListeners([first, second]);
        Assert(attempts.SequenceEqual(new[] { first.User, second.User }), "startup continues to the second channel");
        Assert(manager.TryGetServer(first) is null && manager.TryGetServer(second) is null, "failed listeners are not published");
        manager.Dispose();
        Assert(manager.GetOrCreate(second) is null && attempts.Count == 2, "a disposed manager does not reopen listeners");
    }
    finally { RdpSessionService.CredentialReader = null; }

    var journal = ReadFailureJournal(logDirectory);
    Assert(journal.Any(line => line.Contains("agent-manager.read-credential ") && line.Contains($" {firstId} {first.AgentPort} ")),
        "the credential exception retains the channel ID and listener port");
    Assert(journal.Any(line => line.Contains("agent-manager.credential-missing ") && line.Contains($" {secondId} {second.AgentPort} ")),
        "the following channel records its own credential result");
    Assert(journal.Any(line => line.Contains("agent-manager.log-callback ") && line.Contains($" {firstId} ")) &&
        journal.Any(line => line.Contains("agent-manager.log-callback ") && line.Contains($" {secondId} ")),
        "the throwing observer is reported for each channel");
    Assert(journal.Any(line => line.Contains("agent-manager.listener-after-dispose ") && line.Contains($" {secondId} ")),
        "a late listener request has its own diagnostic");
    Assert(journal.All(line => !line.Contains(privateText)), "credential and observer exception text stays private");
}

static async Task TestAgentGatewaySinkFailure(string logDirectory)
{
    const string account = "synthetic-gateway";
    const string failedId = "abc123def501";
    const string nextId = "abc123def502";
    const string privateText = "synthetic-stats-destination-path";
    using var temp = new TempDirectory();
    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var token = budget.Token;
    var key = Convert.ToBase64String(new byte[32]);
    var keyPath = Path.Combine(temp.Path, "agent.key");
    File.WriteAllText(keyPath, key);
    using var server = new AgentSessionServer(0, account, keyPath, _ => { }, "17a9c003");
    server.Start();
    var port = server.BoundPort;
    var saved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var gateway = new AgentSessionGateway(server, $"127.0.0.1:{port}", port, stats =>
    {
        if (stats.Id == failedId) throw new IOException(privateText);
        saved.TrySetResult(stats.Id);
    });
    gateway.ResetStatus(nextId);
    using var client = new TcpClient();
    var (reader, writer) = await ConnectAgentAsync(client, port, account, key, 12343, token);
    Assert(await reader.ReadFrameAsync(token) is HelloOkFrame, "the agent authenticated");
    writer.Write(new StatsFrame { Id = failedId });
    writer.Write(new StatsFrame { Id = nextId });
    writer.Write(new StatusFrame { Id = nextId, Phase = "done", Events = null! });
    Equal(nextId, await saved.Task.WaitAsync(token), "the sink receives the next frame after a failure");
    while (gateway.LastStatusPhase != "done") await Task.Delay(20, token);
    Assert(gateway.TryReadStatus() is { Phase: "done", Events.Count: 0 },
        "a terminal status is still readable when the wire event list is null");
    Assert(gateway.DrainStats().Select(frame => frame.Id).SequenceEqual(new[] { failedId, nextId }),
        "both received frames remain visible in the gateway queue");
    gateway.Dispose();
    Assert(!gateway.IsOnline, "the disposed gateway reports unavailable");

    var journal = ReadFailureJournal(logDirectory);
    Assert(journal.Any(line => line.Contains("agent-gateway.save-stats ") && line.Contains($" {failedId} {port} ")),
        "a sink failure is correlated with the statistics frame and its port");
    Assert(journal.Any(line => line.Contains("agent-gateway.null-status-collections ") && line.Contains($" {nextId} 1 ")),
        "the malformed events list is correlated with the command whose terminal status was preserved");
    Assert(journal.All(line => !line.Contains(privateText)), "the destination exception text stays private");
}

static string[] ReadFailureJournal(string logDirectory) =>
    Directory.EnumerateFiles(Path.Combine(logDirectory, "failures"), "failures-*.log").SelectMany(File.ReadLines).ToArray();

static void TestStatsRefreshDiagnostics(string logDirectory)
{
    const string missing = "c68d50ee3600";
    const string locked = "c68d50ee3601";
    const string malformed = "c68d50ee3602";
    const string privateTask = "private-stats-refresh-fixture";
    using var temp = new TempDirectory();
    var bridge = RdpBridge.For(temp.Path);
    var fallback = Directory.CreateDirectory(Path.Combine(temp.Path, "fallback")).FullName;
    var fallbackFile = Path.Combine(fallback, StatsSourcePlanner.HistoryFileName);
    File.WriteAllText(fallbackFile, """{"fallback":{"Count":2}}""");
    StatsSource[] sources =
    [
        new("Channel", StatsSourceKind.Bridge, temp.Path),
        new("Channel", StatsSourceKind.AgentPayload, fallback),
    ];

    Assert(StatsSourcePlanner.Collect(sources, missing).Single().History["fallback"].Count == 2,
        "a missing bridge snapshot uses the old statistics source");
    File.WriteAllText(bridge.StatsPath, """{"bridge":{"Count":3}}""");
    if (OperatingSystem.IsWindows())
    {
        using (File.Open(bridge.StatsPath, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert(StatsSourcePlanner.Collect(sources, locked).Single().History["fallback"].Count == 2,
                "a fully locked snapshot leaves the fallback available");
        Assert(StatsSourcePlanner.Collect(sources, locked).Single().History["bridge"].Count == 3,
            "after release the bridge again takes precedence");
    }

    File.WriteAllText(bridge.StatsPath, "{\"" + privateTask + "\":");
    File.WriteAllText(fallbackFile, "{\"" + privateTask + "\":");
    Assert(StatsSourcePlanner.Collect(sources, malformed).Count == 0,
        "corrupt snapshot and history are reported independently");

    var journal = ReadFailureJournal(logDirectory);
    Assert(journal.All(row => !row.Contains($" {missing} ")), "normal missing snapshots have no failure event");
    if (OperatingSystem.IsWindows())
    {
        var lockedRows = journal.Where(row => row.Contains($" {locked} ")).ToArray();
        for (var attempt = 1; attempt <= 4; attempt++)
            Assert(lockedRows.Any(row => row.Contains(" rdp-bridge.read-stats-retry ") &&
                row.Contains($"hresult=0x80070020 count={attempt}")), $"sharing violation in attempt {attempt} was lost");
        Assert(lockedRows.Any(row => row.Contains(" rdp-bridge.read-stats ") && row.Contains("hresult=0x80070020 count=5")),
            "the exhausted read keeps the fifth attempt and error code");
    }
    foreach (var stage in new[] { "rdp-bridge.parse-stats", "runtime-stats.read-history" })
        Assert(journal.Any(row => row.Contains($" {stage} ") && row.Contains($" {malformed} ")), $"{stage} lost the refresh ID");
    Assert(journal.All(row => !row.Contains(privateTask)), "diagnostic output excludes statistics contents");
}

static void TestAgentStatsArtifacts(string logDirectory)
{
    const string commandId = "abc123def601";
    const string privateTask = "synthetic-private-stats-task";
    using var temp = new TempDirectory();
    var bridge = RdpBridge.For(temp.Path);
    var today = new DateTime(2026, 1, 2);
    const string originalSnapshot = "{\"old\":{\"Count\":1}}";
    File.WriteAllText(bridge.StatsPath, originalSnapshot);
    var frame = new StatsFrame
    {
        Id = commandId,
        Records = [null!, new StatsRecord { Name = "bad", Count = -1 },
            new StatsRecord { Name = privateTask, Count = 1 }, new StatsRecord { Name = privateTask, Count = 2 }],
        Runs = [new RuntimeRecord { TaskName = privateTask, ElapsedSeconds = 10, Time = "2026-01-02 09:08:07" }],
    };
    var archivePath = Path.Combine(temp.Path, $"stats-{commandId}.ndjson");
    var runPath = Path.Combine(temp.Path, RuntimeStatsTimeline.BridgeRunsDirectory,
        $"run-{RuntimeStatsTimeline.ArchiveId(commandId)}.json");
    using (File.Open(bridge.StatsPath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var published = AgentArtifactSink.PublishStats(temp.Path, frame, ThrowObserver);
        Assert(!published.SnapshotWritten && published.RunWritten && published.HasVisibleChanges,
            "a locked snapshot still allows the run and archive to publish");
        Assert(File.Exists(archivePath) && File.Exists(runPath), "both independent outputs were recorded");
    }
    Equal(originalSnapshot, File.ReadAllText(bridge.StatsPath), "the locked snapshot was preserved");
    var originalRun = File.ReadAllText(runPath);
    var originalArchive = File.ReadAllText(archivePath);
    Assert(AgentProtocol.Deserialize(originalArchive) is StatsFrame saved && saved.Records.Count == 4,
        "the raw archive captured all source rows before snapshot filtering");

    frame.Runs[0].ElapsedSeconds = 25;
    using (File.Open(runPath, FileMode.Open, FileAccess.Read, FileShare.None))
    using (File.Open(archivePath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        var published = AgentArtifactSink.PublishStats(temp.Path, frame, ThrowObserver);
        Assert(published.SnapshotWritten && !published.RunWritten && published.HasVisibleChanges,
            "blocked run and archive publication still allows the filtered snapshot to publish");
    }
    Equal(originalRun, File.ReadAllText(runPath), "blocked publication preserves the prior run");
    Equal(originalArchive, File.ReadAllText(archivePath), "blocked publication preserves the prior raw archive");
    var history = bridge.TryReadStatsSnapshot()!;
    Assert(history.Count == 1 && history[privateTask].Count == 2, "invalid rows are skipped and the later duplicate wins");

    var recovered = AgentArtifactSink.PublishStats(temp.Path, frame);
    Assert(recovered.SnapshotWritten && recovered.RunWritten, "retry publishes both visible artifacts after release");
    Assert(File.ReadAllText(runPath) != originalRun && File.ReadAllText(archivePath) != originalArchive,
        "retry replaces both previous artifacts with the new version");
    var timeline = RuntimeStatsTimeline.Load(temp.Path, [new StatsSource("Synthetic", StatsSourceKind.Bridge, temp.Path)], today);
    Assert(timeline.Count == 1 && timeline[0].Seconds == 25 && timeline[0].TaskName == privateTask,
        "the refreshed timeline parses the replaced run with its latest duration");
    Assert(!Directory.EnumerateFiles(temp.Path, "*.tmp", SearchOption.AllDirectories).Any(), "temporary outputs were removed");

    var journal = ReadFailureJournal(logDirectory);
    foreach (var stage in new[] { "rdp-bridge.write-stats", "runtime-stats.run.publish-json",
        "agent-artifact.stats-archive.publish-ndjson", "agent-artifact.stats-log-callback",
        "agent-artifact.run-written", "agent-artifact.stats-snapshot-written", "agent-artifact.stats-archive-written" })
        Assert(journal.Any(line => line.Contains($" {stage} ") && line.Contains($" {commandId} ")), $"{stage} retained the command ID");
    Assert(journal.Any(line => line.Contains(" agent-artifact.invalid-stats-records ") && line.EndsWith(" count=2")) &&
        journal.Any(line => line.Contains(" agent-artifact.duplicate-stats-records ") && line.EndsWith(" count=1")),
        "invalid and duplicate record counts are visible");
    Assert(journal.All(line => !line.Contains(privateTask) && !line.Contains(temp.Path)), "structured logs omit task names and paths");

    void ThrowObserver(string _) => throw new IOException(privateTask);
}

static void TestAgentShotArtifacts(string logDirectory)
{
    const string commandId = "abc123def602";
    const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLbtAAAAABJRU5ErkJggg==";
    using var temp = new TempDirectory();
    var shot = new ShotFrame { Id = commandId, TaskName = "synthetic-shot", Stage = "before_kill", Data = "!" };
    Assert(AgentArtifactSink.SaveShot(temp.Path, shot) is null, "invalid Base64 is rejected");
    shot.Data = Convert.ToBase64String(new byte[] { 1, 2, 3 });
    Assert(AgentArtifactSink.SaveShot(temp.Path, shot) is null, "a non-PNG payload is rejected before writing");

    shot.Data = png;
    var path = AgentArtifactSink.SaveShot(temp.Path, shot, _ => throw new IOException("synthetic-preview-observer"));
    Assert(path is not null && File.ReadAllBytes(path).SequenceEqual(Convert.FromBase64String(png)),
        "a throwing log observer does not change the successful PNG publication result");
    using (File.Open(path!, FileMode.Open, FileAccess.Read, FileShare.None))
        Assert(AgentArtifactSink.SaveShot(temp.Path, shot) is null, "an occupied PNG destination fails explicitly");
    Assert(File.ReadAllBytes(path!).SequenceEqual(Convert.FromBase64String(png)), "the previous PNG is preserved on failure");
    Assert(AgentArtifactSink.SaveShot(temp.Path, shot) == path, "releasing the destination makes retry possible");

    var journal = ReadFailureJournal(logDirectory);
    foreach (var stage in new[] { "agent-artifact.decode-shot", "agent-artifact.shot-invalid-png",
        "agent-artifact.shot-log-callback", "agent-shot.publish-png" })
        Assert(journal.Any(line => line.Contains($" {stage} ") && line.Contains($" {commandId} ")), $"{stage} retained the command ID");
    Assert(journal.All(line => !line.Contains("synthetic-preview-observer") && !line.Contains(png)), "logs omit observer details and image data");
}

static async Task TestAgentSessionReplacement(string logDirectory)
{
    const string account = "synthetic-agent-account";
    const string privateText = "synthetic-private-agent-data";
    const string oldRequestId = "abc123def401";
    const string newRequestId = "abc123def402";
    const string cancelledRequestId = "abc123def403";
    const int oldPid = 12341;
    const int newPid = 12342;
    using var temp = new TempDirectory();
    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var token = budget.Token;
    var keyPath = Path.Combine(temp.Path, "agent.key");
    var key = Convert.ToBase64String(new byte[32]);
    File.WriteAllText(keyPath, key);
    using var server = new AgentSessionServer(0, account, keyPath, _ => { });
    server.Start();
    var port = server.BoundPort;
    Assert(port > 0, "an ephemeral loopback port was assigned");
    server.Start();
    Equal(port, server.BoundPort, "the listener starts once");

    using var rejected = new TcpClient();
    var (rejectedReader, _) = await ConnectAgentAsync(rejected, port, account, key, oldPid, token, validKey: false);
    Assert(await rejectedReader.ReadFrameAsync(token) is HelloRejectFrame, "invalid MAC was rejected");
    Assert(!server.IsOnline, "a rejected connection does not publish a session");

    using var first = new TcpClient();
    var (firstReader, firstWriter) = await ConnectAgentAsync(first, port, account, key, oldPid, token);
    Assert(await firstReader.ReadFrameAsync(token) is HelloOkFrame, "the first agent authenticated");
    firstWriter.Write(new StatusFrame { Id = oldRequestId, Phase = "running", StatusText = privateText });
    Equal(oldRequestId, (await server.Statuses.ReadAsync(token)).Id, "the first agent published status");

    var retired = server.CallMcpAsync(new McpCallFrame { Id = oldRequestId, Op = "synthetic" },
        Timeout.InfiniteTimeSpan, token);
    Assert(await firstReader.ReadFrameAsync(token) is McpCallFrame { Id: oldRequestId }, "the first agent received its request");

    using var second = new TcpClient();
    var (secondReader, secondWriter) = await ConnectAgentAsync(second, port, account, key, newPid, token);
    Assert(await secondReader.ReadFrameAsync(token) is HelloOkFrame, "the replacement agent authenticated");
    var disconnected = await retired.WaitAsync(token);
    Assert(!disconnected.Ok && disconnected.Id == oldRequestId && disconnected.Error.Contains("已断开"),
        "replacement settles the pending request with its original ID");
    Assert(await firstReader.ReadFrameAsync(token) is ByeFrame, "the retired connection was sent a bye");
    Assert(await firstReader.ReadFrameAsync(token) is null, "the retired socket was closed");

    secondWriter.Write(new StatusFrame { Id = newRequestId, Phase = "running" });
    Equal(newRequestId, (await server.Statuses.ReadAsync(token)).Id, "the new agent owns status delivery");
    Equal(newRequestId, server.LastStatus?.Id, "the latest status belongs to the active connection");
    var followUp = server.CallMcpAsync(new McpCallFrame { Id = newRequestId, Op = "synthetic" },
        TimeSpan.FromSeconds(10), token);
    Assert(await secondReader.ReadFrameAsync(token) is McpCallFrame { Id: newRequestId }, "the replacement receives new calls");
    secondWriter.Write(new McpReplyFrame { Id = newRequestId, Ok = false, Error = privateText });
    var reply = await followUp.WaitAsync(token);
    Assert(!reply.Ok && reply.Id == newRequestId, "the replacement can resolve its own request");

    var cancelled = await server.CallMcpAsync(new McpCallFrame { Id = cancelledRequestId, Op = "synthetic" },
        TimeSpan.FromSeconds(10), new CancellationToken(canceled: true));
    Assert(!cancelled.Ok && cancelled.Id == cancelledRequestId && cancelled.Error.Contains("已取消"),
        "a cancelled request settles with its own ID");
    secondWriter.Write(new PingFrame { T = 17 });
    Assert(await secondReader.ReadFrameAsync(token) is PingFrame { Type: AgentMessageTypes.Pong, T: 17 },
        "no cancelled request was transmitted ahead of the pong");

    secondWriter.Write(new ByeFrame { Reason = privateText });
    secondWriter.Write(new StatusFrame { Id = newRequestId, Phase = "done" });
    Assert((await server.Statuses.ReadAsync(token)).Phase == "done", "status after the logoff announcement is still delivered");
    var truncated = Encoding.UTF8.GetBytes(privateText);
    await second.GetStream().WriteAsync(truncated, token);
    second.Client.Shutdown(SocketShutdown.Send);
    Assert(await secondReader.ReadFrameAsync(token) is null, "the listener closes a session with a truncated frame");
    server.Dispose();
    Equal(port, server.BoundPort, "the last bound port remains available for shutdown diagnostics");

    var logLines = ReadFailureJournal(logDirectory);
    var events = logLines.Where(line => line.Contains("[failure-v1] agent-server.", StringComparison.Ordinal)).ToArray();
    Assert(events.Any(line => line.Contains("agent-server.authentication-rejected ")), "the authentication failure is recorded");
    var accepted = events.Where(line => line.Contains("agent-server.connection-authenticated ")).ToArray();
    Equal(2, accepted.Length, "both successful handshakes are recorded");
    var connectionIds = accepted.Select(line => line.Split(' ')[6]).ToArray();
    Assert(connectionIds.All(id => id.Length == 12 && id.All(Uri.IsHexDigit)) && connectionIds[0] != connectionIds[1],
        "each accepted connection has a unique diagnostic ID");
    Assert(events.Any(line => line.Contains("agent-server.connection-replaced ") && line.Contains($" {connectionIds[0]} {oldPid} ")),
        "replacement is correlated with the old connection and PID");
    Assert(events.Any(line => line.Contains("agent-server.request-disconnected ") && line.Contains($" {oldRequestId} ")),
        "the interrupted request is correlated with its ID");
    Assert(events.Any(line => line.Contains("agent-server.request-rejected ") && line.Contains($" {newRequestId} ")),
        "the negative reply is correlated with its ID");
    Assert(events.Any(line => line.Contains("agent-server.request-cancelled ") && line.Contains($" {cancelledRequestId} ")),
        "the cancellation is correlated with its ID");
    Assert(events.Any(line => line.Contains("agent-server.peer-bye ") && line.Contains($" {connectionIds[1]} {newPid} ")),
        "the logoff announcement is recorded against the active connection");
    Assert(events.Any(line => line.Contains("agent-server.read-session-frame-truncated ") &&
        line.Contains($" {connectionIds[1]} {port} ") && line.EndsWith($" count={truncated.Length}")),
        "truncated frames are recorded with their byte count and connection ID");
    Assert(logLines.All(line => !line.Contains(privateText) && !line.Contains(account) && !line.Contains(key)),
        "structured records omit agent payloads, account names and credentials");

}

static async Task TestModelLogErrorCapture()
{
    const string account = "synthetic-agent-account";
    const string legacyCommandId = "abc123def500";
    const string commandId = "abc123def501";
    const string taskName = "synthetic task";
    using var temp = new TempDirectory();
    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var token = budget.Token;
    var keyPath = Path.Combine(temp.Path, "agent.key");
    var key = Convert.ToBase64String(new byte[32]);
    File.WriteAllText(keyPath, key);
    using var server = new AgentSessionServer(0, account, keyPath, _ => { });
    server.Start();
    var projector = new AgentLogProjector(baseDirectory: temp.Path);
    using var gateway = new AgentSessionGateway(server, "loopback", server.BoundPort, logProjector: projector);

    var task = new TaskConfig
    {
        Name = taskName,
        ScriptPath = Path.Combine(temp.Path, "fixture.exe"),
        ExternalLogPath = Path.Combine(temp.Path, "fixture.log"),
        ExternalLogPattern = "*.log",
        ExternalLogEncoding = ExternalLogEncodings.Utf8,
        ExternalLogView = ExternalLogViews.Panel,
    };

    using var olderAgent = new TcpClient();
    var (olderReader, olderWriter) = await ConnectAgentAsync(olderAgent, server.BoundPort, account, key, 12344, token);
    var legacyCommand = new RdpCommand
    {
        Id = legacyCommandId,
        EnableLogErrorScreenshot = true,
        EnableModelLogErrorScreenshot = false,
        Tasks = [task],
    };
    Assert(await olderReader.ReadFrameAsync(token) is HelloOkFrame, "the older agent authenticated");
    while (!server.IsOnline) await Task.Delay(10, token);
    Assert(!server.SupportsModelLogErrorCapture, "the older agent lacks model-only screenshot support");
    Assert(gateway.WriteCommand(legacyCommand), "the legacy fallback command was sent to the same older agent");
    var legacyFrame = await olderReader.ReadFrameAsync(token) as CommandFrame;
    Assert(legacyFrame is { Id: legacyCommandId, EnableLogErrorScreenshot: true, EnableModelLogErrorScreenshot: false } &&
           legacyFrame.Tasks.Count == 1 && legacyFrame.Tasks[0].DisplayName == task.DisplayName,
        "the older agent receives raw rule screenshots enabled and model-only screenshots disabled");

    long legacyOffset = 0;
    olderWriter.Write(new LogFrame
    {
        Id = legacyCommandId, Seq = 1, TaskName = task.DisplayName,
        Message = "[ERROR] legacy rule failure", Level = "error", CaptureTail = 7,
    });
    RdpLiveLog? legacyLog = null;
    while (legacyLog is null)
    {
        gateway.TryReadLiveLogs(legacyCommandId, ref legacyOffset, out var legacyLogs);
        if (legacyLogs.Count != 0) legacyLog = legacyLogs[0];
        else await Task.Delay(10, token);
    }
    olderWriter.Write(new PingFrame { T = 10 });
    Assert(await olderReader.ReadFrameAsync(token) is PingFrame { Type: AgentMessageTypes.Pong, T: 10 },
        "the older agent does not receive a controller CaptureLogErrorFrame");
    Assert(legacyLog is not null && legacyLog.RawCaptureId.Length == 0,
        "the legacy fallback does not mint a controller-side screenshot identifier");

    using var agent = new TcpClient();
    var (reader, writer) = await ConnectAgentAsync(agent, server.BoundPort, account, key, 12345, token, agentVersion: "3.2.10");
    Assert(await reader.ReadFrameAsync(token) is HelloOkFrame, "the supported agent authenticated");
    while (!server.SupportsModelLogErrorCapture) await Task.Delay(10, token);
    var command = new RdpCommand
    {
        Id = commandId,
        EnableModelLogErrorScreenshot = true,
        Tasks = [task],
    };
    Assert(gateway.WriteCommand(command), "the command was sent");
    Assert(await reader.ReadFrameAsync(token) is CommandFrame
        { Id: commandId, EnableModelLogErrorScreenshot: true, EnableLogErrorScreenshot: false },
        "the wire command keeps the legacy model flag without enabling raw captures");

    long offset = 0;
    var pending = new List<RdpLiveLog>();
    writer.Write(new LogFrame
    {
        Id = commandId, Seq = 1, TaskName = task.DisplayName,
        Message = "[INFO] synthetic normal", Level = "info", CaptureTail = 7,
    });
    var ordinary = await NextLiveLogAsync();
    await AssertNoCaptureAsync(11);
    Assert(ordinary.CaptureTail == 0 && ordinary.RawCaptureId.Length == 0 &&
        ordinary.Message.Contains("synthetic normal", StringComparison.Ordinal),
        "a non-rule row is projected without a screenshot token");
    ordinary.AnalysisErrors = [new AnalyzedTaskError("model summary", "12:00:00")];
    Assert(gateway.TryCaptureModelLogError(commandId, ordinary) is null &&
        ordinary.CaptureTail == 0 && ordinary.RawCaptureId.Length == 0,
        "model analysis cannot attach a screenshot token to a non-rule row");

    writer.Write(new LogFrame
    {
        Id = commandId, Seq = 2, TaskName = task.DisplayName,
        Message = "[ERROR] synthetic rule failure", Level = "error", CaptureTail = 7,
    });
    var capture = await reader.ReadFrameAsync(token) as CaptureLogErrorFrame
        ?? throw new InvalidOperationException("the rule error did not request a screenshot");
    Assert(capture.Id == commandId && capture.TaskName == taskName &&
        capture.TailToken == 7 && capture.CaptureId.Length == 12 && capture.CaptureId.All(Uri.IsHexDigit),
        "the raw rule error requests a screenshot with the original command and capture token");
    var rule = await NextLiveLogAsync();
    Assert(rule.CaptureTail == 0 && rule.RawCaptureId == capture.CaptureId &&
        rule.Message.Contains("synthetic rule failure", StringComparison.Ordinal),
        "projection preserves the rule capture id and clears the agent token");
    rule.AnalysisErrors = [new AnalyzedTaskError("model-confirmed summary", "12:34:56")];
    Assert(gateway.TryCaptureModelLogError(commandId, rule) is null &&
        rule.CaptureTail == 0 && rule.RawCaptureId == capture.CaptureId,
        "model analysis neither reuses nor replaces a rule screenshot token");

    writer.Write(new LogFrame
    {
        Id = commandId, Seq = 2, TaskName = task.DisplayName,
        Message = "[ERROR] synthetic rule failure", Level = "error", CaptureTail = 7,
    });
    writer.Write(new LogFrame
    {
        Id = commandId, Seq = 3, TaskName = task.DisplayName,
        Message = "[ERROR] synthetic untracked failure", Level = "error", CaptureTail = 0,
    });
    var untracked = await NextLiveLogAsync();
    await AssertNoCaptureAsync(12);
    Assert(untracked.CaptureTail == 0 && untracked.RawCaptureId.Length == 0 &&
        untracked.Message.Contains("synthetic untracked failure", StringComparison.Ordinal),
        "an error without an agent tail token does not request a rule screenshot");
    untracked.AnalysisErrors = [new AnalyzedTaskError("model-only failure", "12:35:00")];
    Assert(gateway.TryCaptureModelLogError(commandId, untracked) is null &&
        untracked.CaptureTail == 0 && untracked.RawCaptureId.Length == 0,
        "model analysis cannot set a screenshot token without a rule capture");

    writer.Write(new StatusFrame { Id = commandId, Phase = "done" });
    while (gateway.TryReadStatus()?.Phase != "done") await Task.Delay(10, token);
    writer.Write(new LogFrame
    {
        Id = commandId, Seq = 4, TaskName = task.DisplayName,
        Message = "[ERROR] late rule failure", Level = "error", CaptureTail = 7,
    });
    var late = await NextLiveLogAsync();
    await AssertNoCaptureAsync(13);
    Assert(late.CaptureTail == 0 && late.RawCaptureId.Length == 0,
        "a rule error in the terminal drain is archived without requesting a screenshot");
    late.AnalysisErrors = [new AnalyzedTaskError("late model summary", "12:36:00")];
    Assert(gateway.TryCaptureModelLogError(commandId, late) is null &&
        late.CaptureTail == 0 && late.RawCaptureId.Length == 0,
        "a model result delivered in the terminal drain cannot set a screenshot token");

    using var replacement = new TcpClient();
    var (replacementReader, replacementWriter) = await ConnectAgentAsync(replacement, server.BoundPort, account, key, 12346,
        token, agentVersion: "3.2.10");
    Assert(await replacementReader.ReadFrameAsync(token) is HelloOkFrame, "the replacement agent authenticated");
    while (server.CurrentGeneration is null || server.IsCurrentGeneration(rule.CaptureConnectionGeneration))
        await Task.Delay(10, token);
    Assert(!server.SendLogErrorCapture(commandId, taskName, "abc123def502", 7, rule.CaptureConnectionGeneration),
        "a token from the old connection is rejected before sending to the replacement");
    replacementWriter.Write(new PingFrame { T = 19 });
    Assert(await replacementReader.ReadFrameAsync(token) is PingFrame { Type: AgentMessageTypes.Pong, T: 19 },
        "the stale request did not reach the replacement agent");

    async Task<RdpLiveLog> NextLiveLogAsync()
    {
        while (true)
        {
            if (pending.Count > 0)
            {
                var next = pending[0];
                pending.RemoveAt(0);
                return next;
            }
            gateway.TryReadLiveLogs(commandId, ref offset, out var logs);
            if (logs.Count != 0)
            {
                pending.AddRange(logs);
                continue;
            }
            await Task.Delay(10, token);
        }
    }

    async Task AssertNoCaptureAsync(long ping)
    {
        writer.Write(new PingFrame { T = ping });
        Assert(await reader.ReadFrameAsync(token) is PingFrame { Type: AgentMessageTypes.Pong, T: ping },
            "no unexpected screenshot request was sent");
    }
}

static void TestLegacyMasProtocolCompatibility()
{
    const string legacyHello = """{"type":"hello","id":"","conditionalQueueTerminal":true,"agentVersion":"3.2.4","impl":"rust","user":"legacy-account","sessionId":2,"integrity":"synthetic-integrity","pid":12360,"lastCommandId":"","lastPhase":"","supportsPause":true,"masExecutor":4,"accountSid":"S-1-5-21-1000"}""";
    var hello = AgentProtocol.Deserialize(legacyHello) as HelloFrame;
    Assert(hello is { AgentVersion: "3.2.4", Impl: "rust", User: "legacy-account", Pid: 12360, SupportsPause: true, ConditionalQueueTerminal: true },
        "old agents advertising masExecutor and accountSid still complete the hello handshake");
    var serializedHello = AgentProtocol.Serialize(hello!);
    Assert(serializedHello.Contains("\"type\":\"hello\"", StringComparison.Ordinal) &&
           !serializedHello.Contains("masExecutor", StringComparison.Ordinal) &&
           !serializedHello.Contains("accountSid", StringComparison.Ordinal),
        "the controller no longer advertises removed MAS capabilities");
    var rejectedUnknownHello = false;
    try
    {
        AgentProtocol.Deserialize(legacyHello[..^1] + ",\"unexpected\":1}");
    }
    catch (JsonException)
    {
        rejectedUnknownHello = true;
    }
    Assert(rejectedUnknownHello, "hello still rejects fields other than the two legacy MAS fields");
    var rejectedLegacyMasDeserialize = false;
    try
    {
        AgentProtocol.Deserialize("""{"type":"mas_data","id":"legacy-4"}""");
    }
    catch (InvalidDataException)
    {
        rejectedLegacyMasDeserialize = true;
    }
    Assert(rejectedLegacyMasDeserialize, "the public deserialize path still rejects legacy mas_* frame types");

    var relativeMouse = new RelMouseFrame { Dx = 13, Dy = -7, Wheel = 2, Down = 1, Up = 3, ReleaseAll = true };
    var mouseLine = AgentProtocol.Serialize(relativeMouse);
    var roundTrip = AgentProtocol.Deserialize(mouseLine) as RelMouseFrame;
    Assert(roundTrip is { Dx: 13, Dy: -7, Wheel: 2, Down: 1, Up: 3, ReleaseAll: true },
        "relative mouse serialization and parsing remain unchanged");

    var frames = string.Join("\n",
        """{"type":"mas_data","id":"legacy-1","executionId":"e1","seq":1,"data":"AA=="}""",
        """{"type":"mas_component_begin","id":"legacy-2","executionId":"e1","name":"legacy-component","hash":"hash","bytes":1}""",
        """{"type":"mas_download_begin","id":"legacy-3","executionId":"e1","transferId":"t1","accountSid":"S-1-5-21-1000","name":"legacy-component","hash":"hash","bytes":1}""",
        mouseLine,
        """{"type":"ping","id":"","t":77}""") + "\n";
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(frames));
    var reader = new AgentFrameReader(stream);
    Assert(reader.ReadFrame() is RelMouseFrame { Dx: 13, Dy: -7, Wheel: 2, Down: 1, Up: 3, ReleaseAll: true },
        "legacy mas_* frames are discarded without affecting the following relative mouse frame");
    Assert(reader.ReadFrame() is PingFrame { T: 77 },
        "ordinary frames after legacy mas_* frames are still delivered");
    Assert(reader.ReadFrame() is null, "the reader ends cleanly after discarded legacy frames");
}

static void TestLegacyMasFileBridgeRejection()
{
    using var temp = new TempDirectory();
    var bridge = new RdpBridge(temp.Path);
    const string ciphertext = "  opaque-ciphertext-旧任务  ";
    var legacy = new TaskConfig
    {
        Name = "旧插件任务",
        Enabled = true,
        MasPlugin = "legacy-plugin",
        MasCommunityHash = "legacy-community-hash",
        MasProfileJson = ciphertext,
        ScriptPath = "ordinary.exe",
    };
    var rejected = new RdpCommand { Id = "abc123def703", Tasks = { legacy } };
    Assert(!bridge.WriteCommand(rejected), "the file bridge rejects an enabled legacy MAS task before writing command.json");
    Assert(bridge.LastError == TaskCompatibilityGuard.ReasonFor(legacy),
        "the file bridge reports the shared compatibility reason");
    Assert(!File.Exists(bridge.CommandPath), "a rejected command does not create command.json");
    Assert(legacy.MasPlugin == "legacy-plugin" && legacy.MasCommunityHash == "legacy-community-hash" &&
           legacy.MasProfileJson == ciphertext,
        "rejection leaves the original compatibility fields untouched");

    var disabledFinishLegacy = legacy.Clone();
    disabledFinishLegacy.Enabled = false;
    disabledFinishLegacy.TaskKind = TaskKinds.Finish;
    Assert(!bridge.WriteCommand(new RdpCommand { Id = "abc123def703f", Tasks = { disabledFinishLegacy } }),
        "the file bridge rejects a disabled finish legacy MAS task instead of silently dropping it");
    Assert(bridge.LastError == TaskCompatibilityGuard.ReasonFor(disabledFinishLegacy) &&
           !File.Exists(bridge.CommandPath),
        "a disabled finish legacy task is rejected before writing command.json");
    Assert(disabledFinishLegacy.MasPlugin == "legacy-plugin" && disabledFinishLegacy.MasProfileJson == ciphertext &&
           !disabledFinishLegacy.Enabled && disabledFinishLegacy.TaskKind == TaskKinds.Finish,
        "rejecting a disabled finish legacy task leaves its fields and enabled state untouched");

    var ordinaryAutoMas = new TaskConfig
    {
        Name = "普通 AUTO-MAS 脚本",
        Enabled = true,
        ScriptPath = @"C:\Tools\AUTO-MAS.exe",
    };
    Assert(!TaskCompatibilityGuard.IsLegacyMasTask(ordinaryAutoMas),
        "an ordinary AUTO-MAS.exe script task is not classified as legacy");
    Assert(bridge.WriteCommand(new RdpCommand { Id = "abc123def704", Tasks = { ordinaryAutoMas } }),
        $"an ordinary AUTO-MAS.exe script task is still accepted by the file bridge ({bridge.LastError})");
    Assert(bridge.TryReadCommand(out var ordinaryCommand) && ordinaryCommand is { Tasks.Count: 1 } &&
           ordinaryCommand.Tasks[0].ScriptPath == @"C:\Tools\AUTO-MAS.exe" &&
           ordinaryCommand.Tasks[0].MasPlugin is null &&
           ordinaryCommand.Tasks[0].MasCommunityHash is null &&
           ordinaryCommand.Tasks[0].MasProfileJson is null,
        "the ordinary script command is written without legacy MAS fields");

    var disabledLegacy = new TaskConfig
    {
        Name = "停用的旧插件任务",
        Enabled = false,
        MasPlugin = "legacy-plugin-2",
        MasCommunityHash = "legacy-hash-2",
        MasProfileJson = ciphertext,
        Order = 5,
    };
    var ordinary = new TaskConfig { Name = "普通脚本任务", Enabled = true, ScriptPath = "ordinary.exe", Order = 6 };
    Assert(bridge.WriteCommand(new RdpCommand { Id = "abc123def705", Tasks = { disabledLegacy, ordinary } }),
        $"a disabled legacy task does not block ordinary dispatch ({bridge.LastError})");
    Assert(bridge.TryReadCommand(out var mixedCommand) && mixedCommand is { Tasks.Count: 1 } &&
           mixedCommand.Tasks[0].Name == "普通脚本任务" && mixedCommand.Tasks[0].Order == 6,
        "the file bridge filters disabled legacy tasks and keeps the ordinary task and its order");
    Assert(disabledLegacy.MasPlugin == "legacy-plugin-2" && disabledLegacy.MasCommunityHash == "legacy-hash-2" &&
           disabledLegacy.MasProfileJson == ciphertext && disabledLegacy.Order == 5 && !disabledLegacy.Enabled,
        "filtering a disabled legacy task does not mutate its original fields or order");

    var clone = legacy.Clone();
    Assert(clone.MasPlugin == legacy.MasPlugin && clone.MasCommunityHash == legacy.MasCommunityHash &&
           clone.MasProfileJson == legacy.MasProfileJson && clone.IsLegacyMasTask,
        "cloning a legacy task preserves all compatibility fields verbatim");
    var roundTripped = JsonSerializer.Deserialize<TaskConfig>(JsonSerializer.Serialize(legacy));
    Assert(roundTripped is not null && roundTripped.MasPlugin == legacy.MasPlugin &&
           roundTripped.MasCommunityHash == legacy.MasCommunityHash &&
           roundTripped.MasProfileJson == legacy.MasProfileJson &&
           TaskCompatibilityGuard.IsLegacyMasTask(roundTripped),
        "JSON round-trip preserves all compatibility fields verbatim");
}

static async Task TestLegacyMasGatewayRejection()
{
    const string account = "synthetic-legacy-mas-gateway";
    using var temp = new TempDirectory();
    using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var token = budget.Token;
    var key = Convert.ToBase64String(new byte[32]);
    var keyPath = Path.Combine(temp.Path, "agent.key");
    File.WriteAllText(keyPath, key);
    using var server = new AgentSessionServer(0, account, keyPath, _ => { });
    server.Start();
    using var gateway = new AgentSessionGateway(server, "loopback", server.BoundPort);
    using var agent = new TcpClient();
    var (reader, writer) = await ConnectAgentAsync(agent, server.BoundPort, account, key, 12361, token, legacyHello: true);
    Assert(await reader.ReadFrameAsync(token) is HelloOkFrame,
        "a legacy agent advertising MAS capability still completes the controller handshake");
    while (!gateway.IsOnline) await Task.Delay(10, token);

    var ciphertext = "  legacy-profile-ciphertext  ";
    var legacy = new TaskConfig
    {
        Name = "旧插件任务",
        Enabled = true,
        MasPlugin = "legacy-plugin",
        MasCommunityHash = "legacy-hash",
        MasProfileJson = ciphertext,
        ScriptPath = "ordinary.exe",
    };
    var ordinary = new TaskConfig { Name = "普通脚本", Enabled = true, ScriptPath = "ordinary.exe" };
    var rejected = new RdpCommand { Id = "abc123def706", Tasks = { legacy, ordinary } };
    Assert(!gateway.WriteCommand(rejected),
        "the session gateway rejects a batch containing an enabled legacy MAS task before dispatch");
    Assert(gateway.LastError == TaskCompatibilityGuard.ReasonFor(legacy),
        "the session gateway reports the shared compatibility reason");

    writer.Write(new PingFrame { T = 61 });
    Assert(await reader.ReadFrameAsync(token) is PingFrame { Type: AgentMessageTypes.Pong, T: 61 },
        "the rejected batch is not sent and the ordinary session remains usable");
    Assert(legacy.MasPlugin == "legacy-plugin" && legacy.MasCommunityHash == "legacy-hash" &&
           legacy.MasProfileJson == ciphertext && legacy.Enabled,
        "gateway rejection does not mutate the source task");

    var disabledFinishLegacy = legacy.Clone();
    disabledFinishLegacy.Enabled = false;
    disabledFinishLegacy.TaskKind = TaskKinds.Finish;
    Assert(!gateway.WriteCommand(new RdpCommand { Id = "abc123def706f", Tasks = { disabledFinishLegacy } }),
        "the session gateway rejects a disabled finish legacy MAS task instead of silently dropping it");
    Assert(gateway.LastError == TaskCompatibilityGuard.ReasonFor(disabledFinishLegacy) &&
           disabledFinishLegacy.MasPlugin == "legacy-plugin" &&
           disabledFinishLegacy.MasProfileJson == ciphertext && !disabledFinishLegacy.Enabled &&
           disabledFinishLegacy.TaskKind == TaskKinds.Finish,
        "gateway rejection reports the shared reason and leaves the disabled finish legacy task untouched");

    var disabledLegacy = legacy.Clone();
    disabledLegacy.Enabled = false;
    Assert(gateway.WriteCommand(new RdpCommand { Id = "abc123def707", Tasks = { disabledLegacy, ordinary } }),
        $"a disabled legacy task does not block ordinary dispatch through the gateway ({gateway.LastError})");
    var sent = await reader.ReadFrameAsync(token) as CommandFrame;
    Assert(sent is { Id: "abc123def707", Tasks.Count: 1 } &&
           sent.Tasks[0].Name == "普通脚本" && !sent.Tasks[0].IsLegacyMasTask &&
           disabledLegacy.MasPlugin == "legacy-plugin" && disabledLegacy.MasProfileJson == ciphertext,
        "the gateway filters disabled legacy tasks and keeps compatibility fields on the original");
}

static async Task<(AgentFrameReader Reader, AgentFrameWriter Writer)> ConnectAgentAsync(
    TcpClient client, int port, string account, string key, int pid, CancellationToken token, bool validKey = true,
    string agentVersion = "3.2.4", int sessionId = 0, bool legacyHello = false)
{
    await client.ConnectAsync(IPAddress.Loopback, port, token);
    client.SendTimeout = 5_000;
    var stream = client.GetStream();
    var reader = new AgentFrameReader(stream);
    var writer = new AgentFrameWriter(stream);
    var challenge = await reader.ReadFrameAsync(token) as ChallengeFrame
        ?? throw new InvalidOperationException("the listener did not provide a challenge");
    var nonce = new byte[32];
    var mac = validKey ? AgentKeyStore.ComputeMac(key, Convert.FromBase64String(challenge.Nonce), nonce) : new byte[32];
    writer.Write(new AuthFrame { AgentNonce = Convert.ToBase64String(nonce), Mac = Convert.ToBase64String(mac) });
    var hello = new HelloFrame
    {
        User = account,
        AgentVersion = agentVersion,
        Impl = "rust",
        Pid = pid,
        SessionId = sessionId,
    };
    if (legacyHello)
    {
        var serialized = AgentProtocol.Serialize(hello);
        var raw = Encoding.UTF8.GetBytes(
            serialized[..^1] + ",\"masExecutor\":4,\"accountSid\":\"S-1-5-21-1000\"}\n");
        await stream.WriteAsync(raw, token);
        await stream.FlushAsync(token);
    }
    else
    {
        writer.Write(hello);
    }
    return (reader, writer);
}

static void TestAgentFrameBoundaries()
{
    const string adjacentFrame = "{\"type\":\"ping\",\"t\":17}";
    const string prefix = "{\"type\":\"bye\",\"reason\":\"";
    var longLine = new string(' ', 16_383 - prefix.Length) + prefix + "中文\"}";
    using var complete = new MemoryStream(Encoding.UTF8.GetBytes(longLine + "\n" + adjacentFrame + "\n"));
    var reader = new AgentFrameReader(complete);
    Assert(reader.ReadFrame() is ByeFrame { Reason: "中文" }, "a fragmented frame keeps its complete UTF-8 content");
    Assert(reader.ReadFrame() is PingFrame { T: 17 }, "a following frame in the same chunk is preserved");
    Assert(reader.ReadFrame() is null, "EOF after a complete frame is clean");

    ExpectFrameError([0xf0, 0x28, 0x8c, 0xbc, (byte)'\n'], "frame-invalid-utf8", 4);
    ExpectFrameError([(byte)'{'], "frame-truncated", 1);

    var limit = AgentProtocol.MaxShotLineBytes;
    var atLimit = new byte[limit + 1];
    Array.Fill(atLimit, (byte)' ');
    atLimit[^1] = (byte)'\n';
    using var maximum = new MemoryStream(atLimit);
    Equal(limit, new AgentFrameReader(maximum).ReadLine()?.Length, "the existing maximum frame size is accepted");

    atLimit[^1] = (byte)' ';
    ExpectFrameError(atLimit, "frame-oversize", limit + 1);

    static void ExpectFrameError(byte[] payload, string reason, int count)
    {
        using var stream = new MemoryStream(payload);
        try { _ = new AgentFrameReader(stream).ReadLine(); }
        catch (AgentFrameReadException error)
        {
            Equal(reason, error.Reason, "the byte framing failure is classified");
            Equal(count, error.ByteCount, "the diagnostic contains the observed byte count");
            return;
        }
        throw new InvalidOperationException($"expected frame failure {reason}");
    }
}


static async Task TestMstscaxHostPipe(string logDirectory)
{
    const string channel = "a76c8e49";
    const string privateText = "MstscaxPrivateFixture";
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    using var server = MstscaxHostIpc.CreateServer(channel, out var name);
    var accept = server.WaitForConnectionAsync(deadline.Token);
    using var client = MstscaxHostIpc.CreateClientByName(name);
    await client.ConnectAsync(deadline.Token);
    await accept;

    var ready = new MstscaxHostIpc.Event { Kind = "ready", HostHwnd = 11, ControlHwnd = 12, CaptureHwnd = 13 };
    var state = new MstscaxHostIpc.Event { Kind = "state", Value = "connected", Text = "状态回报" };
    var combined = Encoding.UTF8.GetBytes(MstscaxHostIpc.Write(ready) + "\r\n" + MstscaxHostIpc.Write(state) + "\r\n");
    var reader = new AgentFrameReader(server);
    var firstRead = reader.ReadLineAsync(deadline.Token).AsTask();
    await client.WriteAsync(combined, deadline.Token);
    var line = await firstRead;
    Assert(MstscaxHostIpc.ReadReady(line!, capture: true, channel, peerPid: 73) is { CaptureHwnd: 13 },
        "the complete ready frame validates the host, control and capture window");
    var afterReady = await reader.ReadLineAsync(deadline.Token);
    Assert(MstscaxHostIpc.Read<MstscaxHostIpc.Event>(afterReady!, "mstscax-host.parse-event", channel)
        is { Value: "connected", Text: "状态回报" }, "an event in the same byte burst as readiness is preserved");
    Assert(MstscaxHostIpc.ReadReady(MstscaxHostIpc.Write(state), false, channel, 73) is null,
        "a state event cannot complete the handshake");
    ready.CaptureHwnd = 0;
    Assert(MstscaxHostIpc.ReadReady(MstscaxHostIpc.Write(ready), true, channel, 73) is null,
        "capture mode requires a capture window");
    Assert(MstscaxHostIpc.ReadReady(MstscaxHostIpc.Write(ready), false, channel, 73) is not null,
        "window mode accepts the same frame without a capture handle");

    using var canceledRead = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
    try
    {
        _ = await reader.ReadLineAsync(canceledRead.Token);
        throw new InvalidOperationException("the idle pipe read did not cancel");
    }
    catch (OperationCanceledException) when (canceledRead.IsCancellationRequested) { }

    var incomplete = Encoding.UTF8.GetBytes("{\"text\":\"" + privateText);
    var partialRead = reader.ReadLineAsync(deadline.Token).AsTask();
    await client.WriteAsync(incomplete, deadline.Token);
    client.Dispose();
    try
    {
        _ = await partialRead;
        throw new InvalidOperationException("an unterminated pipe frame was accepted");
    }
    catch (AgentFrameReadException error)
    {
        Equal("frame-truncated", error.Reason, "EOF after a partial IPC frame is distinct from a clean close");
        Equal(incomplete.Length, error.ByteCount, "truncation keeps a byte count");
        MstscaxHostIpc.ReportFrameFailure("mstscax-host.read-event", error, channel, 73);
    }

    var journal = ReadFailureJournal(logDirectory);
    Assert(journal.Any(row => row.Contains("mstscax-host.unexpected-ready ") && row.Contains($" {channel} 73 ")),
        "unexpected readiness is correlated with the channel and child PID");
    Assert(journal.Any(row => row.Contains("mstscax-host.ready-missing-window ") && row.Contains($" {channel} 73 ")),
        "missing window evidence is retained");
    Assert(journal.Any(row => row.Contains("mstscax-host.read-event.frame-truncated ") && row.Contains($"count={incomplete.Length}")),
        "truncation is visible in the same channel journal");
    Assert(journal.All(row => !row.Contains(privateText)), "untrusted message content stays out of the diagnostic journal");
}

static void TestFrameTimingReportFailure(string logDirectory)
{
    const string channel = "25caf118";
    const string privateText = "private-frame-timing-callback-message";
    var calls = 0;
    var timings = new FrameTimings(_ =>
    {
        calls++;
        throw new IOException(privateText);
    }, window: true, control: false, bgra: false, correlation: channel);
    timings.Add(FrameTimings.Stage.Open, 25);
    timings.Report();
    timings.Report();

    Equal(1, calls, "a failed observer is called once and cannot throw through stream cleanup");
    var journal = ReadFailureJournal(logDirectory);
    Equal(1, journal.Count(row => row.Contains("mcp-frame.timing-report-failed ") && row.Contains($" {channel} ")),
        "the callback failure is recorded once with its channel");
    Assert(journal.All(row => !row.Contains(privateText)), "exception messages are omitted from the journal");
}

sealed class FixtureLogAdapter : IExternalLogAdapter
{
    private const string FixtureId = "test-only-adapter";
    public const int Order = 1000;
    public static AdapterDescriptor Description { get; } = new(FixtureId,
        [new MatchRule("fixture-preset", Order, input => input.PresetId == FixtureId)],
        () => new FixtureLogAdapter(), lines => lines.Contains("fixture-line"));

    private bool _faulted;
    private int _ticks;
    public string Id => FixtureId;

    public ExternalLogProjection Project(string rawLine, long nowMs)
    {
        if (rawLine == "fault")
        {
            _faulted = true;
            throw new InvalidDataException("fixture projection failure");
        }
        return ExternalLogProjection.CompactLine("fixture:" + rawLine, rawLine, ExternalLogKind.Notice, "");
    }

    public ExternalLogProjection? Tick(long nowMs) => _ticks++ switch
    {
        0 => ExternalLogProjection.CompactLine("queued", "queued", ExternalLogKind.Heartbeat, ""),
        1 => throw new InvalidDataException("fixture tick failure"),
        _ => null,
    };

    public void Reset()
    {
        if (_faulted) throw new InvalidDataException("fixture reset failure");
        _ticks = 0;
    }
}

sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Yomori.LogChecks", Guid.NewGuid().ToString("N"));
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
            // Keep test cleanup best-effort; assertion failures remain the signal.
        }
    }
}
