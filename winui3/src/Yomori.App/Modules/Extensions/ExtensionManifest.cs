using System.Collections.Immutable;

namespace Yomori.Modules.Extensions;

internal enum ExtensionKind { BuiltIn, DataPack }

/// <summary>内置描述由宿主登记。磁盘清单只能声明数据包，所有能力名均为标识符。</summary>
internal sealed record ExtensionManifest(
    ExtensionKind Kind,
    string Id,
    Version PackageVersion,
    int ContractMajor,
    Version MinimumHostVersion,
    ImmutableArray<string> RequiredCapabilities,
    ImmutableArray<string> OptionalCapabilities,
    ImmutableArray<string> Resources);

internal sealed record ExtensionResource(ImmutableArray<string> Aliases, ImmutableDictionary<string, string> Fields);

internal static class ExtensionContract
{
    internal const int Major = 1;
    internal const int MaxCandidateDirectories = 64;
    internal const int MaxRetainedSnapshots = 64;
    internal const int MaxManifestBytes = 16 * 1024;
    internal const int MaxCapabilities = 16;
    internal const int MaxResources = 32;
    internal const int MaxResourceBytes = 256 * 1024;
    internal const int MaxTotalResourceBytes = 1024 * 1024;
    internal const int MaxEntriesPerResource = 256;
    internal const string ManifestName = "manifest.json";
}
