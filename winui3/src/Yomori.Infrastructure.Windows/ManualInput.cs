using System.Runtime.InteropServices;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

public static class ManualInput
{
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern uint MapVirtualKeyW(uint code, uint map);
    public static bool Focused(long window, int peer)
    {
        var hwnd = (nint)window;
        return peer > 0 && hwnd != 0 && GetForegroundWindow() == hwnd &&
            NativeMethods.GetWindowThreadProcessId(hwnd, out var pid) != 0 && pid == peer;
    }
    public static bool Current(ManualGesture gesture, int peer)
    {
        if (!Focused(gesture.Window, peer) || unchecked(Environment.TickCount64 - gesture.Issued) is < 0 or > 350) return false;
        return gesture.Kind switch
        {
            "relative" => gesture.Key == 0,
            "claim" or "claim-relative" => gesture.Key == 0 && gesture.X == 0 && gesture.Y == 0,
            "left" or "right" or "hold-left" or "hold-right" or "track" or "release" => gesture.Key == 0 && gesture.X is >= 0 and <= 1 && gesture.Y is >= 0 and <= 1,
            "key" or "hold-key" or "ctrl-key" or "shift-key" => gesture.X == 0 && gesture.Y == 0 &&
                gesture.Key is 8 or 9 or 13 or 32 or (>= 37 and <= 40) or (>= 48 and <= 57) or (>= 65 and <= 90),
            _ => false
        };
    }
    // A dropped connection cannot strand a held gesture in a waiting UI process.
    internal static string Pair(Func<bool, bool> send)
    {
        bool down, up = false;
        try { down = send(true); }
        finally { up = send(false); }
        return down && up ? "queued" : "unknown";
    }
}
