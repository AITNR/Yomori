namespace Yomori.Models
{
    // Runner integration also compiles against the real task model in the standard Windows build.
    public sealed class TaskConfig
    {
        public bool UseArgs { get; set; }
        public string Args { get; set; } = "";
        public int ConfirmEnterDelaySeconds { get; set; }
        public string LaunchPresetId { get; set; } = "";
        public string WaitMode { get; set; } = "";
        public bool IsScriptTask { get; set; }
        public string ChannelId { get; set; } = "";
        public string ScriptPath { get; set; } = "";
    }
    public static class WaitModes { public const string DirectProcess = "direct_process"; }
}
namespace Yomori.Services
{
    internal static class FailureLog
    {
        internal enum Level { Error, Warning, Info }

        internal static void Write(string operation, Exception? error = null, string? correlation = null, int? code = null,
            Level level = Level.Error, int? observations = null, long? elapsedMs = null, bool localOnly = false,
            bool coalesce = false, bool handledRoute = false) =>
            Console.Error.WriteLine($"{operation}: {error?.GetType().Name ?? level.ToString()}");
    }
    internal interface IMonitoredProcess { }
    internal sealed class ManagedProcessAdapter(System.Diagnostics.Process process) : IMonitoredProcess
    { internal System.Diagnostics.Process Process { get; } = process; }
}
