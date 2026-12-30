// 全屏窗口：创建自己的 RdpView 并接管同一 RdpEmbeddedClient（画面会话不中断）。
// WinUI 3 不允许把可视树元素跨窗口移动，因此全屏 ≠ 移动控件，而是 = 第二个渲染器接管。
using System;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Yomori.Services;

namespace Yomori.Views
{
    internal sealed class RdpFullScreenWindow : Window
    {
        public RdpView View { get; }

        /// <summary>
        /// 本窗口的顶层 HWND。键盘钩子用它判断「全屏窗口是不是前台」——
        /// 不是前台就不能接管键盘（见 <see cref="RdpFullScreenCoordinator"/>）。
        /// </summary>
        public IntPtr Handle { get; }

        public RdpFullScreenWindow(RdpEmbeddedClient client)
        {
            RdpView? view = null;
            var stage = "rdp-fullscreen.create-view";
            try
            {
                View = view = new RdpView();
                View.DiagnosticLog = App.RemoteChannel.AppendLog;
                stage = "rdp-fullscreen.attach-view";
                View.AttachClient(client);
                Content = View;
                Title = "Yomori · 远程桌面（全屏）";

                stage = "rdp-fullscreen.set-presenter";
                AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);

                stage = "rdp-fullscreen.get-window-handle";
                Handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (Handle == IntPtr.Zero) throw new InvalidOperationException("无法获取全屏窗口句柄。");
                stage = "rdp-fullscreen.initialize-view";
                View.SetIndependentWindow(true);
                Closed += (_, _) =>
                {
                    try { View.SetIndependentWindow(false); }
                    catch (Exception error) { FailureLog.Write("rdp-fullscreen.reset-view", error, client.DiagnosticChannelId); }
                };
            }
            catch (Exception error)
            {
                FailureLog.Write(stage, error, client.DiagnosticChannelId);
                try { view?.DetachClient(); }
                catch (Exception detachError) { FailureLog.Write("rdp-fullscreen.detach-failed-view", detachError, client.DiagnosticChannelId); }
                try { Close(); }
                catch (Exception closeError) { FailureLog.Write("rdp-fullscreen.close-failed-window", closeError, client.DiagnosticChannelId); }
                throw;
            }
        }
    }
}
