namespace Yomori.Models;

// One immutable policy per invocation. Calendar compatibility and background scheduling
// are not implicit permission to log into another account.
internal enum ChannelLaunchPolicy
{
    Normal,
    OnlineOnly,
    CalendarConnect,
}

// A message alone is always an error. Only an explicit cancellation can settle as stopped.
internal sealed record StartupFailure(string Message, bool Stopped = false)
{
    internal static readonly StartupFailure Cancelled = new("已停止", true);
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(message))]
    public static implicit operator StartupFailure?(string? message) => message is null ? null : new(message);
    public override string ToString() => Message;
}
