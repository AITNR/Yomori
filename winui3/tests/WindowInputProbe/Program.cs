using System.Diagnostics;
using System.Text.Json;

// Passive test target. Never hooks, activates, captures or sends input to another window.
internal sealed class Probe : Form
{
    private readonly string _run = Guid.NewGuid().ToString("N")[..12];
    private readonly string _mode;
    private int _marker, _paint, _event, _remaining;
    private readonly System.Windows.Forms.Timer _refresh = new() { Interval = 16 };

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--sky"] or ["--drive"] or [])
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            using var target = new SkyTarget(challenge: args is ["--drive"]);
            Application.Run(target);
            return 0;
        }
        if (args is ["--self-test"])
        {
            SkyTarget.CheckSequence();
            CheckHybridScenes();
            foreach (var mode in new[] { "immediate", "delayed", "unchanged" })
            {
                using var probe = new Probe(mode);
                probe.Released();
                for (var i = 1; i <= 5; i++)
                {
                    probe.Advance();
                    var expected = mode == "immediate" || mode == "delayed" && i >= 4;
                    if (probe._marker != (expected ? 1 : 0)) return 1;
                }
            }
            using var motion = new Probe("motion");
            using var image = new Bitmap(1920, 1080);
            motion.DrawToBitmap(image, new Rectangle(0, 0, 1920, 1080));
            int code = 0;
            for (var bit = 0; bit < 20; bit++)
                if (image.GetPixel(70 + bit * 12, 70).R > 128) code |= 1 << bit;
            if (motion._paint == 0 || code != (0xA0000 | (motion._paint & 65535))) return 1;
            Console.WriteLine("Window input probe: three paint scenarios and motion marker passed (no desktop input)");
            return 0;
        }
        if (args.Length != 1 || args[0] is not ("immediate" or "delayed" or "unchanged" or "motion"))
        {
            Console.Error.WriteLine("WindowInputProbe.exe immediate|delayed|unchanged|motion");
            return 2;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var window = new Probe(args[0]);
        Application.Run(window);
        return 0;
    }

    // Pure signal replay. This does not inspect, focus or inject into any real window.
    private static void CheckHybridScenes()
    {
        var mode = new Yomori.Services.InputModeResolver(new("auto"));
        long frame = 0;
        void Expect(string signal, string expected)
        {
            mode.Sample(++frame, signal);
            if (mode.Mode != expected) throw new InvalidOperationException("Input mode replay failed");
        }
        foreach (var scene in new[] { "absolute", "relative", "absolute" })
        {
            long epoch = mode.Epoch;
            Expect(scene, "transition");
            if (mode.Epoch == epoch) throw new InvalidOperationException("Old scene still authorized");
            Expect(scene, scene);
        }
        Expect("unknown", "unknown"); // Hidden or custom cursor without positive camera evidence.
        Expect("relative", "transition");
        mode.Reset(); // A replaced or obscured target must start from scratch.
        Expect("relative", "transition");
        Expect("relative", "relative");
        try { mode.Sample(frame, "relative"); }
        catch (InvalidOperationException) when (!mode.Stable)
        {
            Console.WriteLine("Skydive mode replay: menu, camera, ambiguity, revocation and stale frame passed");
            return;
        }
        throw new InvalidOperationException("Stale scene accepted");
    }

    private Probe(string mode)
    {
        _mode = mode;
        Text = $"Yomori input probe: {mode} {_run}";
        if (mode == "motion")
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = Point.Empty;
            ClientSize = new Size(1920, 1080);
            _refresh.Interval = 8;
        }
        else ClientSize = new Size(640, 360);
        DoubleBuffered = true;
        _refresh.Tick += (_, _) => Invalidate();
        Shown += (_, _) => _refresh.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _refresh.Dispose();
        base.Dispose(disposing);
    }

    private void Record(string name, int? x = null, int? y = null)
    {
        var qpc = (long)((Int128)Stopwatch.GetTimestamp() * 10_000_000 / Stopwatch.Frequency);
        Console.WriteLine(JsonSerializer.Serialize(new { run = _run, mode = _mode, seq = ++_event,
            qpc_100ns = qpc, name, x, y, paint = _paint, marker = _marker, dpi = DeviceDpi }));
    }

    private void Released() => _remaining = _mode switch { "immediate" => 1, "delayed" => 4, _ => 0 };
    private void Advance()
    {
        _paint++;
        if (_remaining > 0 && --_remaining == 0) _marker++;
    }

    protected override void WndProc(ref Message m)
    {
        var name = m.Msg switch
        {
            0x200 => "move", 0x201 => "left_down", 0x202 => "left_up", 0x204 => "right_down",
            0x205 => "right_up", 0x207 => "middle_down", 0x208 => "middle_up", 0x215 => "capture_changed",
            7 => "focus", 8 => "blur",
            0x100 or 0x104 when _mode == "motion" => "key_down",
            0x101 or 0x105 when _mode == "motion" => "key_up", _ => null,
        };
        if (name != null)
        {
            if (m.Msg is >= 0x200 and <= 0x208)
            {
                var p = m.LParam.ToInt64();
                Record(name, unchecked((short)p), unchecked((short)(p >> 16)));
                if (name.EndsWith("_up", StringComparison.Ordinal)) Released();
            }
            else Record(name);
        }
        base.WndProc(ref m);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Advance();
        e.Graphics.Clear((_marker & 1) == 0 ? Color.MidnightBlue : Color.DarkGreen);
        e.Graphics.DrawString($"{_mode}  marker {_marker}", Font, Brushes.White, 20, 20);
        e.Graphics.DrawRectangle(Pens.White, 120, 80, 80, 80);
        // A separate counter lets the reader identify paints even with a stable response marker.
        e.Graphics.DrawString($"paint {_paint}", Font, Brushes.White, 20, 200);
        if (_mode == "motion")
        {
            int code = 0xA0000 | (_paint & 65535);
            for (var bit = 0; bit < 20; bit++)
                e.Graphics.FillRectangle((code & (1 << bit)) != 0 ? Brushes.White : Brushes.Black, 64 + bit * 12, 64, 12, 12);
            e.Graphics.FillRectangle(Brushes.Orange, (_paint * 7) % 1856, 400, 64, 64);
        }
        Record("paint");
    }
}
