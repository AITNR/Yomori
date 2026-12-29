using Yomori.Services;

internal static class PreviewStallChecks
{
    internal static void Run()
    {
        const long start = 100_000;
        Require(!PreviewStallDetector.IsFresh(start - 1, start, start), "cached frame predating request");
        Require(!PreviewStallDetector.IsFresh(start + 10, start, start + 5), "future-dated frame");
        Require(!PreviewStallDetector.IsFresh(start, start, start + 1_501), "stale WGC frame");
        Require(PreviewStallDetector.IsFresh(start + 50, start, start + 800), "fresh WGC frame");
        Require(!PreviewStallDetector.IsFresh(start + 2_999, start, start + 3_000), "expired request");

        Require(!PreviewStallDetector.IsFreshPaint(50, 50, 40, 200, 100, 0), "cached FreeRDP first repaint");
        Require(!PreviewStallDetector.IsFreshPaint(51, 50, 51, 200, 100, 0), "same paint already presented");
        Require(!PreviewStallDetector.IsFreshPaint(51, 50, 40, 90, 100, 0), "native paint before request");
        Require(PreviewStallDetector.IsFreshPaint(51, 50, 40, 200, 100, 30), "new native paint");
        Require(!PreviewStallDetector.IsFreshDirectSlot(10, 14, 3), "old ready GPU slots not drained");
        Require(!PreviewStallDetector.IsFreshDirectSlot(10, 10, 4), "heartbeats and presents without publication");
        Require(!PreviewStallDetector.IsFreshDirectSlot(10, 4, 4), "GPU publisher generation reset");
        Require(PreviewStallDetector.IsFreshDirectSlot(10, 14, 4), "verified advanced direct slot");
        var bgra = new byte[512 * 100];
        for (var y = 0; y < 100; y++)
        for (var x = 0; x < 100; x++) bgra[y * 512 + x * 4 + 2] = 255;
        Require(PreviewStallDetector.SampleCpu(bgra, 100, 100, 512) is { } software &&
            software.Length == 4096 && Array.TrueForAll(software, x => x == 76), "FreeRDP BGRA software format and padded stride");
        Require(PreviewStallDetector.SampleCpu(bgra, 100, 100, 399) is null, "invalid software stride");

        var still = new PreviewStallDetector();
        for (var ms = 0; ms <= 70_000; ms += 5_000)
        {
            Require(still.Observe(Frame(start + ms)) == (ms == 60_000), "sixty seconds, once only");
            Require(still.HasObservation && still.IsStalled == (ms >= 60_000),
                "continuous picture state is retained separately from one-shot alert");
        }
        still.Interrupt();
        Require(!still.HasObservation && !still.IsStalled && still.ObservedMs == 0,
            "missing picture evidence clears observation but is not another alert");

        var longer = new PreviewStallDetector(180);
        for (var ms=0; ms <= 185_000; ms+=5_000)
            Require(longer.Observe(Frame(start+ms)) == (ms == 180_000), "configured 180s threshold");
        var boundary = Frame(start);
        for (int y=0;y<16;y++) for (int x=0;x<16;x++) boundary.Luma[y*64+x]+=4;
        Require(PreviewStallDetector.CountStable(Frame(start).Luma, boundary.Luma)==16, "inclusive 1024");
        boundary.Luma[0]++;
        Require(PreviewStallDetector.CountStable(Frame(start).Luma, boundary.Luma)==15, "1025 is unstable");
        foreach (var moving in new[] {4,5})
        {
            var d = new PreviewStallDetector();
            for (var ms=0;ms<=60_000;ms+=5_000)
            {
                var sample = Frame(start+ms);
                if (ms!=0) for (var i=0;i<moving;i++)
                    for (var y=0;y<16;y++) for (var x=0;x<16;x++)
                        sample.Luma[(i/4*16+y)*64+i%4*16+x]=180;
                Require(d.Observe(sample) == (moving==4 && ms==60_000), "four vs five moving tiles");
            }
        }
        var interrupted = new PreviewStallDetector();
        for (var ms = 0; ms < 60_000; ms += 5_000)
            Require(!interrupted.Observe(Frame(start + ms)), "no early alert");
        Require(!interrupted.Observe(Frame(start + 55_000)), "same frame cannot complete the run");
        interrupted.Interrupt();
        for (var ms = 60_000; ms <= 120_000; ms += 5_000)
            Require(interrupted.Observe(Frame(start + ms)) == (ms == 120_000), "missing frame resets time");

        foreach (var gap in new[]{8000,8001})
        {
            var d = new PreviewStallDetector();
            for (var ms=0;ms<=55_000;ms+=5000) Require(!d.Observe(Frame(start+ms)), "gap setup");
            Require(d.Observe(Frame(start+55_000+gap))==(gap==8000), "inclusive 8000ms continuity boundary");
        }
        var drift=new PreviewStallDetector();
        for (var ms=0;ms<=120_000;ms+=5_000)
            Require(!drift.Observe(Frame(start+ms,value:(byte)(40+ms/5000))),"slow drift is compared to the original baseline");
        var changedAt55=new PreviewStallDetector();
        for (var ms=0;ms<=115_000;ms+=5_000)
            Require(changedAt55.Observe(Frame(start+ms,value:(byte)(ms<55_000?40:200)))==(ms==115_000),"scene change at 55 seconds resets accumulated time");

        var changedSource = new PreviewStallDetector();
        for (var ms = 0; ms <= 55_000; ms += 5_000)
            Require(!changedSource.Observe(Frame(start + ms)), "no early alert before resize");
        Require(!changedSource.Observe(Frame(start + 60_000, revision: 1)), "resize/rebind resets");
        Require(!changedSource.Observe(Frame(start + 75_000, revision: 1)), "loss of fresh frames resets");
        Require(!changedSource.Observe(Frame(start + 80_000, value: 0, revision: 1)), "black frame is not evidence");

        var hud = new PreviewStallDetector();
        for (var ms = 0; ms <= 60_000; ms += 5_000)
        {
            var frame = Frame(start + ms);
            if (ms % 10_000 != 0)
            {
                for (var y = 0; y < PreviewStallDetector.Tile; y++)
                for (var x = 0; x < PreviewStallDetector.Tile; x++)
                    frame.Luma[y * PreviewStallDetector.Side + x] = 200;
            }
            Require(hud.Observe(frame) == (ms == 60_000), "small HUD motion does not mask idle scene");
        }
        for (var ms = 65_000; ms <= 125_000; ms += 5_000)
            Require(hud.Observe(Frame(start + ms, value: 100)) == (ms == 125_000), "motion rearms the alert");
    }

    private static PreviewStallSample Frame(long ms, byte value = 48, int revision = 0)
    {
        var pixels = new byte[PreviewStallDetector.Side * PreviewStallDetector.Side];
        Array.Fill(pixels, value);
        return new(revision, 1920, 1080, ms, pixels);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Preview stall check failed: {message}.");
    }
}
