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

        public RdpChannelWindow(RdpEmbeddedClient client, string channelId)
        {
            View = new RdpView();
            View.DiagnosticLog = App.ViewModel.AppendLog;
            View.AttachClient(client);
            Content = View;
            Title = $"Yomori · {App.ViewModel.ChannelDisplayName(channelId)}";

            // 默认给一个能看清整屏又不铺满的尺寸；用户可自由缩放 / 并排
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1024, 640));
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            View.SetIndependentWindow(true);
            View.RelativeMouseToggleRequested += (_, _) =>
            {
                if (View.IsInputLocked || hwnd == IntPtr.Zero) return;
                RelativeMouseController.Instance.Toggle(
                    channelId,
                    hwnd,
                    DispatcherQueue,
                    canStayActive: () => !View.IsInputLocked && client.State == RdpClientState.Connected,
                    beforeEnter: View.ReleaseStuckButtons,
                    onEntered: () => View.Focus(FocusState.Programmatic),
                    getClipRect: () => RelativeMouseController.TryGetElementScreenRect(View, hwnd));
            };
            Activated += (_, args) =>
            {
                if (args.WindowActivationState == WindowActivationState.Deactivated)
                {
                    TryRun("rdp-channel-window.deactivated-release-windowed-keys",
                        View.ReleaseWindowedKeys,
                        client.DiagnosticChannelId);
                    RelativeMouseController.Instance.ExitIfWindow(hwnd, null);
                }
            };
            var stopFollowingLock = View.FollowManualInputLock(channelId);
            Closed += (_, _) =>
            {
                RelativeMouseController.Instance.ExitIfWindow(hwnd, null);
                stopFollowingLock();
                View.SetIndependentWindow(false);
            };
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
