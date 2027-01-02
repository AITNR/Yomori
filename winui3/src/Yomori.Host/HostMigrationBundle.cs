using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Yomori.Host;

// The win-x64 publish job produces uncompressed .NET 8 bundles (format 6.0).
// Read only the apphost and its index. Never run a host or extract a bundle.
internal static class MigrationBundle
{
    internal const int MaxImageBytes = 256 * 1024 * 1024;
    private const int MaxEntries = 4096;
    private const int MaxStringBytes = 4096;
    private enum FileType : byte { Assembly = 1, NativeBinary = 2, DepsJson = 3, RuntimeConfigJson = 4 }
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] Signature = Convert.FromHexString(
        "8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE");

    private static (int End, long Header) ReadHost(MemoryStream image, string assembly)
    {
        using var pe = new PEReader(image, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        var coff = headers.CoffHeader;
        if (headers.PEHeader is not { Magic: PEMagic.PE32Plus } native || pe.HasMetadata ||
            coff.Machine != Machine.Amd64 || (coff.Characteristics & Characteristics.Dll) != 0 ||
            (coff.Characteristics & Characteristics.ExecutableImage) == 0 || native.SizeOfHeaders <= 0 ||
            headers.SectionHeaders.Length is < 1 or > 96) throw new InvalidDataException();

        int end = native.SizeOfHeaders;
        long? header = null;
        var target = Utf8.GetBytes(assembly + "\0");
        bool foundTarget = false;
        // The same signature may also occur in a bundled dependency. Only the
        // native image contains the authoritative apphost marker.
        foreach (var section in headers.SectionHeaders)
        {
            if (section.SizeOfRawData == 0) continue;
            if (section.PointerToRawData < native.SizeOfHeaders || section.SizeOfRawData < 0 ||
                section.SizeOfRawData > image.Length - section.PointerToRawData) throw new InvalidDataException();
            end = Math.Max(end, section.PointerToRawData + section.SizeOfRawData);
            var bytes = image.GetBuffer().AsSpan(section.PointerToRawData, section.SizeOfRawData);
            int slot = bytes.IndexOf(target);
            foundTarget |= slot == 0 || (slot > 0 && bytes[slot - 1] == 0);
            int marker = bytes.IndexOf(Signature);
            if (marker < 0) continue;
            if (marker < 8 || header != null || bytes[(marker + 1)..].IndexOf(Signature) >= 0)
                throw new InvalidDataException();
            header = BinaryPrimitives.ReadInt64LittleEndian(bytes[(marker - 8)..]);
        }
        if (!foundTarget || header == null) throw new InvalidDataException();
        return (end, header.Value);
    }

    // BinaryWriter strings have a 7-bit encoded byte length. Our limit needs
    // at most two bytes, so reject longer/noncanonical encodings before allocating.
    private static string ReadText(BinaryReader reader)
    {
        int length = reader.ReadByte();
        if (length >= 128)
        {
            int high = reader.ReadByte();
            if (high is 0 or >= 128) throw new InvalidDataException();
            length = (length & 127) | (high << 7);
        }
        if (length is <= 0 or > MaxStringBytes) throw new InvalidDataException();
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length || bytes.AsSpan().Contains((byte)0)) throw new InvalidDataException();
        return Utf8.GetString(bytes);
    }

    // Null means a genuine loose apphost (zero bundle pointer and no overlay).
    // A malformed or unsupported bundle must never fall back to a sibling DLL.
    internal static MemoryStream? OpenAssembly(MemoryStream image, string name, int maxAssemblyBytes)
    {
        string assembly = name + ".dll";
        var (end, header) = ReadHost(image, assembly);
        if (header == 0 && image.Length == end) return null;
        if (header <= end || header >= image.Length) throw new InvalidDataException();
        image.Position = header;
        using var reader = new BinaryReader(image, Utf8, leaveOpen: true);
        if (reader.ReadUInt32() != 6 || reader.ReadUInt32() != 0) throw new InvalidDataException();
        int count = reader.ReadInt32();
        if (count is < 3 or > MaxEntries) throw new InvalidDataException();
        _ = ReadText(reader); // bundle ID
        var deps = (reader.ReadInt64(), reader.ReadInt64());
        var config = (reader.ReadInt64(), reader.ReadInt64());
        // IncludeNativeLibrariesForSelfExtract includes NativeBinary entries.
        // Only BundleAllContent sets the legacy NetcoreApp3CompatMode header flag.
        if (reader.ReadUInt64() != 0) throw new InvalidDataException();

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ranges = new List<(long Start, long End)>(count);
        long offset = 0, length = 0;
        bool hasDeps = false, hasConfig = false;
        for (int i = 0; i < count; i++)
        {
            long start = reader.ReadInt64(), size = reader.ReadInt64(), compressed = reader.ReadInt64();
            var kind = (FileType)reader.ReadByte();
            if (start < end || size <= 0 || size > header - start || compressed != 0 ||
                kind is not (FileType.Assembly or FileType.NativeBinary or FileType.DepsJson or FileType.RuntimeConfigJson))
                throw new InvalidDataException();
            ranges.Add((start, start + size));
            string path = ReadText(reader).Replace('\\', '/');
            if (!paths.Add(path) || path.Split('/').Any(p => p.Length == 0 || p.EndsWith(' ') ||
                p.EndsWith('.') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) throw new InvalidDataException();
            string leaf = Path.GetFileName(path);
            if (leaf.Equals("Yomori.Host.dll", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("Yomori.Control.dll", StringComparison.OrdinalIgnoreCase))
            {
                if (path != assembly || kind != FileType.Assembly || size > maxAssemblyBytes) throw new InvalidDataException();
                (offset, length) = (start, size);
            }
            else if (kind == FileType.DepsJson)
            {
                if (path != name + ".deps.json" || (start, size) != deps) throw new InvalidDataException();
                hasDeps = true;
            }
            else if (kind == FileType.RuntimeConfigJson)
            {
                if (path != name + ".runtimeconfig.json" || (start, size) != config) throw new InvalidDataException();
                hasConfig = true;
            }
        }
        if (offset == 0 || !hasDeps || !hasConfig || image.Position != image.Length) throw new InvalidDataException();
        ranges.Sort();
        for (int i = 1; i < ranges.Count; i++)
            if (ranges[i].Start < ranges[i - 1].End) throw new InvalidDataException();
        return new MemoryStream(image.GetBuffer(), (int)offset, (int)length, writable: false);
    }
}
