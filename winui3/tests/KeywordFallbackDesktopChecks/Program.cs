using System.Diagnostics;
using System.Runtime.InteropServices;
using Yomori.Models;
using Yomori.Services;

if (args.Length != 1) throw new ArgumentException("Pass the built, test-only fixture executable.");
var fixture = Path.GetFullPath(args[0]);
if (Path.GetFileName(fixture) != "KeywordFallbackFixture.exe" || !File.Exists(fixture))
    throw new InvalidOperationException("This smoke test accepts only the dedicated fixture.");
if (!Environment.UserInteractive || Process.GetCurrentProcess().SessionId == 0)
{
    Console.WriteLine("KEYWORD_UIA_SMOKE_SKIPPED: runner is not in a Windows interactive session");
    return 0;
}

var scratch = Directory.CreateTempSubdirectory("yomori-keyword-fixture-").FullName;
var countFile = Path.Combine(scratch, "click-count.txt");
Process Start(string mode) => KeywordFallbackBroker.StartStandard(fixture, new[] { mode, countFile }, Path.GetDirectoryName(fixture)!);
async Task<KeywordFallbackResult> Preview(Process fixtureProcess)
{
    KeywordFallbackResult? last = null;
    for (var pass = 0; pass < 12; pass++)
    {
        if (fixtureProcess.HasExited) throw new InvalidOperationException("Fixture exited before preview");
        FocusFixture(fixtureProcess);
        last = await KeywordFallbackBroker.PreviewAsync(fixture, CancellationToken.None);
        if (last.Code == "preview") return last;
        await Task.Delay(250);
    }
    fixtureProcess.Refresh();
    throw new InvalidOperationException($"Windows UIA did not reach fixture: {last?.Code}; "
        + $"fixtureHwnd={fixtureProcess.MainWindowHandle.ToInt64():x}; foreground={FixtureFocus.Foreground.ToInt64():x}; "
        + $"fixtureSession={fixtureProcess.SessionId}; driverSession={Process.GetCurrentProcess().SessionId}");
}
bool FocusFixture(Process p)
{
    p.Refresh();
    var h = p.MainWindowHandle;
    if (h == IntPtr.Zero || FixtureFocus.Pid(h) != p.Id) return false;
    return FixtureFocus.ActivateOwnedFixture(h);
}

async Task<string?> ReadCountAfterClickAsync()
{
    for (var attempt = 0; attempt < 20; attempt++)
    {
        try
        {
            if (File.Exists(countFile))
            {
                var value = File.ReadAllText(countFile);
                if (value.Length > 0) return value;
            }
        }
        catch (IOException) { }
        await Task.Delay(50);
    }
    return null;
}

void Close(Process p)
{
    if (!p.HasExited) p.Kill(entireProcessTree: false);
    p.WaitForExit(4000);
}
void Verify(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine("KEYWORD_UIA_SMOKE_PASS: " + name);
}

