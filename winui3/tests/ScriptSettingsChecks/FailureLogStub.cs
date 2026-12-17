namespace Yomori.Services;

// The production logger is outside these pure persistence and schema fixtures.
internal static class FailureLog
{
    internal enum Level { Error, Warning, Info }
    internal static bool HandledRouteTraceEnabled => false;
    internal static void Write(string operation, Level level = Level.Error, bool handledRoute = false) { }
}
