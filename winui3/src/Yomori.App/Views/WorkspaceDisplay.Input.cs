using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceDisplay
{
    private void AttachManualControl(StackPanel bar, Grid root, WorkspaceTile tile)
    {
        var enable = new ToggleSwitch { Header = "手动输入", OffContent = "只读", OnContent = "点击和单键" };
        var feedback = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 560, TextWrapping = TextWrapping.Wrap };
        bar.Children.Add(enable);
        bar.Children.Add(feedback);
        bool busy = false, focused = false;
        long generation = 0;
        Activated += (_, args) =>
        {
            focused = args.WindowActivationState != WindowActivationState.Deactivated;
            if (!focused) { enable.IsOn = false; generation++; }
        };
        enable.Toggled += (_, _) =>
        {
            generation++;
            if (enable.IsOn && (!focused || !tile.CanInput))
            {
                enable.IsOn = false;
                feedback.Text = "请等待当前窗口获得焦点并呈现首帧。";
                return;
            }
            feedback.Text = enable.IsOn ? "仅发送鼠标左右点击、字母、数字、方向键、回车、空格、Tab 和退格。" : "只读";
        };
        async Task SendAsync(string kind, double x, double y, int key)
        {
            if (busy || _closed || !enable.IsOn || !focused) return;
            busy = true;
            var op = Guid.NewGuid();
            var issued = generation;
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                await tile.SendAsync(op, new ManualGesture(hwnd.ToInt64(), Environment.TickCount64, kind, x, y, key));
                if (!_closed && generation == issued) feedback.Text = "按下和释放已投递，请查看远程画面确认效果。";
            }
            catch (Exception ex)
            {
                FailureLog.Write("workspace.manual-input", ex, op.ToString("N"), localOnly: true);
                if (!_closed)
                {
                    enable.IsOn = false;
                    feedback.Text = $"{(ex is InvalidOperationException ? ex.Message : "未取得输入回执，请勿重复发送。")} 操作 {op:N}";
                }
            }
            finally { busy = false; }
        }
        tile.Picture.PointerPressed += async (_, e) =>
        {
            if (!enable.IsOn || !focused || e.KeyModifiers != VirtualKeyModifiers.None) return;
            var panel = tile.Picture;
            var point = e.GetCurrentPoint(panel);
            var left = point.Properties.IsLeftButtonPressed;
            if (left == point.Properties.IsRightButtonPressed || panel.ActualWidth <= 0 || panel.ActualHeight <= 0) return;
            double x = point.Position.X / panel.ActualWidth, y = point.Position.Y / panel.ActualHeight;
            if (x is < 0 or > 1 || y is < 0 or > 1) return;
            e.Handled = true;
            await SendAsync(left ? "left" : "right", x, y, 0);
        };
        root.PreviewKeyDown += async (_, e) =>
        {
            if (!enable.IsOn || !focused) return;
            if (e.Key == VirtualKey.Escape) { enable.IsOn = false; return; }
            var key = (int)e.Key;
            if (key is not (8 or 9 or 13 or 32 or (>= 37 and <= 40) or (>= 48 and <= 57) or (>= 65 and <= 90))) return;
            if (Modified(VirtualKey.Control) || Modified(VirtualKey.Menu) || Modified(VirtualKey.Shift) ||
                Modified(VirtualKey.LeftWindows) || Modified(VirtualKey.RightWindows)) return;
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) await SendAsync("key", 0, 0, key);
        };
        static bool Modified(VirtualKey key) => (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) &
            Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
    }
}
