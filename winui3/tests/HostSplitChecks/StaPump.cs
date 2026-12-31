using System.Runtime.InteropServices;
using Yomori.Services;

internal sealed class StaPump(CancellationToken ct)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public TrayNative.POINT Point;
        public uint Private;
    }

    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref Message msg);
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint handles,
        uint timeout, uint mask, uint flags);

    internal static Task RunAsync(Action<StaPump> exercise, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { exercise(new StaPump(ct)); done.SetResult(); }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    internal void Drain()
    {
        while (PeekMessageW(out var msg, 0, 0, 0, 1))
        {
            ct.ThrowIfCancellationRequested();
            DispatchMessageW(ref msg);
        }
    }

    // Keep pumping the STA while asynchronous pipe I/O runs on the thread pool.
    internal void Wait(Task work)
    {
        while (!work.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            Drain();
            if (MsgWaitForMultipleObjectsEx(0, 0, 10, 0x04ff, 4) == uint.MaxValue)
                throw new InvalidOperationException("Waiting for window messages failed");
        }
        work.GetAwaiter().GetResult();
    }
}
