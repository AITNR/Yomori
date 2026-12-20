using System.IO.Compression;
using System.Security.Cryptography;
using Yomori.Models;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private sealed record LocalChoice(string Project, string Path, string Digest, long Expires);
    private readonly Dictionary<string, LocalChoice> _localChoices = new();

    private async Task<object> ImportScriptAsync(ScriptRequest request, LaunchProject project, LaunchPresetLibrary library, CancellationToken token)
    {
        var before = _vm.Config.LocalScriptEntries;
        bool Current() => !token.IsCancellationRequested && _vm.Config.McpAllowControl && _vm.CanEditMcpConfiguration
            && ReferenceEquals(before, _vm.Config.LocalScriptEntries) && ReferenceEquals(library, LaunchPresetStore.Library);
        if (!Current()) return ScriptError("busy", "请先完成当前编辑或运行。");
        using var lease = ScriptTransferGate.TryEnter(fromMcp: true);
        if (lease is null) return ScriptError("busy", "脚本传输中。", "transfer_active");
        LocalChoice? choice = null;
        string? path;
        if (request.Confirmation is { } key)
        {
            if (!_localChoices.Remove(key, out choice) || choice.Expires <= Environment.TickCount64 || choice.Project != project.Id)
                return ScriptError("stale", "请重新选择入口。");
            path = choice.Path;
        }
        else path = await PickLocalScriptAsync(project.Name);
        if (path is null) return ScriptError("cancelled", "已取消选择。");
        if (!ScriptSetup.LocalPath(path)) return ScriptError("invalid_directory", "仅允许本机固定磁盘上的普通文件。");
        var zip = File.Exists(path) && Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);
        var stage = Path.Combine(PackageRoot, ".import-" + Guid.NewGuid().ToString("N"));
        if (!ScriptSetup.LocalPath(stage) || Path.Exists(stage)) return ScriptError("invalid_directory", "无法创建独立暂存目录。");
        string? owned = null;
        try
        {
            var candidate = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                string? archiveHash = null;
                if (zip)
                {
                    using var input = File.OpenRead(path);
                    archiveHash = Convert.ToHexString(SHA256.HashData(input));
                    input.Position = 0;
                    using var archive = new ZipArchive(input, ZipArchiveMode.Read);
                    Directory.CreateDirectory(stage);
                    owned = stage;
                    ExtractLocalZip(archive, stage, token);
                }
                var source = zip ? stage : path;
                var files = Directory.Exists(source) ? ScriptPackageService.FindEntries(project, source, false, library: library)
                    : new[] { source };
                if (zip) files = ScriptPackageService.FindEntries(project, stage, true, library: library);
                var entries = ScriptSetup.Entries(library, project, PackageRoot, files).Where(e => !e.Managed).Take(2).ToArray();
                if (entries.Length != 1) return null;
                var entry = entries[0];
                using var exe = File.OpenRead(entry.Path);
                var hash = Convert.ToHexString(SHA256.HashData(exe));
                var relative = zip ? Path.GetRelativePath(stage, entry.Path) : entry.Path;
                var digest = ScriptSetup.Digest(new { project.Id, library.Rev, path, relative, hash, archiveHash, entry.Version, before });
                return new { entry, relative, archiveHash, digest };
            }, token);
            lease.Dispose(); // No await between releasing the worker gate and committing on the UI dispatcher.
            if (!Current()) return ScriptError("stale", "权限、目录或编辑状态已改变。");
            if (candidate is null) return ScriptError("manual_required", "找不到唯一的可用入口，请直接选择项目的 EXE。");
            var target = Path.Combine(PackageRoot, "Local", candidate.archiveHash ?? "unused");
            var final = zip ? Path.Combine(target, candidate.relative) : candidate.entry.Path;
            if (before?.GetValueOrDefault(project.Id)?.Contains(final, StringComparer.OrdinalIgnoreCase) == true)
                return Ok(new { status = "already_registered", projectId = project.Id, next = "installed" });
            if (choice is null)
            {
                var confirmation = Guid.NewGuid().ToString("N");
                if (_localChoices.Count >= 8) _localChoices.Remove(_localChoices.Keys.First());
                _localChoices[confirmation] = new(project.Id, path, candidate.digest, Environment.TickCount64 + 120000);
                return Ok(new { status = "confirmation_required", projectId = project.Id, source = "local_unverified",
                    file = Path.GetFileName(final), version = candidate.entry.Version, presets = candidate.entry.Choices.Select(c => c.Key).ToArray(),
                    confirmation, expiresIn = 120 });
            }
            if (candidate.digest != choice.Digest || choice.Expires <= Environment.TickCount64) return ScriptError("stale", "选择内容已变化。");
            if (zip)
            {
                if (!ScriptSetup.LocalPath(target) || Path.Exists(target)) return ScriptError("conflict", "目标已存在。", "directory_conflict");
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.Move(stage, target);
                owned = target;
            }
            var registered = ScriptSetup.Entries(library, project, PackageRoot, [final]).SingleOrDefault(e => !e.Managed && e.Path == final);
            if (registered is null) return ScriptError("stale", "入口复核失败。");
            var updated = before is null ? new Dictionary<string, List<string>>() : new Dictionary<string, List<string>>(before);
            updated[project.Id] = [.. (before?.GetValueOrDefault(project.Id) ?? []), final];
            if (!_vm.SaveMcpConfiguration(() => _vm.Config.LocalScriptEntries = updated, () => _vm.Config.LocalScriptEntries = before))
                return ScriptError("save_failed", "登记失败，未覆盖原安装。");
            owned = null;
            return Ok(new { status = "registered", projectId = project.Id, source = "local_unverified", entryId = registered.Id, entry = registered.Describe() });
        }
        finally
        {
            if (owned is not null && Directory.Exists(owned))
            {
                try { Directory.Delete(owned, true); }
                catch (Exception error) { FailureLog.Write("mcp-script.import-cleanup", error, localOnly: true); }
            }
        }
    }

    internal static void ExtractLocalZip(ZipArchive archive, string stage, CancellationToken token)
    {
        long remaining = 2L << 30;
        if (archive.Entries.Count > 20000) throw new InvalidDataException();
        var buffer = new byte[81920];
        foreach (var item in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = item.FullName.Replace('\\', '/');
            if (name.StartsWith('/') || name.Contains(':') || name.Split('/').Any(s => s is ".." or "." || s.EndsWith(' ') || s.EndsWith('.'))
                || ((item.ExternalAttributes >> 16) & 0xf000) == 0xa000 || item.Length > remaining) throw new InvalidDataException();
            if (name.EndsWith('/')) continue;
            var dest = Path.GetFullPath(Path.Combine(stage, name));
            if (!dest.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !ScriptSetup.LocalPath(dest))
                throw new InvalidDataException();
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using var input = item.Open();
            using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                if ((remaining -= count) < 0) throw new InvalidDataException();
                output.Write(buffer, 0, count);
            }
        }
    }
}
