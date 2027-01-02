using System.Text.Json.Serialization;

namespace Yomori.Contracts;

// Target is an opaque key from this preview or the explicit literal "new". Never a path.
public sealed record MigrationQueueChoice(int Row, string Target);
public sealed record MigrationQueuePlan(string Source, string SourceHash, long Revision, DateOnly Day, MigrationQueueChoice[] Choices);
public sealed record MigrationQueueRow(int Row, string Label);
public sealed record MigrationQueueTarget(string Key, string Label);
public sealed record MigrationQueueView(string Source, string SourceHash, long Revision, DateOnly Day,
    MigrationQueueRow[] Rows, MigrationQueueTarget[] Targets);

// Separate one-shot, mutually verified setup pipe. Never accepted by the running Host.
// A folder is only an optional read-only legacy source. No request can name a destination.
public sealed record MigrationRequest(string Build, string Action, string? Folder = null,
    string? Choice = null, string? Preview = null, Guid? Requested = null, Guid? ExitEpoch = null,
    string? PortableZip = null, string? TrustedSha256 = null,
    MigrationQueuePlan? Queue = null, string? QueueProof = null);
public sealed record MigrationSource(string Choice, string Location, DateTimeOffset LastUsed,
    string[] Channels, int Tasks, int Claims, int Pending, string Next, string Details, bool Selectable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NeedsMapping = false);
public sealed record MigrationResult(string Build, string State, string Message = "", Guid? Target = null,
    string? Preview = null, MigrationSource[]? Sources = null, bool CanRevert = false, MigrationQueueView? Queue = null);
