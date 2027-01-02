using System.Text.Json;
using Yomori.Host;
using Yomori.Transport;
using static Yomori.Transport.InputHostSignal;

// Only the paired test apphost calls this entry. Its private, inherited stdio
// carries selection metadata and assertions, never an input command or reply.
public static class PairedInputHost
{
    public static Task RunAsync(Guid workspace, Guid epoch, int bridge, CancellationToken ct) =>
        Checks.PairedAsync(workspace, epoch, bridge, ct);
}

internal static partial class Checks
{
    internal static async Task PairedAsync(Guid workspace, Guid epoch, int bridge, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(1, 1);
        var target = new Target(new("paired", workspace, epoch), stop.Token);
        using var claim = target.Selections.Claim(target.Window) ?? throw new InvalidDataException();
        var coordinator = target.Coordinator(gate);
        var listening = WebInputHostPipe.ListenAsync(workspace, epoch, coordinator, stop.Token);
        Task? selector = null;
        var left = new InputHostIntent(2, 0, false);
        bool held = false, released = false, verified = false;
        var operation = Guid.Empty;
        try
        {
            Console.WriteLine(JsonSerializer.Serialize(new Scene(target.Binding.Window, target.Window.Display.Binding)));
            while (await Console.In.ReadLineAsync(ct) is { } line)
            {
                if (line == "stop") { Check(verified, "final no-replay check"); break; }
                using var doc = JsonDocument.Parse(line);
                var msg = doc.RootElement;
                var step = msg.GetProperty("step").GetString();
                if (step == "bind")
                {
                    var review = msg.GetProperty("review").Deserialize<FrameReview>()!;
                    Check(selector == null && review.Fresh, "fresh W4 review");
                    selector = await target.BindAsync(bridge, review, stop.Token);
                }
                else if (step == "publish")
                {
                    var header = msg.GetProperty("header").Deserialize<FrameHeader>();
                    target.Frames.Published(header);
                    Check(target.Frames.Contains(new(Guid.Empty, (long)header.Sequence, header.Ticks, header.Ticks)),
                        "published original capture header");
                }
                else
                {
                    await gate.WaitAsync(ct);
                    try
                    {
                        switch (step)
                        {
                            case "pending":
                                Check(coordinator.Occupied && target.Reservation != null && !target.Marked, "reserved");
                                break;
                            case "armed":
                                operation = msg.GetProperty("operation").GetGuid();
                                Check(operation != Guid.Empty && target.Reservation == operation && !target.Marked,
                                    "approved operation without delivery");
                                break;
                            case "held":
                                Check(!held && coordinator.Occupied && target.Marked && target.Reservation == operation,
                                    "original operation held");
                                target.Expect(left, new InputHostSignal(1, Down, 632, 329));
                                held = true;
                                break;
                            case "released":
                                Check(held && !released, "release after hold");
                                target.Expect(left, new InputHostSignal(2, Up, 632, 329));
                                released = true;
                                goto case "idle";
                            case "quiet":
                                Check(released, "verified after release");
                                verified = true;
                                goto case "idle";
                            case "idle":
                                Check(!coordinator.Occupied && target.Reservation == null && !target.Marked && !target.Frozen,
                                    "virtual target idle");
                                break;
                            default: throw new InvalidDataException();
                        }
                        target.Empty();
                    }
                    finally { gate.Release(); }
                }
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    Step = step, DownAt = Interlocked.Read(ref target.DownAt), UpAt = Interlocked.Read(ref target.UpAt),
                    Downs = Volatile.Read(ref target.Downs), Ups = Volatile.Read(ref target.Ups)
                }));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await listening.WaitAsync(Timeout);
            if (selector != null) await selector.WaitAsync(Timeout);
        }
        target.Empty(); // Teardown, endpoint EOF and watchdog cannot release a second time.
    }
}
