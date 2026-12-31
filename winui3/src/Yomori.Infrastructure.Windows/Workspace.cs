using System.Text.Json;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// No directory supplied by the client is ever resolved here. Preview roots are separate
// from the application's AppPaths, even when launched from a portable installation.
public sealed class Workspace : IDisposable
{
    private readonly FileStream _lock;
    public string Root { get; }
    public string Scripts => Path.Combine(Root, "scripts");
    public string Operations => Path.Combine(Root, "operations");
    public Workspace(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("工作区无效。");
        var parent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(parent)) throw new InvalidOperationException("无法定位当前用户数据目录。");
        foreach (string part in new[] { "Yomori", "HostWorkspaces", id.ToString("N") })
        {
            parent = Directory.CreateDirectory(Path.Combine(parent, part)).FullName;
            CheckPath(parent);
        }
        Root = parent;
        var path = Path.Combine(Root, ".host.lock");
        CheckPath(path);
        _lock = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            foreach (string dir in new[] { Scripts, Operations, Path.Combine(Root, "logs") })
            {
                Directory.CreateDirectory(dir);
                CheckPath(dir);
            }
            foreach (var file in Directory.EnumerateFileSystemEntries(Root)) CheckPath(file);
            FailureLog.Configure(Path.Combine(Root, "logs"), Path.Combine(Root, "logs"));
        }
        catch { _lock.Dispose(); throw; }
    }
    public static void CheckPath(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("工作区不允许重解析点。");
    }
    public string ProgramPath(string? name)
    {
        CheckPath(Scripts);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 180 || name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) != -1 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择工作区 scripts 目录内的可执行文件。");
        var path = Path.Combine(Scripts, name);
        CheckPath(path);
        if (!File.Exists(path)) throw new InvalidOperationException("工作区未找到指定脚本，请重新检查目录。");
        return path;
    }
    public static T Load<T>(string path) where T : class
    {
        CheckPath(path);
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("记录内容为空。");
    }
    public static void Save<T>(string path, T value)
    {
        CheckPath(path);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public void Dispose() => _lock.Dispose();
}
