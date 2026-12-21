using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal static partial class MasCatalog
{
    // Read-only T06 summary. This type is not a catalog target, package, install
    // receipt, or execution capability. There is intentionally no install method.
    internal enum OfficialPreflightState
    {
        InputReady, SdkMismatch, UnknownMetadata, RuntimeUnavailable, Rejected
    }

    internal sealed record OfficialPreflight(OfficialPreflightState State, int Retained = 0);

    // The shipping upstream release evaluated for this integration is v0.1.31.
    // Its ref does not provide the official candidate solve/prepare/verify interface.
    // No fallback to a development binary, pip, or the normal AUTO-MAS install route.
    internal const string OfficialInstallerGate =
        "官方 Runtime 候选安装通道尚未通过受信接入验证；此处只做预检，不下载或安装。";

    internal static async Task<OfficialPreflight> ReadOfficialPreflightAsync(
        MasListing listing, CancellationToken cancellation)
    {
        if (!listing.FromUpstream || !IsPackage(listing.Package) ||
            !IsText(listing.UpstreamPluginId, 80) || !IsText(listing.Version, 80) ||
            listing.UpstreamRequirements.Length == 0)
            return new(OfficialPreflightState.UnknownMetadata);

        await MasComponents.RefreshDisplayStatusesAsync().WaitAsync(cancellation).ConfigureAwait(false);
        if (MasComponents.GetVerifiedPreviewSnapshot() is not { } verified)
            return new(OfficialPreflightState.RuntimeUnavailable);

        var response = await RunUpstreamBridgeAsync(verified.Runtime, JsonSerializer.Serialize(new
        {
            mode = "official_install_preflight",
            sdk = verified.Runtime.Sdk,
            candidate = new
            {
                package = listing.Package, id = listing.UpstreamPluginId,
                version = listing.Version, requiresDist = listing.UpstreamRequirements,
            },
            installed = verified.Installed.Select(item => new
            {
                package = item.Name, id = item.PluginId, version = item.Version, requiresDist = item.Dependencies,
            }),
        }), cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (response is null) return new(OfficialPreflightState.Rejected);
        try
        {
            using var document = JsonDocument.Parse(response);
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object) return new(OfficialPreflightState.Rejected);
            return Field(json, "state") switch
            {
                "sdk_mismatch" => new(OfficialPreflightState.SdkMismatch),
                "metadata_unknown" => new(OfficialPreflightState.UnknownMetadata),
                "input_ready" when Field(json, "package") == NormalizeDistribution(listing.Package) &&
                                   Field(json, "id") == listing.UpstreamPluginId &&
                                   Field(json, "version") == listing.Version &&
                                   Field(json, "sdk") == verified.Runtime.Sdk &&
                                   json.TryGetProperty("retained", out var count) &&
                                   count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out var items) &&
                                   items >= 0 && items <= verified.Installed.Length =>
                    new(OfficialPreflightState.InputReady, items),
                _ => new(OfficialPreflightState.Rejected),
            };
        }
        catch (JsonException error)
        {
            FailureLog.Write("mas.catalog.official-preflight-response", error, level: FailureLog.Level.Info);
            return new(OfficialPreflightState.Rejected);
        }
    }
}
