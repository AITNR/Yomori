using System.IO;

namespace Yomori;

// The picker chooses an existing projection. It never supplies a path for the host to open.
internal static class WorkspaceProgramSelection
{
    internal static string? Match(string folder, string path, IEnumerable<string> programs)
    {
        if (!Path.IsPathFullyQualified(folder) || !Path.IsPathFullyQualified(path) ||
            !string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase)) return null;
        var file = Path.GetFileName(path);
        if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return programs.FirstOrDefault(key => string.Equals(key, file, StringComparison.OrdinalIgnoreCase));
    }
}
