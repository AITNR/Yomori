using System.IO;

namespace Yomori.Services;

// Only the workspace chooses and verifies paths. Never replace an existing installation.
internal sealed record ScriptWorkspaceFiles(Action<string, string> MoveFile,
    Action<string, string> MoveDirectory, Action<string> DeleteTree)
{
    internal static ScriptWorkspaceFiles Local { get; } = new(File.Move, Directory.Move,
        path => Directory.Delete(path, recursive: true));
}