try
{
    KeywordFallbackResult idle;
    using (var child = Start("idle"))
    {
        try
        {
            idle = await Preview(child);
            var center = FixtureFocus.ClientCenter(child);
            var picked = await StartupClickBroker.PickAtPhysicalPointAsync(
                "pick-window", center.X, center.Y, CancellationToken.None);
            Verify(picked.Code == "window" && picked.WindowTitle == "Yomori UIA isolated fixture"
                && !File.Exists(countFile), "startup-click window pick is read-only and selects only the fixture");
        }
        finally { Close(child); }
    }

    StartupClickSettings marked;
    using (var child = Start("startup-v1"))
    {
        try
        {
            for (var pass = 0; pass < 30 && !FocusFixture(child); pass++) await Task.Delay(100);
            var center = FixtureFocus.ClientCenter(child);
            var window = await StartupClickBroker.PickAtPhysicalPointAsync("pick-window", center.X, center.Y, CancellationToken.None);
            Verify(window.Code == "window" && window.WindowTitle == "Yomori UIA isolated fixture",
                "window pick excludes the version and build suffix");
            var button = await StartupClickBroker.PickAtPhysicalPointAsync("pick-button", center.X, center.Y, CancellationToken.None);
            Verify(button.Code == "button" && button.ButtonName == "执行任务" && button.ButtonAutomationId == "fixture.start"
                && button.ButtonPath.Count > 1 && button.ButtonFrameworkId.Length > 0 && button.LocationX is null
                && !File.Exists(countFile), "read-only UIA pick resolves the button under its child text");
            var blank = await StartupClickBroker.PickAtPhysicalPointAsync("pick-button", center.X, center.Y + 60, CancellationToken.None);
            Verify(blank.Code == "button-unavailable" && blank.LocationX is null && !File.Exists(countFile),
                "UIA cannot mark a blank area as a click position");
            marked = StartupClickProtocolMapper.ToSettings(button);
            marked.Enabled = true;
        }
        finally { Close(child); }
    }
    using (var child = Start("startup-v2"))
    {
        try
        {
            for (var pass = 0; pass < 30 && !FocusFixture(child); pass++) await Task.Delay(100);
            var result = await StartupClickBroker.ExecuteLocalAsync(marked, child.Id, CancellationToken.None);
            Verify(result.Code == "sent" && await ReadCountAfterClickAsync() == "1",
                $"the marked UIA path still resolves after the window version changes: {result.Code}");
        }
        finally { Close(child); File.Delete(countFile); }
    }

    KeywordFallbackResult running;
    using (var child = Start("running"))
    {
        try { running = await Preview(child); }
        finally { Close(child); }
    }

    var rule = new KeywordFallbackRule
    {
        Key = Guid.NewGuid().ToString("N"), Version = 1, ImagePath = fixture, ImageSha256 = idle.ImageSha256,
        WindowClass = idle.WindowClass, WindowName = idle.WindowName,
        Button = idle.Buttons.Single(b => b.Name == "执行任务"),
        Idle = idle.Markers.Single(m => m.Name == "已就绪"),
        Running = running.Markers.Single(m => m.Name == "任务运行中"),
    };
    Verify(rule.IsComplete() && idle.LimitedTarget && running.LimitedTarget && !File.Exists(countFile),
        "two real read-only UIA previews, no invocation");

    foreach (var mode in new[] { "idle", "timeout" })
    {
        if (File.Exists(countFile)) File.Delete(countFile);
        using var child = Start(mode);
        try
        {
            for (var pass = 0; pass < 30 && !FocusFixture(child); pass++) await Task.Delay(100);
            var settings = new StartupClickSettings
            {
                Enabled = true,
                WindowKeywords = "Yomori UIA isolated fixture",
                ButtonName = "执行任务",
            };
            var result = await StartupClickBroker.ExecuteLocalAsync(settings, child.Id, CancellationToken.None);
            var actualClicks = await ReadCountAfterClickAsync();
            Verify(result.Code == "sent" && actualClicks == "1",
                $"startup-click {mode}: title+button name sends exactly once; code={result.Code}, count={actualClicks ?? "0"}");

            if (mode == "timeout")
            {
                var state = await Preview(child);
                Verify(state.Code == "preview" && state.Markers.Any(marker => marker.Name == "已就绪")
                    && state.Markers.All(marker => marker.Name != "任务运行中"),
                    "startup-click timeout fixture has no run-page acknowledgement but still returns sent");
            }
        }
        finally { Close(child); }
    }

    foreach (var item in new (string Mode, string Result)[] { ("duplicate", "idle-not-confirmed"), ("disabled", "idle-not-confirmed"), ("running", "already-running"), ("idle", "confirmed"), ("timeout", "invoked-unconfirmed") })
    {
        File.Delete(countFile);
        using (var session = KeywordFallbackBroker.Begin(rule, fixture, CancellationToken.None))
        using (var child = Start(item.Mode))
        {
            try
            {
                for (var pass = 0; pass < 30 && !FocusFixture(child); pass++) await Task.Delay(100);
                var result = session.Trigger(child.Id);
                var expectedClicks = item.Mode is "idle" or "timeout" ? "1" : null;
                var actualClicks = File.Exists(countFile) ? File.ReadAllText(countFile) : null;
                Verify(result == item.Result && actualClicks == expectedClicks,
                    $"{item.Mode}: result={result}, recorded clicks={actualClicks ?? "0"}, diagnostic={session.LastDiagnostic}");
            }
            finally { Close(child); }
        }
        if (item.Mode == "timeout")
        {
            Verify(KeywordFallbackBroker.HasUnconfirmed(fixture), "uncertain attempt is durable and prevents retry");
            KeywordFallbackBroker.ResetUnconfirmed(fixture);
        }
    }
    return 0;
}
finally
{
    if (File.Exists(countFile)) File.Delete(countFile);
    Directory.Delete(scratch);
}

internal static class FixtureFocus
{
    // Test harness only: place its own inert window in front. Production never grabs focus.
    internal static IntPtr Foreground => GetForegroundWindow();
    internal static int Pid(IntPtr h) { GetWindowThreadProcessId(h, out var pid); return pid; }
    internal static (int X, int Y) ClientCenter(Process process)
    {
        process.Refresh();
        var window = process.MainWindowHandle;
        if (window == IntPtr.Zero || Pid(window) != process.Id || !GetClientRect(window, out var rect))
            throw new InvalidOperationException("Fixture client area is unavailable.");
        var point = new POINT { X = (rect.Right - rect.Left) / 2, Y = (rect.Bottom - rect.Top) / 2 };
        if (!ClientToScreen(window, ref point)) throw new InvalidOperationException("Fixture point could not be mapped to screen.");
        return (point.X, point.Y);
    }
    internal static bool ActivateOwnedFixture(IntPtr h)
    {
        if (Foreground == h) return true;
        if (SetForegroundWindow(h)) return Foreground == h;
        var foregroundThread = GetWindowThreadProcessId(Foreground, out _);
        var currentThread = GetCurrentThreadId();
        _ = GetQueueStatus(0x04FF);
        var attached = foregroundThread != 0 && foregroundThread != currentThread &&
            AttachThreadInput(currentThread, foregroundThread, true);
        try { return SetForegroundWindow(h) && Foreground == h; }
        finally { if (attached) AttachThreadInput(currentThread, foregroundThread, false); }
    }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out RECT rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref POINT point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] private static extern uint GetQueueStatus(uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [StructLayout(LayoutKind.Sequential)] private struct POINT { internal int X; internal int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { internal int Left; internal int Top; internal int Right; internal int Bottom; }
}
