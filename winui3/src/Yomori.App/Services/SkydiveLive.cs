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
    internal sealed class CleanupUnconfirmed : Exception { }
    private delegate int Launch([MarshalAs(UnmanagedType.LPWStr)] string exe, SafePipeHandle input, SafePipeHandle output,
        out IntPtr job, out IntPtr process);
    private delegate int Encode(ref IntPtr state, IntPtr texture, long timestamp, [Out] byte[] data, int capacity,
        out int size, out int width, out int height);
    private delegate void Release(IntPtr state);
    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint timeout);

    private static FileStream Verified(string name, string key)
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

    // The probe-only binding is required for every video session. A connection check never
    // acquires a capture slot, sends a prompt or grants control.
    internal sealed record Drive(WindowGpuCapture Capture, FreeRdpChannelInput Input, string TaskText,
        Func<CancellationToken, Task<(CodexFrame Frame, string Proof)>> Observe,
        Func<SkyStep, CodexFrame, CancellationToken, Task> Execute);

    internal static async Task RunAsync(Drive? drive, SkydiveBackend backend, SkydiveEngine engine,
        Action check, Func<CancellationToken, Task> requireAccount, Action<string> status, CancellationToken ct)
    {
        check();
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
            var encode = Export<Encode>("sky_encode");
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
            Task? pump = null;
            try
            {
                send.DisposeLocalCopyOfClientHandle();
                read.DisposeLocalCopyOfClientHandle();
                var token = deadline.Token;
                // Anonymous pipes are synchronous. Closing the job breaks a blocked read/write on revocation.
                async Task Send(char kind, ReadOnlyMemory<byte> data)
                {
                    check();
                    await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        var header = new byte[5];
                        header[0] = checked((byte)kind);
                        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), data.Length);
                        send.Write(header);
                        token.ThrowIfCancellationRequested();
                        if (drive == null || kind == 'A') send.Write(data.Span);
                        else
                        {
                            // The small trailing commit byte is the point a complete pipe packet
                            // becomes readable. Do not hold the agent gate during a large write.
                            send.Write(data.Span[..^1]);
                            var target = drive.Capture.Window.Target;
                            target.Server.CommitObservation(target.Generation, target.Epoch, () =>
                            {
                                token.ThrowIfCancellationRequested();
                                send.WriteByte(data.Span[^1]);
                                return ValueTask.CompletedTask;
                            }).GetAwaiter().GetResult();
                        }
                    }, token);
                }
                Task<(char Kind, byte[] Body)> Receive() => Task.Run(() =>
                {
                    var header = new byte[5];
                    read.ReadExactly(header);
                    var kind = (char)header[0];
                    int n = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
                    if (kind switch { 'O' => n is < 1 or > 131072, 'D' => n is < 1 or > 65536,
                        'R' or 'B' or 'F' => n != 0, _ => true }) throw new InvalidDataException();
                    var data = new byte[n];
                    read.ReadExactly(data);
                    token.ThrowIfCancellationRequested();
                    return (kind, data);
                }, token);
                status("正在生成 WebRTC 请求，音频收发已停用…");
                deadline.CancelAfter(TimeSpan.FromSeconds(14));
                var offer = await Receive();
                if (offer.Kind != 'O') throw new CodexFailure("实时组件未提供有效的视频协商信息。");
                check();
                deadline.CancelAfter(TimeSpan.FromSeconds(34));
                if (drive != null) await drive.Observe(token);
                await requireAccount(token);
                check();
                string? task = drive == null ? null : drive.TaskText + "\n仅操作当前隔离测试窗。每一步先读取画面上方的六位画面码，" +
                    "用 label 命令的 text 只报告这六位数字；再发一个动作：press right、中央单击或中央下滚一格（dy=-1）。" +
                    "每步等新画面和新码。禁止其他输入。达成用户要求或不确定时用 task.finish 停止。";
                status(drive == null ? "测试实时连接，不发送任务或画面…" : "正在提交本轮文字任务并协商实时视频…");
                var answer = await backend.ExchangeAsync(engine, new UTF8Encoding(false, true).GetString(offer.Body), task, token, check);
                status("实时信令应答已核验，正在等待数据通道…");
                deadline.CancelAfter(TimeSpan.FromSeconds(25));
                await requireAccount(token);
                await Send('A', answer);
                if ((await Receive()).Kind != 'R') throw new CodexFailure("实时会话不匹配，已停止。", CodexIssue.Signaling);
                check();
                await requireAccount(token);
                check();
                if (drive == null || slot == null)
                {
                    status("实时信令与 WebRTC 数据通道已接通。未发送指令、画面或键鼠。");
                    return;
                }
                var capture = drive.Capture;
                status("Skydive 已连接，正在核验首帧…");
                var commands = new SkydiveCommands();
                var receipts = Channel.CreateBounded<char>(1);
                var ready = Channel.CreateBounded<SkydiveCommands.Ready>(20);
                CodexFailure? interrupted = null;
                // Read cancellation even while the UI is checking focus or waiting for local evidence.
                pump = Task.Run(async () =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested)
                        {
                            var message = await Receive().ConfigureAwait(false);
                            if (message.Kind == 'D')
                            {
                                foreach (var cmd in commands.Ingest(message.Body))
                                    if (!ready.Writer.TryWrite(cmd)) throw SkydiveCommands.Invalid();
                            }
                            else if (message.Kind is not ('F' or 'B') || !receipts.Writer.TryWrite(message.Kind))
                                throw SkydiveCommands.Invalid();
                        }
                    }
                    catch (Exception error)
                    {
                        if (!token.IsCancellationRequested)
                        {
                            FailureLog.Write("sky.receive-stop", code: (int)CodexIssue.Protocol, level: FailureLog.Level.Warning);
                            interrupted = error as CodexFailure ?? new CodexFailure("实时数据通道中断或消息不兼容。", CodexIssue.Protocol);
                            deadline.Cancel();
                        }
                    }
                });
                async Task Commit(char kind, byte[] payload, char expected)
                {
                    await requireAccount(token);
                    check();
                    token.ThrowIfCancellationRequested();
                    await Send(kind, payload);
                    if (await receipts.Reader.ReadAsync(token) != expected) throw SkydiveCommands.Invalid();
                    check();
                }
                try
                {
                    var buffer = new byte[2 * 1024 * 1024 - 8];
                    long previous = 0;
                    int count = 0;
                    while (true)
                    {
                        check();
                        deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        long started = Environment.TickCount64;
                        int size = 0, width = 0, height = 0;
                        void EncodeTexture(IntPtr texture, long stamp)
                        {
                            if (encode(ref encoder, texture, stamp, buffer, buffer.Length, out size, out width, out height) != 0 ||
                                size < 5 || size > buffer.Length || width is < 64 or > 1280 || height is < 64 or > 1280)
                                throw new CodexFailure("未取得有效画面或同显卡 H.264 硬件编码不可用。已停止，不回退到截图。");
                        }
                        long stamp = await Task.Run(() => capture.ReadVideoAsync(slot, EncodeTexture, token), token);
                        // Validate the paired probe snapshot before committing each live frame.
                        await drive.Input.VerifyLiveTargetAsync(token);
                        check();
                        if (stamp <= previous || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp is < 0 or >= 1500 ||
                            Environment.TickCount64 - started >= 2000) throw new CodexFailure("视频帧过期或时间倒退，已停止。");
                        deadline.CancelAfter(TimeSpan.FromSeconds(2));
                        var frame = new byte[8 + size];
                        BinaryPrimitives.WriteInt64LittleEndian(frame, stamp);
                        Buffer.BlockCopy(buffer, 0, frame, 8, size);

                        await Commit('V', frame, 'F');
                        previous = stamp;
                        if (++count == 1 || count % 10 == 0)
                            status($"实时视频 {width}×{height} · 写入 {count} 帧 · 已核实 {drive.Input.Confirmed} 步");
                        while (ready.Reader.TryRead(out var command))
                        {
                            deadline.CancelAfter(TimeSpan.FromSeconds(7));
                            check();
                            token.ThrowIfCancellationRequested();
                            command.Fresh();
                            bool finish = command.Kind is "task.finish" or "stop" or "hangup" or "done";
                            if (!finish)
                            {
                                var (observation, proof) = await drive.Observe(token);
                                SkyStep? step;
                                try { step = commands.Authorize(command, proof, width, height); }
                                catch (CodexFailure)
                                {
                                    FailureLog.Write("sky.command-denied", code: (int)CodexIssue.Protocol, level: FailureLog.Level.Warning);
                                    await Commit('K', SkydiveCommands.Receipt(command, false), 'B');
                                    throw;
                                }
                                if (step.HasValue)
                                {
                                    await requireAccount(token);
                                    check();
                                    command.Fresh();
                                    int before = drive.Input.Confirmed;
                                    if (before >= 5) throw SkydiveCommands.Invalid();
                                    await drive.Execute(step.Value, observation, token);
                                    var after = await drive.Observe(token);
                                    if (drive.Input.Confirmed != before + 1 || after.Proof == proof ||
                                        after.Frame.CapturedAt <= observation.CapturedAt) throw SkyReceipt.Invalid();
                                }
                            }
                            await Commit('K', SkydiveCommands.Receipt(command, true), 'B');
                            if (finish || drive.Input.Confirmed == 5)
                            {
                                status(drive.Input.Confirmed == 5 ? "测试窗已核实 5 步、9 个事件，按住 0。" :
                                    $"服务已结束本轮。测试窗实际核实 {drive.Input.Confirmed} 步。");
                                return;
                            }
                        }
                        long delay = 100 - (Environment.TickCount64 - started);
                        if (delay > 0) await Task.Delay((int)delay, token);
                    }
                }
                catch (OperationCanceledException) when (interrupted != null && !ct.IsCancellationRequested)
                {
                    FailureLog.Write("sky.command-interrupted", code: (int)CodexIssue.Interrupted, level: FailureLog.Level.Warning);
                    throw interrupted;
                }
            }
            catch (IOException ex)
            {
                FailureLog.Write("sky.transport-pipe", code: ex.HResult);
                ct.ThrowIfCancellationRequested();
                throw new CodexFailure("Skydive 收发中断或协议不兼容，本轮已停止。请重新预览。");
            }
            finally
            {
                deadline.Cancel();
                job.Dispose();
                var exited = await Task.Run(() => WaitForSingleObject(process, 2500) == 0);
                if (encoder != IntPtr.Zero) await Task.Run(() => release(encoder));
                if (!exited) throw new CleanupUnconfirmed();
                if (pump != null) await pump;
            }
        }
        finally { NativeLibrary.Free(lib); }
    }
}
