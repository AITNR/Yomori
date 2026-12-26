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

    internal static async Task RunAsync(WindowGpuCapture capture, SkydiveBackend backend, SkydiveEngine engine,
        string task, Action check, Func<CancellationToken, Task> requireAccount, Action<string> status, CancellationToken ct)
    {
        check();
        using var native = await Task.Run(() => Verified("YomoriSkydive.dll", "SkydiveNativeHash"), ct);
        using var peer = await Task.Run(() => Verified("yomori-skydive.exe", "SkydivePeerHash"), ct);
        using var slot = await Task.Run(capture.OpenVideoSlot, ct);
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
            if (launch(peer.Name, send.ClientSafePipeHandle, read.ClientSafePipeHandle, out var j, out var p) != 0)
                throw new CodexFailure("无法启动隔离的 Skydive 收发器，不会以管理员模式重试。");
            using var job = new SafeFileHandle(j, true);
            using var process = new SafeProcessHandle(p, true);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var kill = deadline.Token.Register(job.Dispose);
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
                        send.Write(data.Span);
                    }, token);
                }
                Task<(char Kind, byte[] Body)> Receive() => Task.Run(() =>
                {
                    var header = new byte[5];
                    read.ReadExactly(header);
                    var kind = (char)header[0];
                    int n = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
                    if (kind == 'O' ? n is < 1 or > 131072 : n != 0) throw new InvalidDataException();
                    var data = new byte[n];
                    read.ReadExactly(data);
                    token.ThrowIfCancellationRequested();
                    return (kind, data);
                }, token);
                status("正在协商视频与有序数据通道，尚未发送画面或任务…");
                deadline.CancelAfter(TimeSpan.FromSeconds(14));
                var offer = await Receive();
                if (offer.Kind != 'O') throw new CodexFailure("实时组件未提供有效的视频协商信息。");
                check();
                deadline.CancelAfter(TimeSpan.FromSeconds(43));
                var answer = await backend.ExchangeAsync(engine, new UTF8Encoding(false, true).GetString(offer.Body), token);
                deadline.CancelAfter(TimeSpan.FromSeconds(25));
                await Send('A', answer);
                if ((await Receive()).Kind != 'R') throw new CodexFailure("实时会话不匹配，已停止。");
                check();
                status("Skydive 实时会话已建立，正在核验首帧…");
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
                    // Local account/read only; do not write the task or a frame after the binding changes.
                    await requireAccount(token);
                    check();
                    if (stamp <= previous || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - stamp is < 0 or >= 1500 ||
                        Environment.TickCount64 - started >= 2000) throw new CodexFailure("视频帧过期或时间倒退，已停止。");
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    var frame = new byte[8 + size];
                    BinaryPrimitives.WriteInt64LittleEndian(frame, stamp);
                    Buffer.BlockCopy(buffer, 0, frame, 8, size);
                    if (count == 0) await Send('T', Encoding.UTF8.GetBytes(task));
                    await Send('V', frame);
                    var response = await Receive();
                    check();
                    if (response.Kind is 'H' or 'C')
                    {
                        status(response.Kind == 'H' ? "收到操作或安全检查请求，已停止共享并交还给你。未执行模型键鼠。" : "实时会话已结束，未执行模型键鼠。");
                        return;
                    }
                    if (response.Kind != 'F') throw new CodexFailure("收发器返回了未知事件，本轮已停止。");
                    previous = stamp;
                    if (++count == 1 || count % 10 == 0) status($"实时观察 · H.264 {width}×{height} · 已写入视频轨 {count} 帧。模型键鼠关闭。");
                    long delay = 100 - (Environment.TickCount64 - started);
                    if (delay > 0) await Task.Delay((int)delay, token);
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
                job.Dispose();
                var exited = await Task.Run(() => WaitForSingleObject(process, 2500) == 0);
                if (encoder != IntPtr.Zero) await Task.Run(() => release(encoder));
                if (!exited) throw new CleanupUnconfirmed();
            }
        }
        finally { NativeLibrary.Free(lib); }
    }
}
