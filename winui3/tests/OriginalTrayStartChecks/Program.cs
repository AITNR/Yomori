using Yomori;
using Yomori.Host;

static void Check(bool pass, string reason)
{
    if (!pass) throw new InvalidOperationException(reason);
}

var host = new HostState();
var workspace = Guid.NewGuid();
var epoch = host.Position.Epoch;
string id = workspace.ToString("N"), tag = epoch.ToString("N"), zero = Guid.Empty.ToString("N");
var click = host.ReadTrayStartReview()!;
Check(click() == epoch && click() == null, "single click only");
host.BusyGate(true);
Check(host.ReadTrayStartReview() == null, "nonblocking menu");
host.BusyGate(false);
click = host.ReadTrayStartReview()!;
host.BusyGate(true);
Check(click() == null, "nonblocking click");
host.BusyGate(false);
Check(click() == null, "busy click consumed");
foreach (Action<HostState> change in new Action<HostState>[] {
    h => h.ExitBusy = true, h => h.ShutdownPending = true, h => h._maintenance = true,
    h => h._autoExit = 1, h => h._autoClosing = 1, h => h._config.WizardPending = true, h => h._allowLocal = false })
{
    var h = new HostState();
    var old = h.ReadTrayStartReview()!;
    change(h);
    Check(old() == null && h.ReadTrayStartReview() == null, "lost eligibility");
}
foreach (Action<HostState> change in new Action<HostState>[] {
    h => h.Position = new(Guid.NewGuid(), 1), h => h.Position = new(h.Position.Epoch, 2),
    h => h.Today = h.Today.AddDays(1), h => h._config.Version = "changed" })
{
    var h = new HostState();
    var old = h.ReadTrayStartReview()!;
    change(h);
    Check(old() == null && h.ReadTrayStartReview()!() == h.Position.Epoch, "changed menu snapshot");
}
var remote = new HostState { _allowLocal = false, _agent = new() };
Check(remote.ReadTrayStartReview()!() == remote.Position.Epoch, "manual agent permission");

Check(StartupRouting.TryParseDesktop(["--host-workspace", id, "--review-today", tag], out var review) &&
    review == new DesktopActivation(workspace, ReviewEpoch: epoch), "review arguments");
foreach (var intent in new DesktopActivation[] { default, new(Legacy: true), new(workspace), new(workspace, epoch), review })
{
    byte[] packet = intent.Encode();
    Check(packet.Length == 34 && DesktopActivation.TryDecode(packet, out var decoded) && decoded == intent, "roundtrip");
}
foreach (var invalid in new DesktopActivation[] { new(ReviewEpoch: epoch), new(workspace, epoch, ReviewEpoch: epoch),
    new(workspace, Legacy: true, ReviewEpoch: epoch), new(workspace, ReviewEpoch: Guid.Empty) })
{
    try { invalid.Encode(); throw new InvalidOperationException("ambiguous review"); }
    catch (ArgumentException) { }
}
foreach (string[] argsCase in new string[][] {
    ["--review-today", tag], ["--host-workspace", id, "--review-today"], ["--host-workspace", id, "--review-today", zero],
    ["--host-workspace", zero, "--review-today", tag], ["--host-workspace", id, "--review-today", epoch.ToString("D")],
    ["--host-workspace", id, "--review-today", tag, "--show-run", tag], ["--host-workspace", id, "--start", tag] })
    Check(!StartupRouting.TryParseDesktop(argsCase, out _), "invalid review arguments");
foreach (var offset in new[] { 2, 18 })
{
    byte[] packet = review.Encode();
    Check(packet[1] == 4, "separate review intent");
    Array.Clear(packet, offset, 16);
    Check(!DesktopActivation.TryDecode(packet, out _), "missing binding or epoch");
}
await MainWindow.CheckReviews(epoch, Check);
Console.WriteLine("Tray review checks passed.");

namespace Yomori.Host
{
    internal sealed partial class HostState
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        internal void BusyGate(bool held) { if (held) _gate.Wait(); else _gate.Release(); }
        internal Yomori.Contracts.Cursor Position = new(Guid.NewGuid(), 1);
        internal DateOnly Today = new(2026, 1, 1);
        internal bool ExitBusy, ShutdownPending, _maintenance, _allowLocal = true;
        internal long? _autoExit, _autoClosing;
        internal (string Version, bool WizardPending) _config = ("original", false);
        internal object? _agent;
    }
}
