namespace Yomori.Services;

internal static class ScriptSettingsTaskProjects
{
    private static readonly StringComparer ProjectIds = StringComparer.OrdinalIgnoreCase;

    internal static HashSet<string> Collect(IEnumerable<string> available,
        IEnumerable<(bool IsScript, string? ProjectId, string? PresetId)> tasks)
    {
        var known = available.ToHashSet(ProjectIds);
        var configured = new HashSet<string>(ProjectIds);
        foreach (var (script, projectId, presetId) in tasks)
            if (script && ProjectKey(projectId, presetId) is { } id && known.Contains(id))
                configured.Add(id);
        return configured;
    }

    internal static bool Matches(string expected, string? projectId, string? presetId) =>
        ProjectIds.Equals(expected, ProjectKey(projectId, presetId));

    private static string? ProjectKey(string? projectId, string? presetId)
    {
        if (!string.IsNullOrWhiteSpace(projectId)) return projectId.Trim();
        if (string.IsNullOrWhiteSpace(presetId)) return null;

        // Old tasks can refer to a project through an explicit project:preset key.
        // Never infer the project from a user-defined task label or a shared frontend executable.
        var separator = presetId.IndexOf(':');
        return separator > 0 && !presetId.AsSpan(separator + 1).Trim().IsEmpty
            ? presetId[..separator].Trim()
            : null;
    }
}
