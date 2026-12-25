using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Yomori.Models;

namespace Yomori.Services;

internal sealed unsafe class MiniYuanYuanTaskLogRuntime : ITaskLogGpuRuntime
{
    private const uint SearchDllLoadDir = 0x100, SearchUserDirs = 0x400, SearchSystem32 = 0x800;
    private const int MaxErrorLength = 1024;
    private const int MaxDeviceLength = 512;
    private readonly TaskLogMiniYuanYuanPrompt _prompt;
    private nint _shim, _handle;
    private delegate* unmanaged[Cdecl]<byte*, byte*, int, byte*, int, nint> _create;
    private delegate* unmanaged[Cdecl]<nint, void> _destroy;
    private delegate* unmanaged[Cdecl]<nint, int*, int, float*, float*, byte*, int, int> _evaluate;
    private delegate* unmanaged[Cdecl]<nint, byte*, int, int> _deviceInfo;
    public string Device { get; } = "Vulkan0 (llama.cpp MiniYuanYuan)";

    public MiniYuanYuanTaskLogRuntime(string directory)
    {
        _prompt = new TaskLogMiniYuanYuanPrompt(directory);
        if (!SetDefaultDllDirectories(SearchSystem32 | SearchUserDirs) || AddDllDirectory(directory) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Environment.SetEnvironmentVariable("GGML_VK_DISABLE_ASYNC", "1");
        Environment.SetEnvironmentVariable("GGML_VK_SUBALLOCATION_BLOCK_SIZE", "8388608");
        Environment.SetEnvironmentVariable("GGML_VK_DISABLE_COOPMAT2", "1");
        try
        {
            _shim = Load(directory, "minibicross-tasklog.dll");
            _create = (delegate* unmanaged[Cdecl]<byte*, byte*, int, byte*, int, nint>)
                Export(_shim, "minibicross_tasklog_create");
            _destroy = (delegate* unmanaged[Cdecl]<nint, void>)Export(_shim, "minibicross_tasklog_destroy");
            _evaluate = (delegate* unmanaged[Cdecl]<nint, int*, int, float*, float*, byte*, int, int>)
                Export(_shim, "minibicross_tasklog_eval");
            _deviceInfo = (delegate* unmanaged[Cdecl]<nint, byte*, int, int>)
                Export(_shim, "minibicross_tasklog_device_info");
            var error = stackalloc byte[MaxErrorLength];
            var model = Utf8(Path.Combine(directory, "model.gguf"));
            fixed (byte* modelPath = model)
            fixed (byte* deviceName = "Vulkan0\0"u8)
                _handle = _create(modelPath, deviceName, 99, error, MaxErrorLength);
            if (_handle == 0)
                throw new InvalidOperationException(ErrorText(error, MaxErrorLength) ?? "MiniYuanYuan Vulkan initialization failed.");
            var info = stackalloc byte[MaxDeviceLength];
            if (_deviceInfo(_handle, info, MaxDeviceLength) > 0 && ErrorText(info, MaxDeviceLength) is { } device)
                Device = device;
        }
        catch (Exception ex)
        {
            FailureLog.Write("log-model.miniyuanyuan-start", ex);
            Dispose();
            throw;
        }
    }

    public TaskLogModelJudgment Evaluate(TaskLogModelInput input)
    {
        var raw = EvaluateRaw(input);
        return TaskLogMiniYuanYuanOutput.Decode(raw.Sequence, raw.Keywords, raw.Prompt, input.Text ?? string.Empty);
    }

    internal TaskLogMiniYuanYuanRaw EvaluateRaw(TaskLogModelInput input)
    {
        if (_handle == 0) throw new ObjectDisposedException(nameof(MiniYuanYuanTaskLogRuntime));
        var encoded = _prompt.Encode(input);
        var sequence = new float[16];
        var keywordLogits = new float[encoded.Tokens.Length * 3];
        var error = new byte[MaxErrorLength];
        int result;
        fixed (int* tokens = encoded.Tokens)
        fixed (float* sequenceLogits = sequence)
        fixed (float* keyword = keywordLogits)
        fixed (byte* errorText = error)
            result = _evaluate(_handle, tokens, encoded.Tokens.Length, sequenceLogits, keyword, errorText, MaxErrorLength);
        if (result != 0)
            throw new TaskLogGpuException("log-model.miniyuanyuan-eval", result,
                ErrorText(error) ?? "MiniYuanYuan Vulkan evaluation failed.");
        return new TaskLogMiniYuanYuanRaw(sequence, keywordLogits, encoded);
    }

    public void Dispose()
    {
        if (_handle != 0 && _destroy != null) _destroy(_handle);
        _handle = 0;
        // The shim and llama.cpp backend registry are process-scoped; the worker
        // exits to release them, matching the existing GPU log model runtime.
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + '\0');
    private static nint Export(nint dll, string symbol) => NativeLibrary.GetExport(dll, symbol);

    private static string? ErrorText(byte* error, int capacity)
    {
        if (error == null || capacity <= 0) return null;
        var length = 0;
        while (length < capacity && error[length] != 0) length++;
        return length == 0 ? null : Encoding.UTF8.GetString(error, length);
    }

    private static string? ErrorText(byte[] error)
    {
        var length = Array.IndexOf(error, (byte)0);
        if (length < 0) length = error.Length;
        return length == 0 ? null : Encoding.UTF8.GetString(error, 0, length);
    }

    private static nint Load(string directory, string file)
    {
        var handle = LoadLibraryExW(Path.Combine(directory, file), 0, SearchDllLoadDir | SearchSystem32);
        return handle == 0 ? throw new Win32Exception(Marshal.GetLastWin32Error()) : handle;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint flags);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint AddDllDirectory(string path);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern nint LoadLibraryExW(string path, nint file, uint flags);
}

internal sealed record TaskLogMiniYuanYuanRaw(
    float[] Sequence,
    float[] Keywords,
    TaskLogMiniYuanYuanPromptEncoded Prompt);

internal static class TaskLogMiniYuanYuanOutput
{
    private const double Threshold = 0.55;

