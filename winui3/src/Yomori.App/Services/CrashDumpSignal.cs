using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Services;

/// <summary>One-shot handoff to an opted-in helper; no allocation or locks in the fatal callback.</summary>
internal sealed class CrashDumpSignal : IDisposable
{
    // Fixed process-lifetime storage. Disable/re-enable must not free it while a fatal callback is using it.
    private static IntPtr _packet;
    private static CrashDumpSignal? _armed;
    private static int _sent;
    internal static void Arm(CrashDumpSignal? signal) => Volatile.Write(ref _armed, signal);
    internal static IntPtr Packet => _packet;

    internal string Token { get; } = Guid.NewGuid().ToString("N");
    private readonly EventWaitHandle _request;
    private readonly EventWaitHandle _done;
    internal EventWaitHandle Stop { get; }

    internal CrashDumpSignal()
    {
        if (_packet == IntPtr.Zero) _packet = Marshal.AllocHGlobal(16);
        _request = new(false, EventResetMode.ManualReset, Name(Token, "request"));
        _done = new(false, EventResetMode.ManualReset, Name(Token, "done"));
        Stop = new(false, EventResetMode.ManualReset, Name(Token, "stop"));
    }

    private static string Name(string token, string part) => $@"Local\Yomori.Dump.{token}.{part}";

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetEvent(SafeWaitHandle handle);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    internal static void NotifyManaged()
    {
        if (Volatile.Read(ref _armed) is null) return;
        try { Notify(Marshal.GetExceptionPointers()); }
        catch { Notify(IntPtr.Zero); }
    }

    internal static void Notify(IntPtr exceptionPointers)
    {
        var signal = Volatile.Read(ref _armed);
        if (signal is null || Interlocked.Exchange(ref _sent, 1) != 0) return;
        try
        {
            Marshal.WriteInt64(_packet, 0, exceptionPointers.ToInt64());
            Marshal.WriteInt32(_packet, 8, unchecked((int)GetCurrentThreadId()));
            // The exception pointers are valid only while the faulting thread waits here.
            Thread.MemoryBarrier();
            if (SetEvent(signal._request.SafeWaitHandle)) WaitForSingleObject(signal._done.SafeWaitHandle, 6000);
        }
        catch { /* Preserve normal termination, including a concurrent opt-out. */ }
    }

    public void Dispose()
    {
        Stop.Dispose();
        _done.Dispose();
        _request.Dispose();
    }
}
