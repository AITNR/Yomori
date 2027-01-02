using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yomori.Contracts;

// A projection of a desktop approval for trusted local peers only. Never accept it from a browser.
// Every bit is required on the wire, even when false. No changes to Protocol or the W1 read role.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebTaskQueueAccess(
    [property: JsonRequired] string Slot,
    [property: JsonRequired] string Channel,
    [property: JsonRequired] bool Preflight,
    [property: JsonRequired] bool Start,
    [property: JsonRequired] bool Stop)
{
    public override string ToString() => nameof(WebTaskQueueAccess);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebTaskEditAccess(
    [property: JsonRequired] string Scope,
    [property: JsonRequired] string Slot,
    [property: JsonRequired] string Channel,
    [property: JsonRequired] ImmutableArray<string> TaskIds,
    [property: JsonRequired] bool Move,
    [property: JsonRequired] bool Toggle,
    [property: JsonRequired] bool Undo)
{
    public override string ToString() => nameof(WebTaskEditAccess);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WebTaskAccess(
    [property: JsonRequired] int Version,
    [property: JsonRequired] Guid Workspace,
    [property: JsonRequired] Guid DeviceId,
    [property: JsonRequired] Guid Epoch,
    [property: JsonRequired] Guid GrantId,
    [property: JsonRequired] DateTimeOffset ExpiresAt,
    [property: JsonRequired] ImmutableArray<WebTaskQueueAccess> Control,
    [property: JsonRequired] ImmutableArray<WebTaskEditAccess> Arrangement)
{
    public const int CurrentVersion = 1;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public override string ToString() => nameof(WebTaskAccess);

    public byte[] ToUtf8()
    {
        if (!IsWellFormed()) throw new InvalidOperationException("Invalid Web task approval.");
        var data = JsonSerializer.SerializeToUtf8Bytes(this, Json);
        if (data.Length > Protocol.MaxBytes) throw new InvalidOperationException("Web task approval too large.");
        return data;
    }

    // In .NET 8 duplicate properties otherwise overwrite earlier values and a missing offset
    // assumes local time. Use this boundary instead of the outer transport's serializer.
    public static bool TryRead(ReadOnlyMemory<byte> data, DateTimeOffset now, [NotNullWhen(true)] out WebTaskAccess? access)
    {
        access = null;
        if (data.Length is 0 or > Protocol.MaxBytes) return false;
        try
        {
            using var document = JsonDocument.Parse(data, new() { MaxDepth = 5 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !UniqueNames(root) ||
                !root.TryGetProperty("expiresAt", out var expires) || expires.ValueKind != JsonValueKind.String ||
                expires.GetString() is not { } value || !(value.EndsWith('Z') || value.EndsWith("+00:00", StringComparison.Ordinal)))
                return false;
            var parsed = root.Deserialize<WebTaskAccess>(Json);
            if (parsed == null || !parsed.IsWellFormed() || parsed.ExpiresAt <= now) return false;
            access = parsed;
            return true;
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; } // Invalid UTF-8 or unpaired surrogate.
    }

    private static bool UniqueNames(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array) return element.EnumerateArray().All(UniqueNames);
        if (element.ValueKind != JsonValueKind.Object) return true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().All(p => names.Add(p.Name) && UniqueNames(p.Value));
    }

    // Imported IDs outside this subset remain desktop-only. Empty channel denotes only the local queue.
    private static bool ValidId(string? id) => id is { Length: > 0 and <= 160 } &&
        id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    internal static bool ValidChannel(string? id) => id is { Length: <= 64 } &&
        !id.Equals("local", StringComparison.OrdinalIgnoreCase) &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool ValidScope(string? scope) => scope == "daily" ||
        scope is { Length: 6 } && scope.StartsWith("week-", StringComparison.Ordinal) && scope[5] is >= '0' and <= '6' ||
        scope is { Length: 10 } && DateOnly.TryParseExact(scope, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    internal bool IsWellFormed()
    {
        if (Version != CurrentVersion || Workspace == Guid.Empty || DeviceId == Guid.Empty || Epoch == Guid.Empty ||
            GrantId == Guid.Empty || ExpiresAt == default || ExpiresAt.Offset != TimeSpan.Zero ||
            Control.IsDefault || Arrangement.IsDefault || Control.IsEmpty && Arrangement.IsEmpty) return false;

        // Fail the complete approval for ambiguous rows. Never merge bits across approvals.
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Control)
            if (row == null || !ValidId(row.Slot) || !ValidChannel(row.Channel) ||
                !keys.Add($"{row.Slot}/{row.Channel}") || (row.Start && !row.Preflight) || (!row.Preflight && !row.Stop)) return false;
        foreach (var row in Arrangement)
            if (row == null || !ValidScope(row.Scope) || !ValidId(row.Slot) || !ValidChannel(row.Channel) ||
                !keys.Add($"{row.Scope}/{row.Slot}/{row.Channel}") || (!row.Move && !row.Toggle) ||
                row.TaskIds.IsDefaultOrEmpty || !row.TaskIds.All(ValidId) ||
                row.TaskIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != row.TaskIds.Length) return false;
        return true;
    }
}

public enum WebTaskControlAction { Preflight = 1, Start, Stop }
public enum WebTaskEditAction { Move = 1, Toggle, UndoMove, UndoToggle }

// Construct from the live, trusted pairing and the current desktop approval. Revocation state
// stays in process. Replace the approval and cancel its token on every change, including narrowing.
public sealed class WebTaskAccessPolicy(
    Guid workspace, Guid deviceId, Guid epoch, DateTimeOffset sessionExpiresAt,
    ImmutableArray<string> visibleChannels, CancellationToken sessionRevoked,
    WebTaskAccess? approval, CancellationToken approvalRevoked, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly bool _validSession = workspace != Guid.Empty && deviceId != Guid.Empty && epoch != Guid.Empty &&
        !visibleChannels.IsDefaultOrEmpty && visibleChannels.All(WebTaskAccess.ValidChannel) &&
        visibleChannels.Distinct(StringComparer.OrdinalIgnoreCase).Count() == visibleChannels.Length;
    private readonly WebTaskAccess? _approval = approval != null && approval.IsWellFormed() &&
        approval.Workspace == workspace && approval.DeviceId == deviceId && approval.Epoch == epoch &&
        approval.ExpiresAt <= sessionExpiresAt && !visibleChannels.IsDefault &&
        approval.Control.All(q => visibleChannels.Contains(q.Channel)) &&
        approval.Arrangement.All(q => visibleChannels.Contains(q.Channel)) ? approval : null;

    private bool LiveSession => _validSession && sessionRevoked.CanBeCanceled &&
        !sessionRevoked.IsCancellationRequested && _clock.GetUtcNow() < sessionExpiresAt;

    public bool CanRead(string channel) => LiveSession && visibleChannels.Contains(channel);

    [MemberNotNullWhen(true, nameof(_approval))]
    private bool Current(Guid grantId) => _approval != null && _approval.GrantId == grantId && LiveSession &&
        approvalRevoked.CanBeCanceled && !approvalRevoked.IsCancellationRequested && _clock.GetUtcNow() < _approval.ExpiresAt;

    // Host supplies ALL actual queues after resolving the target. No wildcard or null stop target.
    public bool CanControl(Guid grantId, WebTaskControlAction action, string slot, ImmutableArray<string> channels)
    {
        if (!Current(grantId) || channels.IsDefaultOrEmpty || (action == WebTaskControlAction.Stop && channels.Length != 1) ||
            channels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != channels.Length) return false;
        foreach (var channel in channels)
        {
            var row = _approval.Control.FirstOrDefault(q => q.Slot == slot && q.Channel == channel);
            if (row == null) return false;
            var allowed = action switch
            {
                WebTaskControlAction.Preflight => row.Preflight,
                WebTaskControlAction.Start => row.Preflight && row.Start,
                WebTaskControlAction.Stop => row.Stop,
                _ => false
            };
            if (!allowed) return false;
        }
        return true;
    }

    // Host determines the complete affected range and, for undo, verifies ownership of the top edit.
    public bool CanEdit(Guid grantId, WebTaskEditAction action, string scope, string slot, string channel,
        ImmutableArray<string> affectedTaskIds)
    {
        if (!Current(grantId) || affectedTaskIds.IsDefaultOrEmpty) return false;
        var row = _approval.Arrangement.FirstOrDefault(q => q.Scope == scope && q.Slot == slot && q.Channel == channel);
        if (row == null || affectedTaskIds.Except(row.TaskIds, StringComparer.Ordinal).Any()) return false;
        return action switch
        {
            WebTaskEditAction.Move => row.Move,
            WebTaskEditAction.Toggle => row.Toggle && affectedTaskIds.Length == 1,
            WebTaskEditAction.UndoMove => row.Undo && row.Move,
            WebTaskEditAction.UndoToggle => row.Undo && row.Toggle && affectedTaskIds.Length == 1,
            _ => false
        };
    }
}
