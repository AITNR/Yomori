using Yomori.Services;

namespace Yomori;

public sealed partial class MainWindow
{
    private void ScheduleScriptAdaptationChecks()
    {
        if (!ScriptAdaptationUpdates.IsConfigured) return;
        var closed = false;
        var queue = DispatcherQueue;
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromDays(1);
        timer.Tick += (_, _) => _ = CheckAsync();
        timer.Start();
        Closed += (_, _) =>
        {
            closed = true;
            timer.Stop();
        };
        if (!queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = CheckAsync()))
            FailureLog.Write("script-adaptation.enqueue-startup", level: FailureLog.Level.Warning);

        async Task CheckAsync()
        {
            if (closed) return;
            var correlation = Guid.NewGuid().ToString("N")[..12];
            try
            {
                var check = ScriptAdaptationUpdates.CheckAsync(UpdateNetworkSettings.FromConfig(VM.Config), correlation);
                correlation = check.Correlation;
                var result = await check.Result;
                if (!queue.TryEnqueue(() =>
                {
                    if (closed) return;
                    try { VM.AppendLog($"[脚本适配] {result}"); }
                    catch (Exception error) { FailureLog.Write("script-adaptation.report-startup", error, correlation); }
                })) FailureLog.Write("script-adaptation.enqueue-startup-result", correlation: correlation, level: FailureLog.Level.Warning);
            }
            catch (Exception error) { FailureLog.Write("script-adaptation.startup-check", error, correlation); }
        }
    }
}
