using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Yomori.WebCapture;

// One instance per approved window. The source owns an ID3D11Texture2D reference through the
// synchronous Encode call. No pointer, device or parameter set is shared across observations.
public sealed class WebCaptureH264Encoder : IWebCaptureH264Encoder
{
    private readonly object _gate = new();
    private readonly DedicatedWindowCaptureRequest _target;
    private readonly WindowCodec _codec;
    private readonly WindowAccessUnit _units = new();
    private readonly byte[] _buffer;
    private ulong _sequence;
    private CaptureTimestamp _origin;
    private CaptureTimestamp _previous;
    private bool _requestIdr = true;

    internal static string LibraryPath => ResolveLibraryPath(AppContext.BaseDirectory, Environment.ProcessPath,
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name);

    // The bundled selector runs as <app>/server/Yomori.Host.exe. Only that exact apphost
    // uses the suite DLL one directory up. Select by identity, never by which file exists.
    internal static string ResolveLibraryPath(string baseDirectory, string? processPath, string? entryAssembly)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        if (entryAssembly == "Yomori.Host" && Path.GetFileName(directory).Equals("server", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(processPath, Path.Combine(directory, "Yomori.Host.exe"), StringComparison.OrdinalIgnoreCase))
            directory = Path.GetDirectoryName(directory)!;
        return Path.Combine(directory, "YomoriSkydive.dll");
    }

    // A preflight must not execute DLL initialization, start Media Foundation or reserve a GPU.
    // The constructor independently verifies the same file under a read lock before loading it.
    public static bool IsAvailable(string? nativeSha256) => IsAvailable(nativeSha256, LibraryPath);

    internal static bool IsAvailable(string? nativeSha256, string path)
    {
        try
        {
            using var file = VerifiedLibrary(path, nativeSha256);
            using var pe = new PEReader(file);
            if (!pe.PEHeaders.IsDll || pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 ||
                pe.PEHeaders.PEHeader?.ExportTableDirectory is not { Size: >= 40 } exports) return false;
            // IMAGE_EXPORT_DIRECTORY.NumberOfNames and AddressOfNames.
            var directory = pe.GetSectionData(exports.RelativeVirtualAddress).GetReader(0, 40);
            directory.Offset = 24;
            var count = directory.ReadInt32();
            if (count is < 3 or > 4096) return false;
            directory.Offset = 32;
            var names = pe.GetSectionData(directory.ReadInt32()).GetReader(0, count * 4);
            var required = new HashSet<string> { "sky_encode_window_v1", "sky_request_keyframe_v1", "sky_release" };
            for (var i = 0; i < count && required.Count != 0; i++)
            {
                var name = pe.GetSectionData(names.ReadInt32()).GetReader();
                var length = name.IndexOf(0);
                if (length is > 0 and <= 64) required.Remove(name.ReadUTF8(length));
            }
            return required.Count == 0;
        }
        catch (Exception) { return false; }
    }

