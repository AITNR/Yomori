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
        queue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = CheckAsync());

        async Task CheckAsync()
        {
            if (closed) return;
            var result = await ScriptAdaptationUpdates.CheckAsync(UpdateNetworkSettings.FromConfig(VM.Config));
            queue.TryEnqueue(() =>
            {
                if (!closed) VM.AppendLog($"[脚本适配] {result}");
            });
        }
    }
}
