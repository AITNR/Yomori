namespace WebInputWindowChecks;

// Synthetic values only. No Form, HWND, native calls, transport or message pump.
internal static class SelfTest
{
    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }

    private static nint Pack(int x, int y) => unchecked((x & 0xffff) | (y << 16));

    internal static int Run()
    {
        try
        {
            foreach (var (dpi, left, top) in new[] { (96, 1, 31), (120, 2, 39), (144, 2, 47), (192, 3, 61) })
            {
                // Vary non-client offsets and client parity without rescaling the message coordinates.
                int extra = dpi == 120 ? 1 : 0;
                var s = new Surface(new(800 + left * 2, 480 + top + 1), new(left, top, 800 + extra, 480 + extra), dpi);
                Check(s.Valid, "frame geometry");
                CheckPoints(s, extra);
                CheckDragAndRelease(s);
                CheckErrors(s);
                Console.WriteLine($"PASS {dpi} DPI | 9 exact points, drag, releases, isolation, negative cases");
            }
            var min = new Surface(new(64, 64), new(0, 0, 64, 64), 96);
            Check(min.Valid && (min with { Frame = new(8192, 8192) }).Valid, "W4 limits");
            foreach (Size invalid in new Size[] { new(62, 64), new(64, 65), new(65, 64), new(64, 8194), new(8194, 64) })
                Check(!(min with { Frame = invalid }).Valid, "W4 odd or out-of-range frame");
            Check(!(min with { Client = new(1, 0, 64, 64) }).Valid, "client outside frame");
            Console.WriteLine("PASS W4 geometry | offline model only, no windows or input");
            return 0;
        }
        catch (InvalidOperationException error)
        {
            Console.Error.WriteLine($"FAIL {error.Message}");
            return 1;
        }
    }

    private static void CheckPoints(Surface s, int extra)
    {
        var a = new InputRecord();
        var b = new InputRecord();
        int i = 0;
        foreach (int y in new[] { 0, 240, 479 + extra })
        foreach (int x in new[] { 0, 400, 799 + extra })
        {
            Point target = s.Target(i);
            Check(target == new Point(x, y), "client pixel scaled twice");
            Check(s.FramePoint(target) == new Point(s.Client.Left + x, s.Client.Top + y), "frame offset");
            a.Observe(s, 0x201, 1, Pack(x, y));
            a.Observe(s, 0x202, 0, Pack(x, y));
            Check(a.Hits[i++] == 1, "exact hit");
        }
        Check(a is { Received: 18, Downs: 9, Ups: 9, Releases: 9, Errors: 0, Misses: 0, Held: Button.None }, "nine clicks");
        Check(b.Received == 0 && b.Hits.Sum() == 0 && !b.Recent.Any(), "other instance received input");
        b.Observe(s, 0x200, 0, Pack(1, 1));
        Check(b.Received == 1 && b.Moves == 1 && a.Received == 18, "single stray move must break zero");
    }

    private static void CheckDragAndRelease(Surface s)
    {
        var a = new InputRecord();
        a.Observe(s, 0x100, 16, 0);
        a.Observe(s, 0x204, 6, Pack(0, 0));
        a.Observe(s, 0x200, 6, Pack(12, 47));
        a.Observe(s, 0x200, 6, Pack(400, 240));
        a.Observe(s, 8, 0, 0); // WM_KILLFOCUS is not a release.
        Check(a.Held == (Button.Shift | Button.Right) && a.Releases == 0, "held after focus loss");
        a.Observe(s, 0x205, 4, Pack(400, 240));
        Check(a.Held == Button.Shift && a.Releases == 1, "primary released first");
        a.Observe(s, 0x101, 16, 0);
        Check(a is { Received: 6, Downs: 2, Ups: 2, Moves: 2, DragMoves: 2, Drags: 1, Releases: 2,
            Held: Button.None, Errors: 0 } && a.Hits.Sum() == 0, "drag is not a click");
        a.Observe(s, 0x205, 0, Pack(400, 240));
        a.Observe(s, 0x101, 16, 0);
        Check(a is { Ups: 4, Releases: 2, UnpairedUps: 2, Errors: 2 }, "duplicate button and modifier releases");

        var key = new InputRecord();
        key.Observe(s, 0x100, 16, 0);
        key.Observe(s, 0x100, 65, 12345);
        key.Observe(s, 0x102, 65, 12345); // WM_CHAR is never recorded.
        key.Observe(s, 0x101, 16, 0);
        Check(key.Errors == 1 && key.Releases == 0, "wrong release order");
        key.Observe(s, 0x101, 65, 12345);
        key.Observe(s, 0x101, 16, 0);
        Check(key is { Received: 5, Releases: 2, Held: Button.None } &&
            key.Recent.ElementAt(1) == "#2  Key down" && key.Recent.ElementAt(3) == "#4  Key up", "anonymous key pair");
    }

    private static void CheckErrors(Surface s)
    {
        var a = new InputRecord();
        foreach (var (x, y) in new[] { (-1, 0), (0, -1), (s.Client.Width, 0), (0, s.Client.Height) })
            a.Observe(s, 0x201, 1, Pack(x, y));
        Check(a is { Errors: 4, Received: 4, Held: Button.None } && a.Hits.Sum() == 0, "signed client bounds");
        a.Observe(s, 0x201, 1, Pack(401, 240));
        a.Observe(s, 0x202, 0, Pack(401, 240));
        Check(a.Misses == 1 && a.Hits.Sum() == 0, "one-pixel miss");
        // A frame-space point delivered as a client-space point must not light the center.
        var wrong = s.FramePoint(new Point(400, 240));
        a.Observe(s, 0x204, 2, Pack(wrong.X, wrong.Y));
        a.Observe(s, 0x205, 0, Pack(wrong.X, wrong.Y));
        Check(a.Misses == 2 && a.Hits.Sum() == 0, "non-client offset applied twice");
        a.Observe(s, 0x201, 1, Pack(0, 0));
        a.Observe(s, 0x200, 0, Pack(55, 42));
        a.Observe(s, 0x202, 0, Pack(0, 1));
        Check(a is { Errors: 6, Releases: 2, Held: Button.Left, DragMoves: 0 }, "missing button flag and wrong release pixel");
    }
}