    internal static TaskLogModelJudgment Decode(
        float[] sequence,
        float[] keywordLogits,
        TaskLogMiniYuanYuanPromptEncoded prompt,
        string text)
    {
        if (sequence.Length != 16 || keywordLogits.Length != prompt.Tokens.Length * 3)
            throw new InvalidDataException("MiniYuanYuan output shape is invalid.");

        var (flat, flatConfidence) = ArgMax(sequence.AsSpan(0, 6));
        var label = flatConfidence >= Threshold ? flat : 0;
        var (scope, scopeConfidence) = ArgMax(sequence.AsSpan(6, 3));
        var (phase, phaseConfidence) = ArgMax(sequence.AsSpan(9, 3));
        var (outcome, _) = ArgMax(sequence.AsSpan(12, 4));
        var keywords = DecodeKeywords(keywordLogits, prompt, text);
        var boundary = scope is 1 or 2 && phase is 1 or 2 &&
            scopeConfidence >= Threshold && phaseConfidence >= Threshold &&
            (phase == 1 || outcome is 1 or 2 or 3) &&
            keywords.Count > 0
            ? new TaskLogBoundaryResult(
                (TaskLogBoundaryScope)scope,
                (TaskLogBoundaryPhase)phase,
                phase == 2 ? (TaskLogBoundaryOutcome)outcome : TaskLogBoundaryOutcome.None,
                keywords)
            : null;
        return new TaskLogModelJudgment(label, boundary);
    }

