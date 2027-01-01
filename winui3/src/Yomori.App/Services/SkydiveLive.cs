using System.Threading.Channels;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Services;

internal static class SkydiveLive
{
    private sealed record TurnEnd(char Kind, long At, long HighWater);
    internal sealed class CleanupUnconfirmed : Exception { }
    private delegate int Launch([MarshalAs(UnmanagedType.LPWStr)] string exe, SafePipeHandle input, SafePipeHandle output,
        out IntPtr job, out IntPtr process);
    private delegate int Encode(ref IntPtr state, IntPtr texture, long timestamp, [Out] byte[] data, int capacity,
        out int size, out int width, out int height, int proof, [Out] byte[] luma, out int stage);
    private delegate int RequestKeyframe(IntPtr state);
    private delegate void Release(IntPtr state);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);
    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    private static CodexFailure PeerFailure(int code, SkyPeerRejection? detail = null)
    {
        FailureLog.Write("sky.peer-stage", code: code, localOnly: true, level: FailureLog.Level.Warning);
        string reason = code switch
        {
            1 or 2 => "未能生成本机 WebRTC 请求，请检查实时组件和可用网络。",
            3 => "收发器未及时收到主控的实时应答。",
            4 or 5 or 6 => "收发器无法核验或解析服务应答，未连接。",
            7 => "收发器未能应用远端媒体描述，未打开数据通道。",
            8 => "等待 WebRTC 数据通道 30 秒超时。请检查当前网络是否允许实时连接。",
            9 or 10 => "WebRTC 连接在数据通道就绪前关闭。请检查网络或稍后重试。",
            11 or 12 => "实时数据通道已关闭，已停止本轮。",
            13 => "实时服务事件不兼容或顺序异常，已停止本轮。",
            15 => "发送实时视频帧失败，已停止本轮。",
            16 => "发送语音失败，已停止本轮。可重新开始并使用文字。",
            17 or 18 => "追加指令或操作回执未确认，已停止且不重发。",
            19 or 20 => "实时会话等待超时，已停止本轮。",
            21 => "实时事件格式无效。",
            22 => "实时事件的会话标识不匹配。",
            23 => "实时事件的模型或会话类型已改变。",
            24 => "服务返回错误，未继续发送。",
            25 => "服务要求安全检查，已交还控制。",
            26 => "收到不支持的实时事件，已停止。",
            27 => "会话就绪前收到操作请求，未派发。",
            28 => "未在时限内收到服务创建会话的确认。",
            29 => "实时事件流已关闭。",
            30 => "收到重复的会话创建事件。",
            31 => "实时指令转交失败，未自动重试。",
            32 => "未定位到可信的 Codex 桌面版 RTC 组件。",
            33 => "隔离收发器无法加载 Codex 桌面版实时组件，请检查安装和访问权限。",
            34 or 35 => "实时组件版本不兼容或创建失败，请检查 Codex 桌面版。",
            41 => "服务拒绝键盘能力声明。", 42 => "服务拒绝控制能力声明。",
            43 => "服务未接受指定模型。", 44 => "服务未接受实时传输参数。",
            45 => "服务拒绝会话请求参数。", 46 => "服务未授予当前工作区或模型访问权限。",
            47 => "服务报告额度或速率限制。", 48 => "服务未接受当前专用登录。",
            49 => "实时服务报告内部错误。", 50 => "服务撤回了操作或请求停止。",
            51 => "运行中收到未分类的服务错误，已停止。", 52 => "实时会话报告错误，已停止。",
            57 => "服务已结束专用测试，未确认的步骤不计为成功。",
            56 => "服务报告任务未完成，已停止，不会重放操作。",
            55 => "关键帧缺少解码所需参数，未继续发送。",
            53 => "服务返回的动作组包含错误，未执行该组。", 54 => "服务更新会话时报告错误。",
            _ => "实时组件通信异常，已停止本轮。"
        };
        if (detail is { } rejection) reason += $"（{rejection.Hint()}）";
        return new CodexFailure($"收发阶段 {code:D2}：{reason}", code == 50 ? CodexIssue.Cancelled : code is 56 or 57 ? CodexIssue.Interrupted : CodexIssue.Signaling);
    }

    internal static FileStream Verified(string name, string key)
    {
        var file = File.Open(Path.Combine(AppContext.BaseDirectory, name), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var hash = typeof(SkydiveLive).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == key).Value;
            if (file.Length is < 1024 or > 67108864 || (File.GetAttributes(file.Name) & FileAttributes.ReparsePoint) != 0 ||
                Convert.ToHexString(SHA256.HashData(file)) != hash) throw new CodexFailure("实时组件校验失败，请使用同次构建的完整安装包。");
            return file;
        }
        catch
        {
            FailureLog.Write("sky.component-check");
            file.Dispose();
            throw;
        }
    }

    // A connection check never
    // acquires a capture slot, sends a prompt or grants control.
    internal sealed record Drive(SkyLiveSource Capture, FreeRdpChannelInput? Input, string TaskText, SkyRunControl Control,
        Func<CancellationToken, Task<(CodexFrame Frame, string Proof)>> Observe,
        Func<SkyStep, CodexFrame, CancellationToken, Task> Execute, ISkyLiveControl? Bound, SkyStopTrace StopTrace)
    {
        internal int Confirmed => Bound?.Confirmed ?? Input!.Confirmed;
    }

    internal static async Task RunAsync(Drive? drive, SkydiveBackend backend, SkydiveEngine engine,
        Action check, Func<CancellationToken, Task> requireAccount, Action<string> status, CancellationToken ct)
    {
        check();
        using var runtime = await Task.Run(SkydiveRuntime.Open, ct);
        using var native = await Task.Run(() => Verified("YomoriSkydive.dll", "SkydiveNativeHash"), ct);
        using var peer = await Task.Run(() => Verified("yomori-skydive.exe", "SkydivePeerHash"), ct);
        using var slot = drive == null ? null : await Task.Run(drive.Capture.OpenVideoSlot, ct);
        using var send = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var read = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var lib = NativeLibrary.Load(native.Name, typeof(SkydiveLive).Assembly, DllImportSearchPath.System32);
        T Export<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(lib, name));
        IntPtr encoder = IntPtr.Zero;
        try
        {
            var launch = Export<Launch>("sky_launch");
            var encode = Export<Encode>(drive?.Control.LocalConsole == true ? "sky_encode_live_v1" : "sky_encode_v3");
            var forceKeyframe = Export<RequestKeyframe>("sky_request_keyframe_v1");
            var release = Export<Release>("sky_release");
            check();
            int launchResult = launch(peer.Name, send.ClientSafePipeHandle, read.ClientSafePipeHandle, out var j, out var p);
            if (launchResult != 0)
            {
                FailureLog.Write("sky.peer-launch", code: launchResult, level: FailureLog.Level.Warning);
                throw new CodexFailure($"无法启动隔离的 Skydive 收发器（0x{launchResult:X8}）。未发送任务或画面。", CodexIssue.Signaling);
            }
            using var job = new SafeFileHandle(j, true);
            using var process = new SafeProcessHandle(p, true);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var kill = deadline.Token.Register(job.Dispose);
            Task? pump = null, audioPump = null, videoPump = null;
            int phase = 1;
            CodexFailure? interrupted = null;
            bool voice = drive?.Control.VoiceAllowed == true;
            bool console = drive?.Control.LocalConsole == true;
            bool metrics = drive?.Bound != null;
            long firstAcceptance = -1, firstCommand = -1, firstTelemetry = -1;
            var flow = new SkyFlow();
            using var stages = drive == null ? null : new SkyStageTimings(drive.StopTrace.Id);
            if (drive?.Bound is { } timedExecutor) timedExecutor.Timings = stages;
            var textStart = new SkyTextStart();
            bool VideoReadyForText() => textStart.Ready(flow, Environment.TickCount64, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            int receivedGroups = 0, deliveredGroups = 0, rejectedGroups = 0;
            int textWrites = 0, batchesCompleted = 0, stepsConfirmed = 0;
            if (console && drive?.Bound == null) throw SkyReceipt.Invalid();
            using var writer = new SemaphoreSlim(1, 1);
            var voiceReceipts = Channel.CreateBounded<SkyAudioAck>(4);
            try
            {
                send.DisposeLocalCopyOfClientHandle();
                read.DisposeLocalCopyOfClientHandle();
                var token = deadline.Token;
                // Anonymous pipes are synchronous. Closing the job breaks a blocked read/write on revocation.
                async Task<bool> Send(char kind, ReadOnlyMemory<byte> data, byte[]? pcm = null)
                {
                    await writer.WaitAsync(token);
                    try
                    {
                        check();
                        if (pcm != null && (!voice || !drive!.Control.Voice.CanQueue(pcm))) return false;
                        await Task.Run(() =>
                        {
                            token.ThrowIfCancellationRequested();
                            var header = new byte[5];
                            header[0] = checked((byte)kind);
                            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), data.Length);
                            send.Write(header);
                            token.ThrowIfCancellationRequested();
                            if (drive == null || kind is 'A' or 'P') send.Write(data.Span);
                            else
                            {
                                // The peer cannot process an incomplete packet. A muted PCM frame
                                // commits with a zero tombstone and is discarded before encoding.
                                send.Write(data.Span[..^1]);
                                drive.Capture.CommitAsync(() =>
                                {
                                    token.ThrowIfCancellationRequested();
                                    if (pcm == null) send.WriteByte(data.Span[^1]);
                                    else drive.Control.Voice.Commit(pcm, send.WriteByte);
                                    return ValueTask.CompletedTask;
                                }).GetAwaiter().GetResult();
                            }
                        }, token);
                        return true;
                    }
                    finally { writer.Release(); }
                }
                Task<(char Kind, byte[] Body)> Receive() => Task.Run(() =>
                {
                    var header = new byte[5];
                    read.ReadExactly(header);
                    var kind = (char)header[0];
                    int n = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
                    if (kind switch { 'O' => n is < 1 or > 262144, 'D' => n is < 1 or > 65536, 'E' => n is not (1 or 5),
                        'W' => !console || n != 9,
                        'T' => !metrics || n != SkyFlow.Bytes,
                        'U' => !console || n != 8,
                        'i' or 'X' or 'Z' => !metrics || n != 8,
                        'N' => n != (console ? 8 : 0),
                        'R' or 'B' or 'F' or 'f' or 'J' or 'q' => n != 0,
                        'm' => !voice || n != 16, 'x' => !voice || n != 17, _ => true }) throw new InvalidDataException();
                    var data = new byte[n];
                    read.ReadExactly(data);
                    token.ThrowIfCancellationRequested();
                    if (kind == 'E' && n == 5)
                    {
                        var rejection = SkyPeerRejection.Read(data);
                        FailureLog.Write("sky.peer-rejection", correlation: drive?.StopTrace.Id, code: rejection.Source * 100 + rejection.Reason,
                            observations: rejection.Field * 100 + rejection.Item, localOnly: true, level: FailureLog.Level.Warning);
                        throw PeerFailure(data[0], rejection);
                    }
                    if (kind == 'E') throw PeerFailure(data[0] is >= 1 and <= 57 ? data[0] : 0);
                    return (kind, data);
                }, token);
                // Ordinary targets start with an empty session.input. The paired probe
                // alone needs its visual challenge in the bootstrap.
                string? initialText = drive?.Bound != null && !string.IsNullOrWhiteSpace(drive.TaskText) ? drive.TaskText : null;
                if (initialText != null && !drive!.Control.BeginInitial(initialText))
                    throw new CodexFailure("草稿已变化或内容无效，未提交任务。请核对后重新开始。", CodexIssue.RequestRefused);
                string? task = drive?.Input != null && !string.IsNullOrWhiteSpace(drive.TaskText) ? drive.TaskText : null;
                if (drive?.Input != null)
                    task = (task ?? "等待用户语音指令。") + "\n仅限配套测试窗。每步先用 label 的 text 返回当前六位画面码，再按提示执行一次右键盘方向键、中央左击或下滚一格，等新画面。";
                status("正在生成实时连接请求…");
                deadline.CancelAfter(TimeSpan.FromSeconds(14));
                await Send('P', System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    runtime = runtime.Name, interactive = console, voice, audio_receipts = voice ? 2 : 0, task, metrics, probe = drive?.Input != null, model = engine.Model, effort = engine.Effort,
                    source = slot == null ? null : new[] { slot.Layout.Width, slot.Layout.Height }
                }));
                var offer = await Receive();
                if (offer.Kind != 'O') throw PeerFailure(2);
                check();
                phase = 2;
                deadline.CancelAfter(TimeSpan.FromSeconds(34));
                if (drive?.Bound != null)
                {
                    // Only refresh stale pixels. A fresh preview still needs an identity check.
                    await drive.Capture.VerifyIdleAsync(token);
                    if (!drive.Capture.FreshPreview)
                    {
                        var original = drive.Capture.ConfirmedBinding;
                        await drive.Observe(token);
                        if (!drive.Capture.LocalConsole && (drive.Capture.ForegroundChanged || drive.Capture.ConfirmedBinding != original))
                            throw SkyFramePolicy.Failure(CodexIssue.BeforeSignal);
                        await drive.Capture.VerifyIdleAsync(token);
                    }
                }
                else if (drive != null) await drive.Observe(token); // paired challenge never reuses a proof
                await requireAccount(token);
                check();
                status(drive == null ? "测试实时连接，不发送任务或画面…" : "正在创建实时会话…");
                async Task Handshake()
                {
                    void CheckBeforeSend()
                    {
                        check();
                        if (console && initialText != null && drive!.Control.InitialDraftCurrent?.Invoke() != true)
                            throw new CodexFailure("连接前草稿已变化，未提交旧任务。", CodexIssue.RequestRefused);
                        if (drive?.Bound != null && !drive.Capture.FreshPreview) throw SkyFramePolicy.Failure(CodexIssue.BeforeSignal);
                    }
                    var answer = await backend.ExchangeNativeAsync(engine, offer.Body, task, token, CheckBeforeSend);
                    status("实时信令应答已核验，正在等待服务创建会话…");
                    phase = 3;
                    await requireAccount(token);
                    await Send('A', answer);
                    deadline.CancelAfter(TimeSpan.FromSeconds(48));
                    if ((await Receive()).Kind != 'R') throw new CodexFailure("实时会话不匹配，已停止。", CodexIssue.Signaling);
                }
                var handshake = Handshake();
                try
                {
                    while (drive?.Bound != null && !handshake.IsCompleted)
                    {
                        if (await Task.WhenAny(handshake, Task.Delay(5000, token)) == handshake) break;
                        token.ThrowIfCancellationRequested();
                        check();
                        await drive!.Capture.VerifyIdleAsync(token);
                    }
                }
                finally
                {
                    if (!handshake.IsCompleted && drive?.Bound != null)
                    {
                        deadline.Cancel();
                        await handshake.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                    else await handshake;
                }
                check();
                await requireAccount(token);
                check();
                phase = 4;
                if (drive == null || slot == null)
                {
                    await Send('Q', new byte[] { 0 });
                    if ((await Receive()).Kind != 'q') throw PeerFailure(12);
                    status("实时信令、数据通道和服务会话均已确认。未发送指令、画面或键鼠。");
                    return;
                }
                var capture = drive.Capture;
                var accounts = new SkyAccountBatch(async cancellation =>
                {
                    check();
                    long began = SkyStageTimings.Start();
                    try { await requireAccount(cancellation); }
                    finally { stages!.End("account-rpc", began); }
                }, token);
                bool canPoll = Version.TryParse(capture.AgentVersion, out var agentVersion) &&
                    agentVersion >= new Version(3, 2, 27);
                status("会话已创建，正在核验首帧…");
                var round = new SkyConsoleRound(() => Environment.TickCount64);
                var commands = new SkydiveCommands { Continuous = console };
                var receipts = Channel.CreateBounded<char>(1);
                var videoReceipts = Channel.CreateBounded<char>(1);
                var ready = Channel.CreateBounded<SkyCommandGroup>(16);
                SkyCommandGroup? pending = null;
                int closing = 0;
                TurnEnd? turnEnd = null;
                bool InterruptedTurn() => Volatile.Read(ref turnEnd) != null;
                long submittedAt = 0, submittedHighWater = -1;
                long replacedThrough = 0;
                int acceptanceFloor = 0;
                long segmentStart = Environment.TickCount64;
                bool Replaced(SkyCommandGroup group) => group.Number <= Volatile.Read(ref replacedThrough);
                bool externalText = false;
                async Task FinishPeer()
                {
                    // Only orderly completion waits for destruction. Stop and revocation still kill immediately.
                    Interlocked.Exchange(ref closing, 1);
                    if (videoPump != null) await videoPump;
                    drive.Control.Disconnect();
                    deadline.CancelAfter(TimeSpan.FromSeconds(4));
                    await Send('Q', new byte[] { 0 });
                    if (await receipts.Reader.ReadAsync(token) != 'q') throw PeerFailure(12);
                }
                // Read cancellation even while the UI is checking focus or waiting for local evidence.
                pump = Task.Run(async () =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested)
                        {
                            var message = await Receive().ConfigureAwait(false);
                            if (message.Kind == 'q' && Volatile.Read(ref closing) != 0)
                            {
                                if (!receipts.Writer.TryWrite('q')) throw SkydiveCommands.Invalid();
                                return;
                            }
                            if (message.Kind == 'T')
                            {
                                if (!flow.Accept(message.Body)) throw SkydiveCommands.Invalid();
                                var totals = flow.Latest!;
                                long sinceStart = Environment.TickCount64 - segmentStart;
                                if (totals[13] > 0) Interlocked.CompareExchange(ref firstAcceptance, sinceStart, -1);
                                if (totals[14] > 0) Interlocked.CompareExchange(ref firstTelemetry, sinceStart, -1);
                                if (totals[15] > 0) Interlocked.CompareExchange(ref firstCommand, sinceStart, -1);
                                continue;
                            }
                            if (message.Kind == 'X')
                            {
                                long through = BinaryPrimitives.ReadInt64LittleEndian(message.Body);
                                if (through != Volatile.Read(ref receivedGroups) || through < Volatile.Read(ref replacedThrough))
                                    throw SkydiveCommands.Invalid();
                                Volatile.Write(ref replacedThrough, through);
                                continue;
                            }
                            if (message.Kind is 'Z' or 'W' or 'N' or 'U')
                            {
                                if (message.Kind == 'N' && !console) throw PeerFailure(45);
                                if (message.Kind == 'W' && message.Body[0] is not (1 or 2)) throw SkydiveCommands.Invalid();
                                long at = SkydiveCommands.SubmissionTime(BinaryPrimitives.ReadUInt64LittleEndian(message.Body.AsSpan(message.Kind == 'W' ? 1 : 0)));
                                if (console && at < submittedAt) continue;
                                // Freeze the old batch and audio sequence now, not after the UI has
                                // finished waiting for the previous input report / release frame.
                                Interlocked.Exchange(ref turnEnd, new TurnEnd(message.Kind, at, commands.HighestBatch));
                                if (console) drive.Control.Voice.EndRound();
                                if (message.Kind == 'W') FailureLog.Write("sky.runtime-notice", code: message.Body[0],
                                    correlation: drive.StopTrace.Id, level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                                if (message.Kind == 'N') FailureLog.Write("sky.typed-refusal", code: 45, level: FailureLog.Level.Warning, localOnly: true);
                                continue;
                            }
                            if (message.Kind == 'D')
                            {
                                if (!ready.Writer.TryWrite(commands.ReadGroup(message.Body))) throw SkydiveCommands.Invalid();
                                Interlocked.Increment(ref receivedGroups);
                            }
                            else if (message.Kind is 'm' or 'x')
                            {
                                var ack = SkyAudioAck.Read(message.Kind, message.Body);
                                if (console) drive.Control.Voice.Acknowledge(ack);
                                else if (!voice || !voiceReceipts.Writer.TryWrite(ack))
                                    throw SkydiveCommands.Invalid();
                            }
                            else if (message.Kind is 'F' or 'f' or 'J')
                            {
                                if (!videoReceipts.Writer.TryWrite(message.Kind)) throw SkydiveCommands.Invalid();
                            }
                            else if (message.Kind == 'i')
                            {
                                // Read before any next D packet, even when the UI thread resumes late.
                                submittedAt = SkydiveCommands.SubmissionTime(BinaryPrimitives.ReadUInt64LittleEndian(message.Body));
                                submittedHighWater = commands.HighestBatch;
                                // This peer acknowledged a newer correction, after any earlier notice.
                                if (console) Interlocked.Exchange(ref turnEnd, null);
                                if (!receipts.Writer.TryWrite('i')) throw SkydiveCommands.Invalid();
                            }
                            else if (message.Kind != 'B' || !receipts.Writer.TryWrite(message.Kind))
                                throw SkydiveCommands.Invalid();
                        }
                    }
                    catch (Exception error)
                    {
                        if (!token.IsCancellationRequested)
                        {
                            interrupted = error as CodexFailure ?? new CodexFailure("实时数据通道中断或消息不兼容。", CodexIssue.Protocol);
                            if (interrupted.Issue == CodexIssue.Cancelled) drive.StopTrace.Mark(SkyStopReason.Service);
                            deadline.Cancel(); // immediately fence queued actions and cancel any in-flight lease
                            FailureLog.Write("sky.receive-stop", code: (int)(interrupted.Issue ?? CodexIssue.Protocol), level: FailureLog.Level.Warning);
                        }
                    }
                });
                long lastVideo = 0;
                long firstVideoAt = long.MaxValue;
                long lastInstruction = 0;
                long micEpoch = 0;
                long retiredBatch = -1;
                void RetireEarlierCommands()
                {
                    retiredBatch = commands.HighestBatch;
                    lastInstruction = Environment.TickCount64;
                }
                async Task SendAudio(byte[] pcm)
                {
                    // Check authorization for every write. Only legacy audio follows video cadence.
                    var gate = drive.Control.Voice;
                    if (console)
                    {
                        await requireAccount(token);
                        check();
                        if (!await Send('M', pcm, pcm)) gate.Dropped(pcm, 1);
                        return;
                    }
                    if (!drive.Control.MediaReady || Environment.TickCount64 - lastVideo > 350) { gate.Dropped(pcm, 2); return; }
                    await requireAccount(token);
                    check();
                    if (!drive.Control.MediaReady || Environment.TickCount64 - lastVideo > 350 || !await Send('M', pcm, pcm))
                    {
                        gate.Dropped(pcm, 2);
                        return;
                    }
                    long epoch = BinaryPrimitives.ReadInt64LittleEndian(pcm);
                    long sequence = BinaryPrimitives.ReadInt64LittleEndian(pcm.AsSpan(8));
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(1000);
                    {
                        while (true)
                        {
                            var ack = await voiceReceipts.Reader.ReadAsync(timeout.Token);
                            if (!ack.Matches(epoch, sequence)) continue;
                            if (ack.Reason == 0) gate.MarkSent(pcm);
                            else gate.Dropped(pcm, ack.Reason);
                            break;
                        }
                    }
                }
                var keyframes = new SkyKeyframes();
                long firstCapture = 0, lastCapture = 0, lastPush = 0;
                int maxInterval = 0, activeFrames = 0;
                int forceAttempts = 0, forceFailures = 0;
                async Task Commit(char kind, byte[] payload, char expected, long requestVersion = 0)
                {
                    long began = SkyStageTimings.Start();
                    await accounts.CheckAsync();
                    stages!.End(kind == 'V' ? "video-account" : "result-account", began);
                    check();
                    token.ThrowIfCancellationRequested();
                    began = SkyStageTimings.Start();
                    await Send(kind, payload);
                    stages.End(kind == 'V' ? "video-write" : "result-write", began);
                    began = SkyStageTimings.Start();
                    char ack = await (kind == 'V' ? videoReceipts : receipts).Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), token);
                    stages.End(kind == 'V' ? "rtc-local-ack" : "result-ack", began);
                    if (kind == 'V' && ack is 'f' or 'F' or 'J') keyframes.Observed(ack, requestVersion, Environment.TickCount64);
                    else if (ack != expected) throw SkydiveCommands.Invalid();
                    check();
                    if (kind == 'K') deliveredGroups++;
                }
                async Task<string?> WriteTextAsync()
                {
                    await drive.Bound!.ReleaseAsync(token);
                    await requireAccount(token);
                    await writer.WaitAsync(token);
                    try
                    {
                        check();
                        token.ThrowIfCancellationRequested();
                        // One framed write on the existing pipe, initiated under the generation
                        // gate. Do not await I/O under that gate or hold the writer for the ACK.
                        var write = textStart.TryWrite(drive.Control, flow, Environment.TickCount64,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), packet =>
                                capture.CommitAsync(() => send.WriteAsync(packet, token)));
                        if (write is not { } started) return null;
                        drive.Control.InstructionStatus?.Invoke(started.Id, "sending");
                        await started.Write;
                        return started.Id;
                    }
                    finally { writer.Release(); }
                }
                try
                {
                    var buffer = new byte[2 * 1024 * 1024 - 16];
                    var luma = new byte[256];
                    long previous = 0, encoded = 0, lastHeartbeat = 0;
                    string? publishedBinding = null;
                    async Task KeepAliveAsync()
                    {
                        if (!console || Environment.TickCount64 - lastHeartbeat < 5000) return;
                        await Send('H', new byte[] { 1 });
                        lastHeartbeat = Environment.TickCount64;
                    }
                    int count = 0;
                    int width = 0, height = 0;
                    int externalRefusals = 0, lastReason = -1;
                    var frames = new SkyFramePolicy(Environment.TickCount64);
                    bool reopen = false;
                    async Task VideoFrame()
                    {
                        int size = 0;
                        bool requestNow = false;
                        int? forceResult = null;
                        void EncodeTexture(IntPtr texture, long stamp)
                        {
                            if (console && (stamp <= encoded || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp is < 0 or >= 1500)) return;
                            if (requestNow && encoder != IntPtr.Zero) forceResult = forceKeyframe(encoder);
                            int hr = encode(ref encoder, texture, stamp, buffer, buffer.Length, out size, out width, out height, 0, luma, out int encodeStage);
                            SkydiveEncoding.Check(hr, encodeStage, size, buffer.Length, width, height);
                            encoded = stamp;
                        }
                        var stage = count == 0 ? CodexIssue.FirstVideo : CodexIssue.VideoIdle;
                        long gateStart = SkyStageTimings.Start();
                        using var sample = drive.Bound == null ? null : await drive.Bound.ReadAsync(token);
                        stages!.End("read-gate", gateStart);
                        token.ThrowIfCancellationRequested();
                        check();
                        long started = Environment.TickCount64;
                        var blockedBy = drive.Bound?.SampleBlock;
                        bool safe = drive.Bound != null && blockedBy == null;
                        if (blockedBy != null) stages.Blocked(blockedBy);
                        if (!safe) reopen = false;
                        bool adaptive = safe && !reopen;
                        bool active = drive.Bound != null && (drive.Control.Sending ||
                            (console ? round.Active || drive.Control.Voice.Enabled : externalText));
                        requestNow = keyframes.Due(started, active);
                        long requestVersion = keyframes.Version;
                        bool urgent = adaptive && (active || drive.Bound!.NeedsRefresh || keyframes.Pending || sample!.Urgent || count < 2 || drive.Control.WantFastFrame());
                        var pendingRead = drive.Bound?.InFlight;
                        int serial = pendingRead?.Serial ?? 0;
                        bool shortPoll = canPoll && adaptive && active && urgent && serial == 0 && count >= 2 &&
                            sample?.Urgent == false && !drive.Bound!.NeedsRefresh && frames.IdleCount == 0 && frames.Age(started) < 850;
                        var received = await Task.Run(() => capture.ReadVideoAsync(slot, EncodeTexture, reopen, stage, token,
                            adaptive, urgent, serial, shortPoll, stages), token);
                        if (shortPoll && received == -1)
                        {
                            check(); token.ThrowIfCancellationRequested();
                            return; // release the turn; no publication, deadline extension or evidence
                        }
                        if (received == 0)
                        {
                            if (pendingRead == null || !await pendingRead.VerifiedAsync(serial, token) || drive.Bound?.CanSample != true)
                                throw SkyFramePolicy.Failure(CodexIssue.InputEvidence);
                            check(); token.ThrowIfCancellationRequested();
                            FailureLog.Write("sky.zero-read", code: 1, localOnly: true, level: FailureLog.Level.Info);
                            // No pixels were produced. Return the read turn, not a frame or an idle event.
                            return;
                        }
                        if (forceResult.HasValue)
                        {
                            keyframes.Attempted(started);
                            forceAttempts++;
                            if (forceResult.Value != 0 && ++forceFailures == 1)
                                FailureLog.Write("sky.keyframe-unavailable", correlation: drive.StopTrace.Id, code: forceResult.Value,
                                    localOnly: true, level: FailureLog.Level.Warning);
                        }
                        token.ThrowIfCancellationRequested();
                        check();
                        if (drive.Bound != null && (!console || count == 0) && frames.Expired(Environment.TickCount64)) throw SkyFramePolicy.Failure(stage);
                        if (received is not long stamp)
                        {
                            if (drive.Bound == null) throw SkyReceipt.Invalid();
                            reopen = frames.OnIdle(Environment.TickCount64, safe && drive.Bound.CanSample);
                            textStart.Gap();
                            drive.Control.WaitForFrame(keepUnsent: !round.Active && !externalText);
                            drive.Control.WaitingAfterRelease = console && drive.Bound.AwaitingReleasedFrame;
                            drive.Bound.NoFrame();
                            RetireEarlierCommands();
                            if (frames.IdleCount == 1) await requireAccount(token);
                            check();
                            if (!console && count == 0 && !reopen) throw SkyFramePolicy.Failure(CodexIssue.FirstVideo);
                            if (frames.IdleCount == 1) status(console && drive.Bound.AwaitingReleasedFrame ? "输入已释放，等待原整屏或窗口的新画面，不会重复操作。" :
                                console ? "正在等待新画面，暂不投递操作。" : "等待画面更新，操作和音频发送已暂停。");
                            // This acknowledgement proves only that the original capture worker is alive.
                            // It does not renew lastVideo, publish a frame, advance a round or wake input.
                            await KeepAliveAsync();
                            deadline.CancelAfter(TimeSpan.FromSeconds(5));
                            return;
                        }
                        reopen = false;
                        // Validate the paired probe snapshot before committing each live frame.
                        if (drive.Input != null) await drive.Input.VerifyLiveTargetAsync(token);
                        check();
                        if (stamp <= previous || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp is < 0 or >= 1500 ||
                            Environment.TickCount64 - started >= 2000 || size == 0)
                        {
                            if (!console) throw SkyFramePolicy.Failure(CodexIssue.CaptureCopy);
                            textStart.Gap();
                            keyframes.Request();
                            drive.Control.WaitForFrame(keepUnsent: !round.Active);
                            drive.Control.WaitingAfterRelease = drive.Bound!.AwaitingReleasedFrame;
                            drive.Bound.NoFrame();
                            RetireEarlierCommands();
                            await KeepAliveAsync();
                            deadline.CancelAfter(TimeSpan.FromSeconds(5));
                            sample?.Dispose();
                            await Task.Delay(30, token);
                            return;
                        }
                        deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        var frame = new byte[16 + size];
                        BinaryPrimitives.WriteInt64LittleEndian(frame, stamp);
                        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), width);
                        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(12), height);
                        Buffer.BlockCopy(buffer, 0, frame, 16, size);

                        await Commit('V', frame, 'F', requestVersion: requestVersion);
                        if (drive.Control.WaitingForFrame || console && publishedBinding != null && publishedBinding != capture.ConfirmedBinding)
                            RetireEarlierCommands();
                        publishedBinding = capture.ConfirmedBinding;
                        drive.Bound?.Sent(width, height);
                        if (drive.Bound?.ObserveOnly == true && (count == 0 || capture.ForegroundChanged))
                            drive.Control.Hint(drive.Bound is WorkspaceLiveObserver ? "本轮仅观察，未授权键鼠。" :
                                "当前前台归属或焦点尚未核实，仅查看，不投递操作。", false);
                        previous = stamp;
                        lastVideo = Environment.TickCount64;
                        textStart.Published(lastVideo, stamp);
                        if (firstVideoAt == long.MaxValue) firstVideoAt = lastVideo;
                        if (count != 0) stages.Add(active ? "active-gap" : "standby-gap", frames.Age(lastVideo) * 1000);
                        else stages.Add("warmup", (lastVideo - segmentStart) * 1000);
                        frames.Published(lastVideo, capture.Sampled);
                        if (firstCapture == 0) firstCapture = stamp;
                        if (lastCapture != 0) maxInterval = Math.Max(maxInterval, (int)Math.Min(int.MaxValue, stamp - lastCapture));
                        lastCapture = stamp;
                        lastPush = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (active) activeFrames++;
                        bool restored = drive.Control.WaitingForFrame;
                        drive.Control.PublishedVideo(capture.Sampled, lastVideo);
                        if (restored) status(drive.Control.Voice.Enabled ? "画面已恢复，麦克风保持开启。" : "画面已恢复，麦克风保持关闭。");
                        if (count == 0)
                        {
                            phase = 5;
                            drive.Control.Ready();
                            if (voice)
                            {
                                var captureMic = Export<SkydiveMicrophone.Capture>("sky_capture_mic_v2");
                                audioPump = SkydiveMicrophone.RunAsync(drive.Control, captureMic, SendAudio, status, deadline);
                            }
                        }
                        if (++count == 1 || count % 10 == 0)
                            status($"实时视频 {width}×{height} · 写入 {count} 帧 · 已收到 {drive.Confirmed} 步回执");
                        sample?.Dispose(); // let a queued dispatch revalidate before the next read
                        long delay = (drive.Bound == null ? 100 : 125) - (Environment.TickCount64 - started);
                        if (delay > 0) await Task.Delay((int)delay, token);
                    }
                    async Task VideoLoop()
                    {
                        try
                        {
                            while (!token.IsCancellationRequested && Volatile.Read(ref closing) == 0)
                            {
                                check();
                                await VideoFrame();
                            }
                        }
                        catch (Exception error) when (!token.IsCancellationRequested)
                        {
                            FailureLog.Write("sky.video-pump", code: error.HResult, localOnly: true, level: FailureLog.Level.Warning);
                            if (error is CodexFailure { Issue: CodexIssue.FirstVideo or CodexIssue.VideoIdle or CodexIssue.InputEvidence })
                                drive.StopTrace.Mark(SkyStopReason.Timeout);
                            interrupted ??= error is CodexFailure { Issue: not null } known ? known : SkyFramePolicy.Failure(CodexIssue.CaptureCopy);
                            deadline.Cancel();
                            throw;
                        }
                        finally
                        {
                            FailureLog.Write("sky.first-video", correlation: drive.StopTrace.Id, code: count > 0 ? 1 : 0,
                                elapsedMs: count > 0 ? firstVideoAt - segmentStart : null, localOnly: true, level: FailureLog.Level.Info);
                            FailureLog.Write("sky.idr-gap", correlation: drive.StopTrace.Id, code: keyframes.Actual,
                                elapsedMs: keyframes.MaxGapMs, localOnly: true, level: FailureLog.Level.Info);
                            FailureLog.Write("sky.video-size", correlation: drive.StopTrace.Id, code: width,
                                observations: height, localOnly: true, level: FailureLog.Level.Info);
                            FailureLog.Write("sky.video-pace", correlation: drive.StopTrace.Id, code: activeFrames,
                                observations: maxInterval, elapsedMs: lastCapture - firstCapture, localOnly: true, level: FailureLog.Level.Info);
                            FailureLog.Write("sky.keyframe-requests", correlation: drive.StopTrace.Id, code: forceAttempts,
                                observations: forceFailures, localOnly: true, level: FailureLog.Level.Info);
                            FailureLog.Write("sky.frame-count", correlation: drive.StopTrace.Id, code: frames.Continuous,
                                observations: frames.Samples, elapsedMs: frames.Age(Environment.TickCount64), localOnly: true, level: FailureLog.Level.Info);
                            FailureLog.Write("sky.frame-misses", correlation: drive.StopTrace.Id, code: frames.Misses,
                                localOnly: true, level: FailureLog.Level.Info);
                        }
                    }
                    if (drive.Bound != null)
                    {
                        await drive.Bound.OpenAsync(token);
                        frames = new SkyFramePolicy(Environment.TickCount64);
                        deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        videoPump = VideoLoop();
                    }
                    async Task InspectAsync(SkyCommandGroup group)
                    {
                        var start = Environment.TickCount64;
                        var watch = new SkyInspect(start, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), count);
                        var binding = capture.ConfirmedBinding;
                        keyframes.Request();
                        drive.Control.BoostFrames();
                        while (true)
                        {
                            token.ThrowIfCancellationRequested();
                            check();
                            if (InterruptedTurn() || Replaced(group) || drive.Control.HasInstruction || drive.Control.WaitingForFrame ||
                                group.Superseded(lastInstruction, retiredBatch) ||
                                capture.ConfirmedBinding != binding) throw new SkyRefusal(SkyDeny.Superseded, 12);
                            long now = Environment.TickCount64;
                            long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            if (watch.Fresh(now, count, lastCapture, lastPush) && SkyInspect.ValidReceipt(utc, lastCapture, lastPush))
                            {
                                group.Inspected(now, utc, count, lastCapture,
                                    lastPush, width, height, (int)(now - start));
                                return;
                            }
                            if (watch.Expired(now)) throw new SkyRefusal(SkyDeny.Stale, 13);
                            await Task.Delay(15, token);
                        }
                    }
                    async Task EndRound(TurnEnd boundary)
                    {
                        if (!drive.Control.ClosingRound) drive.Control.BeginClosing();
                        retiredBatch = Math.Max(retiredBatch, boundary.HighWater);
                        lastInstruction = Math.Max(lastInstruction, boundary.At);
                        await drive.Bound!.ReleaseAsync(token);
                        drive.Bound!.EndRound();
                        round.End();
                        drive.Control.Idle();
                        drive.Control.ShowProgress(null);
                        status("正在共享 · 等待下一条指令");
                    }
                    while (true)
                    {
                        check();
                        if (drive.Bound == null) deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        if (drive.Bound?.ReleaseOnChange == true) await drive.Bound.ReleaseAsync(token);
                        if (Interlocked.Exchange(ref turnEnd, null) is { } boundary)
                        {
                            if (!console) { await FinishPeer(); return; }
                            await EndRound(boundary);
                            if (boundary.Kind == 'U') drive.Control.Hint("任务未完成，仍在共享，等待下一条指令。", false);
                            if (boundary.Kind == 'N') drive.Control.Hint("服务未接受文字，请检查后重新输入。", false);
                            if (boundary.Kind == 'W') drive.Control.Hint("实时服务返回提示，仍在共享。请核对画面后继续说话或输入文字。", false);
                            continue;
                        }
                        if (drive.Control.Progress == "等待回应" && flow.Accepted > acceptanceFloor && flow.AppendCount == textWrites)
                            drive.Control.ShowProgress("有采纳·待操作");
                        if (drive.Control.HasInstruction && !drive.Control.DraftCurrent)
                        {
                            drive.Control.DiscardQueued();
                            textStart.End();
                            continue;
                        }
                        // Do not drain the first text into the peer until video is actually flowing.
                        // Waiting yields to the video pump and to pause/stop. Corrections to a live
                        // round still supersede older commands without a second warm-up.
                        if (drive.Bound != null && drive.Control.HasInstruction && !round.Active && !externalText)
                        {
                            long now = Environment.TickCount64;
                            textStart.Begin(now);
                            if (textStart.Expired(now))
                            {
                                drive.Control.DiscardQueued();
                                textStart.End();
                                if (!console) throw new CodexFailure("视频未就绪，外部任务未发送。", CodexIssue.Timeout);
                                drive.Control.Hint("视频未就绪，指令未发送。请稍后手动发送。", false);
                                continue;
                            }
                            if (!VideoReadyForText())
                            {
                                await Task.Delay(20, token);
                                continue;
                            }
                        }
                        else textStart.End();
                        if (!console && initialText != null && textWrites == 0 && !drive.Control.HasInstruction)
                            throw new CodexFailure("初始任务未发送，已停止共享。", CodexIssue.RequestRefused);
                        if (drive.Bound != null && drive.Control.HasInstruction)
                        {
                            drive.Control.Hint("");
                            acceptanceFloor = flow.Accepted;
                            string? instructionId = await WriteTextAsync();
                            if (instructionId == null)
                            {
                                // The frame aged while awaiting the account/writer. Nothing was
                                // written: keep the original queue entry and the original deadline.
                                await Task.Delay(20, token);
                                continue;
                            }
                            textStart.End();
                            if (await receipts.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(3), token) != 'i')
                                throw SkydiveCommands.Invalid();
                            check();
                            if (console && !round.Active) round.Start();
                            textWrites++;
                            keyframes.Request();
                            drive.Control.ShowProgress("等待回应");
                            drive.Control.Sent(instructionId);
                            lastInstruction = Math.Max(lastInstruction, submittedAt);
                            retiredBatch = Math.Max(retiredBatch, submittedHighWater);
                            if (console)
                            {
                                micEpoch = drive.Control.Voice.ActiveEpoch;
                                round.Published(true, lastInstruction);
                            }
                            else externalText = true;
                        }
                        long currentMic = drive.Control.Voice.ActiveEpoch;
                        if (console && currentMic > 0)
                        {
                            if (currentMic != micEpoch && round.HasText)
                            {
                                // Opening the microphone is not a correction to an active typed instruction.
                                micEpoch = currentMic;
                            }
                            else if (currentMic != micEpoch)
                            {
                                micEpoch = currentMic;
                                RetireEarlierCommands();
                                round.Start();
                                round.Published(false, lastInstruction);
                            }
                            else if (!round.Active && drive.Control.Voice.AudioDelivered)
                            {
                                // Same open device, fresh acknowledged audio after the last terminal.
                                round.Start();
                                round.Published(false, lastInstruction);
                            }
                        }
                        if (drive.Bound == null) await VideoFrame();
                        else if (!drive.Control.Connected) { await Task.Delay(20, token); continue; }
                        else if (drive.Control.WaitingForFrame)
                        {
                            // Drain in order. Never resurrect waits or input issued against an unavailable scene.
                            if (pending == null && ready.Reader.TryRead(out var stale)) pending = stale;
                            if (pending != null)
                            {
                                pending.Deny(SkyDeny.Superseded);
                                rejectedGroups++;
                                await Commit('K', pending.TakeReceipt(), 'B');
                                pending = null;
                            }
                            else await Task.Delay(20, token);
                            continue;
                        }
                        // Command scheduling is independent of video. Only the paired probe shares its frame reader.
                        if (pending == null && ready.Reader.TryRead(out var next)) pending = next;
                        if (pending is { } replaced && Replaced(replaced))
                        {
                            if (drive.Bound != null) await drive.Bound.ReleaseAsync(token);
                            replaced.ReplaceQueued();
                            await Commit('K', replaced.TakeReceipt(), 'B');
                            pending = null;
                            continue;
                        }
                        // Wake a superseded wait immediately: never age fresh input behind a cancelled timer.
                        if (pending is { } batch && (batch.Due(Environment.TickCount64) || batch.Superseded(lastInstruction, retiredBatch)))
                        {
                            if (drive.Bound == null) deadline.CancelAfter(TimeSpan.FromSeconds(7));
                            check();
                            token.ThrowIfCancellationRequested();
                            var command = batch.Next;
                            bool finish = command.Kind is "task.finish" or "done";
                            static long UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            bool Authorized(long received) => !InterruptedTurn() && !Replaced(batch) && received >= firstVideoAt && received > lastInstruction &&
                                drive.Control.MediaReady && !drive.Control.WaitingForFrame && !drive.Control.HasInstruction && (console ? round.Allows(received) : externalText);
                            if (drive.Bound is { } executor)
                            {
                                try
                                {
                                    if (batch.Superseded(lastInstruction, retiredBatch) || drive.Control.HasInstruction)
                                        throw new SkyRefusal(SkyDeny.Superseded, drive.Control.HasInstruction ? 1 : batch.RetiredBy(retiredBatch) ? 2 : 3);
                                    if (command.Kind == "inspect")
                                    {
                                        await InspectAsync(batch);
                                    }
                                    else if (!batch.HandleNotice(Environment.TickCount64, UnixNow(), text => drive.Control.Hint(text),
                                        keyframes.Request))
                                    {
                                        if (!Authorized(command.Received)) throw new SkyRefusal(SkyDeny.Superseded,
                                            command.Received < firstVideoAt ? 4 : !drive.Control.MediaReady ? 5 : 6);
                                        if (command.Received > Environment.TickCount64 || (!console || capture is WorkspaceLiveSource || batch.TargetBinding == null) &&
                                            Environment.TickCount64 - command.Received >= 5000) throw new SkyRefusal(SkyDeny.Stale);
                                        if (!finish) drive.Control.ShowProgress("收到操作");
                                        if (finish)
                                        {
                                            if (console) drive.Control.BeginClosing();
                                            batch.Succeed(Environment.TickCount64, UnixNow());
                                        }
                                        else
                                        {
                                            stages!.Add("command-age", (Environment.TickCount64 - command.Received) * 1000);
                                            var accountStart = SkyStageTimings.Start();
                                            await accounts.CheckAsync();
                                            stages.End("input-account", accountStart);
                                            check();
                                            bool allowText = console ? round.HasText : externalText;
                                            var voiceGate = drive.Control.Voice;
                                            long voiceEpoch = console ? micEpoch : voiceGate.ActiveEpoch;
                                            if (!allowText && !voiceGate.Authorized(voiceEpoch, command.Received)) throw new SkyRefusal(SkyDeny.Voice);
                                            if (console && !allowText) voiceGate.AcceptCommand(voiceEpoch, command.Received);
                                            int span;
                                            try
                                            {
                                                span = await executor.DispatchAsync(batch,
                                                    at => Authorized(at) && (allowText || voiceGate.Authorized(voiceEpoch, at)), token,
                                                    () => !InterruptedTurn() && !Replaced(batch) && (!console || !drive.Control.HasInstruction) &&
                                                        (allowText || voiceGate.Authorized(voiceEpoch, command.Received)));
                                            }
                                            finally { stages.Batch(batch.Number, accountStart); }
                                            check();
                                            externalRefusals = 0;
                                            drive.Control.StepReleased?.Invoke(executor.Confirmed);
                                            if (span > 0) { batchesCompleted++; stepsConfirmed += span; }
                                            if (batch.Interrupted)
                                            {
                                                if (console && batch.Finish) drive.Control.BeginClosing();
                                                await executor.ReleaseAsync(token);
                                                drive.Control.Hint($"本组已完成 {span} 项，后续操作已中止，不自动重发。", false);
                                            }
                                            else
                                            {
                                                drive.Control.ShowProgress("已投递·待核对");
                                                batch.Succeed(Environment.TickCount64, UnixNow(), span, executor.AtLimit);
                                                if (executor.AwaitingDestination)
                                                {
                                                    batch.ReplaceQueued();
                                                    RetireEarlierCommands();
                                                    keyframes.Request();
                                                    drive.Control.ShowProgress("正在核对新窗口");
                                                }
                                                status($"本轮已投递 {executor.Confirmed} 次操作，应用效果待核对。");
                                            }
                                        }
                                    }
                                }
                                catch (SkyRefusal refusal) when (!token.IsCancellationRequested)
                                {
                                    await executor.ReleaseAsync(token);
                                    int reason = SkyCommandGroup.Category(command.Kind) * 100 + (int)refusal.Reason;
                                    if (!console)
                                    {
                                        externalRefusals = reason == lastReason ? externalRefusals + 1 : 1;
                                        lastReason = reason;
                                    }
                                    FailureLog.Write("sky.command-policy", code: (int)refusal.Reason, level: FailureLog.Level.Info, localOnly: true);
                                    if (refusal.Detail != 0) FailureLog.Write("sky.command-fence", correlation: drive.StopTrace.Id,
                                        code: refusal.Detail, level: FailureLog.Level.Info, localOnly: true);
                                    if (Replaced(batch)) batch.ReplaceQueued();
                                    else batch.Deny(refusal.Reason);
                                    rejectedGroups++;
                                    drive.Control.Hint(executor is WorkspaceLiveControl live && live.PartiallyExecuted(batch) ? "本组已有操作投递，剩余操作已中止，不会重发。" :
                                        executor is WorkspaceLiveObserver ? "本轮仅观察，未授权键鼠。" :
                                        executor.ObserveOnly ? "仅可查看，等待目标就绪。" : refusal.Reason switch
                                    {
                                        SkyDeny.Policy => "当前桌面或控件不支持此操作，未执行。",
                                        SkyDeny.Cursor or SkyDeny.Position => "未确认指针位置或落点，未执行本步。",
                                        SkyDeny.Stale or SkyDeny.Superseded or SkyDeny.Mode => "画面、模式或指令已变化，已跳过旧操作。",
                                        SkyDeny.Budget => "本组操作超出剩余步数，未执行本步。",
                                        SkyDeny.Shape => "指令参数无效或冲突，未执行本步。",
                                        SkyDeny.Voice => "尚未确认本次开麦的音频送达，未执行本步。",
                                        _ => "本步超出当前允许的操作范围，未执行。"
                                    }, false);
                                }
                                catch (CodexFailure error)
                                {
                                    if (batch.Interrupted && error.Issue == CodexIssue.InputUnconfirmed &&
                                        !token.IsCancellationRequested)
                                    {
                                        // The agent confirmed the prefix, not the effect of the last row.
                                        // One result only; a missing ACK is never a reason to resend input.
                                        await Commit('K', batch.TakeReceipt(), 'B');
                                    }
                                    FailureLog.Write("sky.bound-command-denied", code: (int)(error.Issue ?? CodexIssue.Interrupted),
                                        level: FailureLog.Level.Warning, localOnly: true);
                                    throw;
                                }
                            }
                            else
                            {
                                command.Fresh();
                                if (!finish)
                                {
                                    var (observation, proof) = await drive.Observe(token);
                                    SkyStep? step;
                                    try { step = commands.Authorize(command, proof, width, height); }
                                    catch (CodexFailure)
                                    {
                                        FailureLog.Write("sky.command-denied", code: (int)CodexIssue.Protocol, level: FailureLog.Level.Warning);
                                        batch.Deny(SkyDeny.Policy);
                                        await Commit('K', batch.TakeReceipt(), 'B');
                                        throw;
                                    }
                                    if (step.HasValue)
                                    {
                                        await requireAccount(token);
                                        check();
                                        command.Fresh();
                                        if (drive.TaskText.Length == 0 && !drive.Control.Voice.AfterVoice(command.Received))
                                            throw new CodexFailure("尚未确认持续的非静音输入，未执行模型操作。", CodexIssue.Target);
                                        int before = drive.Confirmed;
                                        if (before >= 5) throw SkydiveCommands.Invalid();
                                        await drive.Execute(step.Value, observation, token);
                                        var after = await drive.Observe(token);
                                        if (drive.Confirmed != before + 1 || after.Proof == proof ||
                                            after.Frame.CapturedAt <= observation.CapturedAt) throw SkyReceipt.Invalid();
                                    }
                                }
                                batch.Succeed(Environment.TickCount64, UnixNow(), end: drive.Confirmed == 5);
                            }
                            if (batch.Complete)
                            {
                                // Local done and the service terminal can overlap. Preserve speech
                                // acquired while releasing keys and sending the single result.
                                TurnEnd? completedTurn = null;
                                if (console && batch.Finish && !InterruptedTurn())
                                {
                                    completedTurn = new TurnEnd('Z', Environment.TickCount64, commands.HighestBatch);
                                    drive.Control.Voice.EndRound();
                                }
                                if ((batch.Finish || externalRefusals >= 3) && drive.Bound != null) await drive.Bound.ReleaseAsync(token);
                                await Commit('K', batch.TakeReceipt(), 'B');
                                pending = null;
                                if (drive.Bound is { AwaitingDestination: true } switching)
                                {
                                    await switching.AwaitDestinationAsync(token);
                                    RetireEarlierCommands();
                                    drive.Control.ShowProgress("已切换应用");
                                }
                                if (batch.Finish || externalRefusals >= 3)
                                {
                                    if (console)
                                    {
                                        if (completedTurn != null) await EndRound(completedTurn);
                                    }
                                    else
                                    {
                                        await FinishPeer();
                                        if (batch.Interrupted) throw new CodexFailure("任务中断，已执行的部分不会重放。", CodexIssue.Interrupted);
                                        status(drive.Bound != null ? $"本轮结束，已收到 {drive.Confirmed} 步释放与后续帧回执，任务效果请人工核对。" :
                                            drive.Confirmed == 5 ? "测试窗已核实 5 步、9 个事件，按住 0。" :
                                            $"服务已结束本轮。测试窗实际核实 {drive.Confirmed} 步。");
                                        return;
                                    }
                                }
                            }
                        }
                        if (drive.Bound != null) await Task.Delay(pending == null ? 10 : 5, token);
                    }
                }
                catch (OperationCanceledException) when (interrupted != null && !ct.IsCancellationRequested)
                {
                    FailureLog.Write("sky.command-interrupted", code: (int)CodexIssue.Interrupted, level: FailureLog.Level.Warning);
                    throw interrupted;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                if (interrupted != null) throw interrupted;
                string step = phase switch { 1 => "本机请求", 2 => "实时信令", 3 => "数据通道", 4 => "首帧", _ => "运行中" };
                if (deadline.IsCancellationRequested)
                {
                    if (drive?.Control.VoiceFailure != true) drive?.StopTrace.Mark(SkyStopReason.Timeout);
                    FailureLog.Write("sky.transport-deadline", code: phase, localOnly: true, level: FailureLog.Level.Warning);
                    if (drive?.Control.VoiceFailure == true) throw new CodexFailure("录音输入不可用，请检查设备或关闭本轮语音。", CodexIssue.Interrupted);
                    throw new CodexFailure($"{step}阶段超时，已停止本轮。", CodexIssue.Timeout);
                }
                bool gone = WaitForSingleObject(process, 0) == 0;
                int detail = phase * 100 + (ex is EndOfStreamException ? 10 : 0) +
                    (gone ? GetExitCodeProcess(process, out var exit) && exit is 1 or 2 ? (int)exit : 3 : 0);
                FailureLog.Write("sky.transport-pipe", code: detail, localOnly: true, level: FailureLog.Level.Warning);
                throw new CodexFailure($"{step}阶段{(gone ? "收发器提前退出" : "管道提前关闭")}（{detail}），未自动重试。", CodexIssue.Signaling);
            }
            finally
            {
                if (metrics && drive != null)
                {
                    if (drive.Bound is { } executor)
                    {
                        FailureLog.Write("sky.host-input", correlation: drive.StopTrace.Id, code: executor.Writes,
                            observations: executor.Reports, localOnly: true, level: FailureLog.Level.Info);
                        FailureLog.Write("sky.host-actions", correlation: drive.StopTrace.Id, code: executor.Dispatched,
                            observations: executor.ReleasedReports, localOnly: true, level: FailureLog.Level.Info);
                    }
                    void First(string name, long elapsed)
                    {
                        if (elapsed >= 0) FailureLog.Write(name, correlation: drive.StopTrace.Id, elapsedMs: elapsed,
                            localOnly: true, level: FailureLog.Level.Info);
                    }
                    First("sky.first-accepted", Interlocked.Read(ref firstAcceptance));
                    First("sky.first-telemetry", Interlocked.Read(ref firstTelemetry));
                    First("sky.first-commands", Interlocked.Read(ref firstCommand));
                    if (voice)
                    {
                        var ctl = drive.Control;
                        var gate = ctl.Voice;
                        void AudioCount(string name, int code, int count) => FailureLog.Write(name, correlation: drive.StopTrace.Id,
                            code: code, observations: count, level: FailureLog.Level.Info, localOnly: true);
                        AudioCount("sky.mic-start", ctl.MicRequests, ctl.MicStarts);
                        AudioCount("sky.mic-data", gate.Captured, gate.Accepted);
                        AudioCount("sky.mic-gate", gate.AudibleSegments, ctl.MicStalls);
                        for (int reason = 1; reason <= 4; reason++)
                            if (gate.Drops[reason] > 0) AudioCount("sky.mic-drop", reason, gate.Drops[reason]);
                    }
                    flow.Report(drive.StopTrace.Id);
                    FailureLog.Write("sky.host-groups", correlation: drive.StopTrace.Id, code: Volatile.Read(ref receivedGroups),
                        observations: deliveredGroups, level: FailureLog.Level.Info, localOnly: true);
                    FailureLog.Write("sky.host-text", correlation: drive.StopTrace.Id, code: textWrites,
                        observations: rejectedGroups, level: FailureLog.Level.Info, localOnly: true);
                    FailureLog.Write("sky.host-evidence", correlation: drive.StopTrace.Id, code: batchesCompleted,
                        observations: stepsConfirmed, level: FailureLog.Level.Info, localOnly: true);
                }
                drive?.Control.Disconnect();
                deadline.Cancel();
                job.Dispose();
                var releaseOwner = drive?.Bound?.CloseAsync();
                var exited = await Task.Run(() => WaitForSingleObject(process, 2500) == 0);
                try
                {
                    if (releaseOwner != null) await releaseOwner;
                }
                finally
                {
                    if (videoPump != null) await videoPump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    if (encoder != IntPtr.Zero) await Task.Run(() => release(encoder));
                    try
                    {
                        if (audioPump != null) await audioPump;
                        if (pump != null && exited) await pump;
                    }
                    finally
                    {
                        if (!exited) throw new CleanupUnconfirmed();
                        if (videoPump?.Exception?.GetBaseException() is AgentSessionServer.CaptureUnconfirmedException pendingCapture)
                            throw pendingCapture;
                    }
                }
            }
        }
        finally { NativeLibrary.Free(lib); }
    }
}
