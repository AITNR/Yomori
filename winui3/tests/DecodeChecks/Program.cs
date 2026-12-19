using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Yomori.Models;
using Yomori.Services;

var tests = new (string Name, Action Run)[]
{
    ("decode_backend defaults, normalization and clone", TestDecodeBackendConfig),
    ("decode policy priority and frozen numeric contract", TestDecodePolicy),
    ("old RDP params ABI has no appended decode field", TestLegacyAbiShape),
    ("version/capability gate falls back without AVC export", TestDecodeApiGate),
    ("decode probe diagnostics preserve the failed export and upstream capability details", TestDecodeProbeDiagnostics),
    ("connect info passes auto decode defaults", TestConnectInfoDefaults),
    ("decode status reports requested entry, not hardware success", TestDecodeStatus),
    ("frame phase stats aggregate windows and stay allocation-free", TestFramePhaseStats),
    ("mapped frame copy status preserves safe fallback semantics", TestMappedFrameCopyStatus),
    ("dirty frame ABI layout and constants", TestDirtyFrameAbi),
    ("dirty copy resize recovery classification", TestDirtyResizeRecovery),
    ("native RDP input and graphics diagnostics accept only numeric status fields", TestNativeSendDiagnostic),
    ("native callback exceptions are journaled without stopping subscribers or disconnect cleanup", TestNativeCallbacks),
    ("native synchronous connect failure diagnostics preserve their ABI", TestConnectDiagnostics),
    ("native teardown diagnostics retain the stage, errors and eventual completion", TestTeardownDiagnostics),
    ("startup-click settings migrate, clone and round-trip through the agent protocol", TestStartupClickConfigAndProtocol),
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

Console.WriteLine($"{tests.Length - failures.Count}/{tests.Length} DecodeChecks passed");
if (failures.Count > 0)
{
    foreach (var failure in failures)
    {
        Console.Error.WriteLine(failure);
    }

    return 1;
}

return 0;

static void TestStartupClickConfigAndProtocol()
{
    var missing = JsonSerializer.Deserialize<TaskConfig>("{}")!;
    missing.Sanitize(1);
    Equal<StartupClickSettings?>(null, missing.StartupClick, "missing optional setting stays absent");

    var legacy = new TaskConfig
    {
        ScriptPath = "C:\\games\\launcher.exe",
        KeywordFallbackEnabled = true,
        KeywordFallback = new KeywordFallbackRule
        {
            Version = KeywordFallbackRule.CurrentVersion,
            Key = "0123456789abcdef0123456789abcdef",
            ImagePath = "C:\\games\\launcher.exe",
            ImageSha256 = new string('a', 64),
            WindowClass = "GameWindow",
            WindowName = "Game",
            Button = new KeywordFallbackNode
            {
                Name = "开始",
                Type = "Button",
                Visible = true,
                Enabled = true,
                Invokable = true,
                Path = new[]
                {
                    new KeywordFallbackPart { Type = "Window", Id = "root", Name = "Game", Class = "GameWindow" },
                    new KeywordFallbackPart { Type = "Button", Id = "start", Name = "开始", Class = "Button" },
                },
            },
        },
    };
    legacy.Sanitize(1);
    var settings = legacy.StartupClick ?? throw new InvalidOperationException("legacy setting was not migrated");
    Equal(true, settings.Enabled, "legacy enable flag migrates");
    Equal("Game", settings.WindowKeywords, "legacy window title migrates");
    Equal("C:\\games\\launcher.exe", settings.WindowProcessPath, "legacy process path migrates");
    Equal("开始", settings.ButtonName, "legacy button name migrates");
    Equal("start", settings.ButtonAutomationId, "legacy automation id migrates");
    Equal(2, settings.ButtonPath.Count, "legacy button path migrates");
    Equal(false, legacy.KeywordFallbackEnabled, "legacy enable flag is cleared");
    Equal<KeywordFallbackRule?>(null, legacy.KeywordFallback, "legacy object is cleared");

    var clone = legacy.Clone();
    clone.StartupClick!.ButtonPath[1].Name = "changed";
    Equal("开始", legacy.StartupClick!.ButtonPath[1].Name, "clone does not share path objects");
    var saved = JsonSerializer.Serialize(legacy);
    var reloaded = JsonSerializer.Deserialize<TaskConfig>(saved)!;
    reloaded.Sanitize(1);
    Equal("开始", reloaded.StartupClick!.ButtonPath[1].Name, "startup click survives task JSON round trip");
    var stable = JsonSerializer.Serialize(reloaded);
    reloaded.Sanitize(1);
    Equal(stable, JsonSerializer.Serialize(reloaded), "sanitize is idempotent after migration");

    var titleOnly = JsonSerializer.Deserialize<StartupClickSettings>(
        """{"enabled":true,"window_title":"MaaEnd v2.36.0-beta.5 (build #328) | 2026-12-19 14:50","button_name":"开始"}""")!;
    titleOnly.Sanitize();
    Equal("MaaEnd", titleOnly.WindowKeywords, "legacy full title becomes stable keywords");
    Assert(titleOnly.IsComplete, "migration preserves the enabled, valid selector");
    Assert(!JsonSerializer.Serialize(titleOnly).Contains("window_title", StringComparison.Ordinal), "legacy title is omitted from saved JSON");
    Equal("M9A Windows 11", StartupClickWindowTitle.Normalize("M9A Windows 11 - v1.2.3+qa.42"), "product digits survive normalization");
    Equal(true, StartupClickWindowTitle.Matches("欢迎 - MaaEnd v3.0.0", titleOnly.WindowKeywords), "version-independent keyword matching");
    Equal(false, StartupClickWindowTitle.Matches("其他软件 v3.0.0", titleOnly.WindowKeywords), "unrelated window is rejected");
    Equal(false, StartupClickWindowTitle.Matches("MaaEnd", ""), "empty keywords cannot match any window");
    Equal("HwndWrapper[Fixture.exe;]", StartupClickWindowTitle.ClassKey("HwndWrapper[Fixture.exe;;d52034e0-68bc-4d4b-a735-46779e77ddb3]"),
        "WPF window classes drop only the per-window GUID");
    Equal("Qt5152QWindowIcon", StartupClickWindowTitle.ClassKey("Qt5152QWindowIcon"), "stable window classes remain intact");
    var explicitKeywords = JsonSerializer.Deserialize<StartupClickSettings>(
        """{"window_keywords":"新窗口","window_title":"旧窗口"}""")!;
    Equal("新窗口", explicitKeywords.WindowKeywords, "new keywords take precedence");

    reloaded.StartupClick!.ButtonFrameworkId = "WPF";
    var target = StartupClickProtocolMapper.FromSettings(reloaded.StartupClick);
    var request = new StartupClickRequest { Id = "0123456789abcdef0123456789abcdef", Action = "execute", Target = target };
    using var requestStream = new MemoryStream();
    new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(StartupClickRequest))
        .WriteObject(requestStream, request);
    var requestJson = System.Text.Encoding.UTF8.GetString(requestStream.ToArray());
    Assert(requestJson.Contains("\"buttonPath\"", StringComparison.Ordinal), "wire request uses camel-case buttonPath");
    Assert(requestJson.Contains("\"automationId\"", StringComparison.Ordinal), "wire request uses camel-case automationId");
    requestStream.Position = 0;
    var decodedRequest = (StartupClickRequest)new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(StartupClickRequest))
        .ReadObject(requestStream)!;
    Equal("开始", decodedRequest.Target!.ButtonName, "wire target name round trips");
    Equal("Game", decodedRequest.Target.WindowKeywords, "wire window keywords round trip");
    Equal("WPF", decodedRequest.Target.ButtonFrameworkId, "wire framework id round trips");
    Equal("start", decodedRequest.Target.ButtonPath[1].AutomationId, "wire target path round trips");

    var reply = new StartupClickResponse
    {
        Id = request.Id,
        Code = "button",
        WindowTitle = target.WindowKeywords!,
        WindowProcessPath = target.WindowProcessPath,
        WindowClass = target.WindowClass,
        ButtonName = target.ButtonName,
        ButtonAutomationId = target.ButtonAutomationId,
        ButtonControlType = target.ButtonControlType,
        ButtonClass = target.ButtonClass,
        ButtonPath = target.ButtonPath,
    };
    var mapped = StartupClickProtocolMapper.ToSettings(reply);
    Equal("Game", mapped.WindowKeywords, "helper reply maps window identity");
    Equal("start", mapped.ButtonPath[1].AutomationId, "helper reply maps full button path");
}

