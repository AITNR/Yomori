using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal sealed record MasListing(string Package, string Name, string Version, string Description, string Dependencies)
{
    public override string ToString() => $"{Name}  ·  {Version}\n{Package}";
    public string Details => $"{Description}\n依赖：{Dependencies}" +
        (Package == "auto-mas-bettergi-adapter" && Version == "0.1.1" ? "\n此版本使用旧版 MAS 会话接口，无法直接加载。" : "");
}

internal static class MasCatalog
{
    private const string Url = "https://data.auto-mas.top/api/v1/files/auto-mas/Client/plugins/download";
    private const int Limit = 8 * 1024 * 1024;
    private static MasListing[]? _last;
    internal static MasListing[]? Last => Volatile.Read(ref _last);

    internal static MasListing[] Bundled() => new[]
        {
            (Id: "auto-mas-bettergi-adapter", Name: "BetterGI 专项"),
            (Id: "auto-mas-maa-adapter", Name: "MAA 专项")
        }.Where(p => MasComponents.Find(p.Id) != null)
        .Select(p => new MasListing(p.Id, p.Name, MasComponents.Find(p.Id)!.Version,
            "当前 Yomori 构建的固定版本，可离线查看安装状态。", "auto-mas-core 5.10.0b2.dev6")).ToArray();

    internal static async Task<MasListing[]> ReadAsync(UpdateNetworkSettings settings, CancellationToken token)
    {
        var client = UpdateService.NetworkClient(settings, allowAutoRedirect: false);
        var uri = new Uri(Url);
        for (int hop = 0; hop < 4; hop++)
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                uri = new Uri(uri, location);
                if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    uri.IdnHost is not ("data.auto-mas.top" or "data2.auto-mas.top"))
                    throw new InvalidDataException("插件目录跳转到了未受信任的地址。");
                continue;
            }
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(Limit).WaitAsync(token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            var entries = Parse(bytes);
            Volatile.Write(ref _last, entries);
            return entries;
        }
        throw new InvalidDataException("插件目录重定向次数过多。");
    }

    internal static MasListing[] Parse(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var items = new Dictionary<string, MasListing>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in doc.RootElement.GetProperty("plugins").EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            string Field(JsonElement node, string key) => node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()!.Trim() : string.Empty;
            string Local(string key)
            {
                if (!entry.TryGetProperty(key, out var node) || node.ValueKind != JsonValueKind.Object) return string.Empty;
                var name = Field(node, "zh_CN");
                return name.Length > 0 ? name : Field(node, "en");
            }
            var package = Field(entry, "package_name");
            var version = Field(entry, "version");
            if (package.Length is 0 or > 160 || version.Length is 0 or > 80) continue;
            var name = Local("display_name_i18n");
            var dependencies = entry.TryGetProperty("requires_dist", out var deps) && deps.ValueKind == JsonValueKind.Array
                ? string.Join("、", deps.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.String).Select(d => d.GetString())) : "";
            items.TryAdd(package, new(package, name.Length > 0 ? name : package, version,
                Local("description_i18n"), dependencies.Length == 0 ? "未声明" : dependencies));
        }
        if (items.Count == 0) throw new InvalidDataException("目录中没有有效插件。");
        return items.Values.OrderBy(item => item.Name).ToArray();
    }
}
