using System.Security.Cryptography;
using System.Text;
using Yomori.Services;

namespace Yomori;

internal static class WorkspaceLaunchStore
{
    private static Binding Current => new(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppContext.BaseDirectory);

    // Notification activation never provisions or switches a database. Only the restricted
    // Host mode may publish default.id during desktop startup.
    internal static bool Matches(Guid requested) => requested != Guid.Empty && Current.Matches(requested);

    // Tests supply two isolated roots. The desktop entry points never accept a path from the caller.
    internal sealed class Binding
    {
        private readonly string _data;
        private readonly string _workspaces;
        private readonly string _launch;
        private readonly string _directory;

        internal Binding(string localApplicationData, string applicationDirectory)
        {
            _data = Path.Combine(CheckedRoot(localApplicationData), "Yomori");
            _workspaces = Path.Combine(_data, "HostWorkspaces");
            _launch = Path.Combine(_data, "WorkspaceLaunch");
            var app = CheckedRoot(applicationDirectory).ToUpperInvariant();
            _directory = Path.Combine(_launch, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(app))));
        }

        internal IReadOnlyList<Guid> List()
        {
            if (!HasWorkspaceRoot()) return Array.Empty<Guid>();
            var ids = new SortedSet<Guid>();
            foreach (var directory in new DirectoryInfo(_workspaces).EnumerateDirectories())
            {
                if (TryParseId(directory.Name, out var id) &&
                    !directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    ids.Add(id);
            }
            return ids.ToArray();
        }

        internal Guid GetOrCreate() => Resolve(null);

        internal bool Matches(Guid requested)
        {
            if (requested == Guid.Empty || !HasWorkspaceRoot() || !Exists(_launch, true) || !Exists(_directory, true))
                return false;
            var migration = Path.Combine(_data, "HostMigration");
            if (Exists(migration, true) && (Exists(Path.Combine(migration, "pending.bin"), false) ||
                Exists(Path.Combine(migration, "offline.bin"), false))) return false;
            if (Read(Path.Combine(_directory, "default.id")) != requested) return false;
            var root = Path.Combine(_workspaces, requested.ToString("N"));
            if (!Exists(root, true) || !Exists(Path.Combine(root, "config.json"), false)) return false;
            using var input = File.OpenRead(Path.Combine(root, "config.json"));
            using var doc = System.Text.Json.JsonDocument.Parse(input, new()
            {
                AllowTrailingCommas = true, CommentHandling = System.Text.Json.JsonCommentHandling.Skip
            });
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        }

        internal void SetDefault(Guid id)
        {
            if (id == Guid.Empty) throw new ArgumentException("未指定要绑定的数据来源。", nameof(id));
            Resolve(id);
        }

        private Guid Resolve(Guid? selection)
        {
            EnsureDirectory(_data);
            EnsureDirectory(_launch);
            using var held = AcquireLock(_directory + ".lock");
            EnsureDirectory(_directory);
            var path = Path.Combine(_directory, "default.id");
            var previous = Read(path);
            var id = selection ?? previous ?? Guid.NewGuid();

            // Host creates the data directory on its first authorized start. Only a manual
            // selection must already exist, and we never open the Host's own lock here.
            bool exists = HasWorkspaceRoot() && Exists(Path.Combine(_workspaces, id.ToString("N")), directory: true);
            if (selection.HasValue && !exists) throw new DirectoryNotFoundException("所选工作区已不存在。");
            if (id != previous) Publish(path, id, overwrite: previous.HasValue);
            return id;
        }

        private bool HasWorkspaceRoot() => Exists(_data, directory: true) && Exists(_workspaces, directory: true);

        private static string CheckedRoot(string path)
        {
            if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("无法定位工作区启动目录。");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            // Inspect each parent before resolving a child through it.
            var parents = new Stack<string>();
            for (DirectoryInfo? part = new(root); part != null; part = part.Parent) parents.Push(part.FullName);
            foreach (var part in parents)
                if (!Exists(part, directory: true)) throw new DirectoryNotFoundException("工作区启动目录不存在。");
            return root;
        }

        // File.Exists and Directory.Exists also return false on access failures. Only a
        // genuinely missing entry can be treated as an unbound installation.
        private static bool Exists(string path, bool directory)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.launch-store.file-missing.a946c6b6", handledRoute: true);
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.launch-store.dir-missing.2154017b", handledRoute: true);
                return false;
            }
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
                throw new UnauthorizedAccessException("工作区路径含重解析点或条目类型错误。");
            return true;
        }

        private static void EnsureDirectory(string path)
        {
            if (Exists(path, directory: true)) return;
            Directory.CreateDirectory(path);
            if (!Exists(path, directory: true)) throw new DirectoryNotFoundException("未能创建工作区启动目录。");
        }

        private static FileStream AcquireLock(string path)
        {
            var deadline = Environment.TickCount64 + 2000;
            while (true)
            {
                Exists(path, directory: false);
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33) // sharing / lock violation
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.normal.launch-store.lock.a4496f83", handledRoute: true);
                    if (Environment.TickCount64 >= deadline) throw new TimeoutException("等待默认工作区锁超时，请重试。", error);
                    Thread.Sleep(25);
                }
            }
        }

        private static bool TryParseId(string text, out Guid id)
        {
            id = Guid.Empty;
            return text.Length == 32 && Guid.TryParseExact(text, "N", out id) && id != Guid.Empty;
        }

        private static Guid? Read(string path)
        {
            if (!Exists(path, directory: false)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> bytes = stackalloc byte[32];
            if (stream.Length == bytes.Length)
            {
                stream.ReadExactly(bytes);
                if (TryParseId(Encoding.ASCII.GetString(bytes), out var id)) return id;
            }
            throw new InvalidDataException("默认工作区记录损坏，已保留原文件。");
        }

        private static void Publish(string path, Guid id, bool overwrite)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream)
                {
                    stream.Write(Encoding.ASCII.GetBytes(id.ToString("N")));
                    stream.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite);
            }
            catch
            {
                FailureLog.Write("frontend.launch-publish", localOnly: true);
                File.Delete(temp);
                throw;
            }
        }
    }
}
