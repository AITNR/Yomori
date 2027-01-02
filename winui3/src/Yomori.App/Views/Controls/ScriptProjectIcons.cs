using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Yomori.Services;

namespace Yomori.Views.Controls;

internal static class ScriptProjectIcons
{
    private static readonly string IconDirectory = Path.Combine(AppContext.BaseDirectory, "Assets", "ScriptIcons");
    private static readonly Dictionary<string, (byte[]? Png, Task<ImageSource?> Image)> Cache = new(StringComparer.OrdinalIgnoreCase);

    internal static Task<ImageSource?> ForProject(string? projectId, string? correlation = null)
    {
        if (!ScriptAdaptationIconPackage.IsProjectId(projectId)) return Task.FromResult<ImageSource?>(null);
        var id = projectId!;
        var png = App.PageModels.Adaptations.FindIcon(id);
        if (Cache.TryGetValue(id, out var cached) && ReferenceEquals(png, cached.Png)) return cached.Image;
        var loaded = LoadAsync(id, png, correlation);
        Cache[id] = (png, loaded);
        return loaded;
    }

    private static async Task<ImageSource?> LoadAsync(string id, byte[]? png, string? correlation)
    {
        if (png is not null)
        {
            try
            {
                return await DecodeAsync(png);
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or IOException)
            {
                FailureLog.Write("script-icon.decode-downloaded", ex, correlation, level: FailureLog.Level.Warning);
            }
        }

        try
        {
            var path = Path.Combine(IconDirectory, id.ToLowerInvariant() + ".png");
            var bundledPng = await File.ReadAllBytesAsync(path);
            return await DecodeAsync(bundledPng);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.script-project-icons.load-async.85b0504e", handledRoute: true);
            return null;
        }
        catch (Exception error)
        {
            FailureLog.Write("script-icon.decode-bundled", error, correlation, level: FailureLog.Level.Warning);
            return null;
        }
    }

    private static async Task<BitmapImage> DecodeAsync(byte[] png)
    {
        var image = new BitmapImage();
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(png);
        await writer.StoreAsync();
        writer.DetachStream();
        stream.Seek(0);
        await image.SetSourceAsync(stream);
        return image;
    }

    internal static string? ResolveProjectId(string? projectId, string? name, string? scriptPath)
    {
        if (projectId is not null) return projectId;

        // 老任务没有项目 ID，只在名称或入口文件能唯一对应时展示项目图标。
        // 保持为显示用途，无需探测本地或远端安装目录。
        var projects = LaunchPresetStore.Library.Projects;
        var nameMatches = projects.Where(project => project.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (nameMatches.Length == 1) return nameMatches[0].Id;

        var entry = Path.GetFileName(scriptPath?.Trim().Trim('"'));
        if (string.IsNullOrEmpty(entry)) return null;
        var entryMatches = projects.Where(project => project.Entries.Contains(entry, StringComparer.OrdinalIgnoreCase)).Take(2).ToArray();
        return entryMatches.Length == 1 ? entryMatches[0].Id : null;
    }
}
