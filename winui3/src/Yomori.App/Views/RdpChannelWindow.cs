// -*- coding: utf-8 -*-
// 通道独立窗口（M6）：把某条通道的画面弹到一个**普通可缩放窗口**里，
// 用户自己并排摆放多路画面 —— 比网格更灵活，且每路仍是独立渲染。
//
// 与 RdpFullScreenWindow 同源：都是「新窗口新建 RdpView 接管同一个 client」。
// WinUI 3 不允许把可视树元素跨窗口移动，所以"弹出" ≠ 搬运控件，而是第二个渲染器接管。
// 区别只在于这里不设全屏、不装键盘钩子（那是"全屏操作"才需要的）。
using Microsoft.UI.Xaml;
using Yomori.Models;
using Yomori.Services;

namespace Yomori.Views
{
    internal sealed class RdpChannelWindow : Window
    {
        public RdpView View { get; }
        internal string WindowTarget { get; }

        public RdpChannelWindow(RdpEmbeddedClient client, string channelId, string windowTarget)
        {
            ArgumentNullException.ThrowIfNull(client);
            ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
            ArgumentException.ThrowIfNullOrWhiteSpace(windowTarget);
            WindowTarget = windowTarget;

            View = new RdpView();
            Action stopFollowingLock = () => { };
            var hwnd = IntPtr.Zero;
            try
            {
                View.DiagnosticLog = App.RemoteChannel.AppendLog;
                View.AttachClient(client);
                Content = Environment.GetEnvironmentVariable("YOMORI_SKYDIVE_PROBE") == "1"
                    ? View.InstallInputProbe(this, client, channelId) : View;
                Title = $"Yomori · {App.RemoteChannel.ChannelDisplayName(channelId)}";

                // 默认给一个能看清整屏又不铺满的尺寸；用户可自由缩放 / 并排
                AppWindow.Resize(new Windows.Graphics.SizeInt32(1024, 640));
                hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (hwnd == IntPtr.Zero) throw new InvalidOperationException("无法获取弹出窗口句柄。");
                View.SetIndependentWindow(true);
                View.RelativeMouseToggleRequested += (_, _) =>
                {
                    if (View.IsInputLocked || hwnd == IntPtr.Zero) return;
                    TryRun("rdp-channel-window.toggle-relative-mouse", () =>
                    {
                        RelativeMouseController.Instance.Toggle(
                            channelId,
                            hwnd,
                            DispatcherQueue,
                            canStayActive: () => !View.IsInputLocked && client.State == RdpClientState.Connected,
                            beforeEnter: View.ReleaseStuckButtons,
                            onEntered: () => View.Focus(FocusState.Programmatic),
                            getClipRect: () => RelativeMouseController.TryGetElementScreenRect(View, hwnd));
                    }, client.DiagnosticChannelId);
                };
                Activated += (_, args) =>
                {
                    if (args.WindowActivationState == WindowActivationState.Deactivated)
                    {
                        TryRun("rdp-channel-window.deactivated-release-windowed-keys",
                            View.ReleaseWindowedKeys, client.DiagnosticChannelId);
                        TryRun("rdp-channel-window.deactivated-mouse-exit",
                            () => RelativeMouseController.Instance.ExitIfWindow(hwnd, null),
                            client.DiagnosticChannelId);
                    }
                };
                stopFollowingLock = View.FollowManualInputLock(channelId);
                Closed += (_, _) =>
                {
                    TryRun("rdp-channel-window.closed-mouse-exit",
                        () => RelativeMouseController.Instance.ExitIfWindow(hwnd, null),
                        client.DiagnosticChannelId);
                    TryRun("rdp-channel-window.closed-stop-follow", stopFollowingLock,
                        client.DiagnosticChannelId);
                    TryRun("rdp-channel-window.closed-reset-independent",
                        () => View.SetIndependentWindow(false), client.DiagnosticChannelId);
                    TryRun("rdp-channel-window.closed-detach-view", View.DetachClient,
                        client.DiagnosticChannelId);
                };
            }
            catch (Exception error)
            {
                FailureLog.Write("rdp-channel-window.create", error, client.DiagnosticChannelId);
                TryRun("rdp-channel-window.create-stop-follow", stopFollowingLock, client.DiagnosticChannelId);
                TryRun("rdp-channel-window.create-reset-independent",
                    () => View.SetIndependentWindow(false), client.DiagnosticChannelId);
                TryRun("rdp-channel-window.create-detach-view", View.DetachClient,
                    client.DiagnosticChannelId);
                try { Close(); }
                catch (Exception closeError)
                {
                    FailureLog.Write("rdp-channel-window.create-close", closeError, client.DiagnosticChannelId);
                }
                throw;
            }
        }

        /// <summary>
        /// 解下画面（关窗时**先**调用）：把 client 交还给页面网格，
        /// 否则页面重新挂载时会出现两个渲染器抢同一个 client。
        /// </summary>
        public void DetachView() => View.DetachClient();

        private static void TryRun(string operation, Action action, string correlation)
        {
            try { action(); }
            catch (Exception error) { FailureLog.Write(operation, error, correlation); }
        }
    }
}
