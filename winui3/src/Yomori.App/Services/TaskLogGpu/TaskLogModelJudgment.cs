using Yomori.Models;

namespace Yomori.Services;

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
