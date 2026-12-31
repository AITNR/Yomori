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
        var enable = new ToggleSwitch { Header = "手动输入", OffContent = "只读", OnContent = "已允许" };
        var drag = new ToggleSwitch { Header = "鼠标拖动", IsEnabled = false };
        var keyboard = new ToggleSwitch { Header = "键盘长按与组合键", IsEnabled = false };
        var feedback = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 405, TextWrapping = TextWrapping.Wrap };
        bar.Children.Add(enable);
        bar.Children.Add(drag);
        bar.Children.Add(keyboard);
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
            keyboard.IsEnabled = drag.IsEnabled = enable.IsOn;
            if (!enable.IsOn) keyboard.IsOn = drag.IsOn = false;
            if (enable.IsOn && (!focused || !tile.CanInput))
            {
                enable.IsOn = false;
                feedback.Text = "请等待当前窗口获得焦点并呈现首帧。";
                return;
            }
            feedback.Text = enable.IsOn ? "仅发送鼠标左右点击、字母、数字、方向键、回车、空格、Tab 和退格。" : "只读";
        };
        drag.Toggled += (_, _) =>
        {
            generation++;
            feedback.Text = drag.IsOn ? "按住鼠标左右键可拖动，最多 6 秒。失焦、离开画面或停更时自动松开。" : "鼠标仅发送单次点击。";
        };
        keyboard.Toggled += (_, _) =>
        {
            generation++;
            feedback.Text = keyboard.IsOn ? "单键可按住最多 6 秒。Ctrl 或 Shift 加单键只发送一次，Esc 停止手动输入。" : "键盘仅发送单次按键。";
        };
        int heldKey = 0;
        uint? pointerId = null;
        double latestX = 0, latestY = 0;
        bool released = false;
        void Track(PointerRoutedEventArgs e, bool end)
        {
            if (pointerId != e.Pointer.PointerId || released) return;
            var panel = tile.Picture;
            var position = e.GetCurrentPoint(panel).Position;
            double x = position.X / panel.ActualWidth, y = position.Y / panel.ActualHeight;
            if (x is >= 0 and <= 1 && y is >= 0 and <= 1) (latestX, latestY) = (x, y);
            else end = true;
            released = end;
            e.Handled = true;
        }
        tile.Picture.PointerMoved += (_, e) => Track(e, false);
        tile.Picture.PointerReleased += (_, e) => Track(e, true);
        tile.Picture.PointerCanceled += (_, e) => { if (pointerId == e.Pointer.PointerId) released = true; };
        tile.Picture.PointerCaptureLost += (_, e) => { if (pointerId == e.Pointer.PointerId) released = true; };
        async Task SendAsync(string kind, double x, double y, int key)
        {
            if (busy || _closed || !enable.IsOn || !focused) return;
            busy = true;
            var op = Guid.NewGuid();
            var issued = generation;
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                var completion = tile.SendAsync(op, new ManualGesture(hwnd.ToInt64(), Environment.TickCount64, kind, x, y, key));
                if (kind is "hold-left" or "hold-right" or "hold-key")
                {
                    int sequence = 0;
                    try
                    {
                        while (!completion.IsCompleted && !_closed && focused && generation == issued && tile.CanInput)
                        {
                            if (await Task.WhenAny(completion, Task.Delay(40)) == completion || _closed || !focused ||
                                generation != issued || !tile.CanInput) break;
                            bool end = released || (kind == "hold-key" && !Modified((VirtualKey)key));
                            await tile.SendAsync(op, new ManualGesture(hwnd.ToInt64(), Environment.TickCount64,
                                end ? "release" : "track", latestX, latestY), ++sequence);
                            if (end) break;
                        }
                    }
                    finally { await completion; }
                }
                else await completion;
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
            if (!enable.IsOn || !focused || busy || e.KeyModifiers != VirtualKeyModifiers.None) return;
            var panel = tile.Picture;
            var point = e.GetCurrentPoint(panel);
            var left = point.Properties.IsLeftButtonPressed;
            if (left == point.Properties.IsRightButtonPressed || panel.ActualWidth <= 0 || panel.ActualHeight <= 0) return;
            double x = point.Position.X / panel.ActualWidth, y = point.Position.Y / panel.ActualHeight;
            if (x is < 0 or > 1 || y is < 0 or > 1) return;
            e.Handled = true;
            if (!drag.IsOn) { await SendAsync(left ? "left" : "right", x, y, 0); return; }
            var pointer = e.Pointer;
            if (!panel.CapturePointer(pointer)) { feedback.Text = "无法捕获指针，未发送操作。"; return; }
            pointerId = pointer.PointerId;
            (latestX, latestY, released) = (x, y, false);
            try { await SendAsync(left ? "hold-left" : "hold-right", x, y, 0); }
            finally
            {
                pointerId = null;
                if (!_closed && panel.IsLoaded) panel.ReleasePointerCapture(pointer);
            }
        };
        root.PreviewKeyUp += (_, e) =>
        {
            if (heldKey == 0 || (int)e.Key != heldKey) return;
            e.Handled = true;
            released = true;
        };
        root.PreviewKeyDown += async (_, e) =>
        {
            if (!enable.IsOn || !focused) return;
            if (e.Key == VirtualKey.Escape) { enable.IsOn = false; return; }
            var key = (int)e.Key;
            if (key is not (8 or 9 or 13 or 32 or (>= 37 and <= 40) or (>= 48 and <= 57) or (>= 65 and <= 90))) return;
            bool ctrl = Modified(VirtualKey.Control), shift = Modified(VirtualKey.Shift);
            if (Modified(VirtualKey.Menu) || (ctrl && shift) || (!keyboard.IsOn && (ctrl || shift)) ||
                Modified(VirtualKey.LeftWindows) || Modified(VirtualKey.RightWindows)) return;
            e.Handled = true;
            if (busy || e.KeyStatus.WasKeyDown) return;
            if (!keyboard.IsOn || ctrl || shift)
            {
                await SendAsync(ctrl ? "ctrl-key" : shift ? "shift-key" : "key", 0, 0, key);
                return;
            }
            (heldKey, latestX, latestY, released) = (key, 0, 0, false);
            try { await SendAsync("hold-key", 0, 0, key); }
            finally { heldKey = 0; }
        };
        static bool Modified(VirtualKey key) => (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key) &
            Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
    }
}
