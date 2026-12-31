// Only the CI-created directory contains this marker. No network or child processes.
if (!File.Exists("fixture.flag")) return 2;
if (args is ["--workspace-fixture", "two words"])
{
    var image = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
    File.AppendAllText("arguments-" + image + ".txt", "ok" + Environment.NewLine);
    if (image == "HostWorker") await Task.Delay(3000);
    return 0;
}
if (args.Length != 0) return 2;
if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) is "FirstStep" or "SecondStep")
{
    File.AppendAllText("children.txt", Path.GetFileNameWithoutExtension(Environment.ProcessPath) + Environment.NewLine);
    return 0;
}
File.AppendAllText("starts.txt", Environment.ProcessId + Environment.NewLine);
int ticks = File.Exists("ui-lifecycle.flag") ? 1800 : 300;
for (int i = 0; i < ticks; ++i)
{
    if (File.Exists("finish.flag")) return 0;
    await Task.Delay(100);
}
return 3;
