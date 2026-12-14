using System.Diagnostics;
using System.Text;

namespace Yomori.Services;

// Owned by the stream gate. The last 512 observations per stage bound both
// memory and the cost of a summary. No capability or user-supplied text here.
internal sealed class FrameTimings(Action<string> log, bool window, bool control, bool bgra, string? correlation = null)
{
    internal enum Stage
    {
        Open, Validate, CaptureGate, CaptureRpc, ConfirmRpc, AgentQueue, AgentWork,
        ConfirmQueue, ConfirmWork, NewFrame, Clock, Export, Mutex, Submit, Map, Rows, Acquire, Release, Age
    }

    private const int Capacity = 512;
    private readonly Dictionary<Stage, Samples> _series = new();
    private long _confirmed, _failed, _cancelled, _timeouts, _expired, _changed, _discarded;
    private bool _reported;

    private sealed class Samples
    {
        internal readonly long[] Values = new long[Capacity];
        internal long Count;
        internal void Add(long value) => Values[Count++ % Capacity] = value;

        internal void Append(StringBuilder text)
        {
            int n = (int)Math.Min(Count, Capacity);
            var data = Values[..n];
            Array.Sort(data);
            long P(int percentile) => data[(n * percentile + 99) / 100 - 1];
            text.Append($"{Count}:{P(50)}/{P(95)}/{P(99)}");
        }
    }

    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("YOMORI_FRAME_TIMING") == "1";
    internal static long Start(FrameTimings? sink) => sink == null ? 0 : Stopwatch.GetTimestamp();
    internal void End(Stage stage, long start) => Add(stage, Stopwatch.GetElapsedTime(start).Ticks / 10);
    internal readonly struct Span(FrameTimings? sink, Stage stage) : IDisposable
    {
        private readonly long _start = Start(sink);
        public void Dispose() => sink?.End(stage, _start);
    }

    internal void Add(Stage stage, long us)
    {
        if (us < 0 || us > 60_000_000) return;
        if (!_series.TryGetValue(stage, out var values)) _series.Add(stage, values = new());
        values.Add(us);
    }

    internal void Agent(long?[]? fields, bool confirm = false)
    {
        if (fields is not [var queued, var work, var wait, var clock, var export]) return;
        if (queued.HasValue) Add(confirm ? Stage.ConfirmQueue : Stage.AgentQueue, queued.Value);
        if (work.HasValue) Add(confirm ? Stage.ConfirmWork : Stage.AgentWork, work.Value);
        if (confirm) return;
        if (wait.HasValue) Add(Stage.NewFrame, wait.Value);
        if (clock.HasValue) Add(Stage.Clock, clock.Value);
        if (export.HasValue) Add(Stage.Export, export.Value);
    }

    internal void Confirmed(long capturedAtMs)
    {
        _confirmed++;
        Add(Stage.Age, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - capturedAtMs) * 1000);
    }

    internal void Discard() => _discarded++;
    internal void Invalidated(bool changed)
    {
        _failed++;
        if (changed) _changed++; else _expired++;
    }

    internal void Failed(Exception error, bool deadline = false)
    {
        _failed++;
        if (deadline || error is TimeoutException) _timeouts++;
        else if (error is OperationCanceledException) _cancelled++;
        else if (error.Message.Contains("过期")) _expired++;
        else if (error.Message.Contains("代次") || error.Message.Contains("换代") ||
                 error.Message.Contains("已改变") || error.Message.Contains("已更换")) _changed++;
        else if (error.Message.Contains("超时") || error.Message.Contains("未等到") ||
                 error.Message.Contains("剩余时间不足") || error.Message.Contains("此通道正在取帧")) _timeouts++;
        else if (error.Message.Contains("已取消") || error.Message.Contains("已停止")) _cancelled++;
    }

    internal void Report()
    {
        if (_reported) return;
        _reported = true;
        try
        {
            var text = new StringBuilder("[frame-timing-us] ");
            text.Append(window ? "window" : "channel").Append(control ? "/control" : "/read")
                .Append(bgra ? "/bgra8" : "/d3d11")
                .Append($" confirmed={_confirmed} failed={_failed} cancelled={_cancelled} timeouts={_timeouts}")
                .Append($" expired={_expired} changed={_changed} discarded={_discarded}");
            foreach (var (stage, series) in _series)
            {
                text.Append(' ').Append(stage).Append('=');
                series.Append(text);
            }
            log(text.ToString());
        }
        catch (Exception error)
        {
            FailureLog.Write("mcp-frame.timing-report-failed", error, correlation, level: FailureLog.Level.Warning);
        }
    }
}
