using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Yomori.Transport;

namespace Yomori.WebBridge;

internal static class WebLauncher
{
    private const int TokenElevationType = 18, TokenLinkedToken = 19, ElevationTypeFull = 2;
    private const uint CreateNoWindow = 0x08000000;

    // The elevated Bridge may use only its own UAC-linked, non-elevated token.
    // No shell, other user's desktop, UAC prompt or inherited-admin retry.
    internal static Process Start(ProcessStartInfo start)
    {
        if (start.UseShellExecute || !Path.IsPathFullyQualified(start.FileName) ||
            File.GetAttributes(start.FileName).HasFlag(FileAttributes.ReparsePoint) ||
            File.GetAttributes(start.WorkingDirectory).HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("web-start-image");

        using var self = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (!GetElevationType(self.AccessToken, TokenElevationType, out var elevation, sizeof(int), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (elevation != ElevationTypeFull)
        {
            // With UAC disabled an administrator can have Default elevation type.
            // Check the actual primary token before allowing a normal CreateProcess.
            LocalPipe.RequireOrdinaryWebProcess();
            return Process.Start(start) ?? throw new InvalidOperationException("web-start");
        }

        if (!GetLinkedToken(self.AccessToken, TokenLinkedToken, out var raw, IntPtr.Size, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using var linked = new SafeAccessTokenHandle(raw);
        LocalPipe.RequireOrdinaryWebToken(linked);

        var command = new StringBuilder(Quote(start.FileName));
        foreach (string arg in start.ArgumentList) command.Append(' ').Append(Quote(arg));
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcessWithTokenW(linked, 0, start.FileName, command, CreateNoWindow, IntPtr.Zero,
            start.WorkingDirectory, ref startup, out var child))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using var processHandle = new SafeProcessHandle(child.Process, ownsHandle: true);
        using var threadHandle = new SafeWaitHandle(child.Thread, ownsHandle: true);
        var web = Process.GetProcessById(child.ProcessId);
        try
        {
            // Retain the process object before closing the CreateProcess handle.
            _ = web.SafeHandle;
            return web;
        }
        catch { web.Dispose(); throw; }
    }

    // Arguments are Windows paths, option names, addresses and identifiers.
    // Literal quotes and embedded terminators are invalid in this contract.
    private static string Quote(string value)
    {
        if (value.Contains('"') || value.Contains('\0')) throw new InvalidOperationException("web-start-argument");
        return '"' + value + new string('\\', value.Length - value.TrimEnd('\\').Length) + '"';
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr ReservedData, StdIn, StdOut, StdErr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetElevationType(SafeAccessTokenHandle token, int kind, out int value, int size, out int needed);

    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetLinkedToken(SafeAccessTokenHandle token, int kind, out IntPtr value, int size, out int needed);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, uint logonFlags, string image,
        StringBuilder command, uint flags, IntPtr environment, string directory, ref StartupInfo startup, out ProcessInfo child);
}
