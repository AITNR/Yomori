using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Yomori.Services;

/// <summary>Windows x64 C ABI from the exact b12977 DLLs pinned by the import manifest.</summary>
internal sealed unsafe class MiniMindTaskLogRuntime : ITaskLogGpuRuntime
{
    private const uint SearchDllLoadDir = 0x100, SearchUserDirs = 0x400, SearchSystem32 = 0x800;
    private nint _llama, _model, _context, _memory;
    private bool _backendInitialized;
    private readonly TaskLogMiniMindPrompt _prompt;
    private delegate* unmanaged[Cdecl]<nint, byte, void> _clear;
    private delegate* unmanaged[Cdecl]<nint, Batch, int> _decode;
    private delegate* unmanaged[Cdecl]<int*, int, Batch> _batch;
    private delegate* unmanaged[Cdecl]<nint, int, float*> _logits;
    public string Device { get; } = "Vulkan0 (llama.cpp b12977)";

    public MiniMindTaskLogRuntime(string directory)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || sizeof(ModelOptions) != 80 ||
            sizeof(ContextOptions) != 176 || sizeof(Batch) != 56)
            throw new PlatformNotSupportedException("MiniMind3 requires the Windows x64 b12977 ABI.");
        using (var vocab = File.OpenRead(Path.Combine(directory, "tokenizer.json")))
            _prompt = new TaskLogMiniMindPrompt(new TaskLogTokenizer(vocab));

        // Only the verified package directory and Windows system DLL directory are searched by
        // this isolated worker. Keep the search directory registered through process lifetime.
        if (!SetDefaultDllDirectories(SearchSystem32 | SearchUserDirs) || AddDllDirectory(directory) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Environment.SetEnvironmentVariable("GGML_VK_DISABLE_ASYNC", "1");
        Environment.SetEnvironmentVariable("GGML_VK_SUBALLOCATION_BLOCK_SIZE", "8388608");
        Environment.SetEnvironmentVariable("GGML_VK_DISABLE_COOPMAT2", "1");
        try
        {
            _llama = Load(directory, "llama.dll");
            var ggml = Load(directory, "ggml.dll");
            var ggmlBase = Load(directory, "ggml-base.dll");
            var fullyOffloaded = 0;
            ((delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, byte*, nint, void>, nint, void>)
                Export(_llama, "llama_log_set"))(&Observe, (nint)(&fullyOffloaded));
            try
            {
                ((delegate* unmanaged[Cdecl]<void>)Export(_llama, "llama_backend_init"))();
                _backendInitialized = true;
                var load = (delegate* unmanaged[Cdecl]<byte*, nint>)Export(ggml, "ggml_backend_load");
                foreach (var file in new[] { "ggml-cpu-x64.dll", "ggml-vulkan.dll" })
                {
                    var pathBytes = Utf8(Path.Combine(directory, file));
                    fixed (byte* path = pathBytes)
                        if (load(path) == 0) throw new InvalidOperationException("GPU backend registration failed.");
                }
                nint device;
                fixed (byte* name = "Vulkan0\0"u8)
                    device = ((delegate* unmanaged[Cdecl]<byte*, nint>)Export(ggml, "ggml_backend_dev_by_name"))(name);
                if (device == 0) throw new InvalidOperationException("Vulkan0 was not registered.");
                var type = ((delegate* unmanaged[Cdecl]<nint, int>)Export(ggmlBase, "ggml_backend_dev_type"))(device);
                var description = Marshal.PtrToStringUTF8(((delegate* unmanaged[Cdecl]<nint, nint>)
                    Export(ggmlBase, "ggml_backend_dev_description"))(device)) ?? string.Empty;
                if (type is not (1 or 2) || new[] { "llvmpipe", "lavapipe", "swiftshader", "basic render" }
                    .Any(software => description.Contains(software, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Vulkan0 is not a hardware GPU.");
                if (description.Length > 0) Device = $"{Device}: {description}";
                var buffer = ((delegate* unmanaged[Cdecl]<nint, nint>)Export(ggmlBase, "ggml_backend_dev_buffer_type"))(device);
                if (buffer == 0) throw new InvalidOperationException("Vulkan device-local buffer type is unavailable.");
                nint* devices = stackalloc nint[2] { device, 0 };
                var options = ((delegate* unmanaged[Cdecl]<ModelOptions>)Export(_llama, "llama_model_default_params"))();
                options.Devices = (nint)devices;
                options.GpuLayers = 999;
                options.LoadMode = 0;
                var modelBytes = Utf8(Path.Combine(directory, "model-q4_0.gguf"));
                fixed (byte* modelPath = modelBytes)
                fixed (byte* pattern = "^token_embd\\.weight$\0"u8)
                {
                    Placement* placement = stackalloc Placement[2] { new((nint)pattern, buffer), default };
                    options.Placements = (nint)placement;
                    _model = ((delegate* unmanaged[Cdecl]<byte*, ModelOptions, nint>)Export(_llama, "llama_model_load_from_file"))(modelPath, options);
                }
                if (_model == 0 || fullyOffloaded == 0) throw new InvalidOperationException("MiniMind3 was not fully offloaded to Vulkan.");

                var config = ((delegate* unmanaged[Cdecl]<ContextOptions>)Export(_llama, "llama_context_default_params"))();
                (config.Context, config.BatchSize, config.UBatchSize) = (256, 8, 4);
                config.Threads = config.BatchThreads = 1;
                _context = ((delegate* unmanaged[Cdecl]<nint, ContextOptions, nint>)Export(_llama, "llama_init_from_model"))(_model, config);
                if (_context == 0 || ((delegate* unmanaged[Cdecl]<nint, uint>)Export(_llama, "llama_n_ctx"))(_context) < TaskLogMiniMindPrompt.MaxTokens)
                    throw new InvalidOperationException("MiniMind3 context initialization failed.");
                _memory = ((delegate* unmanaged[Cdecl]<nint, nint>)Export(_llama, "llama_get_memory"))(_context);
                _clear = (delegate* unmanaged[Cdecl]<nint, byte, void>)Export(_llama, "llama_memory_clear");
                _batch = (delegate* unmanaged[Cdecl]<int*, int, Batch>)Export(_llama, "llama_batch_get_one");
                _decode = (delegate* unmanaged[Cdecl]<nint, Batch, int>)Export(_llama, "llama_decode");
                _logits = (delegate* unmanaged[Cdecl]<nint, int, float*>)Export(_llama, "llama_get_logits_ith");
            }
            finally
            {
                // The startup evidence pointer belongs to this stack frame only.
                ((delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, byte*, nint, void>, nint, void>)
                    Export(_llama, "llama_log_set"))(&Observe, 0);
            }
        }
        catch {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.mini-mind-task-log-run.mini-mind-task-log.c8ff445c", handledRoute: true);
            Dispose(); throw;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void Observe(int level, byte* text, nint state)
    {
        if (state == 0 || text == null || level < 2) return;
        if (Marshal.PtrToStringUTF8((nint)text)?.Contains("offloaded 9/9 layers to GPU", StringComparison.Ordinal) == true)
            *(int*)state = 1;
    }

    public TaskLogModelJudgment Evaluate(TaskLogModelInput input) =>
        TaskLogModelJudgment.FromLabel(TaskLogModelWire.SelectLabel(EvaluateLogits(input)));

    internal float[] EvaluateLogits(TaskLogModelInput input)
    {
        var tokens = _prompt.Encode(input);
        _clear(_memory, 0);
        fixed (int* ids = tokens)
        {
            for (var offset = 0; offset < tokens.Length; offset += 8)
            {
                var result = _decode(_context, _batch(ids + offset, Math.Min(8, tokens.Length - offset)));
                if (result != 0)
                    throw new TaskLogGpuException("log-model.llama-decode-result", result, "MiniMind3 GPU decode failed.");
            }
        }
        var logits = _logits(_context, -1);
        if (logits == null) throw new InvalidOperationException("MiniMind3 GPU logits are missing.");
        return new ReadOnlySpan<float>(logits + 51, 6).ToArray();
    }

    public void Dispose()
    {
        if (_context != 0) ((delegate* unmanaged[Cdecl]<nint, void>)Export(_llama, "llama_free"))(_context);
        if (_model != 0) ((delegate* unmanaged[Cdecl]<nint, void>)Export(_llama, "llama_model_free"))(_model);
        if (_backendInitialized) ((delegate* unmanaged[Cdecl]<void>)Export(_llama, "llama_backend_free"))();
        _context = _model = 0;
        _backendInitialized = false;
        // DLLs are intentionally process-scoped: ggml keeps backend registries and callbacks.
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + '\0');
    private static nint Export(nint dll, string symbol) => NativeLibrary.GetExport(dll, symbol);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct Placement(nint pattern, nint buffer) { public nint Pattern = pattern, Buffer = buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Batch { public int Count; public nint Tokens, Embeddings, Positions, SeqCounts, SeqIds, LogitFlags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ModelOptions
    {
        public nint Devices, Placements;
        public int GpuLayers, SplitMode, LoadMode, LazyMode, MainGpu;
        public nint TensorSplit, Progress, ProgressData, Overrides;
        public byte VocabOnly, CheckTensors, UseExtraBuffers, NoHost, NoAlloc, LoadMtp;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ContextOptions
    {
        public uint Context, BatchSize, UBatchSize, Sequences, Snapshots, MaxOutputs, MaxSeqOutputs;
        public int Threads, BatchThreads, ContextType, RopeType, PoolingType, AttentionType, FlashAttentionType;
        public float RopeBase, RopeScale, YarnExtrapolation, YarnAttention, YarnFast, YarnSlow;
        public uint YarnOriginal;
        public nint Evaluate, EvaluateData;
        public int TypeK, TypeV;
        public nuint MoeCache;
        public float MoeCpuShare;
        public nint Abort, AbortData;
        public byte Embeddings, OffloadKqv, NoPerf, OpOffload, SwaFull, KvUnified;
        public nint Samplers;
        public nuint SamplerCount;
        public nint OtherContext;
    }
}
