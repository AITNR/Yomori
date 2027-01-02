using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using static Yomori.Host.MigrationStorage;

namespace Yomori.Host;

// No DLL from an input archive is loaded, and no path from a ZIP is used for extraction.
// A trusted digest must come from the independent release record, never from the ZIP itself.
internal sealed record MigrationPackage(string Sha256, bool Monolith, SortedDictionary<string, string> Manifest)
{
    private static MigrationConflict Incompatible() => new("回退包不完整、版本不兼容或含旧工作区界面。请核对原版 WinUI 的完整绿色包和发布摘要。");
    private const int MaxAssemblyBytes = 64 * 1024 * 1024;

    private static MemoryStream ReadImage(ZipArchiveEntry entry, int limit)
    {
        if (entry.Length <= 0 || entry.Length > limit) throw Incompatible();
        var bytes = new byte[(int)entry.Length];
        using var input = entry.Open();
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw Incompatible();
        return new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: true);
    }

    private static (HashSet<string> Types, string Build) Inspect(ZipArchiveEntry entry, string name)
    {
        using var data = ReadImage(entry, MaxAssemblyBytes);
        return Inspect(data, name);
    }

    private static (HashSet<string> Types, string Build) InspectBackend(ZipArchiveEntry executable,
        ZipArchiveEntry? loose, string name)
    {
        using var image = ReadImage(executable, MigrationBundle.MaxImageBytes);
        using var assembly = MigrationBundle.OpenAssembly(image, name, MaxAssemblyBytes);
        if (assembly != null && loose == null) return Inspect(assembly, name);
        if (assembly == null && loose != null) return Inspect(loose, name);
        throw Incompatible();
    }

    private static (HashSet<string> Types, string Build) Inspect(Stream data, string name)
    {
        using var reader = new PEReader(data);
        if (!reader.HasMetadata) throw Incompatible();
        var metadata = reader.GetMetadataReader();
        if (!metadata.IsAssembly) throw Incompatible();
        var assembly = metadata.GetAssemblyDefinition();
        if (metadata.GetString(assembly.Name) != name) throw Incompatible();
        var types = new HashSet<string>(StringComparer.Ordinal);
        foreach (var handle in metadata.TypeDefinitions)
        {
            var type = metadata.GetTypeDefinition(handle);
            var typeName = metadata.GetString(type.Name);
            if (typeName == "OfflineTransfer")
            {
                var owner = type.GetDeclaringType();
                if (owner.IsNil) continue;
                var outer = metadata.GetTypeDefinition(owner);
                if (!outer.GetDeclaringType().IsNil || metadata.GetString(outer.Namespace) != "Yomori.Host" ||
                    metadata.GetString(outer.Name) != "MigrationStore") continue;
            }
            if (typeName == "HostMigrationMode" && (!type.GetDeclaringType().IsNil ||
                metadata.GetString(type.Namespace) != "Yomori.Host")) continue;
            types.Add(typeName);
            if (typeName != "CalendarDocument") continue;
            foreach (var fieldHandle in type.GetFields())
            {
                var field = metadata.GetFieldDefinition(fieldHandle);
                if (metadata.GetString(field.Name) != "CurrentSchemaVersion" || field.GetDefaultValue().IsNil) continue;
                var value = metadata.GetConstant(field.GetDefaultValue());
                if (value.TypeCode == ConstantTypeCode.Int32 && metadata.GetBlobReader(value.Value).ReadInt32() == 2)
                    types.Add("CalendarDocument:V2");
            }
        }
        string? build = null;
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            var kind = metadata.GetTypeReference((TypeReferenceHandle)parent);
            if (metadata.GetString(kind.Name) != "AssemblyInformationalVersionAttribute" ||
                metadata.GetString(kind.Namespace) != "System.Reflection") continue;
            var value = metadata.GetBlobReader(attribute.Value);
            if (build != null || value.ReadUInt16() != 1 || value.ReadSerializedString() is not { Length: > 0 } version ||
                string.IsNullOrWhiteSpace(version)) throw Incompatible();
            build = version;
        }
        return (types, build ?? throw Incompatible());
    }

    internal static MigrationPackage Check(string? portable, string? trusted)
    {
        if (portable == null || trusted is not { Length: 64 } || !trusted.All(char.IsAsciiHexDigit) ||
            !Path.IsPathFullyQualified(portable) || !Same.Equals(Path.GetExtension(portable), ".zip")) throw Incompatible();
        using var file = Open(portable);
        string hash = Convert.ToHexString(SHA256.HashData(file));
        if (!Same.Equals(hash, trusted)) throw new MigrationConflict("绿色包与独立发布记录的 SHA-256 不一致，未切换。" );
        file.Position = 0;
        try { return CheckArchive(file, hash); }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException or BadImageFormatException
            or ArgumentException or OverflowException or InvalidOperationException)
        {
            throw Incompatible();
        }
    }

    private static MigrationPackage CheckArchive(Stream file, string hash)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var entries = new Dictionary<string, ZipArchiveEntry>(Same);
        string? root = null;
        foreach (var entry in zip.Entries)
        {
            string[] parts = entry.FullName.Split('/');
            if (parts.Length < 2 || parts.Any(p => p is "" or "." or ".." || p.EndsWith(' ') || p.EndsWith('.') ||
                p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000) throw Incompatible();
            root ??= parts[0];
            string key = string.Join('/', parts.Skip(1));
            if (root != parts[0] || !entries.TryAdd(key, entry)) throw Incompatible();
            // A second copy under another path is not evidence for either role.
            string leaf = parts[^1];
            if ((Same.Equals(leaf, "Yomori.Host.dll") || Same.Equals(leaf, "Yomori.Host.exe")) &&
                !Same.Equals(key, "server/" + leaf)) throw Incompatible();
            if ((Same.Equals(leaf, "Yomori.Control.dll") || Same.Equals(leaf, "Yomori.Control.exe")) &&
                !Same.Equals(key, "client/" + leaf)) throw Incompatible();
        }
        ZipArchiveEntry Required(string key) => entries.TryGetValue(key, out var entry) && entry.Length > 0 ? entry : throw Incompatible();
        Required("Yomori.exe");
        Required("Yomori.runtimeconfig.json");
        Required("Yomori.deps.json");
        if (!entries.Keys.Any(p => p.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)) || entries.ContainsKey("config.json")) throw Incompatible();
        var app = Inspect(Required("Yomori.dll"), "Yomori");
        if (!app.Types.Contains("MainWindow") || app.Types.Contains("WorkspaceWindow")) throw Incompatible();
        bool mono = !entries.Keys.Any(key => key.StartsWith("server/", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("client/", StringComparison.OrdinalIgnoreCase));
        var data = entries.ContainsKey("Yomori.Shared.Windows.dll") ? Inspect(Required("Yomori.Shared.Windows.dll"), "Yomori.Shared.Windows") : app;
        if (data.Build != app.Build || !data.Types.IsSupersetOf(new[] { "CalendarStore", "CalendarDocument:V2", "CalendarRun", "CalendarBinding",
            "CalendarSlot", "CalendarQueue", "CalendarEntry", "ConfigManager", "LegacyQueueRetirement" })) throw Incompatible();
        if (mono)
        {
            if (app.Types.Contains("HostSession") || app.Types.Contains("HostMigration") ||
                !app.Types.Contains("MainViewModel")) throw Incompatible();
        }
        else
        {
            entries.TryGetValue("server/Yomori.Host.dll", out var hostDll);
            entries.TryGetValue("client/Yomori.Control.dll", out var controlDll);
            if ((hostDll == null) != (controlDll == null)) throw Incompatible();
            if (hostDll == null && (entries.ContainsKey("server/Yomori.Host.deps.json") ||
                entries.ContainsKey("server/Yomori.Host.runtimeconfig.json") ||
                entries.ContainsKey("client/Yomori.Control.deps.json") ||
                entries.ContainsKey("client/Yomori.Control.runtimeconfig.json"))) throw Incompatible();
            var host = InspectBackend(Required("server/Yomori.Host.exe"), hostDll, "Yomori.Host");
            var client = InspectBackend(Required("client/Yomori.Control.exe"), controlDll, "Yomori.Control");
            if (!app.Types.Contains("HostMigration") || !host.Types.Contains("HostMigrationMode") ||
                !host.Types.Contains("OfflineTransfer") || host.Build != app.Build || client.Build != app.Build) throw Incompatible();
        }
        var manifest = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, entry) in entries)
        {
            using var input = entry.Open();
            manifest.Add(path, Convert.ToHexString(SHA256.HashData(input)));
        }
        return new(hash, mono, manifest);
    }

    internal void VerifyInstalled(string root)
    {
        if (Monolith) throw Incompatible();
        foreach (var (name, expected) in Manifest)
        {
            using var input = Open(Path.Combine(root, name));
            if (Convert.ToHexString(SHA256.HashData(input)) != expected) throw Incompatible();
        }
        foreach (string file in Directory.EnumerateFiles(root, "Yomori*"))
            if ((Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".exe") && !Manifest.ContainsKey(Path.GetFileName(file)))
                throw Incompatible();
        foreach (string sub in new[] { "server", "client" })
        foreach (string file in Files(Path.Combine(root, sub)))
            if ((Path.GetExtension(file).ToLowerInvariant() is ".dll" or ".exe") &&
                !Manifest.ContainsKey(Path.GetRelativePath(root, file).Replace('\\', '/'))) throw Incompatible();
    }
}
