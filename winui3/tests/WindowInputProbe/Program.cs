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
        if (args is ["--sky"] or [])
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            using var target = new SkyTarget();
            Application.Run(target);
            return 0;
        }
        if (args is ["--self-test"])
        {
            SkyTarget.CheckSequence();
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
            Console.WriteLine("Window input probe: three paint scenarios passed (no desktop input)");
            return 0;
        }
        if (args.Length != 1 || args[0] is not ("immediate" or "delayed" or "unchanged"))
        {
            Console.Error.WriteLine("WindowInputProbe.exe immediate|delayed|unchanged");
            return 2;
        }
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        using var window = new Probe(args[0]);
        Application.Run(window);
        return 0;
    }

    private Probe(string mode)
    {
        _mode = mode;
        Text = $"Yomori input probe: {mode} {_run}";
        ClientSize = new Size(640, 360);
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
            7 => "focus", 8 => "blur", _ => null,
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
        Record("paint");
    }
}
