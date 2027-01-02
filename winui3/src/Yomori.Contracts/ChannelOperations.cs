using System.Text.Json.Serialization;

namespace Yomori.Contracts;

// Secrets are accepted only on the paired UI's one-use apply command, never journalled.
public sealed record ChannelAction(string Kind, string? Account = null, bool? Admin = null,
    bool? Hide = null, bool? Locked = null, string? Bridge = null, string? Generation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Secret = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WizardSupplement? Supplement = null)
{
    public override string ToString() => "ChannelAction";
}

public sealed record ChannelAccount(string Name, bool Usable, bool IsCurrentUser, string Detail, string Note, bool Admin)
{
    public override string ToString() => "ChannelAccount";
}

public sealed record ChannelDetail(string Id, string Bridge, bool InputLocked, bool AllInputLocked);
public sealed record ChannelDetails(ChannelDetail[] Channels, ChannelAccount[]? Accounts = null, bool Partial = false,
    string? Message = null, string? Directory = null, bool NeverExpires = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WizardProgress? Wizard = null);

public sealed record WizardSupplement(Guid Previous, string Version, string? Ini = null)
{
    public override string ToString() => "WizardSupplement";
}

public sealed record WizardProgress(Guid Operation, string State, string Message,
    string? Version = null, int Step = 0, int Total = 0);
