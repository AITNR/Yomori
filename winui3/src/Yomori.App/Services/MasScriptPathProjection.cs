using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Yomori.Services;

internal readonly record struct MasScriptPath(string Folder, string ScriptFile);

/// <summary>
/// OkNte 同时需要目录（Info.RootPath）与脚本文件（Script.ScriptPath）。
/// 本地检查文件及包含关系；远端只做词法校验，绝不探测控制端文件。
/// </summary>
internal static class MasScriptPathProjection
{
    internal static bool IsOkNte(string? scriptType) =>
        string.Equals(scriptType, "OkNte", StringComparison.OrdinalIgnoreCase);

    internal static bool IsReservedScriptField(string? scriptType, string group, string field) =>
        IsOkNte(scriptType) &&
        ((group == "Info" && field == "RootPath") ||
         (group == "Script" && field == "ScriptPath"));

    internal static MasScriptPath ResolveLocalOkNte(string selected, JsonObject profileScript)
    {
        if (string.IsNullOrWhiteSpace(selected)) throw new FileNotFoundException("找不到目标脚本，请重新选择");
        string full;
        try
        {
            full = NormalizeLocalPath(selected);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            FailureLog.Write("mas.path.local-invalid", level: FailureLog.Level.Info,
                code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
            throw new InvalidDataException("OkNte 脚本路径无效", error);
        }
        if (File.Exists(full))
        {
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrWhiteSpace(parent))
                throw new InvalidDataException("OkNte 脚本路径缺少有效目录");
            return new MasScriptPath(parent, full);
        }
        if (!Directory.Exists(full))
            throw new FileNotFoundException("找不到目标脚本，请重新选择");
        var folder = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var existing = ProfileScriptFile(profileScript);
        if (existing is not null)
        {
            try
            {
                var script = NormalizeLocalPath(existing);
                if (File.Exists(script) && IsUnderLocal(folder, script))
                    return new MasScriptPath(folder, script);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or
                                              PathTooLongException or InvalidOperationException)
            {
                FailureLog.Write("mas.path.profile", level: FailureLog.Level.Info,
                    code: error.GetType().Name.GetHashCode(StringComparison.Ordinal));
            }
        }
        throw new FileNotFoundException("OkNte 请选择脚本程序文件");
    }

