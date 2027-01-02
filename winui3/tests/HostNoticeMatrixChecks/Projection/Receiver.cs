using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Models;

// The production HistoryReader and HistoryRefreshNotices run against a synchronous
// in-process transport. No UI dispatcher, window, launcher or shell is installed.
namespace Yomori.ViewModels
{
    public sealed class Receiver(Guid epoch, Func<Command, Reply> send) : IDisposable
    {
        private readonly HostPageModels _page = new(epoch, send);
        public Notice[] Refresh() => _page.Refresh();
        public void MarkRead(string id) => ((INotificationDetails)_page).MarkRead(
            _page.Notifications.Items.Single(n => n.Id == id));
        public void Dispose() => _page.Disconnect();
    }

    internal sealed partial class HostPageModels : INotificationDetails
    {
        private readonly CancellationTokenSource _historyLifetime = new();
        private readonly Guid _historyEpoch;
        private readonly Session _session;
        private bool _detached, _reported;
        private int _added;

        internal HostPageModels(Guid epoch, Func<Command, Reply> send)
        {
            _historyEpoch = epoch;
            _session = new(send);
            Notifications.Added += (_, _) => _added++;
        }

        private sealed class Session(Func<Command, Reply> send)
        {
            internal Task<Reply> SendForEpochAsync(Command command, Guid epoch)
            {
                if (command.Method is not ("notices" or "read-notice")) throw new InvalidOperationException();
                var reply = send(command);
                if (reply.Position.Epoch != epoch) throw new InvalidOperationException();
                return Task.FromResult(reply);
            }
        }

        private HistoryReader HistoryBackend() => new(_historyEpoch,
            (command, _) => _session.SendForEpochAsync(command, _historyEpoch));
        private bool HistoryCurrent(Guid epoch) => !_detached && epoch == _historyEpoch;
        private void Report(string _) => _reported = true;
        private void Notify(string _) { }
        private Task LocateRunAsync(Guid _) => throw new NotSupportedException();

        internal Notice[] Refresh()
        {
            HistoryRefreshNotices();
            Notifications.Flush();
            if (_detached || _reported || !_historyNoticesCurrent || _historyNoticesReading || _historyWrites.Count != 0 ||
                _added != 0 || Notifications.FilePath.Length != 0 || Notifications.PersistenceWriteCount != 0 ||
                Notifications.Items.Any(n => n.ActionKind != "workspace-run"))
                throw new InvalidOperationException("UI refresh, replay or persistence");
            return Notifications.Items.Select(n => new Notice(n.Id, n.Title, n.Body, n.IsRead,
                n.ActionTarget, n.CreatedAt, n.Kind)).ToArray();
        }

        internal void Disconnect()
        {
            _detached = true;
            _historyLifetime.Cancel();
            _historyLifetime.Dispose();
        }
    }

    internal interface INotificationDetails
    {
        void MarkRead(AppNotification item);
        Task ExecuteNotificationActionAsync(AppNotification item);
        void OpenNotificationPage(AppNotification item, string url);
    }
}

namespace Microsoft.UI.Xaml.Controls { internal enum ContentDialogResult { Primary } }
namespace Yomori.Helpers
{
    internal static class DialogHelper
    {
        internal static Task<ContentDialogResult> ShowMessageAsync(params string[] args) => throw new NotSupportedException();
    }
}
namespace Windows.System
{
    internal static class Launcher
    {
        internal static Task<bool> LaunchUriAsync(Uri uri) => throw new NotSupportedException();
    }
}
