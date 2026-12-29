using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Yomori.Models;
using Yomori.Services;
using Kind = Yomori.Models.RdpInputProbe.Kind;

namespace Yomori.Views;

public sealed partial class RdpView
{
    // UI-thread only. A new window or connection must not bypass a failed release.
    private static readonly HashSet<string> BlockedProbeChannels = new(StringComparer.OrdinalIgnoreCase);

    // Only called on a fresh experimental pop-out. Do not restore ordinary forwarding on stop.
    internal UIElement InstallInputProbe(Window owner, RdpEmbeddedClient client, string channelId)
    {
        PointerMoved -= OnPointerMoved;
        PointerPressed -= OnPointerPressed;
        PointerReleased -= OnPointerReleased;
        PointerWheelChanged -= OnPointerWheel;
        PointerExited -= OnPointerReleased;
        KeyDown -= OnKeyDown;
        KeyUp -= OnKeyUp;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var bar = new Grid { Margin = new Thickness(12, 8, 12, 8), ColumnSpacing = 12 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var action = new Button { Content = "开始验证" };
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        var signal = new TextBlock { Text = "○", FontSize = 22, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(status, 1);
        Grid.SetColumn(signal, 2);
        bar.Children.Add(action);
        bar.Children.Add(status);
        bar.Children.Add(signal);
        root.Children.Add(bar);
        Grid.SetRow(this, 1);
        root.Children.Add(this);

        var vm = App.RemoteChannel;
        var label = vm.ChannelDisplayName(channelId);
        var session = client.Session;
        var target = vm.InputProbeTarget(channelId);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        var duration = Stopwatch.StartNew();
        bool timed = RdpNativeInterop.HasInputProbe();
        var probe = new RdpInputProbe(session, timed ? EnqueueProbePacket : EnqueueSharedPacket, timed);
        bool active = false, started = false, reported = false;
        uint? dragId = null;
        string reason = "";
        status.Text = $"{label} · 只读 · 仅限隔离测试，不限制 Skydive 的桌面权限";
        if (!timed) status.Text += " · 仅测入队，已入队操作不可撤回";

        bool Current() => active && probe.Matches(client.Session) && client.State == RdpClientState.Connected &&
            ReferenceEquals(client, _client) && ReferenceEquals(client, vm.GetSurfaceClient(channelId)) &&
            !BlockedProbeChannels.Contains(channelId) &&
            InputForwardingEnabled && FramesRendered != 0 && !RelativeMouseController.Instance.IsActive &&
            target.HasValue && vm.InputProbeTarget(channelId) == target;

        bool Drain(long cancelThrough = 0)
        {
            if (!timed) return true;
            for (int i = 0; i < 256; i++)
            {
                int result = RdpNativeInterop.ycn_rdp_probe_read_v1(session, cancelThrough, out long id, out long qpc);
                if (result <= 0) return result == 0;
                if (!probe.Observe(id, qpc)) return false;
            }
            return true;
        }

        void Report()
        {
            if (reported) return;
            reported = true;
            timer.Stop();
            if (probe.Uncertain)
            {
                BlockedProbeChannels.Add(channelId);
                reason += "，释放或发送未确认，已禁用本通道验证";
                status.Text = $"{label} · {reason}。请停止 Skydive 并人工核对远端。";
            }
            DiagnosticLog?.Invoke($"[输入验证] {reason} · {probe.Report()}");
        }

        void Stop(string why, bool closing = false)
        {
            if (!started || reported) return;
            if (!probe.Stopped)
            {
                reason = why;
                probe.Stop(last => { if (!Drain(last)) reason += "，发送状态未知"; });
                duration.Restart();
                action.IsEnabled = false;
                action.Content = "已停止";
                status.Text = $"{label} · {reason}。请停止 Skydive，核对远端松键后再关窗。";
                dragId = null;
                ReleasePointerCaptures();
            }
            if (closing || probe.Pending == 0) Report();
        }

        bool Ready()
        {
            if (!started || probe.Stopped) return false;
            if (duration.Elapsed >= TimeSpan.FromMinutes(5)) Stop("验证超时");
            else if (!Current()) Stop("焦点、连接、输入锁或任务状态变化");
            else if (probe.Pending >= 32 && !Drain()) Stop("原生发送失败");
            return !probe.Stopped;
        }

        timer.Tick += (_, _) =>
        {
            if (probe.Stopped)
            {
                if (!Drain() || probe.Pending == 0 || duration.ElapsedMilliseconds >= 500) Report();
            }
            else if (Ready() && !Drain()) Stop("原生发送失败");
        };
        action.Click += (_, _) =>
        {
            if (started) { Stop("手动停止"); return; }
            if (BlockedProbeChannels.Contains(channelId))
            {
                action.IsEnabled = false;
                status.Text = "上轮发送或释放未确认，已阻止再次验证。请先人工核对远端。";
                return;
            }
            if (!Current() || !Drain() || !Focus(FocusState.Programmatic))
            {
                status.Text = "请检查首帧、输入锁、代理在线及任务占用。目标变化后请重新弹出。";
                return;
            }
            started = true;
            duration.Restart();
            action.Content = "停止转发";
            status.Text = $"{label} · 验证中（最长 5 分钟）· 未隔离桌面，失焦即停止";
            if (!timed) status.Text += " · 仅测入队";
            timer.Start();
        };
        owner.Activated += (_, e) =>
        {
            active = e.WindowActivationState != WindowActivationState.Deactivated;
            if (!active) Stop("窗口失焦");
        };
        owner.Closed += (_, _) => Stop("关闭窗口", true);
        Unloaded += (_, _) => Stop("画面已卸载", true);
        LostFocus += (_, _) => Stop("画面失焦");
        InputLockChanged += (_, locked) => { if (locked) Stop("输入已锁定"); };
        SessionDisconnected += (_, _) => Stop("已断开");
        PointerCanceled += (_, _) => Stop("指针已取消");
        PointerCaptureLost += (_, _) => { if (dragId.HasValue) Stop("拖动捕获丢失"); };
        PointerExited += (_, _) => { if (dragId.HasValue) Stop("拖动移出窗口"); };
        PointerMoved += (_, e) => Pointer(e, Kind.Move);
        PointerPressed += (_, e) => Pointer(e, Kind.Button, true);
        PointerReleased += (_, e) => Pointer(e, Kind.Button);
        PointerWheelChanged += (_, e) => Pointer(e, Kind.Wheel);
        KeyDown += (_, e) => Key(e, true);
        KeyUp += (_, e) => Key(e, false);
        return root;

        void Pulse() => signal.Text = signal.Text == "●" ? "○" : "●";

        void Key(KeyRoutedEventArgs e, bool down)
        {
            long start = Stopwatch.GetTimestamp();
            e.Handled = true;
            if (down && (ulong)e.Key == 0x77 && Yomori.Services.CodexObservationGuard.StopAutomation()) return;
            if (!Ready() || (ulong)e.Key is 0x78 or 0x7A) return;
            var (code, extended) = RdpInputMapper.MapKey((ushort)e.KeyStatus.ScanCode, e.KeyStatus.IsExtendedKey, (ulong)e.Key);
            if (code == 0) return;
            if (!probe.Key(down, extended, code, start)) Stop("键盘入队失败");
            else Pulse();
        }

        void Pointer(PointerRoutedEventArgs e, Kind kind, bool down = false)
        {
            long start = Stopwatch.GetTimestamp();
            e.Handled = true;
            if (!Ready()) return;
            var pt = e.GetCurrentPoint(this);
            if (dragId.HasValue && dragId != e.Pointer.PointerId) { Stop("指针目标不明"); return; }
            if (!RdpInputProbe.TryMap(pt.Position.X, pt.Position.Y, ActualWidth, ActualHeight,
                    _remoteWidth, _remoteHeight, out var point))
            {
                if (dragId.HasValue) Stop("拖动超出有效画面");
                return;
            }
            var props = pt.Properties;
            uint flags = YcnPointerFlags.Move;
            int count = 1;
            if (kind == Kind.Wheel)
            {
                if (props.IsHorizontalMouseWheel) return;
                var wheel = RdpInputMapper.MapWheel(props.MouseWheelDelta);
                flags = wheel.Flags | wheel.RotationUnits;
                count = wheel.Repeats;
            }
            else if (kind == Kind.Button && down)
            {
                uint button = props.IsLeftButtonPressed ? YcnPointerFlags.Button1 :
                    props.IsRightButtonPressed ? YcnPointerFlags.Button2 : props.IsMiddleButtonPressed ? YcnPointerFlags.Button3 : 0u;
                if (button == 0 || dragId.HasValue || !CapturePointer(e.Pointer)) { Stop("无法独占拖动指针"); return; }
                dragId = e.Pointer.PointerId;
                flags = button | YcnPointerFlags.Down;
            }
            else if (kind == Kind.Button)
            {
                if (!dragId.HasValue) return;
                flags = probe.Button;
                dragId = null;
            }
            for (int i = 0; i < count; i++)
                if (!probe.Pointer(kind, flags, point.X, point.Y, start)) { Stop("指针入队失败"); return; }
            if (kind == Kind.Button && !down) ReleasePointerCapture(e.Pointer);
            if (kind != Kind.Move) Pulse();
        }
    }

    // Shared ABI 1: pass the captured session, never resolve the mutable client again.
    private static bool EnqueueSharedPacket(int session, RdpInputProbe.Packet packet, long _) =>
        packet.Type == Kind.Key
            ? RdpNativeInterop.ycn_rdp_send_key(session, (int)packet.Flags, packet.Y, packet.X) == 0
            : RdpNativeInterop.ycn_rdp_send_mouse(session, packet.Flags, packet.X, packet.Y) == 0;

    private static bool EnqueueProbePacket(int session, RdpInputProbe.Packet packet, long id) =>
        packet.Type == Kind.Key
            ? RdpNativeInterop.ycn_rdp_probe_key_v1(session, (int)packet.Flags, packet.Y, packet.X, id) == 0
            : RdpNativeInterop.ycn_rdp_probe_mouse_v1(session, packet.Flags, packet.X, packet.Y, id) == 0;
}
