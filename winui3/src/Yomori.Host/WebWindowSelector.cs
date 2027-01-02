using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Yomori.Transport;
using Yomori.WebCapture;

namespace Yomori.Host;

// In-process only. A generation identifies a selection, never an approval or a grant to capture.
internal sealed record TargetWindowSelection(DedicatedWindowCaptureRequest Target,
    Func<CancellationToken, ValueTask<bool>> RecheckAsync, SelectionConfirmation? Choice = null)
{
    public override string ToString() => nameof(TargetWindowSelection);
}

internal static class WebWindowSelector
{
    // Optional Windows 19041 component. Never take a component path, hash or type from
    // the command line, a pipe, the current directory or the target account's settings.
    internal static Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureFrameSource?>? FrameFactory()
    {
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return null;
            string? native = Hash("SkydiveNativeHash");
            if (!ValidDigest(native) || !WebCaptureH264Encoder.IsAvailable(native)) return null;
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            if (!root.Name.Equals("server", StringComparison.OrdinalIgnoreCase) || root.Parent == null ||
                root.Attributes.HasFlag(FileAttributes.ReparsePoint) || root.Parent.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            var textures = LoadTextures();
            return (target, clock) => TargetSessionFrames.TryCreate(target, clock, textures, native);
        }
        catch (Exception) { return null; }
    }

    internal static bool ValidDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static string? Hash(string key) => typeof(WebWindowSelector).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().SingleOrDefault(a => a.Key == key)?.Value;