    private static FileStream VerifiedLibrary(string path, string? sha256)
    {
        if (sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Missing native build hash.", nameof(sha256));
        var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (file.Length is < 1024 or > 67108864 || (File.GetAttributes(file.Name) & FileAttributes.ReparsePoint) != 0 ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(sha256)))
                throw new InvalidDataException("Native encoder verification failed.");
            file.Position = 0;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    // nativeSha256 comes from trusted build metadata. There is no search by bare DLL name
    // and no fallback to the old, downscaling sky_encode_live_v1 export.
    public WebCaptureH264Encoder(DedicatedWindowCaptureRequest target, string nativeSha256)
        : this(target, nativeSha256, LibraryPath) { }

    internal WebCaptureH264Encoder(DedicatedWindowCaptureRequest target, string nativeSha256, string libraryPath)
    {
        if (!WebCaptureValidation.IsValidWindow(target)) throw new ArgumentException("Invalid window.", nameof(target));
        _target = target;
        _codec = new WindowCodec(libraryPath, nativeSha256);
        _buffer = new byte[WebCaptureValidation.MaxAnnexBBytes];
    }

    public void RequestKeyFrame()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_codec.IsClosed, this);
            _target.Invalidated.ThrowIfCancellationRequested();
            _requestIdr = true;
        }
    }

    public EncodedVideoFrame Encode(DedicatedWindowTexture texture, ulong frameSequence, bool keyFrame)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_codec.IsClosed, this);
            _target.Invalidated.ThrowIfCancellationRequested();
            if (!WebCaptureValidation.IsValidTexture(texture, _target))
                throw new ArgumentException("Texture does not belong to this window.", nameof(texture));
            if (frameSequence <= _sequence) throw new ArgumentOutOfRangeException(nameof(frameSequence));
            var stamp = new CaptureTimestamp(texture.CaptureTimestampTicks, texture.CaptureTimestampUs,
                texture.CaptureTimestampFrequency);
            if (stamp.Microseconds > long.MaxValue / 10 || (_sequence != 0 && !AdvancesClock(stamp)))
                throw new ArgumentException("Invalid capture clock.", nameof(texture));

            try
            {
                var requireIdr = keyFrame || _requestIdr;
                var size = _codec.Encode(texture, requireIdr, _buffer);
                var bytes = _units.Read(_buffer.AsSpan(0, size), requireIdr, out var idr);
                var frame = new EncodedVideoFrame(_target.TargetGeneration, frameSequence, stamp.Ticks,
                    stamp.Microseconds, stamp.Frequency, _target.Width, _target.Height, idr, bytes);
                _target.Invalidated.ThrowIfCancellationRequested();
                if (_sequence == 0) _origin = stamp;
                _sequence = frameSequence;
                _previous = stamp;
                _requestIdr = false;
                return frame;
            }
            catch
            {
                // ProcessInput may have succeeded even when ProcessOutput or validation failed.
                // Do not send dependent pictures or reopen this generation on a different device.
                Dispose();
                throw;
            }
        }
    }

    private bool AdvancesClock(CaptureTimestamp stamp)
    {
        if (stamp.Frequency != _previous.Frequency || stamp.Ticks <= _previous.Ticks ||
            stamp.Microseconds <= _previous.Microseconds) return false;
        // WebCaptureClock truncates each sample to whole microseconds. The two elapsed times
        // must agree to within one microsecond even when the first sample was taken mid-tick.
        var elapsedTicks = (Int128)(stamp.Ticks - _origin.Ticks) * 1_000_000;
        var elapsedUs = (Int128)(stamp.Microseconds - _origin.Microseconds) * stamp.Frequency;
        return Int128.Abs(elapsedTicks - elapsedUs) < stamp.Frequency;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_codec.IsClosed) return;
            _codec.Dispose();
            Array.Clear(_buffer);
        }
    }

    private sealed class WindowCodec : SafeHandle
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int EncodeWindow(ref nint state, nint texture, long captureUs, int expectedWidth,
            int expectedHeight, [Out] byte[] destination, int capacity, out int size, out int width, out int height,
            out int stage);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Request(nint state);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Release(nint state);

        private readonly EncodeWindow _encode;
        private readonly Request _request;
        private readonly Release _release;
        private nint _state;

        internal WindowCodec(string path, string sha256) : base(0, true)
        {
            using var file = VerifiedLibrary(path, sha256);
            SetHandle(NativeLibrary.Load(file.Name, typeof(WebCaptureH264Encoder).Assembly, DllImportSearchPath.System32));
            try
            {
                _release = Export<Release>("sky_release");
                _request = Export<Request>("sky_request_keyframe_v1");
                _encode = Export<EncodeWindow>("sky_encode_window_v1");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private T Export<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, name));

        public override bool IsInvalid => handle == 0;

        internal int Encode(DedicatedWindowTexture texture, bool requireIdr, byte[] buffer)
        {
            if (requireIdr && _state != 0) Marshal.ThrowExceptionForHR(_request(_state));
            var hr = _encode(ref _state, texture.NativeTexture, texture.CaptureTimestampUs, texture.Width,
                texture.Height, buffer, buffer.Length, out var size, out var width, out var height, out var stage);
            if (hr != 0) throw new ExternalException($"Window H.264 encoding failed at stage {stage} (0x{hr:X8}).", hr);
            if (_state == 0 || stage != 0 || size < 5 || size > buffer.Length ||
                width != texture.Width || height != texture.Height)
                throw new InvalidDataException("Invalid native window frame.");
            return size;
        }

        protected override bool ReleaseHandle()
        {
            if (_state != 0) _release(_state);
            NativeLibrary.Free(handle);
            return true;
        }
    }
}
