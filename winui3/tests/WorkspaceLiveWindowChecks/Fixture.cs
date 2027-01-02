using Yomori.Contracts;
using Yomori.Services;

namespace Yomori.Backend.Windows
{
    // Keep the actual TCP session, gate, frame checks and unified owner. Only the
    // physical GPU slot, OS session lookup and remote agent are simulated.
    public sealed partial class WorkspaceAgent(AgentSessionServer server)
    {
        private readonly AgentSessionServer _server = server;
        private readonly (string Account, int Session) _target = ("window-check", 73);
        internal const string Ref = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        internal const string Source = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        internal const string Binding = "cccccccccccccccccccccccccccccccc";
        internal const string Video = "dddddddddddddddddddddddddddddddd";
        internal static readonly SkyInspection View = new("sample.exe", 1920, 1080);
        internal bool Retired;
        private bool SeparateSession => true;
        private string Channel => "window-check";
        private bool GpuCurrent(string generation) => !Retired && _server.IsCurrentGeneration(generation);
        private string Readiness(string generation) => GpuCurrent(generation) ? "ready" : "offline";
        internal async Task<bool> Reserve(string generation, Func<bool> approved, int milliseconds, CancellationTokenSource stop)
        {
            string? reserved = null;
            try
            {
                var origin = await ReserveWindowAsync(generation, _server.CaptureEpoch(generation)!.Value, 57, View,
                    Ref, approved, milliseconds, stop, stop.Token, value => reserved = value);
                return reserved == Video && origin.Binding == Video;
            }
            catch (InvalidOperationException) { return false; }
        }
        internal Task CheckVideo(string generation, CancellationToken token) =>
            CheckWindowAsync(_windowOrigin!, generation, token, () => true);
        internal void CloseVideo()
        {
            if (_windowOrigin is { } origin) RetireWindow(origin);
        }
    }
}

namespace Yomori.Services
{
    internal sealed class DirectFrameSlot(long adapter, int width, int height, string user, string format, int[]? crop, string channel) : IDisposable
    {
        internal static int Returned;
        internal string Target { get; } = adapter == 57 && width == 1920 && height == 1080 && user == channel &&
            format == "buffered-d3d11" && crop == null ? Guid.NewGuid().ToString("N") : throw new InvalidOperationException();
        internal void WithInput(Action check) { check(); Returned++; }
        public void Dispose() { }
    }
    public sealed class RuntimeRecord { }
    public sealed class RuntimeHistoryItem
    {
        public int Count { get; set; }
        public long TotalSeconds { get; set; }
        public double AverageSeconds { get; set; }
        public string AverageText { get; set; } = "";
        public long LastSeconds { get; set; }
        public string LastText { get; set; } = "";
        public string LastTime { get; set; } = "";
    }
}

namespace Yomori.Models
{
    public sealed class TaskConfig
    {
        public bool HasEnabledSubtasks => false;
        public bool ExternalLogActive => false;
        public string? MasProfileJson { get; set; }
        public string ScriptPath { get; set; } = "";
        public bool UseArgs { get; set; }
        public string Args { get; set; } = "";
        public string WaitMode { get; set; } = "";
        public TaskConfig Clone() => (TaskConfig)MemberwiseClone();
    }
    public sealed class RdpTaskEvent { }
    public sealed class RdpCandidateProcess { }
    internal sealed class AnalyzedTaskError { }
}
