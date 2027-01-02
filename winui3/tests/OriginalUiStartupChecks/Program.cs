using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using Yomori;
using Yomori.Services;

if (args is ["child", var scopeText, ..])
{
    using var second = new SingleInstance(Guid.ParseExact(scopeText, "N"));
    if (second.TryClaim() || !StartupRouting.TryParseDesktop(args[2..], out var activation)) return 2;
    return await second.SignalExistingAsync(activation) ? 0 : 3;
}

int checks = 0;
void Check(bool condition, string scenario)
{
    if (!condition) throw new InvalidOperationException(scenario);
    checks++;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
var scope = Guid.NewGuid();
var workspace = Guid.NewGuid();
var batch = Guid.NewGuid();
var intents = new ConcurrentQueue<DesktopActivation>();
var failures = new ConcurrentQueue<Exception>();
using var self = Process.GetCurrentProcess();
using var user = WindowsIdentity.GetCurrent();
var name = $"Yomori.Frontend.{user.User!.Value}.{self.SessionId}.Test.{scope:N}";

async Task<int> Launch(params string[] options)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
    start.ArgumentList.Add("child");
    start.ArgumentList.Add(scope.ToString("N"));
    foreach (var option in options) start.ArgumentList.Add(option);
    using var child = Process.Start(start) ?? throw new InvalidOperationException("child process unavailable");
    await child.WaitForExitAsync(timeout.Token);
    return child.ExitCode;
}

using (var primary = new SingleInstance(scope))
{
    Check(primary.TryClaim(), "the first UI owns its identity");
    using var contender = new SingleInstance(scope);
    Check(!contender.TryClaim(), "no second UI even on the same thread");
    // A double click can get here before WinUI has finished loading.
    var early = contender.SignalExistingAsync(new DesktopActivation(workspace), timeout.Token);
    primary.StartListener(intent => { intents.Enqueue(intent); return true; }, failures.Enqueue);
    Check(await early && intents.TryDequeue(out var first) && first == new DesktopActivation(workspace), "early tray wake-up");
    Check(await Launch("--legacy-ui") == 0 && intents.TryDequeue(out var old) && old.Legacy, "retired shortcut");
    Check(await Launch("--show-run", batch.ToString("N")) == 2 && intents.IsEmpty, "unscoped batch rejected");
    var processes = Enumerable.Range(0, 5).Select(_ => Launch()).Append(Launch("--host-workspace",
        workspace.ToString("N"), "--show-run", batch.ToString("N"))).ToArray();
    Check((await Task.WhenAll(processes)).All(code => code == 0), "parallel callers received acknowledgement");
    Check(intents.Count == 6 && intents.Count(i => i == default) == 5 &&
        intents.Contains(new DesktopActivation(workspace, batch)), "one delivery per accepted wake-up");
    Check(failures.IsEmpty, "healthy clients handled without errors");
    using (var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
    {
        await peer.ConnectAsync(timeout.Token);
        var malformed = new DesktopActivation(workspace, batch).Encode();
        malformed[1] = 0;
        await peer.WriteAsync(malformed, timeout.Token);
        var reply = new byte[1];
        await peer.ReadExactlyAsync(reply, timeout.Token);
        Check(reply[0] == 0 && intents.Count == 6, "inconsistent binary frame rejected before dispatch");
    }
    using (var peer = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
    {
        await peer.ConnectAsync(timeout.Token);
        await peer.WriteAsync(new byte[] { 1 }, timeout.Token);
    }
    Check(await Launch() == 0 && intents.Count == 7 && failures.Count == 1, "partial frame does not break the listener");
}
using (var successor = new SingleInstance(scope))
{
    Check(successor.TryClaim(), "frontend releases its own identity when it exits");
    successor.StartListener(_ => false, failures.Enqueue);
    Check(await Launch() == 3, "a rejected UI enqueue is not reported as success");
}
using (var conflict = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\" + name))
using (var blocked = new SingleInstance(scope))
{
    var rejected = false;
    try { blocked.TryClaim(); }
    catch (WaitHandleCannotBeOpenedException) { rejected = true; }
    Check(rejected, "wrong kernel object type fails closed");
}
await Yomori.ViewModels.StartupLifecycle.CheckUnboundAsync(Check);
Console.WriteLine($"OriginalUiStartupChecks PASS ({checks} checks)");
return 0;
