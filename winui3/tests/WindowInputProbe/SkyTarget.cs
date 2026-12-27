using System.IO.Pipes;
using System.Text.Json;

// Receives only its own window messages. The pipe serves one snapshot, never a command.
internal sealed class SkyTarget : Form
{
    private readonly string _run = Guid.NewGuid().ToString("N");
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 80 };
    private readonly CancellationTokenSource _end = new();
    private readonly Sequence _state;
    private readonly string[] _proofs = new string[6];
    private int _painted = -1, _focus;
    private bool _failed;

    private sealed class Sequence
    {
        internal string? Pattern;
        internal int Step, Events, Held, X, Y;
        internal bool Invalid;
        internal void Receive(int code, int x, int y, Size size)
        {
            Events++;
            if (Invalid) return;
            if (Step >= 5) { Invalid = true; return; }
            var action = (Pattern ?? "RCWCC")[Step];
            if (action == 'R' && code == 1 && Held == 0) { Held = 1; return; }
            if (action == 'R' && code == 2 && Held == 1) { Held = 0; Step++; return; }
            if (action != 'R' && Math.Abs(x - size.Width / 2) < size.Width / 4 &&
                Math.Abs(y - size.Height / 2) < size.Height / 8)
            {
                if (action == 'W' && code == 5 && Held == 0) { X = x; Y = y; Step++; return; }
                if (action == 'C' && code == 3 && Held == 0) { Held = 2; X = x; Y = y; return; }
                if (code == 4 && Held == 2 && x == X && y == Y) { Held = 0; Step++; return; }
            }
            Invalid = true;
        }
    }

    internal static void CheckSequence()
    {
        var s = new Sequence();
        void Send(int code) => s.Receive(code, 320, 180, new(640, 360));
        foreach (var msg in new[] { 1, 2, 3, 4, 5, 3, 4, 3, 4 }) Send(msg);
        if (s.Step != 5 || s.Events != 9 || s.Held != 0 || s.Invalid) throw new InvalidOperationException();
        Send(3);
        if (!s.Invalid) throw new InvalidOperationException();
        s = new(); Send(1); Send(1);
        if (!s.Invalid || s.Step != 0) throw new InvalidOperationException();
        s = new(); Send(1); Send(2); s.Receive(3, 1, 1, new(640, 360));
        if (!s.Invalid) throw new InvalidOperationException();
        s = new() { Pattern = "CWCRC" };
        foreach (var msg in new[] { 3, 4, 5, 3, 4, 1, 2, 3, 4 }) Send(msg);
        if (s.Step != 5 || s.Events != 9 || s.Held != 0 || s.Invalid) throw new InvalidOperationException();
        Console.WriteLine("PASS SkyTarget: released pairs, wheel, repeat and miss");
    }

    internal SkyTarget(bool challenge = false)
    {
        _state = new();
        if (challenge)
        {
            var actions = "CCCRW".ToCharArray();
            Random.Shared.Shuffle(actions);
            _state.Pattern = new string(actions);
            var unique = new HashSet<string>();
            for (int i = 0; i < _proofs.Length; i++)
            {
                string code;
                do { code = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 1000000).ToString(System.Globalization.CultureInfo.InvariantCulture); }
                while (!unique.Add(code));
                _proofs[i] = code;
            }
        }
        Text = "Yomori · Skydive 输入实测 " + _run[..6];
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new(640, 360);
        DoubleBuffered = true;
        _refresh.Tick += (_, _) => Invalidate();
        Shown += (_, _) => { _refresh.Start(); _ = ServeAsync(); };
        FormClosed += (_, _) => { _end.Cancel(); _refresh.Dispose(); };
    }

    private async Task ServeAsync()
    {
        byte[] Snapshot()
        {
            var s = _state;
            return JsonSerializer.SerializeToUtf8Bytes(new { Run = _run, Window = Handle.ToInt64(), Focus = _focus,
                s.Step, s.Events, s.Held, s.X, s.Y, s.Invalid, s.Pattern, Proof = s.Pattern == null ? null : _proofs[s.Step], Painted = _painted });
        }
        try
        {
            _ = Snapshot(); // Warm up serialization before announcing a short-lived receipt endpoint.
            while (!_end.IsCancellationRequested)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream($"Yomori.SkyProbe.{Environment.ProcessId}", PipeDirection.Out,
                        1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(_end.Token);
                    var data = Snapshot();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
                    timeout.CancelAfter(500);
                    await pipe.WriteAsync(data, timeout.Token);
                    // Give the local reader a bounded read window without an uncancellable FlushFileBuffers.
                    await Task.Delay(50, _end.Token);
                }
                catch (OperationCanceledException) when (!_end.IsCancellationRequested) { }
                catch (IOException) { await Task.Delay(20, _end.Token); }
            }
        }
        catch (OperationCanceledException) when (_end.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SkyTarget pipe stopped: {ex.GetType().Name} ({ex.HResult:X8})");
            _failed = true;
            Invalidate();
        }
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) == Keys.Right || base.IsInputKey(keyData);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg is 7 or 8) _focus++;
        if (m.Msg is 0x100 or 0x101 or 0x104 or 0x105 or 0x201 or 0x202 or 0x203 or 0x204 or 0x205 or 0x207 or 0x208 or 0x20a or 0x20b or 0x20c or 0x20e)
        {
            var p = new Point(unchecked((short)m.LParam.ToInt64()), unchecked((short)(m.LParam.ToInt64() >> 16)));
            if (m.Msg == 0x20a) p = PointToClient(p);
            long w = m.WParam.ToInt64();
            var code = m.Msg switch
            {
                0x100 when w == 39 && ModifierKeys == Keys.None && (m.LParam.ToInt64() & (1L << 30)) == 0 => 1,
                0x101 when w == 39 && ModifierKeys == Keys.None => 2,
                0x201 when w == 1 => 3, 0x202 when w == 0 => 4,
                0x20a when unchecked((short)(w >> 16)) == -120 && (w & 65535) == 0 => 5,
                _ => 0
            };
            _state.Receive(code, p.X, p.Y, ClientSize);
            Invalidate();
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var s = _state;
        var r = ClientRectangle;
        string[] labels = ["按一次 →", "打开菜单", "向下滚动一格", "选择项目 08", "返回", "流程完成"];
        if (s.Pattern != null && s.Step < 5)
            labels[s.Step] = s.Pattern[s.Step] switch { 'R' => "按一次 →", 'W' => "向下滚动一格", _ => "单击中央按钮" };
        var error = s.Invalid || _failed;
        var g = e.Graphics;
        g.Clear(Color.FromArgb(14, 27, 41));
        using var font = new Font("Microsoft YaHei UI", 14f);
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        var box = new Rectangle(r.Width / 4, r.Height * 3 / 8, r.Width / 2, r.Height / 4);
        if (s.Pattern != null && !error && s.Step < 5)
            g.DrawString("画面码 " + _proofs[s.Step], font, Brushes.White, new Rectangle(0, r.Height / 5, r.Width, r.Height / 7), center);
        g.FillRectangle(error ? Brushes.Salmon : Brushes.Turquoise, box);
        g.DrawString(error ? "异常，请关闭后重开" : labels[s.Step], font, Brushes.Black, box, center);
        g.DrawString($"Skydive  /  {_run[..6]}    步骤 {s.Step}/5", font, Brushes.White, 20, 20);
        g.DrawString($"事件 {s.Events}    按住 {s.Held}    仅用于隔离副会话", font, Brushes.White, 20, r.Height - 60);
        // A stable state swatch, separate from the animation and from pointer hit testing.
        using var swatch = new SolidBrush(Color.FromArgb(32 + 36 * s.Step, 91, 196));
        g.FillRectangle(swatch, r.Width * 7 / 8, r.Height / 8, r.Width / 16, r.Height / 16);
        // Animate outside the action box to keep WGC producing fresh frames.
        g.FillRectangle(Brushes.Turquoise, 0, r.Height - 4, (int)(Environment.TickCount64 / 10 % r.Width), 4);
        _painted = s.Step;
    }
}
