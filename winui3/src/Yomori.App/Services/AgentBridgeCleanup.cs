using System;
using System.Collections.Generic;
using System.IO;

namespace Yomori.Services;

internal static class AgentBridgeCleanup
{
    private static readonly string[] FixedFiles =
        ["agent.key", "agent.key.tmp", "status.json", "command.json", "stop.json", "stats.json"];

    internal static List<string> Run(string root, string correlation)
    {
        var problems = new List<string>();
        string[] directories;
        try
        {
            CheckDirectory(root);
            directories = Directory.GetDirectories(root);
        }
        catch (FileNotFoundException) { return problems; }
        catch (DirectoryNotFoundException) { return problems; }
        catch (Exception error)
        {
            Record("list-bridge-directories", error, "无法枚举代理桥目录", correlation, problems);
            return problems;
        }

        foreach (var directory in directories)
        {
            try { CheckDirectory(directory); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            catch (Exception error)
            {
                Record("inspect-bridge-directory", error, "无法确认通道桥目录", correlation, problems);
                continue;
            }

            for (var index = 0; index < FixedFiles.Length; index++)
                Delete(Path.Combine(directory, FixedFiles[index]), correlation, index + 1, problems);

            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "live-log-*.ndjson", SearchOption.TopDirectoryOnly))
                    Delete(file, correlation, FixedFiles.Length + 1, problems);
            }
            catch (DirectoryNotFoundException) { }
            catch (Exception error)
            {
                Record("list-bridge-live-logs", error, "无法枚举通道实时日志", correlation, problems);
            }
        }
        return problems;
    }

    private static void CheckDirectory(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("代理桥路径不是普通目录。");
    }

    private static void Delete(string path, string correlation, int fileKind, List<string> problems)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
        catch (Exception error)
        {
            Record("delete-bridge-file", error, $"{path} 未能删除", correlation, problems, fileKind);
        }
    }

    private static void Record(string stage, Exception error, string message, string correlation, List<string> problems, int? fileKind = null)
    {
        FailureLog.Write("agent-remove." + stage, error, correlation, fileKind);
        problems.Add($"{message}：{error.Message}");
    }
}
