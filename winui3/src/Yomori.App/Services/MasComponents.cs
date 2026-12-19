using System;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

internal static class MasComponents
{
    internal sealed record Asset(string Name, string Hash, long Bytes, string Entry)
    {
        internal string DirectoryPath => Path.Combine(Root, Name, Hash);
        internal bool Ready
        {
            get
            {
                try
                {
                    var marker = Path.Combine(DirectoryPath, ".ready");
                    return File.Exists(Path.Combine(DirectoryPath, Entry)) && File.Exists(marker) &&
                        new FileInfo(marker).Length == 64 && File.ReadAllText(marker) == Hash;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    FailureLog.Write("mas.check-marker", error);
                    return false;
                }
            }
        }
    }
    internal sealed record Package(string Version, string Tag, Asset Runtime, Asset Plugin)
    {
        internal bool Ready => Runtime.Ready && Plugin.Ready;
        internal long MissingBytes => (Runtime.Ready ? 0 : Runtime.Bytes) + (Plugin.Ready ? 0 : Plugin.Bytes);
    }
    // Components are shared by local accounts. Keep executable files outside writable task directories.
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Yomori.Components", "MAS");
    private static readonly Lazy<JsonDocument?> Manifest = new(() =>
    {
        using var stream = typeof(MasComponents).Assembly.GetManifestResourceStream("Yomori.MasComponents");
        return stream == null ? null : JsonDocument.Parse(stream);
    });

    internal static Package? Find(string name)
    {
        if (name is not ("auto-mas-bettergi-adapter" or "auto-mas-maa-adapter") || Manifest.Value is not { } doc) return null;
        var root = doc.RootElement;
        if (!root.GetProperty("plugins").TryGetProperty(name, out var plugin)) return null;
        static Asset Read(string id, JsonElement element, string entry) => new(id, element.GetProperty("sha256").GetString()!,
            element.GetProperty("bytes").GetInt64(), entry);
        return new(plugin.GetProperty("version").GetString()!, root.GetProperty("tag").GetString()!,
            Read("mas-runtime", root.GetProperty("runtime"), "python.exe"),
            Read(name, plugin, Path.Combine("src", plugin.GetProperty("module").GetString()!, "__init__.py")));
    }

    internal static async Task InstallAsync(Package package, UpdateNetworkSettings network, IProgress<string> status, CancellationToken token)
    {
        foreach (var asset in new[] { package.Runtime, package.Plugin })
        {
            if (asset.Ready) continue;
            token.ThrowIfCancellationRequested();
            var parent = Directory.CreateDirectory(Path.Combine(Root, asset.Name)).FullName;
            var temp = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            var zip = temp + ".zip";
            try
            {
                var label = asset == package.Runtime ? "私有 Python 和 MAS SDK" : asset.Name;
                status.Report($"正在下载 {label}…");
                var progress = new Progress<double>(p => status.Report($"正在下载 {label} · {p:P0}"));
                var result = await UpdateService.DownloadAsync(
                    $"https://github.com/AITNR/Yomori/releases/download/{package.Tag}/{asset.Name}.zip", zip, network,
                    progress, token, TimeSpan.FromMinutes(30), asset.Hash, readIdleTimeout: TimeSpan.FromSeconds(90), mirrorDelivery: false);
                token.ThrowIfCancellationRequested();
                if (!result.Ok) throw new IOException(result.Message);
                if (new FileInfo(zip).Length != asset.Bytes) throw new InvalidDataException("组件文件大小不匹配");
                status.Report($"正在解压 {label}…");
                await Task.Run(() =>
                {
                    ZipFile.ExtractToDirectory(zip, temp);
                    token.ThrowIfCancellationRequested();
                    if (!File.Exists(Path.Combine(temp, asset.Entry))) throw new InvalidDataException("组件缺少入口文件");
                    File.WriteAllText(Path.Combine(temp, ".ready"), asset.Hash);
                    using var guard = new FileStream(Path.Combine(parent, asset.Hash + ".install"),
                        FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                    if (asset.Ready) return;
                    var previous = temp + ".previous";
                    if (Directory.Exists(asset.DirectoryPath)) Directory.Move(asset.DirectoryPath, previous);
                    try { Directory.Move(temp, asset.DirectoryPath); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        FailureLog.Write("mas.install.activate", error);
                        if (Directory.Exists(previous) && !Directory.Exists(asset.DirectoryPath))
                            Directory.Move(previous, asset.DirectoryPath);
                        throw;
                    }
                    if (Directory.Exists(previous))
                    {
                        try { Directory.Delete(previous, true); }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                        {
                            FailureLog.Write("mas.install.previous-in-use", error);
                        }
                    }
                }, token);
            }
            finally
            {
                try
                {
                    File.Delete(zip);
                    File.Delete(zip + ".part");
                    if (Directory.Exists(temp)) Directory.Delete(temp, true);
                }
                catch (Exception error) { FailureLog.Write("mas.cleanup", error); }
            }
        }
    }
}