static void TestNativeSendDiagnostic()
{
    Equal(true, RdpEmbeddedClient.TryParseNativeSendDiagnostic("3 1 2147942405 12", out var operation,
        out var code, out var count, out var recovered), "valid numeric input result");
    Equal("rdp-input.send-key-up-recovered", operation, "release recovery stage");
    Equal(unchecked((int)0x80070005), code, "native unsigned code preserved");
    Equal(12, count, "repeat count");
    Equal(true, recovered, "recovery flag");
    Equal(true, RdpEmbeddedClient.TryParseNativeSendDiagnostic("4 2 0 5", out operation,
        out _, out count, out _), "queued input discarded on disconnect");
    Equal("rdp-input.discarded-on-disconnect", operation, "discard stage");
    Equal(5, count, "discard count");
    foreach (var (wire, stage) in new[]
    {
        ("5", "output-clip"), ("6", "output-stop"), ("7", "output-full"),
        ("8", "idr-suppress"), ("9", "idr-resume"), ("10", "refresh"),
        ("11", "idr-refresh"), ("12", "initial-refresh"),
    })
    {
        Equal(true, RdpEmbeddedClient.TryParseNativeSendDiagnostic(wire + " 2 127 7", out operation,
            out code, out count, out recovered), "graphics send reported at disconnect");
        Equal("rdp-graphics.send-" + stage + "-ended", operation, "graphics send stage");
        Equal(127, code, "unavailable callback code");
        Equal(7, count, "graphics failure count");
        Equal(false, recovered, "disconnect is not recovery");
    }
    Equal(true, RdpEmbeddedClient.TryParseNativeSendDiagnostic("10 0 0 1", out operation,
        out code, out count, out recovered), "failed refresh with no FreeRDP error code");
    Equal("rdp-graphics.send-refresh", operation, "first refresh failure stage");
    Equal(0, code, "missing FreeRDP error code remains zero");
    Equal(false, recovered, "initial failure severity");
    Equal(true, RdpEmbeddedClient.TryParseNativeSendDiagnostic("10 1 0 3", out operation,
        out _, out count, out recovered), "successful refresh closes the failed interval");
    Equal("rdp-graphics.send-refresh-recovered", operation, "refresh recovery stage");
    Equal(3, count, "failures before recovery");
    Equal(true, recovered, "refresh recovery severity");
    foreach (var (message, stage, expectedCode) in new[]
    {
        ("13 0 2147500037 1", "send-frame-ack", unchecked((int)0x80004005)),
        ("14 0 127 1", "send-released-frame-ack", 127),
        ("15 0 29 1", "send-heartbeat-frame-ack", 29),
        ("16 0 6 1", "wake-refresh", 6), ("17 0 5 1", "wake-output-mode", 5), ("18 0 6 1", "wake-fault", 6),
    })
    {
        Equal(true, RdpEmbeddedClient.TryParseNativeSendDiagnostic(message, out operation,
            out code, out count, out recovered), "deferred graphics result");
        Equal("rdp-graphics." + stage, operation, "deferred graphics stage");
        Equal(expectedCode, code, "original channel or Win32 error code");
        Equal(1, count, "first failure count");
        Equal(false, recovered, "first failure severity");
    }
    Equal(true, RdpEmbeddedClient.TryParseNativeSendDiagnostic("19 2 0 4", out operation,
        out _, out count, out recovered), "deferred queue overflow");
    Equal("rdp-native.deferred-send-diagnostic-overflow", operation, "deferred queue overflow stage");
    Equal(4, count, "deferred overflow count");
    Equal(false, recovered, "overflow severity");
    foreach (var (message, expectedOperation, expectedCode) in new[]
    {
        ("26 0 0 1", "rdp-native.connect-setup-pre-context", 0),
        ("27 0 1089 1", "rdp-native.connect-setup-pre-setting", 1089),
        ("28 0 0 1", "rdp-native.connect-setup-channel-context", 0),
        ("29 0 99 1", "rdp-native.connect-setup-channel-setting", 99),
        ("30 0 4294967295 1", "rdp-native.connect-setup-subscribe-channels", -1),
        ("31 0 0 1", "rdp-native.connect-setup-load-addins", 0),
        ("32 0 0 1", "rdp-native.connect-setup-post-context", 0),
        ("33 0 0 1", "rdp-native.connect-setup-gdi", 0),
        ("34 0 0 1", "rdp-graphics.attach-missing-interface", 0),
        ("35 0 0 1", "rdp-graphics.attach-missing-gdi", 0),
        ("36 0 0 1", "rdp-graphics.attach-initialize-pipeline", 0),
        ("37 0 14 1", "rdp-graphics.attach-allocate-avc444-gpu", 14),
        ("38 0 127 1", "rdp-graphics.probe-rdpgfx-entry", 127),
        ("39 0 127 1", "rdp-graphics.probe-drdynvc-entry", 127),
        ("40 0 87 1", "rdp-native.connect-setup-credential-arguments", 87),
        ("41 0 14 1", "rdp-native.connect-setup-credential-allocation", 14),
        ("42 0 128 1", "rdp-native.connect-setup-certificate-rejected", 128),
        ("43 0 2147942487 1", "rdp-native.avc444-update", unchecked((int)0x80070057)),
        ("44 0 2147942414 1", "rdp-native.avc444-publish", unchecked((int)0x8007000E)),
        ("45 0 2289696773 1", "rdp-native.avc444-present", unchecked((int)0x887A0005)),
        ("46 0 1359 1", "rdp-native.gfx-end-frame", 1359),
        ("47 0 3221225477 1", "rdp-native.gfx-end-frame-exception", unchecked((int)0xC0000005)),
        ("48 0 13 1", "rdp-native.gfx-surface-command", 13),
        ("49 0 127 1", "rdp-native.gfx-surface-callback-missing", 127),
        ("50 0 87 1", "rdp-native.gfx-surface-command-invalid", 87),
    })
    {
        Assert(RdpEmbeddedClient.TryParseNativeSendDiagnostic(message, out operation, out code, out count, out recovered),
            "single native failure diagnostic");
        Equal(expectedOperation, operation, "native failure stage");
        Equal(expectedCode, code, "original native error code");
        Equal(1, count, "one failure per observation");
        Equal(false, recovered, "native failure recovery flag");
    }
    foreach (var invalid in new[] { "3 1 5 12 PRIVATE", "3 1 5 0", "4 0 0 1", "19 0 0 1", "19 2 5 1", "20 1 0 1", "22 0 6 2", "27 2 0 1", "41 0 14 2", "43 2 0 1", "45 0 2289696773 2", "51 0 0 1", "0 0 -1 2" })
        Equal(false, RdpEmbeddedClient.TryParseNativeSendDiagnostic(invalid, out _, out _, out _, out _), "reject text and invalid fields");
}

