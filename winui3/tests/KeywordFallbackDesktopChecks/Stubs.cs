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
        internal static void Write(string name, Exception error, bool localOnly) =>
            Console.Error.WriteLine($"{name}: {error.GetType().Name}");
    }
    internal interface IMonitoredProcess { }
    internal sealed class ManagedProcessAdapter(System.Diagnostics.Process process) : IMonitoredProcess
    { internal System.Diagnostics.Process Process { get; } = process; }
}
