namespace Yomori.Services;

internal enum TaskLogBoundaryScope : byte
{
    None = 0,
    Script = 1,
    Subtask = 2,
}

internal enum TaskLogBoundaryPhase : byte
{
    None = 0,
    Start = 1,
    End = 2,
}

internal enum TaskLogBoundaryOutcome : byte
{
    None = 0,
    Success = 1,
    Failure = 2,
    Exception = 3,
}

internal readonly record struct TaskLogModelKeyword(int Start, int Length);

internal sealed record TaskLogBoundaryResult(
    TaskLogBoundaryScope Scope,
    TaskLogBoundaryPhase Phase,
    TaskLogBoundaryOutcome Outcome,
    IReadOnlyList<TaskLogModelKeyword> Keywords)
{
    internal bool IsStructurallyValid =>
        Scope is not TaskLogBoundaryScope.None &&
        Phase is not TaskLogBoundaryPhase.None &&
        Keywords.Count > 0 &&
        (Phase == TaskLogBoundaryPhase.Start
            ? Outcome == TaskLogBoundaryOutcome.None
            : Outcome is TaskLogBoundaryOutcome.Success or TaskLogBoundaryOutcome.Failure or TaskLogBoundaryOutcome.Exception);

    internal bool IsVerified(string text)
    {
        if (!IsStructurallyValid) return false;
        foreach (var keyword in Keywords)
        {
            if (keyword.Start < 0 || keyword.Length <= 0 || keyword.Start > text.Length - keyword.Length)
                return false;
            if (string.IsNullOrWhiteSpace(text.Substring(keyword.Start, keyword.Length)))
                return false;
        }
        return true;
    }
}

internal sealed record TaskLogModelJudgment(int Label, TaskLogBoundaryResult? Boundary = null)
{
    internal static TaskLogModelJudgment FromLabel(int label)
    {
        if (label is < 0 or > 5) throw new InvalidDataException("Invalid GPU response label.");
        return new(label);
    }

    internal TaskLogBoundaryResult? VerifiedBoundary(string text) =>
        Label is >= 0 and <= 5 && Boundary is { } boundary && boundary.IsVerified(text)
            ? boundary
            : null;
}