    // A private load context keeps the optional Windows SDK projections out of the
    // controller. Load the bytes that were actually hashed under a deny-write handle.
    internal static Func<DedicatedWindowCaptureRequest, WebCaptureClock, IWebCaptureTextureSource> LoadTextures()
    {
        var files = new Dictionary<string, FileStream>(StringComparer.Ordinal);
        void Verify(string directory, string name, string? digest)
        {
            if (!ValidDigest(digest) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException();
            string path = Path.Combine(directory, name + ".dll");
            var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            files.Add(name, file);
            if (file.Length is < 1024 or > 67108864 || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(digest!)))
                throw new InvalidDataException();
            file.Position = 0;
        }

        const string name = "Yomori.WebCapture.Windows";
        Assembly component;
        AssemblyLoadContext context;
        try
        {
            var dependencies = Path.Combine(AppContext.BaseDirectory, "webcapture");
            Verify(AppContext.BaseDirectory, name, Hash("WebCaptureWindowsHash"));
            foreach (var dependency in new[] { "WinRT.Runtime", "Microsoft.Windows.SDK.NET", "SharpGen.Runtime",
                "SharpGen.Runtime.COM", "Vortice.Mathematics", "Vortice.DirectX", "Vortice.DXGI", "Vortice.Direct3D11" })
                Verify(dependencies, dependency, Hash("WebCaptureDependency." + dependency));

            // Nothing from a partial or altered set may enter the process.
            context = new AssemblyLoadContext("Yomori.WindowPicker");
            foreach (var (key, file) in files)
                if (key != name && context.LoadFromStream(file).GetName().Name != key) throw new InvalidDataException();
            component = context.LoadFromStream(files[name]);
            if (component.GetName().Name != name) throw new InvalidDataException();
        }
        finally { foreach (var file in files.Values) file.Dispose(); }
        if (component.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion != LocalPipe.Build)
            throw new InvalidDataException();
        foreach (var dependency in component.GetReferencedAssemblies()) context.LoadFromAssemblyName(dependency);
        var type = component.GetType("Yomori.WebCapture.DedicatedWindowD3D11TextureSource", throwOnError: true)!;
        var constructor = type.GetConstructor([typeof(DedicatedWindowCaptureRequest), typeof(WebCaptureClock)]);
        if (constructor == null || !typeof(IWebCaptureTextureSource).IsAssignableFrom(type)) throw new InvalidDataException();
        return (target, clock) => (IWebCaptureTextureSource)constructor.Invoke([target, clock]);
    }

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not ["--select-web-window", var workspace, var channel, var host] ||
            !Guid.TryParse(workspace, out var id) || id == Guid.Empty || !WebObservationHostWire.ValidChannel(channel) ||
            !int.TryParse(host, out int controller) || controller <= 0 || controller == Environment.ProcessId) return 2;
        try
        {
            using var installation = File.Open(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var self = new SelectionProcess(Environment.ProcessId);
            // The operator specifies the controller PID. Pin it before opening the endpoint,
            // then verify the kernel-reported server process and session against that pin.
            using var peer = new SelectionProcess(controller);
            self.VerifySuitePeer(peer, peer.Session, peer.User);
            var hello = new SelectionHello(id, channel, self.Session, controller, self.Pid, LocalPipe.Build);
            using var opening = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var pipe = await SelectionProcess.ConnectAsync(hello.PipeName, opening.Token);
            if (SelectionProcess.PeerPid(pipe, peer.Session) != peer.Pid || !peer.Live) return 3;
            await LocalPipe.WriteAsync(pipe, hello, opening.Token);
            var offer = await WebTaskWire.ReadAsync<SelectionOffer>(pipe, opening.Token);
            if (!offer.Matches(hello) || !peer.Live || SelectionProcess.PeerPid(pipe, peer.Session) != peer.Pid) return 3;
            if (FrameFactory() is not { } create) return 3;
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            using var close = stop.Token.UnsafeRegister(static s => ((Stream)s!).Dispose(), pipe);
            try
            {
                var picker = new TargetWindowPicker(offer, self, stop);
                var selected = picker.PickAsync();
                byte[] ping = new byte[1];
                var first = pipe.ReadAsync(ping, stop.Token).AsTask();
                if (await Task.WhenAny(selected, first) != selected || first.IsCompleted) return 3;
                var choice = await selected;
                if (!peer.Live || !choice.Matches(offer) || !await picker.RecheckAsync(stop.Token)) return 3;
                await LocalPipe.WriteAsync(pipe, choice, stop.Token);
                stop.CancelAfter(TimeSpan.FromMinutes(10));
                var app = choice.Application;
                var target = new DedicatedWindowCaptureRequest(id, offer.Epoch, offer.GraphicsInstance, channel,
                    app.Title, app.Hwnd, app.ProcessId, self.Session, app.CreatedUtcTicks, offer.TargetGeneration,
                    app.Width, app.Height, true, stop.Token);
                if (!target.IsValid) return 3;
                return await FollowAsync(pipe, first, ping, new(target, picker.RecheckAsync, choice), () => peer.Live, stop,
                    (selection, stopped) => TargetFramePipe.RunAsync(controller, selection, create, stopped)) ? 0 : 3;
            }
            finally { await stop.CancelAsync(); }
        }
        catch (Exception) { return 3; }
    }

    internal static async Task<bool> FollowAsync(Stream pipe, Task<int> first, byte[] ping, TargetWindowSelection selection,
        Func<bool> alive, CancellationTokenSource stop, Func<TargetWindowSelection, CancellationToken, Task>? frames)
    {
        var ct = stop.Token;
        Task? serving = null;
        try
        {
            var next = first;
            byte number = 1;
            while (!ct.IsCancellationRequested)
            {
                if (serving != null && await Task.WhenAny(next, serving).WaitAsync(TimeSpan.FromSeconds(2), ct) == serving)
                    return false;
                if (await next.WaitAsync(TimeSpan.FromSeconds(2), ct) != 1 || (ping[0] & 127) != number ||
                    !alive() || !selection.Target.IsValid || !await selection.RecheckAsync(ct) || !alive()) return false;
                bool claimed = (ping[0] & 128) != 0;
                if (!claimed && serving != null) return false;
                if (claimed && serving == null)
                {
                    if (frames == null) return false;
                    serving = frames(selection, ct);
                    if (serving.IsCompleted) return false;
                }
                await pipe.WriteAsync(ping, ct);
                number = number == 127 ? (byte)1 : (byte)(number + 1);
                next = pipe.ReadAsync(ping, ct).AsTask();
            }
            return true;
        }
        finally
        {
            await stop.CancelAsync();
            if (serving != null) await serving;
        }
    }
}
