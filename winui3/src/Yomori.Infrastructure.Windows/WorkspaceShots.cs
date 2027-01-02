using System.Buffers.Binary;
using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows;

// One PNG per command and stage. Never derive a path from a task name or a peer-supplied capture ID.
public static class WorkspaceShots
{
    private static readonly string[] Stages = ["before_kill", "after_kill", "log_error"];
    private const int Limit = 9 * 1024 * 1024;
    private static string FileFor(Workspace workspace, string command, string stage)
    {
        if (!Guid.TryParseExact(command, "N", out _) || !Stages.Contains(stage)) throw new InvalidDataException();
        var folder = Path.Combine(workspace.Root, "screenshots");
        Workspace.CheckPath(folder);
        var file = Path.Combine(folder, command + "-" + stage + ".png");
        Workspace.CheckPath(file);
        return file;
    }
    internal static void Save(Workspace workspace, Work work, ShotFrame frame)
    {
        if (work.Command == null || frame.Id != work.Command || frame.WorkspaceSource != work.Generation ||
            frame.Mime != "image/png" || !Stages.Contains(frame.Stage) ||
            !(frame.Stage == "log_error" ? work.ErrorShots : work.TimeoutShots) ||
            !work.Steps.Any(s => s.File != null && s.Name == frame.TaskName) ||
            frame.Width is < 1 or > 8192 || frame.Height is < 1 or > 8192 ||
            frame.Width * frame.Height > 33554432 || string.IsNullOrEmpty(frame.Data) || frame.Data.Length > 12 * 1024 * 1024) return;
        try
        {
            var path = FileFor(workspace, work.Command, frame.Stage);
            if (File.Exists(path)) return;
            var bytes = Convert.FromBase64String(frame.Data);
            if (bytes.Length is < 45 or > Limit || !bytes.AsSpan(0, 16).SequenceEqual(Convert.FromHexString("89504E470D0A1A0A0000000D49484452")) ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)) != frame.Width ||
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)) != frame.Height ||
                !bytes.AsSpan(bytes.Length - 12).SequenceEqual(Convert.FromHexString("0000000049454E44AE426082"))) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write(bytes);
                File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or InvalidDataException)
        { FailureLog.Write("workspace.shot-save", error, work.Command, localOnly: true); }
    }
    public static IEnumerable<ShotInfo> List(Workspace workspace, RunInfo run)
    {
        foreach (var channel in run.Channels ?? [])
            if (channel.CommandId is { } command)
                foreach (var stage in Stages)
                {
                    var file = new FileInfo(FileFor(workspace, command, stage));
                    if (file.Exists && file.Length is >= 45 and <= Limit) yield return new(channel.Channel, stage, file.Length);
                }
    }
    public static byte[] Read(Workspace workspace, string command, string stage, int offset)
    {
        using var stream = File.OpenRead(FileFor(workspace, command, stage));
        if (stream.Length is < 45 or > Limit || offset < 0 || offset >= stream.Length) throw new InvalidDataException();
        stream.Position = offset;
        byte[] part = new byte[(int)Math.Min(192 * 1024, stream.Length - offset)];
        stream.ReadExactly(part);
        return part;
    }
}
