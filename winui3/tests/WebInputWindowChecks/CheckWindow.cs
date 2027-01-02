using System.Runtime.InteropServices;

namespace WebInputWindowChecks;

// One ownerless, focusable HWND. No child controls may intercept a target point.
internal sealed class CheckWindow : Form
{
    private readonly string _marker;
    private readonly InputRecord _input = new();
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 80 };
    private readonly Font _label = new("Microsoft YaHei UI", 16, GraphicsUnit.Pixel);
    private Surface _surface;
    private bool _invalidated;
    private int _tick, _adjustments;

    internal CheckWindow(string marker)
    {
        _marker = marker;
        Text = $"W5 Input Check [{marker}]";
        BackColor = marker == "A" ? Color.FromArgb(13, 49, 85) : Color.FromArgb(83, 35, 65);
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        DoubleBuffered = true;
        ClientSize = new Size(800, 480);
        Shown += (_, _) =>
        {
            // Keep the bottom two client pixels hittable on Windows 11 as well.
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                int square = 1; // DWMWCP_DONOTROUND, this window only
                _ = DwmSetWindowAttribute(Handle, 33, ref square, sizeof(int));
            }
            RefreshSurface();
            _refresh.Start();
        };
        DpiChanged += (_, _) => _adjustments = 0;
        _refresh.Tick += (_, _) => RefreshSurface();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _refresh.Dispose();
            _label.Dispose();
        }
        base.Dispose(disposing);
    }

    private Surface Measure()
    {
        if (WindowState != FormWindowState.Normal ||
            DwmGetWindowAttribute(Handle, 9, out var bounds, 16) != 0) return default;
        Point origin = PointToScreen(Point.Empty);
        return new(new Size(bounds.Right - bounds.Left, bounds.Bottom - bounds.Top),
            new Rectangle(origin.X - bounds.Left, origin.Y - bounds.Top, ClientSize.Width, ClientSize.Height), DeviceDpi);
    }

    private void RefreshSurface()
    {
        Surface next = Measure();
        if (_input.Received == 0)
        {
            // W4 checks DWMWA_EXTENDED_FRAME_BOUNDS, including the title bar. Its parity varies by DPI.
            if (next.Frame != Size.Empty && !next.Valid && _adjustments < 3 &&
                ((next.Frame.Width | next.Frame.Height) & 1) != 0)
            {
                _adjustments++;
                ClientSize += new Size(next.Frame.Width & 1, next.Frame.Height & 1);
                next = Measure();
            }
            _surface = next;
        }
        else if (next != _surface) _invalidated = true;
        _tick++; // W4 needs fresh frames even while waiting between actions.
        Invalidate();
    }

    protected override void WndProc(ref Message m)
    {
        // SelectedInputPort uses SendMessageTimeout. Queued local mouse motion while picking a
        // window must not look like a W5 move. ISMEX_SEND does not identify the sender.
        if (InputRecord.Supported(m.Msg) && (InSendMessageEx(0) & 1) != 0)
        {
            if (!_surface.Valid || Measure() != _surface) _invalidated = true;
            _input.Observe(_surface, m.Msg, m.WParam, m.LParam);
            m.Result = 0;
            return; // No implicit capture, focus change, keyboard translation or I/O on the send path.
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        void Line(string text, int y, bool alert = false) =>
            g.DrawString(text, _label, alert ? Brushes.Gold : Brushes.White, 36, y);
        var s = _surface;
        Line($"W5   [ {_marker} ]      {s.Dpi} DPI      帧 {s.Frame.Width} × {s.Frame.Height}      刷新 {_tick}", 50);
        if (!s.Valid || _invalidated)
        {
            Line("尺寸未就绪或已改变。请停止本轮，重新启动并选窗。", 90, true);
            Line($"已收 {_input.Received}    尚未释放 {_input.Held}", 122, true);
            return;
        }
        Line($"客户区 {s.Client.Width} × {s.Client.Height} px      帧内原点 ({s.Client.X},{s.Client.Y})      同步消息 {_input.Received}", 78);
        Line($"按下 {_input.Downs}    抬起 {_input.Ups}    配对释放 {_input.Releases}    未释放 {_input.Held}", 106, _input.Held != Button.None);
        Line($"移动 {_input.Moves}    拖动移动 {_input.DragMoves}    完成拖动 {_input.Drags}    命中 {_input.Hits.Count(x => x > 0)} / 9", 134);
        Line($"点外点击 {_input.Misses}    多余抬起 {_input.UnpairedUps}    错误 {_input.Errors}", 162, _input.Errors + _input.Misses > 0);
        int row = ClientSize.Height / 2 + 48;
        foreach (string item in _input.Recent)
        {
            Line(item, row);
            row += 26;
        }

        for (int i = 0; i < _input.Hits.Length; i++)
        {
            var point = s.Target(i);
            var frame = s.FramePoint(point);
            var color = _input.Hits[i] == 0 ? Brushes.Gold : Brushes.SpringGreen;
            // Clip the cross to the client rectangle. Only the intersection pixel counts.
            g.FillRectangle(color, point.X - 10, point.Y, 21, 1);
            g.FillRectangle(color, point.X, point.Y - 10, 1, 21);
            string text = $"({point.X},{point.Y}) → ({frame.X},{frame.Y}) ×{_input.Hits[i]}";
            float width = g.MeasureString(text, _label).Width;
            float x = Math.Clamp(point.X - width / 2, 14, Math.Max(14, ClientSize.Width - width - 14));
            g.DrawString(text, _label, color, x, point.Y + (i >= 6 ? -38 : 12));
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out Rect rect, int size);
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int size);
    [DllImport("user32")] private static extern uint InSendMessageEx(nint reserved);
}
