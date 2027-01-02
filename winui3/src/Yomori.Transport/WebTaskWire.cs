using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yomori.Contracts;

[assembly: InternalsVisibleTo("Yomori.Host")]
[assembly: InternalsVisibleTo("Yomori.WebBridge")]
[assembly: InternalsVisibleTo("WebBridgeChecks")]

namespace Yomori.Transport;

// Separate Bridge <-> Host protocol. Never accept Command, browser sessions or confirmation tickets.
internal static class WebTaskWire
{
    internal const string Role = "web-tasks-v1";
    internal static string Name(Guid workspace, string server) => LocalPipe.Name(workspace, server) + "." + Role;
    internal static string Revocation(Guid id) => $@"Local\Yomori.WebTask.Revoked.{id:N}";

    internal static int Verify(PipeStream pipe, string image)
    {
        image = Path.GetFullPath(image);
        if (File.GetAttributes(Path.GetDirectoryName(image)!).HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException();
        return LocalPipe.Verify(pipe, image);
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 12, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static bool Unique(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array) return node.EnumerateArray().All(Unique);
        if (node.ValueKind != JsonValueKind.Object) return true;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        return node.EnumerateObject().All(p => fields.Add(p.Name) && Unique(p.Value));
    }

    internal static async Task<T> ReadAsync<T>(Stream pipe, CancellationToken ct) where T : class
    {
        using var doc = await LocalPipe.ReadAsync<JsonDocument>(pipe, ct).ConfigureAwait(false);
        if (!Unique(doc.RootElement)) throw new InvalidDataException();
        return doc.RootElement.Deserialize<T>(Json) ?? throw new InvalidDataException();
    }
}

internal sealed record TaskHandshake(Guid Workspace, Guid Epoch, string Role, string Build, int Pid);
internal sealed record TaskLaunch(string TodayKey, [property: JsonRequired] long Revision, string ProfileVersion,
    string Slot, [property: JsonRequired] string? Channel, string? Digest = null);
internal sealed record TaskHalt(string Batch, string Channel, string? Slot = null, Guid RunOperation = default);
internal sealed record TaskEdit(string Action, string TodayKey, [property: JsonRequired] long Revision,
    string ProfileVersion, string Scope, string Slot, string Channel, string? TaskId, int? Index,
    int? Destination, bool? Enabled, Guid? UndoOperation);
internal sealed record TaskCall(Guid Id, string Action, Guid Operation = default, TaskLaunch? Launch = null,
    TaskHalt? Halt = null, TaskEdit? Edit = null, int Offset = 0, byte[]? Access = null, Guid Watch = default)
{
    public override string ToString() => nameof(TaskCall);

    internal bool Valid()
    {
        if (Id == Guid.Empty) return false;
        var plain = new TaskCall(Id, Action);
        if (Action == "operation") return Operation != Guid.Empty && this == (plain with { Operation = Operation });
        if (Action == "history") return Offset >= 0 && Offset % Protocol.PageSize == 0 && this == (plain with { Offset = Offset });
        if (Action == "channel") return Halt is { Slot: null, Channel: not null } && Halt.RunOperation == Guid.Empty &&
            this == (plain with { Halt = Halt });
        if (Access is not { Length: > 0 } || Watch == Guid.Empty) return false;
        var approved = plain with { Access = Access, Watch = Watch };
        return Action switch
        {
            "preflight" => Launch is { Digest: null } && this == (approved with { Launch = Launch }),
            "start" => Launch is { Digest.Length: 64 } && Operation != Guid.Empty &&
                this == (approved with { Launch = Launch, Operation = Operation }),
            "check-stop" => Halt is { Slot: null, Channel: not null } && Halt.RunOperation == Guid.Empty &&
                this == (approved with { Halt = Halt }),
            "stop" => Halt is { Slot: not null, Channel: not null } && Halt.RunOperation != Guid.Empty &&
                this == (approved with { Halt = Halt }),
            "edit" => Edit != null && Operation != Guid.Empty && this == (approved with { Edit = Edit, Operation = Operation }),
            _ => false
        };
    }
}

internal sealed record TaskStep(string TaskId, int WaitSeconds, bool BeforeConnect);
internal sealed record TaskQueue(string Channel, TaskStep[] Steps);
internal sealed record TaskAnswer(Guid Id, string? Error = null, bool Uncertain = false, long? Revision = null,
    string? Batch = null, RunInfo? Run = null, RunInfo[]? History = null, bool More = false,
    string? Digest = null, TaskQueue[]? Queues = null, string? Slot = null, Guid RunOperation = default)
{
    public override string ToString() => nameof(TaskAnswer);
}
