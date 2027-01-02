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
        var relative = new ToggleSwitch { Header = "相对移动", OffContent = "关闭", OnContent = "左键滑动" };
        var drag = new ToggleSwitch { Header = "鼠标拖动", IsEnabled = false };
        var keyboard = new ToggleSwitch { Header = "键盘长按与组合键", IsEnabled = false };
        var feedback = new TextBlock { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 405, TextWrapping = TextWrapping.Wrap };
        bar.Children.Add(relative);
        bar.Children.Add(enable);
        bar.Children.Add(drag);
        bar.Children.Add(keyboard);
        bar.Children.Add(feedback);
        bool busy = false, focused = false;
        long generation = 0;
        string? grant = null;
        int motionSequence = 0;
        relative.Toggled += (_, _) => feedback.Text = relative.IsOn
            ? "开启手动输入后，按住左键滑动仅发送位移。需要本机目标会话的空闲代理。" : "已切换为常规输入。";
        var expiry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        expiry.Tick += (_, _) =>
        {
            expiry.Stop();
            enable.IsOn = false;
            feedback.Text = "手动输入已到期，请核对画面后重新开启。";
        };
        Closed += (_, _) => { expiry.Stop(); enable.IsOn = false; };
        Activated += (_, args) =>
        {
            focused = args.WindowActivationState != WindowActivationState.Deactivated;
            if (!focused) { enable.IsOn = false; generation++; }
        };
        enable.Toggled += async (_, _) =>
        {
            long request = ++generation;
            relative.IsEnabled = !enable.IsOn;
            keyboard.IsEnabled = drag.IsEnabled = false;
            if (!enable.IsOn)
            {
                expiry.Stop();
                keyboard.IsOn = drag.IsOn = false;
                var prior = grant;
                grant = null;
                feedback.Text = "只读";
                if (prior != null) await tile.ReleaseControlAsync(prior);
                return;
            }
            if (!focused || !tile.CanInput)
            {
                enable.IsOn = false;
                feedback.Text = "请等待当前窗口获得焦点并呈现首帧。";
                return;
            }
            feedback.Text = "正在申请手动输入…";
            try
            {
                var token = await tile.ClaimAsync(WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64(), relative.IsOn);
                if (_closed || !focused || generation != request || !enable.IsOn || !tile.CanInput)
                {
                    if (!_closed && generation == request) enable.IsOn = false;
                    await tile.ReleaseControlAsync(token);
                    return;
                }
                grant = token;
                expiry.Start();
                motionSequence = 0;
                if (relative.IsOn)
                {
                    feedback.Text = "60 秒内按住左键滑动，仅发送相对位移。松开停止，Esc 退出。";
                    return;
                }
                keyboard.IsEnabled = drag.IsEnabled = true;
                feedback.Text = "本次输入授权 60 秒，失焦或启动任务后失效。Esc 返回只读。";
            }
            catch (Exception error)
            {
                FailureLog.Write("workspace.control-claim", error, localOnly: true);
                if (_closed || request != generation) return;
                enable.IsOn = false;
                feedback.Text = error is InvalidOperationException ? error.Message : "未取得授权，请核对后台和画面。";
            }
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
            if (busy || _closed || !enable.IsOn || !focused || grant is not { } token) return;
            busy = true;
            var op = Guid.NewGuid();
            var issued = generation;
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                var completion = tile.SendAsync(token, op, new ManualGesture(hwnd.ToInt64(), Environment.TickCount64, kind, x, y, key));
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
                            await tile.SendAsync(token, op, new ManualGesture(hwnd.ToInt64(), Environment.TickCount64,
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
            if (grant == null || !enable.IsOn || !focused || busy || e.KeyModifiers != VirtualKeyModifiers.None) return;
            var panel = tile.Picture;
            var point = e.GetCurrentPoint(panel);
            var left = point.Properties.IsLeftButtonPressed;
            if (left == point.Properties.IsRightButtonPressed || panel.ActualWidth <= 0 || panel.ActualHeight <= 0) return;
            double x = point.Position.X / panel.ActualWidth, y = point.Position.Y / panel.ActualHeight;
            if (x is < 0 or > 1 || y is < 0 or > 1) return;
            e.Handled = true;
            if (relative.IsOn)
            {
                if (!left || !panel.CapturePointer(e.Pointer)) return;
                var pointerSource = e.Pointer;
                pointerId = pointerSource.PointerId;
                (latestX, latestY, released) = (x, y, false);
                var issued = generation;
                var token = grant;
                busy = true;
                try
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this).ToInt64();
                    while (!_closed && focused && issued == generation && tile.CanInput && !released)
                    {
                        await Task.Delay(24);
                        if (_closed || !focused || issued != generation || !tile.CanInput || released) break;
                        var dx = (int)Math.Round((latestX - x) * panel.ActualWidth);
                        var dy = (int)Math.Round((latestY - y) * panel.ActualHeight);
                        if (dx == 0 && dy == 0) continue;
                        (x, y) = (latestX, latestY);
                        await tile.SendAsync(token, Guid.NewGuid(), new ManualGesture(hwnd, Environment.TickCount64,
                            "relative", dx, dy), ++motionSequence);
                    }
                }
                catch (Exception error)
                {
                    FailureLog.Write("workspace.relative-move", error, localOnly: true);
                    if (!_closed && issued == generation)
                    {
                        enable.IsOn = false;
                        feedback.Text = error is InvalidOperationException ? error.Message : "移动投递未确认，已停止，请核对远程画面。";
                    }
                }
                finally
                {
                    busy = false;
                    pointerId = null;
                    if (!_closed && panel.IsLoaded) panel.ReleasePointerCapture(pointerSource);
                }
                return;
            }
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
            if (!enable.IsOn || !focused || grant == null) return;
            if (e.Key == VirtualKey.Escape) { enable.IsOn = false; return; }
            if (relative.IsOn) return;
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
