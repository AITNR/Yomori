using Yomori.Services;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

foreach (var mode in new[] { "success", "down-false", "down-throw", "delay-throw", "up-false", "validate-throw", "both-fail" })
{
    var events = new List<string>();
    Exception? failure = null;
    try
    {
        await McpKeyPress.ExecuteAsync(down =>
        {
            events.Add(down ? "down" : "up");
            if (down && mode == "down-throw") throw new InvalidOperationException();
            return down ? mode != "down-false" && mode != "both-fail" : mode != "up-false" && mode != "both-fail";
        }, () =>
        {
            events.Add("validate");
            if (mode == "validate-throw") throw new InvalidOperationException();
            return Task.CompletedTask;
        }, milliseconds =>
        {
            Check(milliseconds == 650, "Queue hold must remain explicit");
            events.Add("hold");
            if (mode == "delay-throw") throw new OperationCanceledException();
            return Task.CompletedTask;
        });
    }
    catch (Exception error) { failure = error; }
    var expected = mode == "validate-throw" ? "validate"
        : mode is "down-false" or "down-throw" or "both-fail" ? "validate,down,up"
        : "validate,down,hold,up";
    Check(string.Join(',', events) == expected, mode + " sequence");
    Check((failure is null) == (mode == "success"), mode + " outcome");
    if (mode == "both-fail") Check(failure is AggregateException, "Preserve both failures");
}

var released = false;
var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var operation = McpKeyPress.ExecuteAsync(down => { if (!down) released = true; return true; },
    () => Task.CompletedTask, _ => hold.Task);
Check(!released && !operation.IsCompleted, "Must await the actual delay before releasing");
hold.SetResult(true);
await operation;
Check(released, "Release after delay");
Console.WriteLine("PASS 8 keyboard sequencing checks (no real input; queue admission only)");

var downReceipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var upReceipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var upStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var delayStarted = false;
var tap = McpKeyPress.ExecuteTrackedAsync(down =>
{
    if (down) return downReceipt.Task;
    upStarted.SetResult(true);
    return upReceipt.Task;
}, () => Task.CompletedTask, 80, ms =>
{
    Check(ms == 80, "Requested short hold");
    delayStarted = true;
    return Task.CompletedTask;
});
Check(!delayStarted && !tap.IsCompleted, "Must wait for down dispatch before timing hold");
downReceipt.SetResult(true);
await upStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
Check(delayStarted && !tap.IsCompleted, "Must wait for up dispatch before success");
upReceipt.SetResult(true);
await tap;

foreach (var mode in new[] { "down", "hold", "up", "validate", "invalid-duration" })
{
    var events = new List<string>();
    try
    {
        await McpKeyPress.ExecuteTrackedAsync(down =>
        {
            events.Add(down ? "down" : "up");
            return Task.FromResult(mode != (down ? "down" : "up"));
        }, () =>
        {
            events.Add("validate");
            return mode == "validate" ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
        }, mode == "invalid-duration" ? 0 : 80, _ =>
        {
            events.Add("hold");
            return mode == "hold" ? Task.FromException(new OperationCanceledException()) : Task.CompletedTask;
        });
        throw new Exception("Expected failure: " + mode);
    }
    catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or ArgumentOutOfRangeException)
    {
        var expected = mode switch
        {
            "invalid-duration" => "",
            "validate" => "validate",
            "down" => "validate,down,up",
            _ => "validate,down,hold,up",
        };
        Check(string.Join(',', events) == expected, mode + " tracked cleanup");
    }
}
Console.WriteLine("PASS 6 tracked keyboard sequencing checks (fake transport)");

long elapsed = 0;
var checks = 0;
await McpKeyPress.HoldAsync(120, () => { checks++; return Task.CompletedTask; }, CancellationToken.None,
    () => elapsed, (ms, _) => { elapsed += ms; return Task.CompletedTask; });
Check(elapsed == 120 && checks == 2, "Check periodically without extending requested hold");

foreach (var stop in new[] { true, false })
{
    long time = 0;
    var held = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseReceipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var cancelled = new CancellationTokenSource();
    Task Gesture() => McpKeyPress.ExecuteTrackedAsync(down =>
    {
        if (down) return Task.FromResult(true);
        releaseStarted.SetResult(true);
        return releaseReceipt.Task;
    }, () => Task.CompletedTask, 5000, milliseconds => McpKeyPress.HoldAsync(milliseconds,
        () => throw new InvalidOperationException("Simulated input lock"), cancelled.Token, () => time,
        (ms, ct) =>
        {
            time += ms;
            held.TrySetResult(true);
            return stop ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
        }));
    var gesture = Gesture();
    await held.Task.WaitAsync(TimeSpan.FromSeconds(2));
    if (stop) cancelled.Cancel();
    await releaseStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(time == 50 && !gesture.IsCompleted, "Interruption starts release promptly and awaits receipt");
    releaseReceipt.SetResult(true);
    try { await gesture; throw new Exception("Expected interruption"); }
    catch (OperationCanceledException) when (stop) { }
    catch (InvalidOperationException) when (!stop) { }
}
Console.WriteLine("PASS 3 hold timing and interruption checks (fake clock/transport)");

var desktopEvents = new List<(int Session, bool Down, ushort Scancode)>();
var timerWait = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
using (var desktop = new McpDesktopInput(
    (session, down, _, scancode, _) =>
    {
        desktopEvents.Add((session, down, scancode));
        return Task.FromResult(true);
    },
    async (_, ct) => await timerWait.Task.WaitAsync(ct)))
{
    var down1 = await desktop.KeyDownAsync("ch1", 7, 0x11, false, 1500, () => Task.CompletedTask);
    Check(desktop.ActiveCount == 1 && !string.IsNullOrEmpty(down1.PressId), "KeyDown must register active pressId");

    // Duplicate press on same session/scancode must be rejected without sending another key-down
    try
    {
        await desktop.KeyDownAsync("ch1", 7, 0x11, false, 1500, () => Task.CompletedTask);
        throw new Exception("Expected duplicate key_down rejection");
    }
    catch (InvalidOperationException) { }
    Check(desktopEvents.Count == 1, "Duplicate key_down must not emit extra transport event");

    var up1 = await desktop.KeyUpAsync(down1.PressId);
    Check(up1.Found && up1.DispatchVerified && !up1.AutoReleased && desktop.ActiveCount == 0, "Explicit KeyUp must release");
    Check(desktopEvents.SequenceEqual(new[] { (7, true, (ushort)0x11), (7, false, (ushort)0x11) }), "KeyDown/KeyUp session pairing");

    // Auto-release on timeout must target original session (session 7), even if caller later reconnects on another session
    desktopEvents.Clear();
    var down2 = await desktop.KeyDownAsync("ch1", 7, 0x1E, false, 200, () => Task.CompletedTask);
    var down3 = await desktop.KeyDownAsync("ch1", 7, 0x20, false, 6000, () => Task.CompletedTask);
    Check(desktop.ActiveCount == 2, "Two distinct keys held simultaneously");
    var relAll = await desktop.ReleaseAllAsync("ch1");
    Check(relAll.Released == 2 && relAll.Unconfirmed == 0 && desktop.ActiveCount == 0, "ReleaseAll releases all held keys on original session");
    var lateUp = await desktop.KeyUpAsync(down2.PressId);
    Check(!lateUp.Found && lateUp.AutoReleased, "Late KeyUp after ReleaseAll reports already released");
}
Console.WriteLine("PASS 6 McpDesktopInput key_down/key_up/release_all state machine checks");