    private static string NormalizeLocalPath(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Any(char.IsControl))
            throw new ArgumentException("路径包含无效控制字符", nameof(raw));
        var expanded = Environment.ExpandEnvironmentVariables(trimmed);
        if (expanded.Length == 0 || expanded.Any(char.IsControl))
            throw new ArgumentException("路径包含无效控制字符", nameof(raw));
        if (expanded.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
            expanded.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidOperationException("请选择本机磁盘上的 OkNte 脚本");
        var full = Path.GetFullPath(expanded);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) && full.Length > 4) full = full[4..];
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidOperationException("请选择本机磁盘上的 OkNte 脚本");
        return full;
    }

    internal static MasScriptPath ResolveRemoteOkNte(string selected, JsonObject profileScript)
    {
        var normalized = NormalizeRemotePath(selected);
        var existing = ProfileScriptFile(profileScript);
        string? profileFile = null;
        if (!string.IsNullOrWhiteSpace(existing))
        {
            try
            {
                var script = NormalizeRemotePath(existing);
                if (LooksLikeRemoteFile(script)) profileFile = script;
            }
            catch (InvalidDataException)
            {
                // 旧配置里的目标路径无效时，明确要求重新选择程序文件。
                FailureLog.Write("mas.path.remote-profile-invalid", level: FailureLog.Level.Info);
            }
        }
        if (profileFile is not null && IsUnderRemote(normalized, profileFile))
            return new MasScriptPath(normalized, profileFile);
        if (LooksLikeRemoteFile(normalized))
            return new MasScriptPath(ParentRemotePath(normalized), normalized);
        throw new InvalidDataException("目标机器上的 OkNte 脚本路径必须是程序文件");
    }

    internal static void ApplyOkNte(JsonObject config, string folder, string scriptFile,
        Func<JsonObject, JsonObject> project)
    {
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(scriptFile))
            throw new NotSupportedException("OkNte 缺少可从任务脚本路径投影的脚本位置");
        var probe = project(new JsonObject
        {
            ["Info"] = new JsonObject { ["RootPath"] = "probe" },
            ["Script"] = new JsonObject { ["ScriptPath"] = "probe" },
        });
        if (!HasProbe(probe["Info"]?["RootPath"]) || !HasProbe(probe["Script"]?["ScriptPath"]))
            throw new NotSupportedException("MAS 执行器配置描述未开放 OkNte 脚本路径");
        Object(config, "Info")["RootPath"] = folder;
        Object(config, "Script")["ScriptPath"] = scriptFile;
    }

    private static string? ProfileScriptFile(JsonObject profileScript)
    {
        if (profileScript["Script"] is not JsonObject script ||
            script["ScriptPath"] is not JsonValue value ||
            !value.TryGetValue<string>(out var text))
            return null;
        var trimmed = text.Trim();
        return trimmed.Length is > 0 and <= 1024 && trimmed.All(ch => !char.IsControl(ch)) ? trimmed : null;
    }

    private static bool HasProbe(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) &&
        string.Equals(text, "probe", StringComparison.Ordinal);

    private static bool IsUnderLocal(string folder, string file)
    {
        var root = Path.GetFullPath(folder);
        var path = Path.GetFullPath(file);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeRemotePath(string raw)
    {
        var text = raw.Replace('/', '\\').Trim();
        if (text.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) text = @"\\" + text[8..];
        else if (text.StartsWith(@"\\?\", StringComparison.Ordinal) && text.Length > 4) text = text[4..];
        if (text.Length == 0 || text.Length > 1024 || text.Any(ch => char.IsControl(ch)))
            throw new InvalidDataException("目标机器上的脚本路径无效");
        string prefix;
        IEnumerable<string> body;
        if (text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = text[2..].Split('\\');
            if (parts.Length < 2 || !ValidRemoteSegment(parts[0]) || !ValidRemoteSegment(parts[1]))
                throw new InvalidDataException("目标机器上的脚本路径无效");
            prefix = @"\\" + parts[0] + "\\" + parts[1];
            body = parts.Skip(2);
        }
        else if (text.Length >= 2 && char.IsAsciiLetter(text[0]) && text[1] == ':')
        {
            if (text.Length > 2 && text[2] != '\\') throw new InvalidDataException("目标机器上的脚本路径无效");
            prefix = text[..2];
            body = text.Length > 2 ? text[3..].Split('\\') : Array.Empty<string>();
        }
        else
        {
            throw new InvalidDataException("目标机器上的脚本路径无效");
        }
        var segments = new List<string>();
        foreach (var segment in body)
        {
            if (segment.Length == 0) continue;
            if (!ValidRemoteSegment(segment))
                throw new InvalidDataException("目标机器上的脚本路径无效");
            segments.Add(segment);
        }
        if (prefix.Length == 2 && prefix[1] == ':')
            return segments.Count == 0 ? prefix + "\\" : prefix + "\\" + string.Join('\\', segments);
        return segments.Count == 0 ? prefix : prefix + "\\" + string.Join('\\', segments);
    }

    private static bool ValidRemoteSegment(string segment) =>
        segment.Length > 0 && segment is not ("." or "..") &&
        segment.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static bool LooksLikeRemoteFile(string normalized)
    {
        if (normalized.EndsWith('\\')) return false;
        var slash = normalized.LastIndexOf('\\');
        var name = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        return name.Length > 0 && name.Contains('.');
    }

    private static string ParentRemotePath(string file)
    {
        var slash = file.LastIndexOf('\\');
        if (slash < 0) throw new InvalidDataException("目标机器上的脚本路径无效");
        var folder = file[..slash];
        if (folder.Length == 2 && folder[1] == ':') folder += "\\";
        if (folder.Length == 0 || folder == "\\") throw new InvalidDataException("目标机器上的脚本路径无效");
        return folder;
    }

    private static bool IsUnderRemote(string folder, string file)
    {
        var root = folder.TrimEnd('\\');
        if (root.Length == 2 && root[1] == ':') root += "\\";
        var prefix = root.EndsWith('\\') ? root : root + "\\";
        return file.Length > prefix.Length && file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static JsonObject Object(JsonObject parent, string name)
    {
        if (parent[name] is JsonObject existing) return existing;
        var created = new JsonObject();
        parent[name] = created;
        return created;
    }
}
