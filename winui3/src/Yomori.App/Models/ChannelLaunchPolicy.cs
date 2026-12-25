namespace Yomori.Models;

// One immutable policy per invocation. Calendar compatibility and background scheduling
// are not implicit permission to log into another account.
internal enum ChannelLaunchPolicy
{
    Normal,
    OnlineOnly,
    CalendarConnect,
}
