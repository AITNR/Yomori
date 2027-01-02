// Only the isolated test directory has this marker. The cleanup fixture starts an identical copy.
if (!File.Exists("fixture.flag")) return 2;
if (args is ["--workspace-fixture", "two words"])
{
    var image = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
    File.AppendAllText("arguments-" + image + ".txt", "ok" + Environment.NewLine);
    if (image == "HostWorker") await Task.Delay(3000);
    return 0;
}
if (args.Length != 0) return 2;
if (File.Exists("cleanup.fixture"))
{
    var image = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
    if (image == "CleanupLauncher")
    {
        string target = Path.Combine(AppContext.BaseDirectory, "CleanupGame.exe");
        if (!File.ReadAllBytes(Environment.ProcessPath!).AsSpan().SequenceEqual(File.ReadAllBytes(target))) return 2;
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = false });
        if (child == null) return 3;
        File.WriteAllText("cleanup-child.pid", child.Id.ToString());
        for (int i = 0; i < 100 && !File.Exists($"ready-{child.Id}"); ++i) await Task.Delay(50);
        return File.Exists($"ready-{child.Id}") ? 0 : 4;
    }
    if (image == "CleanupGame")
    {
        File.WriteAllText($"ready-{Environment.ProcessId}", "");
        for (int i = 0; i < 600 && !File.Exists("cleanup-finish.flag"); ++i) await Task.Delay(100);
        File.WriteAllText($"natural-{Environment.ProcessId}", "");
        return 0;
    }
}
if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) is "FirstStep" or "SecondStep")
{
    File.AppendAllText("children.txt", Path.GetFileNameWithoutExtension(Environment.ProcessPath) + Environment.NewLine);
    return 0;
}
if (File.Exists("caption.flag") && Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted")
{
    // Visible, nonactivating test window. Keep the creating thread alive until exit.
    if (FixtureWindow.CreateWindowExW(0x08000000, "STATIC", "Workspace 窗口 Sample", 0x90000000,
        0, 0, 150, 50, 0, 0, 0, 0) == 0) return 4;
    File.AppendAllText("starts.txt", Environment.ProcessId + Environment.NewLine);
    for (int i = 0; i < 300; i++)
    {
        if (File.Exists("finish.flag")) return 0;
        Thread.Sleep(100);
    }
    return 3;
}
File.AppendAllText("starts.txt", Environment.ProcessId + Environment.NewLine);
int ticks = File.Exists("ui-lifecycle.flag") ? 1800 : 300;
for (int i = 0; i < ticks; ++i)
{
    if (File.Exists("finish.flag")) return 0;
    await Task.Delay(100);
}
return 3;

internal static class FixtureWindow
{
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    internal static extern nint CreateWindowExW(uint extended, string name, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
}
