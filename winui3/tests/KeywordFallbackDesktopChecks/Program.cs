using System.Diagnostics;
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
        last = await KeywordFallbackBroker.PreviewAsync(fixture, CancellationToken.None);
        if (last.Code == "preview") return last;
        await Task.Delay(250);
    }
    throw new InvalidOperationException("Windows UIA did not reach fixture: " + last?.Code);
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
                var result = session.Trigger(child.Id);
                var expectedClicks = item.Mode is "idle" or "timeout" ? "1" : null;
                var actualClicks = File.Exists(countFile) ? File.ReadAllText(countFile) : null;
                Verify(result == item.Result && actualClicks == expectedClicks,
                    $"{item.Mode}: result={result}, recorded clicks={actualClicks ?? "0"}");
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
