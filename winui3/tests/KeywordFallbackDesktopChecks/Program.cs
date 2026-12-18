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
        try { idle = await Preview(child); }
        finally { Close(child); }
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
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] private static extern uint GetQueueStatus(uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
