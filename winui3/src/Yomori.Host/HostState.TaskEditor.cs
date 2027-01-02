using Yomori.Contracts;

namespace Yomori.Host;

internal sealed partial class HostState
{
    internal static bool IsTaskEditorPeer(int peer)
    {
        if (peer <= 0) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(peer);
            var expected = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Yomori.exe"));
            return !process.HasExited && string.Equals(process.MainModule?.FileName, expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    private Reply ReadTaskEditor(Guid id, Command command)
    {
        try
        {
            _config.CheckCurrent();
            var doc = _calendar.Read();
            if (command.Version != _config.Version || command.Revision != doc.Revision)
                return Failure(id, "revision", "task-editor", "任务或通道已变化。", "请刷新后再试。");
            if (command.Target == "package")
            {
                var package = _packages.View;
                if (package == null || command.Instance != package.Operation || package.Project == null ||
                    package.Phase is not ("installed" or "updated" or "checked" or "preview" or "manual" or "installed-check"))
                    throw new InvalidDataException();
                string[] paths = package.Phase == "manual"
                    ? [Path.Combine(_workspace.Scripts, "packages", "Installers")]
                    : (package.Programs ?? []).Select(_workspace.ProgramPath).ToArray();
                var payload = TaskEditorWire.Pack(paths);
                return new(id, Position, Revision: doc.Revision,
                    TaskEditor: new(TaskEditorWire.Digest(payload), _config.Version, 0, payload.Length, payload));
            }
            var bytes = TaskEditorWire.Pack(doc, TaskEditorWire.Limit);
            if (command.Offset >= bytes.Length) throw new InvalidDataException();
            var end = Math.Min(bytes.Length, command.Offset + TaskEditorWire.ChunkSize);
            return new(id, Position, Revision: doc.Revision, More: end != bytes.Length,
                TaskEditor: new(TaskEditorWire.Digest(bytes), _config.Version, command.Offset, bytes.Length,
                    bytes[command.Offset..end]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.Text.Json.JsonException)
        {
            return Failure(id, "unavailable", "task-editor", "未能读取完整任务和日历。", "请核对数据并刷新。");
        }
    }
}
