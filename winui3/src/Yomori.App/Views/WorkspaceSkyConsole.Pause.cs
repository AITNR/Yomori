using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceSkyConsole
{
    // The viewer still owns the emergency stop. Show no input widgets while
    // paused. This button belongs only to the retired segment's local wait.
    internal async Task<bool> WaitForResumeAsync(SkyRunControl control, Func<bool> current,
        Func<long> frames, CancellationToken token)
    {
        if (_disposed || _root.Child != null || !control.Paused || !current() || token.IsCancellationRequested) return false;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        var resume = new Button { Content = "继续", IsEnabled = false };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        bool Bound() => !_disposed && _root.Child == resume && !wait.IsCancellationRequested && current();
        var gate = new WorkspaceSkyResume(control, Bound, frames);
        bool requested = false;
        void Refresh(object? sender, object args)
        {
            if (_root.Child != resume) return;
            if (!Bound()) { wait.Cancel(); return; }
            resume.IsEnabled = gate.CanResume(Environment.TickCount64);
            resume.Content = resume.IsEnabled ? "继续并重新核对" : "等待直传新画面";
        }
        void Continue(object sender, RoutedEventArgs args)
        {
            if (_root.Child != resume) return;
            if (!Bound()) { wait.Cancel(); return; }
            if (!gate.Resume(Environment.TickCount64)) return;
            requested = true;
            resume.IsEnabled = false;
        }

        resume.Click += Continue;
        timer.Tick += Refresh;
        _detach = () =>
        {
            timer.Stop();
            timer.Tick -= Refresh;
            resume.Click -= Continue;
            wait.Cancel();
        };
        _root.Child = resume;
        try
        {
            var pending = control.WaitForResumeAsync(wait.Token);
            Refresh(null, EventArgs.Empty);
            timer.Start();
            await pending;
            return requested && Bound();
        }
        finally { if (_root.Child == resume) Unbind(); }
    }
}
