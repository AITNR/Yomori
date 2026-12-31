using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Yomori.Services;

// A controller-owned, long-lived child. Viewer processes never own its control pipe.
// Its COM object remains disconnected. The D3D11 frames contain only test colours.
internal sealed class MediaProbe : IAsyncDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly Process _child;
    private int _sequence;
    private readonly HashSet<Guid> _issued = new();

    internal MediaProbe()
    {
        var id = Guid.NewGuid();
        _pipe = new NamedPipeServerStream(Name(id), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            _child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                ArgumentList = { "--media", id.ToString("N"), Environment.ProcessId.ToString() }
            }) ?? throw new InvalidOperationException("Cannot start media host");
        }
        catch { _pipe.Dispose(); throw; }
    }

    private static string Name(Guid id) => $"yomori-test-media-{id:N}";

    internal async Task ConnectAsync(CancellationToken ct)
    {
        await _pipe.WaitForConnectionAsync(ct);
        ProbeWire.CheckPeer(_pipe, _child, Environment.ProcessPath!);
        await ExpectAsync("media-ready", ct);
    }

    internal async Task<FrameOffer> PublishAsync(long mount, CancellationToken ct)
    {
        if (mount != ++_sequence) throw new InvalidDataException("Wrong viewer generation");
        await ProbeWire.WriteAsync(_pipe, new Hello(ProbeWire.Version, "publish"), ct);
        var offer = await ProbeWire.ReadAsync<FrameOffer>(_pipe, ct);
        if (offer.Producer != _child.Id || offer.Frame != mount || offer.Resource == Guid.Empty || !_issued.Add(offer.Resource))
            throw new InvalidDataException("Stale or foreign media grant");
        return offer;
    }

    internal async Task RetireAsync(bool dropped, CancellationToken ct)
    {
        await ProbeWire.WriteAsync(_pipe, new Hello(ProbeWire.Version, dropped ? "discard" : "return"), ct);
        await ExpectAsync("retired", ct);
    }

    private async Task ExpectAsync(string action, CancellationToken ct)
    {
        if (await ProbeWire.ReadAsync<Hello>(_pipe, ct) != new Hello(ProbeWire.Version, action))
            throw new InvalidDataException("Unexpected media response");
    }

    internal async Task VerifyShutdownAsync(CancellationToken ct)
    {
        _pipe.Dispose(); // The owner is still alive. Closing its control channel must suffice.
        await _child.WaitForExitAsync(ct);
        if (_child.ExitCode != 0 || _sequence != 4) throw new InvalidOperationException("Media shutdown failed");
        Console.WriteLine($"media pid={_child.Id} exited on owner pipe close after {_sequence} viewers");
    }

    public async ValueTask DisposeAsync()
    {
        _pipe.Dispose();
        using (_child)
        {
            if (!_child.HasExited && !_child.WaitForExit(3000)) _child.Kill();
            await _child.WaitForExitAsync();
        }
    }

    internal static async Task RunChildAsync(Guid id, int ownerPid)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var owner = Process.GetProcessById(ownerPid);
        using var pipe = new NamedPipeClientStream(".", Name(id), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(timeout.Token);
        ProbeWire.CheckPeer(pipe, owner, Environment.ProcessPath!);
        owner.Exited += (_, _) => timeout.Cancel();
        owner.EnableRaisingEvents = true;
        if (owner.HasExited) return;
        var temp = Directory.CreateTempSubdirectory("yomori-test-media-");
        try
        {
            FailureLog.Configure(temp.FullName, temp.FullName);
            await StaPump.RunAsync(pump => Serve(pump, pipe, timeout.Token), timeout.Token);
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void Serve(StaPump pump, Stream pipe, CancellationToken ct)
    {
        var control = MstscaxInterop.CreateControl(out var clsid, out _, Console.WriteLine);
        try
        {
            if (control is null) throw new InvalidOperationException("Cannot create disconnected mstscax control");
            int hr = start_device(0, out ulong luid);
            bool software = hr == unchecked((int)0x887A0004); // DXGI_ERROR_UNSUPPORTED
            if (software) hr = start_device(1, out luid);
            FrameOffer.Check(hr, "create D3D11 device");
            Console.WriteLine($"media pid={Environment.ProcessId} mstscax={clsid} disconnected D3D11={(software ? "WARP (no hardware)" : "hardware")} LUID={luid:X}");
            pump.Wait(ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "media-ready"), ct));
            for (int frame = 1; frame <= 4; frame++)
            {
                if (Receive() != "publish") throw new InvalidDataException("Expected a media request");
                CheckDisconnected();
                var offer = new FrameOffer(Environment.ProcessId, Guid.NewGuid(), frame, software, luid);
                FrameOffer.Check(publish_frame(offer.Name(), frame), "publish");
                pump.Wait(ProbeWire.WriteAsync(pipe, offer, ct));
                var action = Receive();
                if (action is not ("return" or "discard")) throw new InvalidDataException("Expected retirement");
                FrameOffer.Check(retire_frame(action == "discard" ? 1 : 0), "retire");
                CheckDisconnected();
                Console.WriteLine($"media frame={frame} {action} device healthy, mstscax disconnected");
                pump.Wait(ProbeWire.WriteAsync(pipe, new Hello(ProbeWire.Version, "retired"), ct));
            }
            try { Receive(); throw new InvalidDataException("Expected owner pipe close"); }
            catch (EndOfStreamException) { }
        }
        finally { if (control is not null) Marshal.FinalReleaseComObject(control); }

        string Receive()
        {
            var request = ProbeWire.ReadAsync<Hello>(pipe, ct);
            pump.Wait(request);
            var hello = request.GetAwaiter().GetResult();
            if (hello.Version != ProbeWire.Version) throw new InvalidDataException("Media protocol mismatch");
            return hello.Action;
        }

        void CheckDisconnected()
        {
            var state = MstscaxInterop.TryGet(control!, control!.GetType(), "Connected", Console.WriteLine);
            if (state is null || Convert.ToInt32(state) != 0) throw new InvalidOperationException("Unexpected mstscax state");
        }
    }

    [DllImport("HostSplitTexture.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern int start_device(int software, out ulong luid);
    [DllImport("HostSplitTexture.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern int publish_frame(string name, int frame);
    [DllImport("HostSplitTexture.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    private static extern int retire_frame(int dropped);
}
