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