    private static (int Index, double Confidence) ArgMax(ReadOnlySpan<float> values)
    {
        if (values.Length == 0) throw new InvalidDataException("Empty model logits.");
        var best = 0;
        for (var index = 0; index < values.Length; index++)
        {
            if (!float.IsFinite(values[index])) throw new InvalidDataException("Invalid model logit.");
            if (values[index] > values[best]) best = index;
        }
        double sum = 0;
        foreach (var value in values) sum += Math.Exp((double)value - values[best]);
        return (best, 1.0 / sum);
    }

    private static IReadOnlyList<TaskLogModelKeyword> DecodeKeywords(
        float[] keywordLogits,
        TaskLogMiniYuanYuanPromptEncoded prompt,
        string text)
    {
        var raw = new List<(int Start, int End)>();
        var activeStart = -1;
        var activeEnd = -1;
        for (var index = 0; index < prompt.CurrentSpans.Length; index++)
        {
            var tokenIndex = prompt.CurrentOffset + index;
            var tag = ArgMaxTag(keywordLogits.AsSpan(tokenIndex * 3, 3));
            var span = prompt.CurrentSpans[index];
            var start = span.Start;
            var end = span.Start + span.Length;
            if (tag == 1)
            {
                Flush();
                activeStart = start;
                activeEnd = end;
            }
            else if (tag == 2 && activeStart >= 0)
                activeEnd = end;
            else
                Flush();
        }
        Flush();

        var cleaned = new List<(int Start, int End)>();
        foreach (var span in raw)
        {
            var start = span.Start;
            var end = span.End;
            while (start < end && text[start] is ' ' or '\t') start++;
            while (end > start && text[end - 1] is ' ' or '\t') end--;
            if (start < end && IsQuoteEdge(text[start])) start++;
            if (end > start && IsQuoteEdge(text[end - 1])) end--;
            if (start < end) cleaned.Add((start, end));
        }
        var intervals = PairedIntervals(text);
        var merged = new List<(int Start, int End)>();
        foreach (var (start, end) in cleaned)
        {
            if (merged.Count > 0)
            {
                var (previousStart, previousEnd) = merged[^1];
                var gap = previousEnd == start - 1 && text[previousEnd] == ' ';
                var inside = intervals.Any(pair => pair.Open < start && end <= pair.Close && pair.Open <= previousStart);
                if (gap && inside)
                {
                    merged[^1] = (previousStart, end);
                    continue;
                }
            }
            merged.Add((start, end));
        }
        return merged.Select(span => new TaskLogModelKeyword(span.Start, span.End - span.Start)).ToArray();

        void Flush()
        {
            if (activeStart >= 0 && activeEnd > activeStart)
                raw.Add((activeStart, activeEnd));
            activeStart = -1;
            activeEnd = -1;
        }
    }

    private static int ArgMaxTag(ReadOnlySpan<float> values)
    {
        var best = 0;
        for (var index = 0; index < values.Length; index++)
        {
            if (!float.IsFinite(values[index])) throw new InvalidDataException("Invalid model logit.");
            if (values[index] > values[best]) best = index;
        }
        return best;
    }

    private static bool IsQuoteEdge(char value) => value is '"' or '\'' or '“' or '”' or '「' or '」' or '『' or '』' or '`';

    private static List<(int Open, int Close)> PairedIntervals(string text)
    {
        var result = new List<(int Open, int Close)>();
        foreach (var (open, close) in new[] { ('[', ']'), ('“', '”'), ('「', '」'), ('『', '』'), ('(', ')'), ('（', '）') })
        {
            var stack = new Stack<int>();
            for (var index = 0; index < text.Length; index++)
            {
                if (text[index] == open) stack.Push(index);
                else if (text[index] == close && stack.Count > 0) result.Add((stack.Pop(), index));
            }
        }
        var quotes = new List<int>();
        for (var index = 0; index < text.Length; index++)
            if (text[index] == '"') quotes.Add(index);
        for (var index = 0; index + 1 < quotes.Count; index += 2)
            result.Add((quotes[index], quotes[index + 1]));
        return result;
    }
}
