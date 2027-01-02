using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Backend.Windows;

// An unnamed, non-inheritable job for one launch. Closing the job never kills its members.
// Bind the suspended launcher before user code runs, so even a short-lived launcher is covered.
internal sealed class ScriptProcessJob : IDisposable
{
    private const int Suspended = 0x4, NoWindow = 0x08000000, JobProcessIdList = 3;
    private const int Synchronize = 0x100000, QueryLimited = 0x1000, Terminate = 1;
    private readonly SafeFileHandle _job = CreateJobObjectW(0, null);
    public void Dispose() => _job.Dispose();

    internal Process Start(ProcessStartInfo info)
    {
        if (_job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var startup = new Startup { Size = Marshal.SizeOf<Startup>() };
        var command = new StringBuilder($"\"{info.FileName}\" {info.Arguments}");
        if (!CreateProcessW(info.FileName, command, 0, 0, false, Suspended | NoWindow, 0, info.WorkingDirectory, ref startup, out var created))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using var raw = new SafeProcessHandle(created.Process, true);
        using var thread = new SafeWaitHandle(created.Thread, true);
        Process? process = null;
        try
        {
            if (!AssignProcessToJobObject(_job, raw)) throw new Win32Exception(Marshal.GetLastWin32Error());
            process = Process.GetProcessById(created.Id);
            _ = process.Handle;
            if (ResumeThread(thread) != 1) throw new Win32Exception(Marshal.GetLastWin32Error());
            return process;
        }
        catch
        {
            process?.Dispose();
            if (!TerminateProcess(raw, 1) || WaitForSingleObject(raw, 5000) != 0)
                throw new InvalidOperationException("无法核实挂起脚本的退出。");
            throw;
        }
    }

    // Resolve only members of our job. Recheck membership on the exact handle used to terminate,
    // never on an image name or a PID alone. Refuse unbounded trees and unknown exit results.
    internal bool CloseTarget(string approved, CancellationToken stop)
    {
        var ids = new nint[1026];
        long deadline = Environment.TickCount64 + 5000;
        int Remaining() => (int)Math.Max(0, deadline - Environment.TickCount64);
        for (var pass = 0; pass < 4; pass++)
        {
            if (!QueryInformationJobObject(_job, JobProcessIdList, ids, ids.Length * IntPtr.Size, out int used) || used < 8) return false;
            int count = MemoryMarshal.Read<int>(MemoryMarshal.AsBytes(ids.AsSpan())[4..]);
            int start = 8 / IntPtr.Size;
            if (count < 0 || count > 1024 || used < 8 + count * IntPtr.Size) return false;
            bool changed = false;
            foreach (var pid in ids.AsSpan(start, count))
            {
                if (stop.IsCancellationRequested) return false;
                using var child = OpenProcess(Synchronize | QueryLimited | Terminate, false, checked((int)pid));
                if (child.IsInvalid)
                {
                    if (Marshal.GetLastWin32Error() == 87) continue; // already gone
                    return false;
                }
                if (!IsProcessInJob(child, _job, out bool member)) return false;
                if (!member) continue;
                uint state = WaitForSingleObject(child, 0);
                if (state == 0) continue;
                if (state != 258 || Remaining() == 0) return false; // Only WAIT_TIMEOUT proves it is still running.
                var path = new StringBuilder(32768);
                int size = path.Capacity;
                if (!QueryFullProcessImageNameW(child, 0, path, ref size))
                {
                    // A helper can exit between the zero-time wait and image lookup. Never
                    // terminate an unidentified process. Only its own signalled handle is proof.
                    if (WaitForSingleObject(child, Math.Min(250, Remaining())) == 0) continue;
                    return false;
                }
                if (!string.Equals(path.ToString(), approved, StringComparison.OrdinalIgnoreCase)) continue;
                if (stop.IsCancellationRequested || Remaining() == 0) return false;
                if (!TerminateProcess(child, 1) && WaitForSingleObject(child, Math.Min(250, Remaining())) != 0) return false;
                if (WaitForSingleObject(child, Remaining()) != 0) return false;
                changed = true;
            }
            if (!changed) return true;
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Attributes, Flags;
        public short ShowWindow, ReservedSize;
        public nint ReservedData, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Created { public nint Process, Thread; public int Id, ThreadId; }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateProcessW(string image, StringBuilder command, nint process, nint thread, bool inherit,
        int flags, nint environment, string directory, ref Startup startup, out Created created);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, [Out] nint[] buffer, int size, out int used);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, out bool member);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, int exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, int milliseconds);
}
