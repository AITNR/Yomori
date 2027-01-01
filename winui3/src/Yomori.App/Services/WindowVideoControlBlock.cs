using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Yomori.Services;

internal sealed unsafe class WindowVideoControlBlock : IDisposable
{
    private readonly SafeFileHandle _mapping;
    private readonly EventWaitHandle _wake = new(false, EventResetMode.AutoReset);
    private IntPtr _view;
    private long _consumed;
    private readonly long _generation;
    private ref long Word(int index) => ref ((long*)_view)[index];
    private long Read(int index) => Volatile.Read(ref Word(index));
    private void Write(int index, long value) => Volatile.Write(ref Word(index), value);
    internal long Consumed => _consumed;
    internal long Published => Read(VideoLayout.Published);
    internal long Busy => Read(VideoLayout.Busy);

    internal WindowVideoControlBlock(string name, string sid, ReadOnlyFrameBuffer.Source source, int fps)
    {
        var tag = name[@"Global\YomoriFrame_".Length..];
        _generation = long.Parse(tag[..15], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (!DirectGpuControlBlock.TryCreateSecurityDescriptorForSid(sid, out var sd, out var error))
            throw new Win32Exception(error, "无法建立窗口视频 ACL");
        try
        {
            var sa = new SharedTextureHandle.Win32SecurityAttributes {
                nLength = (uint)Marshal.SizeOf<SharedTextureHandle.Win32SecurityAttributes>(), lpSecurityDescriptor = sd };
            _mapping = CreateFileMappingW(new IntPtr(-1), ref sa, 4, 0, VideoLayout.Bytes, @"Global\YomoriVideo_" + tag);
            error = Marshal.GetLastPInvokeError();
            if (_mapping.IsInvalid || error == 183) throw new Win32Exception(error, "无法独占创建窗口视频控制块");
            _view = MapViewOfFile(_mapping, 6, 0, 0, VideoLayout.Bytes);
            if (_view == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError(), "无法映射窗口视频控制块");
            var signal = CreateEventW(ref sa, false, false, @"Global\YomoriWake_" + tag);
            error = Marshal.GetLastPInvokeError();
            if (signal.IsInvalid || error == 183)
            {
                signal.Dispose();
                throw new Win32Exception(error, "无法独占创建窗口视频事件");
            }
            var original = _wake.SafeWaitHandle;
            _wake.SafeWaitHandle = signal;
            original.Dispose();
            Write(1, VideoLayout.Version); Write(2, VideoLayout.Bytes); Write(3, _generation);
            Write(4, source.Width); Write(5, source.Height); Write(6, source.AdapterLuid);
            Write(VideoLayout.Fps, fps); Write(VideoLayout.HostBeat, Environment.TickCount64);
            Write(0, VideoLayout.Magic);
        }
        catch (Exception ex)
        {
            FailureLog.Write("window-video.create", ex, source.Channel);
            Dispose();
            throw;
        }
        finally { DirectGpuControlBlock.FreeSecurityDescriptor(sd, source.Channel); }
    }

    internal void Check(int fps)
    {
        var now = Environment.TickCount64;
        Write(VideoLayout.HostBeat, now);
        Write(VideoLayout.Fps, fps);
        if (Read(0) != VideoLayout.Magic || Read(1) != VideoLayout.Version || Read(2) != VideoLayout.Bytes ||
            Read(3) != _generation || Read(VideoLayout.End) != 0 || Read(VideoLayout.Stop) != 0 ||
            now - Read(VideoLayout.AgentBeat) > 6000)
            throw new InvalidOperationException("窗口视频源已停止、失效或心跳超时");
    }

    internal void Stop() => Write(VideoLayout.Stop, 1);
    internal WaitHandle Signal => _wake;

    // A single controller task owns both consumption and disposal. Never recycle a
    // slot until the keyed mutex has been returned, even for skipped old frames.
    internal (int Index, long Ticks, long Utc)? TakeLatest(Action<int> discard)
    {
        long published = Published;
        long Sequence(int i)
        {
            int slot = VideoLayout.Slot(i);
            if (Read(slot) != VideoLayout.Ready) return 0;
            var value = Read(slot + 1);
            return value <= published ? value : 0;
        }
        long a = Sequence(0), b = Sequence(1);
        int index = VideoLayout.Latest(a, b, _consumed);
        if (index < 0) return null;
        int other = 1 - index;
        if ((other == 0 ? a : b) > 0)
        {
            Claim(other);
            discard(other);
            Release(other);
        }
        Claim(index);
        int at = VideoLayout.Slot(index);
        _consumed = Read(at + 1);
        return (index, Read(at + 2), Read(at + 3));
    }

    private void Claim(int i)
    {
        if (Interlocked.CompareExchange(ref Word(VideoLayout.Slot(i)), VideoLayout.Reading, VideoLayout.Ready) != VideoLayout.Ready)
            throw new InvalidOperationException("窗口视频槽所有权已变化");
    }
    internal void Release(int index) => Write(VideoLayout.Slot(index), VideoLayout.Free);
    public void Dispose()
    {
        _wake.Dispose();
        var view = Interlocked.Exchange(ref _view, IntPtr.Zero);
        if (view != IntPtr.Zero && !UnmapViewOfFile(view))
            FailureLog.Write("window-video.unmap", code: Marshal.GetLastPInvokeError());
        _mapping?.Dispose();
    }

    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateEventW(ref SharedTextureHandle.Win32SecurityAttributes security, bool manual, bool initial, string name);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileMappingW(IntPtr file, ref SharedTextureHandle.Win32SecurityAttributes security,
        uint protect, uint high, uint low, string name);
    [DllImport("kernel32", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(SafeFileHandle handle, uint access, uint high, uint low, nuint bytes);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr address);
}