static void TestConnectDiagnostics()
{
    Equal(20, Marshal.SizeOf<RdpNativeInterop.ConnectDiagnostics>(), "size of connect diagnostics v1");
    Equal(16, Marshal.OffsetOf<RdpNativeInterop.ConnectDiagnostics>(nameof(RdpNativeInterop.ConnectDiagnostics.WinsockCleanupError)).ToInt32(),
        "offset of last cleanup error");
    Equal<string?>(null, RdpNativeInterop.ConnectFailureOperation(0), "no diagnostic on success");
    Equal("rdp-native.connect-invalid-graphics-options", RdpNativeInterop.ConnectFailureOperation(3), "invalid graphics mode");
    Equal("rdp-native.connect-setting-rejected", RdpNativeInterop.ConnectFailureOperation(14), "rejected setting");
    Equal("rdp-native.connect-create-worker", RdpNativeInterop.ConnectFailureOperation(17), "worker creation");
    Equal("rdp-native.connect-unknown-stage", RdpNativeInterop.ConnectFailureOperation(uint.MaxValue), "future stage");
}

static void TestTeardownDiagnostics()
{
    const string channel = "903bc845";
    Equal(32, Marshal.SizeOf<RdpNativeInterop.TeardownDiagnostics>(), "size of teardown diagnostics v1");
    Equal(28, Marshal.OffsetOf<RdpNativeInterop.TeardownDiagnostics>(nameof(RdpNativeInterop.TeardownDiagnostics.CloseThreadError)).ToInt32(),
        "offset of last teardown error");
    var directory = Directory.CreateTempSubdirectory("yomori-teardown-check-").FullName;
    FailureLog.Configure(directory, directory);
    try
    {
        var snapshots = new (int Status, RdpNativeInterop.TeardownDiagnostics Diagnostics)[]
        {
            (1, new() { Stage = 2, ElapsedMs = 250 }),
            (1, new() { Stage = 2, ElapsedMs = 5_000 }),
            (1, new() { Stage = 2, ElapsedMs = 10_000 }),
            (1, new() { Stage = 3, ElapsedMs = 15_000, Flags = 1, AbortError = 0x0002000B }),
            (1, new() { Stage = 7, ElapsedMs = 20_000, Flags = 3, AbortError = 0x0002000B }),
            (1, new() { Stage = 7, ElapsedMs = 80_000, Flags = 3, AbortError = 0x0002000B }),
            (2, new() { Stage = 6, ElapsedMs = 85_000, Flags = 3, AbortError = 0x0002000B,
                CloseStopError = 6, CloseInputError = 5, CloseThreadError = 6 }),
        };
        var next = 0;
        var waits = new List<int>();
        RdpNativeInterop.TrackTeardownAsync(42, channel, () => snapshots[next++], milliseconds =>
        {
            waits.Add(milliseconds);
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();
        Equal(snapshots.Length, next, "final snapshot consumed");
        Assert(waits.SequenceEqual(new[] { 250, 5_000, 5_000, 5_000, 5_000, 5_000 }), "polling backs off for long cleanup");
        RdpNativeInterop.TrackTeardownAsync(43, channel, () => (2, new() { Stage = 6, ElapsedMs = 1 }),
            _ => throw new Exception("completed teardown should not be polled again")).GetAwaiter().GetResult();
        RdpNativeInterop.TrackTeardownAsync(44, channel, () => (0, default),
            _ => throw new Exception("an expired snapshot should end the observation")).GetAwaiter().GetResult();

        var rows = Directory.EnumerateFiles(Path.Combine(directory, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).Where(line => line.Contains($" {channel} ", StringComparison.Ordinal)).ToArray();
        int Count(string stage, string detail) => rows.Count(line =>
            line.Contains($"[failure-v1] rdp-native.teardown-{stage} ", StringComparison.Ordinal) &&
            line.Contains(detail, StringComparison.Ordinal));
        Equal(1, Count("waiting-wait-references", "42 warning elapsed_ms=5000"), "first wait warning");
        Equal(0, Count("waiting-wait-references", "elapsed_ms=10000"), "no repeated message during the rate-limit interval");
        Equal(1, Count("waiting-protocol-disconnect", "42 warning elapsed_ms=15000"), "stage change is reported");
        Equal(2, Count("waiting-free-context", "42 warning"), "minute-long wait is sampled again");
        Equal(1, Count("abort-connect", "131083 warning"), "abort failure retains the original code once");
        Equal(1, Count("protocol-disconnect", "0 warning"), "failed disconnect with no extended error is retained once");
        Equal(1, Count("close-stop", "6 warning"), "stop handle close failure");
        Equal(1, Count("close-input", "5 warning"), "input handle close failure");
        Equal(1, Count("close-thread", "6 warning"), "thread handle close failure");
        Equal(1, Count("completed-after-delay", "42 info elapsed_ms=85000"), "completion recorded after a slow teardown");
        Equal(0, Count("completed-after-delay", "43 info"), "healthy fast cleanup needs no warning");
        Equal(1, Count("snapshot-unavailable", "44 warning"), "expiry records the original session");
    }
    finally
    {
        FailureLog.Configure(null);
        Directory.Delete(directory, recursive: true);
    }
}

static void TestNativeCallbacks()
{
    const string channel = "a1ba4321";
    const string privatePayload = "private-native-callback-payload";
    const int syntheticSession = 0; // Delivers managed callbacks with no native session or DLL calls.
    var directory = Directory.CreateTempSubdirectory("yomori-callback-check-").FullName;
    FailureLog.Configure(directory, directory);
    try
    {
        using var client = new RdpEmbeddedClient { DiagnosticChannelId = channel };
        var connected = 0;
        var resized = 0;
        var reported = 0;
        var disconnected = 0;
        var frames = 0;
        int frameFailure = 5;
        EventHandler<RdpFrameEventArgs> failingFrame = (_, _) =>
        {
            if (frameFailure != 0) throw new System.ComponentModel.Win32Exception(frameFailure, privatePayload);
        };
        client.Connected += (_, _) => throw new InvalidOperationException(privatePayload);
        client.Connected += (_, _) => connected++;
        client.DesktopResized += (_, _) => throw new InvalidOperationException(privatePayload);
        client.DesktopResized += (_, _) => resized++;
        client.ErrorOccurred += (_, _) => throw new InvalidOperationException(privatePayload);
        client.ErrorOccurred += (_, _) => reported++;
        client.Disconnected += (_, _) => throw new InvalidOperationException(privatePayload);
        client.Disconnected += (_, _) => disconnected++;
        client.FrameArrived += failingFrame;
        client.FrameArrived += (_, _) => frames++;

        Assert(client.TryBeginConnection(), "fresh client should acquire a connection lifetime");
        var completion = client.Completion;
        Assert(!completion.IsCompleted && !client.TryBeginConnection(), "a pending lifetime cannot be replaced");
        var callbacks = client.CreateNativeCallbacks();
        try
        {
            callbacks.Connected(IntPtr.Zero, syntheticSession, 1280, 720);
            Equal(RdpClientState.Connected, client.State, "connected state");
            callbacks.DesktopResize(IntPtr.Zero, syntheticSession, 1920, 1080);
            callbacks.Error(IntPtr.Zero, syntheticSession, -6, privatePayload);
            callbacks.Error(IntPtr.Zero, syntheticSession, -30, "15 0 29 1");
            callbacks.Error(IntPtr.Zero, syntheticSession, -30, "22 0 6 1");
            callbacks.Error(IntPtr.Zero, syntheticSession, -30, "30 0 4294967295 1");
            callbacks.Error(IntPtr.Zero, syntheticSession, -30, "38 0 127 1");
            callbacks.FrameReady(IntPtr.Zero, syntheticSession, 1280, 720, 5120);
            callbacks.FrameReady(IntPtr.Zero, syntheticSession, 1280, 720, 5120);
            frameFailure = 32;
            callbacks.FrameReady(IntPtr.Zero, syntheticSession, 1280, 720, 5120);
            frameFailure = 0;
            callbacks.FrameReady(IntPtr.Zero, syntheticSession, 1280, 720, 5120);
            frameFailure = 6;
            callbacks.FrameReady(IntPtr.Zero, syntheticSession, 1280, 720, 5120);
            client.FrameArrived -= failingFrame;
            callbacks.FrameReady(IntPtr.Zero, syntheticSession, 1280, 720, 5120);
            frameFailure = 87;
            client.FrameArrived += failingFrame;
            callbacks.FrameReady(IntPtr.Zero, syntheticSession, 1280, 720, 5120);
        }
        finally
        {
            callbacks.Disconnected(IntPtr.Zero, syntheticSession, YcnDisconnectReason.Error, privatePayload);
        }
        Equal(1, connected, "second connected subscriber");
        Equal(1, resized, "second resize subscriber");
        Equal(1, reported, "second error subscriber and numeric diagnostic filtered");
        Equal(1, disconnected, "second disconnect subscriber");
        Equal(7, frames, "later frames and second subscriber");
        Assert(completion.IsCompletedSuccessfully, "throwing subscribers must not block terminal cleanup");
        Equal(RdpClientState.Disconnected, client.State, "terminal state");

        var journal = string.Empty;
        bool HasEvent(string operation, string detail) => journal.Split('\n').Any(line =>
            line.Contains($"[failure-v1] {operation} ", StringComparison.Ordinal) &&
            line.Contains($" {channel} ", StringComparison.Ordinal) && line.Contains(detail, StringComparison.Ordinal));
        Assert(SpinWait.SpinUntil(() =>
        {
            var failures = Path.Combine(directory, "failures");
            if (!Directory.Exists(failures)) return false;
            journal = string.Join("\n", Directory.EnumerateFiles(failures, "failures-*.log").Select(path =>
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }));
            return journal.EndsWith('\n') && HasEvent("rdp-native.callback-disconnected", "hresult=0x80131509");
        }, TimeSpan.FromSeconds(5)), "native callback queue should persist diagnostics");
        Assert(HasEvent("rdp-native.callback-connected", "hresult=0x80131509"), "connected exception");
        Assert(HasEvent("rdp-native.callback-desktop-resize", "hresult=0x80131509"), "resize exception");
        Assert(HasEvent("rdp-native.callback-error", "hresult=0x80131509"), "error subscriber exception");
        Assert(HasEvent("rdp-graphics.send-heartbeat-frame-ack", "29 warning count=1"), "numeric error remains available");
        Assert(HasEvent("rdp-native.event-loop-wait", "6 error count=1"), "terminal wait failure preserves its system code");
        Assert(HasEvent("rdp-native.connect-setup-subscribe-channels", "-1 error count=1"), "subscription keeps original signed code");
        Assert(HasEvent("rdp-graphics.probe-rdpgfx-entry", "127 warning count=1"), "optional probe remains a warning");
        Assert(HasEvent("rdp-native.callback-frame-ready-ended", "native=5 count=2"), "repeated errors before native code change");
        Assert(HasEvent("rdp-native.callback-frame-ready-recovered", "native=32 count=1"), "frame subscriber recovered");
        Assert(HasEvent("rdp-native.callback-frame-ready-ended", "native=6 count=1"), "subscriber removal closes active failure");
        Assert(HasEvent("rdp-native.callback-frame-ready-ended", "native=87 count=1"), "disconnect closes active failure");
        Assert(!journal.Contains(privatePayload, StringComparison.Ordinal), "diagnostics must omit exception and native message payloads");
    }
    finally
    {
        FailureLog.Configure(null);
        Directory.Delete(directory, recursive: true);
    }
}

static void TestDecodeProbeDiagnostics()
{
    const string channel = "9bc92a15";
    Equal(32, Marshal.SizeOf<RdpNativeInterop.DecodeProbeDiagnostics>(), "size of probe diagnostics v1");
    Equal(28, Marshal.OffsetOf<RdpNativeInterop.DecodeProbeDiagnostics>(nameof(RdpNativeInterop.DecodeProbeDiagnostics.UpstreamCapabilities)).ToInt32(),
        "offset of upstream capabilities");
    var root = Directory.CreateTempSubdirectory("yomori-decode-probe-").FullName;
    FailureLog.Configure(root, root);
    try
    {
        RdpNativeInterop.ReportDecodeProbeDiagnostics(new() { ModuleError = 126 }, channel);
        RdpNativeInterop.ReportDecodeProbeDiagnostics(new() { VersionExportError = 127, PolicyExportError = 127 }, channel);
        RdpNativeInterop.ReportDecodeProbeDiagnostics(new() { UpstreamVersion = 2 }, channel);
        RdpNativeInterop.ReportDecodeProbeDiagnostics(new() { UpstreamVersion = 1, UpstreamCapabilities = 1 }, channel);
        RdpNativeInterop.ReportDecodeProbeDiagnostics(new() { UpstreamVersion = 1, UpstreamCapabilities = 3 }, channel);
        var journal = Directory.EnumerateFiles(Path.Combine(root, "failures"), "failures-*.log")
            .SelectMany(File.ReadAllLines).Where(row => row.Contains("[failure-v1] rdp-native.decode-probe-", StringComparison.Ordinal)).ToArray();
        Equal(5, journal.Length, "report root causes and omit healthy result");
        foreach (var (stage, code) in new[]
        {
            ("freerdp-module", 126), ("version-export", 127), ("policy-export", 127),
            ("upstream-version", 2), ("upstream-capabilities", 1),
        })
        {
            Assert(journal.Any(row => row.Contains($"rdp-native.decode-probe-{stage} ", StringComparison.Ordinal) &&
                row.Contains($" {channel} {code} error", StringComparison.Ordinal)), $"missing decode probe stage {stage}");
        }
    }
    finally
    {
        FailureLog.Configure(null);
        Directory.Delete(root, recursive: true);
    }
}

static void TestDecodeBackendConfig()
{
    var missing = JsonSerializer.Deserialize<RdpConfig>("{}")!;
    Equal(DecodeBackends.Auto, missing.DecodeBackend, "missing key defaults to auto");

    var invalid = JsonSerializer.Deserialize<RdpConfig>("""{"decode_backend":"bogus"}""")!;
    Equal(DecodeBackends.Auto, invalid.DecodeBackend, "invalid value normalizes to auto");

    var software = JsonSerializer.Deserialize<RdpConfig>("""{"decode_backend":" SOFTWARE "}""")!;
    Equal(DecodeBackends.Software, software.DecodeBackend, "software is trimmed and normalized");

    var clone = (RdpConfig)software.Clone();
    Equal(DecodeBackends.Software, clone.DecodeBackend, "clone keeps decode_backend");
    clone.DecodeBackend = "unexpected";
    Equal(DecodeBackends.Auto, clone.DecodeBackend, "setter normalizes invalid values");
}

static void TestDecodePolicy()
{
    Equal(0u, RdpDecodePolicy.LegacyNonAvc, "legacy policy value");
    Equal(1u, RdpDecodePolicy.Auto, "auto policy value");
    Equal(2u, RdpDecodePolicy.Software, "software policy value");

    Equal(RdpDecodePolicy.Auto, RdpDecodePolicy.Resolve(null, null, false), "null config is auto");
    Equal(RdpDecodePolicy.Auto, RdpDecodePolicy.Resolve("bogus", "bogus", false), "invalid config is auto");
    Equal(RdpDecodePolicy.Software, RdpDecodePolicy.Resolve("software", "auto", false), "decode software");
    Equal(RdpDecodePolicy.Software, RdpDecodePolicy.Resolve("auto", "software", false), "render software wins");
    Equal(RdpDecodePolicy.Software, RdpDecodePolicy.Resolve("auto", "auto", true), "nod3d wins");
    Equal(RdpDecodePolicy.Software, RdpDecodePolicy.Resolve("software", "auto", true), "both software");
}

static void TestLegacyAbiShape()
{
    var fields = typeof(YcnRdpParams).GetFields(BindingFlags.Instance | BindingFlags.Public);
    var names = string.Join(",", fields.Select(f => f.Name));
    Equal("Host,Port,Username,Domain,Password,DesktopWidth,DesktopHeight,ColorDepth,UseNla,AllowSelfsigned,EnableAudio,UseGfx",
        names, "legacy params field order");
    Assert(!fields.Any(f => f.Name.Contains("Decode", StringComparison.Ordinal)),
        "decode_policy must not be appended to the legacy params struct");

    var lastOffset = Marshal.OffsetOf<YcnRdpParams>(nameof(YcnRdpParams.UseGfx)).ToInt32();
    Assert(Marshal.SizeOf<YcnRdpParams>() >= lastOffset + sizeof(int),
        "legacy params size covers the original final field");
}

static void TestDecodeApiGate()
{
    Equal(0u, YcnDecodePolicies.LegacyNonAvc, "legacy policy");
    Equal(1u, YcnDecodePolicies.AutoHardwarePreferred, "auto policy");
    Equal(2u, YcnDecodePolicies.SoftwareAvc, "software policy");
    Equal(1u, (uint)YcnDecodeCapabilities.AvcDecode, "AVC capability bit");
    Equal(2u, (uint)YcnDecodeCapabilities.HardwareDiagnostics, "hardware diagnostics bit");
    Equal(4u, (uint)YcnDecodeCapabilities.HardwareCompiled, "hardware compiled bit");

    Assert(!RdpNativeInterop.ShouldUseVersionedConnect(0, 0x7), "old API uses legacy connect");
    Assert(!RdpNativeInterop.ShouldUseVersionedConnect(2, 0x7), "unknown API version uses legacy connect");
    Assert(!RdpNativeInterop.ShouldUseVersionedConnect(1, 0x1), "AVC without HW diagnostics uses legacy connect");
    Assert(!RdpNativeInterop.ShouldUseVersionedConnect(1, 0x2), "HW diagnostics without AVC uses legacy connect");
    Assert(RdpNativeInterop.ShouldUseVersionedConnect(1, 0x3), "AVC + HW diagnostics uses versioned connect");
    Assert(RdpNativeInterop.ShouldUseVersionedConnect(1, 0x7), "compiled HW bit is optional for software AVC fallback");
}

static void TestConnectInfoDefaults()
{
    var info = new RdpConnectInfo
    {
        Host = "127.0.0.1",
        Username = "user",
        Password = "secret",
    };

    Equal(DecodeBackends.Auto, info.DecodeBackend, "default decode backend");
    Equal(RenderBackends.Auto, info.RenderBackend, "default render backend");
}

static void TestDecodeStatus()
{
    using var client = new RdpEmbeddedClient();
    var status = client.DecodeStatus();
    Assert(status.Contains("decode_backend=auto", StringComparison.Ordinal), "reports configured auto");
    Assert(status.Contains("entry=connect", StringComparison.Ordinal), "reports legacy entry before probe");
    Assert(status.Contains("hw_compiled=no", StringComparison.Ordinal), "does not mark hardware as compiled");
    Assert(!status.Contains("hardware active", StringComparison.OrdinalIgnoreCase),
        "does not claim successful hardware decode");
}

static void TestDirtyFrameAbi()
{
    Equal(16, System.Runtime.InteropServices.Marshal.SizeOf<RdpNativeInterop.YcnDirtyRect>(), "dirty rect ABI size");
    Equal(40, System.Runtime.InteropServices.Marshal.SizeOf<RdpNativeInterop.YcnDirtyFrameInfo>(), "dirty info ABI size");
    Equal(0u, RdpNativeInterop.DirtyKindEmpty, "dirty empty kind");
    Equal(1u, RdpNativeInterop.DirtyKindBoxes, "dirty boxes kind");
    Equal(2u, RdpNativeInterop.DirtyKindFull, "dirty full kind");
}

static void TestDirtyResizeRecovery()
{
    var grown = new RdpNativeInterop.YcnDirtyFrameInfo
    {
        ApiVersion = 1,
        Token = 42,
        Width = 2560,
        Height = 1440,
        Stride = 2560 * 4,
    };
    Assert(RdpEmbeddedClient.ShouldResizeDirtyTarget(-2, in grown, 42, 1920, 1080), "-2 with larger dims should resize instead of permanent fallback");
    Assert(RdpEmbeddedClient.ShouldResizeDirtyTarget(-1, in grown, 42, 1920, 1080), "-1 (stride too narrow) with larger dims should resize instead of permanent fallback");
    Assert(!RdpEmbeddedClient.ShouldResizeDirtyTarget(-2, in grown, 99, 1920, 1080), "mismatched token must not trigger resize");
    Assert(!RdpEmbeddedClient.ShouldResizeDirtyTarget(-1, in grown, 42, 2560, 1440), "same dimensions on -1 must fall back rather than resize-loop");
    Assert(!RdpEmbeddedClient.ShouldResizeDirtyTarget(-8, in grown, 42, 1920, 1080), "-8 is transient NoFrame, not resize");

    // 复制与 ACK 之间收到原生刷新/尺寸重置时返回 -22 (YCN_ERR_DIRTY_STALE_SEQ)，必须视为可恢复。
    Equal(RdpEmbeddedClient.RdpDirtyAckOutcome.Ok, RdpEmbeddedClient.ClassifyDirtyAckResult(0), "ack 0 is Ok");
    Equal(RdpEmbeddedClient.RdpDirtyAckOutcome.StaleSequence, RdpEmbeddedClient.ClassifyDirtyAckResult(RdpNativeInterop.ErrDirtyStaleSeq), "-22 stale seq is recoverable");
    Equal(RdpEmbeddedClient.RdpDirtyAckOutcome.Fatal, RdpEmbeddedClient.ClassifyDirtyAckResult(RdpNativeInterop.ErrDirtyNotAttached), "-20 not attached is fatal");
    Equal(RdpEmbeddedClient.RdpDirtyAckOutcome.Fatal, RdpEmbeddedClient.ClassifyDirtyAckResult(RdpNativeInterop.ErrDirtyStaleToken), "-21 stale token is fatal");
    Equal(RdpEmbeddedClient.RdpDirtyAckOutcome.Fatal, RdpEmbeddedClient.ClassifyDirtyAckResult(-1), "-1 generic error is fatal");
}
static void TestMappedFrameCopyStatus()
{
    Equal(RdpMappedFrameCopyResult.Success, RdpEmbeddedClient.ClassifyMappedFrameCopyResult(0), "successful mapped copy");
    Equal(RdpMappedFrameCopyResult.ResizeRequired, RdpEmbeddedClient.ClassifyMappedFrameCopyResult(-2), "mapped copy resize");
    Equal(RdpMappedFrameCopyResult.NoFrame, RdpEmbeddedClient.ClassifyMappedFrameCopyResult(-4), "missing session is no-frame");
    Equal(RdpMappedFrameCopyResult.NoFrame, RdpEmbeddedClient.ClassifyMappedFrameCopyResult(-8), "not-connected is no-frame");
    Equal(RdpMappedFrameCopyResult.Error, RdpEmbeddedClient.ClassifyMappedFrameCopyResult(-1), "invalid native state is fatal-class error");
    Equal(RdpMappedFrameCopyResult.Error, RdpEmbeddedClient.ClassifyMappedFrameCopyResult(-99), "unknown native error is not silently ignored");
}

static void TestFramePhaseStats()
{
    var stats = new RdpFramePhaseStats();
    var ms = Stopwatch.Frequency / 1000;
    var firstBytes = 7680L * 1080;
    var secondBytes = 5120L * 720;

    stats.RecordGrab(ms * 2, 1920, 1080, 7680);
    stats.RecordGrab(ms * 4, 1280, 720, 5120);
    stats.RecordD3D(ms * 3, 1920, 1080, 7680, uploaded: true);
    stats.RecordD3D(ms * 9, 1920, 1080, 7680, uploaded: false);
    stats.RecordSoftCommit(ms * 5, 1280, 720, 5120);
    stats.RecordSoftAwait(ms * 7);
    stats.RecordTick(ms * 6);
    stats.RecordTick(ms * 8);

    var snap = stats.TakeSnapshot(5000);
    Equal(2L, snap.Grab.Count, "grab count");
    Equal(3.0, Math.Round(snap.Grab.AverageMs, 3), "grab average ms");
    Equal(4.0, Math.Round(snap.Grab.MaxMs, 3), "grab max ms");
    Equal(firstBytes + secondBytes, snap.Grab.Bytes, "grab bytes");
    Equal(Math.Round((firstBytes + secondBytes) * 1000.0 / 5000.0, 3),
        Math.Round(snap.Grab.BytesPerSecond(5000), 3), "grab bytes/sec");
    Equal(2L, snap.D3D.Count, "d3d attempt count includes failures");
    Equal(1L, snap.D3DFailures, "d3d failure count");
    Equal(6.0, Math.Round(snap.D3D.AverageMs, 3), "d3d average includes failed attempt");
    Equal(9.0, Math.Round(snap.D3D.MaxMs, 3), "d3d max includes failed attempt");
    Equal(firstBytes, snap.D3D.Bytes, "d3d bytes count only successful uploads");
    Equal(1L, snap.SoftCommit.Count, "soft count");
    Equal(5.0, Math.Round(snap.SoftCommit.AverageMs, 3), "soft average");
    Equal(secondBytes, snap.SoftCommit.Bytes, "soft bytes");
    Equal(1L, snap.SoftAwait.Count, "soft await count");
    Equal(7.0, Math.Round(snap.SoftAwait.AverageMs, 3), "soft await average");
    Equal(2L, snap.Tick.Count, "tick count");
    Equal(7.0, Math.Round(snap.Tick.AverageMs, 3), "tick average");
    Equal(8.0, Math.Round(snap.Tick.MaxMs, 3), "tick max");
    Equal(1280u, snap.Width, "last width");
    Equal(720u, snap.Height, "last height");
    Equal(5120u, snap.Stride, "last stride");
    Equal(1, snap.ResolutionChanges, "resolution change count");

    var reset = stats.TakeSnapshot(5000);
    Equal(0L, reset.Grab.Count, "snapshot resets grab count");
    Equal(0L, reset.D3D.Count, "snapshot resets d3d count");
    Equal(1280u, reset.Width, "last resolution is retained between windows");
    Equal(0, reset.ResolutionChanges, "resolution changes reset per window");

    // 热路径要求：Stopwatch 计时只读时间戳 + long 累加，不分帧分配。
    for (var i = 0; i < 32; i++)
    {
        stats.RecordGrab(ms, 1280, 720, 5120);
        stats.RecordD3D(ms, 1280, 720, 5120, uploaded: true);
        stats.RecordSoftCommit(ms, 1280, 720, 5120);
        stats.RecordSoftAwait(ms);
        stats.RecordTick(ms);
    }
    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 256; i++)
    {
        stats.RecordGrab(ms, 1280, 720, 5120);
        stats.RecordD3D(ms, 1280, 720, 5120, uploaded: true);
        stats.RecordSoftCommit(ms, 1280, 720, 5120);
        stats.RecordSoftAwait(ms);
        stats.RecordTick(ms);
    }
    var after = GC.GetAllocatedBytesForCurrentThread();
    Equal(0L, after - before, "hot-path records must not allocate");

    stats.Reset();
    var cleared = stats.TakeSnapshot(5000);
    Equal(0L, cleared.Grab.Count, "Reset clears counters");
    Equal(0u, cleared.Width, "Reset clears resolution");
}

static void Equal<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
    {
        throw new InvalidOperationException($"{message}: expected {expected}, got {actual}");
    }
}

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}
