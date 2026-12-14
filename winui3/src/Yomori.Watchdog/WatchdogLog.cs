using System;
using System.IO;
using System.Text;
using Yomori.Services;

namespace Yomori.Watchdog;

internal static class WatchdogLog
{
    private const int MaxBytes = 5 * 1024 * 1024;

    internal static void Append(string path, string line, int? targetPid, int maxBytes = MaxBytes)
    {
        // Use a separate lease because Windows can reject replacement while the destination is open.
        using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        try
        {
            Rotate(path, maxBytes, targetPid);
        }
        catch (Exception error)
        {
            FailureLog.Write("watchdog.rotate-log", error, code: targetPid);
        }

        // Keep the write handle only for this record so other watchdogs can append or rotate.
        using var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(output);
        writer.WriteLine(line);
    }

    private static void Rotate(string path, int maxBytes, int? targetPid)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= maxBytes) return;

        var bytes = new byte[maxBytes / 2];
        int start;
        using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var length = source.Length;
            if (length <= maxBytes) return;
            source.Position = length - bytes.Length - 1;
            start = source.ReadByte() == '\n' ? 0 : -1;
            source.ReadExactly(bytes);
        }
        if (start < 0)
        {
            var newline = Array.IndexOf(bytes, (byte)'\n');
            start = newline < 0 ? bytes.Length : newline + 1;
        }
        if (start == bytes.Length)
        {
            FailureLog.Write("watchdog.rotate-log-no-line-boundary", code: targetPid, observations: bytes.Length);
            return;
        }

        ArtifactFileWriter.Publish(path, output =>
        {
            output.Write(Encoding.UTF8.GetBytes("[日志超过大小上限，已保留末尾]" + Environment.NewLine));
            output.Write(bytes.AsSpan(start));
            if (bytes[^1] != '\n') output.WriteByte((byte)'\n');
        }, "watchdog.rotate-log", "log", null,
            (stage, error) => FailureLog.Write(stage, error, code: targetPid));
    }
}
