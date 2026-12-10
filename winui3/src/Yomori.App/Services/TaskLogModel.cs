using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Yomori.Services;

/// <summary>One on-demand Vulkan runtime shared by all task log streams.</summary>
internal static class TaskLogModel
{
    internal const string ModelHash = "7a8ea3d828f05e2daef297d77cbd3aec5e476db52e877a86725e123f70567aa2";
    internal const string TokenizerHash = "71f32c68cf63a15355a8fc171b7594b3d41870fe0ddb54fc6aefa55f73a4a668";
    private static readonly string DirectoryPath = Path.Combine(AppContext.BaseDirectory, "assets", "task-log-model");
    private static readonly string ServerPath = Path.Combine(DirectoryPath, "llama-server.exe");
    private static readonly string ModelPath = Path.Combine(DirectoryPath, "model-q4_0.gguf");
    private static readonly string TokenizerPath = Path.Combine(DirectoryPath, "tokenizer.json");
    private static readonly object SessionLock = new();
    private static bool _enabled;
    private static int _users;
    private static Session? _current;
    private static Task _stopping = Task.CompletedTask;

    public static bool Installed => File.Exists(ServerPath) && File.Exists(ModelPath) && File.Exists(TokenizerPath);
    public static bool Enabled => Volatile.Read(ref _enabled);

    public static void SetEnabled(bool enabled)
    {
        lock (SessionLock)
        {
            Volatile.Write(ref _enabled, enabled);
            if (!enabled) StopSession();
        }
    }

    /// <summary>Keep one shared session available while a log stream or history analysis needs it.</summary>
    public static Usage Acquire()
    {
        lock (SessionLock)
        {
            _users++;
            return new Usage();
        }
    }

    private static void StopSession()
    {
        if (_current is not { } session) return;
        _current = null;
        _stopping = session.StopAsync();
    }

    internal sealed class Usage : IDisposable
    {
        private bool _disposed;

        public Session? ActiveSession
        {
            get
            {
                lock (SessionLock)
                {
                    if (_disposed || !_enabled) return null;
                    if (_current is null && Installed) _current = new Session(_stopping);
                    return _current;
                }
            }
        }

        public void Dispose()
        {
            lock (SessionLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (--_users == 0) StopSession();
            }
        }
    }

    internal sealed class Session
    {
        private readonly object _gate = new();
        private readonly SemaphoreSlim _slots = new(1);
        private readonly CancellationTokenSource _stop = new();
        private Task? _previousStop;
        private Task<Runtime?>? _server;
        private int _queued;

        public Session(Task previousStop) => _previousStop = previousStop;

        private Task<Runtime?> GetServerAsync()
        {
            lock (_gate)
            {
                if (_stop.IsCancellationRequested) return Task.FromResult<Runtime?>(null);
                if (_server is not null) return _server;

                var previousStop = _previousStop!;
                _previousStop = null;
                return _server = Task.Run(async () =>
                {
                    await previousStop.ConfigureAwait(false);
                    return await StartAsync(_stop.Token).ConfigureAwait(false);
                });
            }
        }

        public async Task<bool> CheckReadyAsync(CancellationToken cancellation) =>
            await GetServerAsync().WaitAsync(cancellation).ConfigureAwait(false) is not null;

        public Task StopAsync()
        {
            lock (_gate)
            {
                _stop.Cancel();
                var server = _server;
                var previousStop = _previousStop;
                // A projector can hold this session after its stream ends. Drop the runtime and tokenizer.
                _server = null;
                _previousStop = null;
                return server is null ? previousStop ?? Task.CompletedTask : Task.Run(async () =>
                {
                    var runtime = await server.ConfigureAwait(false);
                    runtime?.Dispose();
                });
            }
        }

        /// <summary>Null is a runtime miss, 0 is a deliberate model classification.</summary>
        public async Task<int?> ClassifyAsync(string name, string text, string[] history, CancellationToken cancellation = default)
        {
            if (_stop.IsCancellationRequested || cancellation.IsCancellationRequested) return null;
            if (Interlocked.Increment(ref _queued) > 64)
            {
                Interlocked.Decrement(ref _queued);
                return null;
            }

            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                var runtime = await GetServerAsync().WaitAsync(deadline.Token).ConfigureAwait(false);
                if (runtime is null) return null;
                await _slots.WaitAsync(deadline.Token).ConfigureAwait(false);
                try
                {
                    return await Task.Run(() => runtime.ScoreAsync(name, text, history, deadline.Token), deadline.Token)
                        .ConfigureAwait(false);
                }
                finally { _slots.Release(); }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or
                                       InvalidOperationException or OperationCanceledException or FormatException or KeyNotFoundException)
            {
                return null;
            }
            finally { Interlocked.Decrement(ref _queued); }
        }
    }

    private static async Task<Runtime?> StartAsync(CancellationToken stop)
    {
        if (stop.IsCancellationRequested) return null;
        Runtime? runtime = null;
        try
        {
            using (var model = File.OpenRead(ModelPath))
            {
                if (!Convert.ToHexString(SHA256.HashData(model)).Equals(ModelHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Task log model hash differs from V27");
            }
            stop.ThrowIfCancellationRequested();
            TaskLogTokenizer tokenizer;
            using (var vocabulary = File.OpenRead(TokenizerPath))
            {
                if (!Convert.ToHexString(SHA256.HashData(vocabulary)).Equals(TokenizerHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Task log tokenizer hash differs from V27");
                vocabulary.Position = 0;
                tokenizer = new TaskLogTokenizer(vocabulary);
            }

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var start = new ProcessStartInfo(ServerPath)
            {
                WorkingDirectory = DirectoryPath, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var arg in new[] { "--host", "127.0.0.1", "--port", port.ToString(), "--api-key", key,
                "--offline", "--no-webui", "--no-slots", "--model", ModelPath,
                "--device", "Vulkan0", "--n-gpu-layers", "999", "--ctx-size", "160", "--parallel", "1",
                "--threads", "1", "--threads-batch", "1", "--batch-size", "8", "--ubatch-size", "4",
                "--no-context-shift", "--cache-ram", "0", "--ctx-checkpoints", "0", "--reasoning", "off",
                "--load-mode", "none", "--override-tensor", @"^token_embd\.weight$=Vulkan0", "-lv", "4" })
                start.ArgumentList.Add(arg);
            start.Environment["GGML_VK_DISABLE_ASYNC"] = "1";
            start.Environment["GGML_VK_SUBALLOCATION_BLOCK_SIZE"] = "8388608";
            start.Environment["GGML_VK_DISABLE_COOPMAT2"] = "1";

            var process = new Process { StartInfo = start };
            var gpu = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(string? value)
            {
                if (value?.Contains("offloaded 9/9 layers to GPU", StringComparison.Ordinal) == true)
                    gpu.TrySetResult();
            }
            process.OutputDataReceived += (_, e) => Observe(e.Data);
            process.ErrorDataReceived += (_, e) => Observe(e.Data);
            stop.ThrowIfCancellationRequested();
            if (!process.Start()) throw new InvalidOperationException("Could not start Vulkan runtime");
            runtime = new Runtime(process, port, key, tokenizer);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(stop);
            startup.CancelAfter(TimeSpan.FromSeconds(15));
            while (!process.HasExited)
            {
                try
                {
                    using var response = await runtime.Client.GetAsync("health", startup.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        await gpu.Task.WaitAsync(startup.Token).ConfigureAwait(false);
                        return runtime;
                    }
                }
                catch (HttpRequestException) { }
                await Task.Delay(100, startup.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceWarning("Task log model unavailable: {0}", ex.GetType().Name);
        }
        runtime?.Dispose();
        return null;
    }

    private sealed class Runtime : IDisposable
    {
        // Token sequences exported from PanelPrompt and the V27 tokenizer.
        private static readonly int[] Prefix = { 1,118,4849,234,1547,1958,2800,1372,302,51,1821,4601,459,989,1740,1616,294,52,1740,1725,294,53,1740,5294,294,54,1740,1996,294,55,1740,3403,5757,294,56,1740,388,2505,746,302,2848,1740,764,6302,1725,4863,5294,294,322,139,1107,464,2980,2033,758,51,302,2,234,1,832,311,234 };
        private static readonly int[] Suffix = { 2,234,1,1388,570,811,234,25,234,234,26,234,234 };
        private static readonly int[] Focus = { 1740,2326,388,337 };
        private static readonly int[] Current = { 2672,3702,337 };
        private static readonly int[][] Bias = Enumerable.Range(51, 6).Select(id => new[] { id, 64 }).ToArray();
        private readonly Process _process;
        private readonly TaskLogTokenizer _tokenizer;
        private readonly Dictionary<string, int[]> _tokens = new(StringComparer.Ordinal);
        private int _disposed;

        public HttpClient Client { get; }

        public Runtime(Process process, int port, string key, TaskLogTokenizer tokenizer)
        {
            _process = process;
            _tokenizer = tokenizer;
            Client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            };
            Client.DefaultRequestHeaders.Authorization = new("Bearer", key);
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }

        public async Task<int?> ScoreAsync(string name, string text, string[] history, CancellationToken token)
        {
            if (_process.HasExited) return null;
            var prompt = new List<int>(128);
            prompt.AddRange(Prefix);
            if (name.Length > 0)
            {
                prompt.AddRange(Focus);
                prompt.AddRange(Tokens(name).Take(12));
                prompt.Add(234);
            }
            var current = Tokens(text)
                .Take(Math.Min(38, 128 - prompt.Count - Current.Length - Suffix.Length)).ToArray();
            var room = 128 - prompt.Count - Current.Length - current.Length - Suffix.Length;
            var context = new Stack<int[]>();
            for (var i = history.Length - 1; i >= 0 && room > 1; i--)
            {
                var chunk = Tokens(history[i])
                    .Take(Math.Min(22, room - 1)).Append(234).ToArray();
                context.Push(chunk);
                room -= chunk.Length;
            }
            foreach (var chunk in context) prompt.AddRange(chunk);
            prompt.AddRange(Current);
            prompt.AddRange(current);
            prompt.AddRange(Suffix);
            using var document = await SendAsync("completion", new
            {
                prompt, n_predict = 1, grammar = "root ::= [012345]", temperature = 1,
                top_p = 1, top_k = 0, min_p = 0, n_probs = 6, post_sampling_probs = true,
                samplers = new[] { "temperature" }, cache_prompt = false, logit_bias = Bias,
            }, token).ConfigureAwait(false);
            if (!document.RootElement.TryGetProperty("completion_probabilities", out var samples) ||
                samples.GetArrayLength() != 1 || !samples[0].TryGetProperty("top_probs", out var probabilities)) return null;
            var bestLabel = -1;
            double best = 0;
            double total = 0;
            var seen = 0;
            foreach (var probability in probabilities.EnumerateArray())
            {
                if (!probability.TryGetProperty("id", out var id) || !probability.TryGetProperty("prob", out var value)) return null;
                var label = id.GetInt32() - 51;
                var score = value.GetDouble();
                if (label is < 0 or > 5 || !double.IsFinite(score) || score < 0 || (seen & (1 << label)) != 0) return null;
                seen |= 1 << label;
                total += score;
                if (score > best) (best, bestLabel) = (score, label);
            }
            if (seen != 63 || total <= 0) return null;
            return best / total >= 0.55 ? bestLabel : 0;
        }

        private int[] Tokens(string text)
        {
            if (_tokens.TryGetValue(text, out var cached)) return cached;
            var ids = _tokenizer.Encode(text);
            if (_tokens.Count >= 4096) _tokens.Clear();
            _tokens.Add(text, ids);
            return ids;
        }

        private async Task<JsonDocument> SendAsync(string route, object body, CancellationToken token)
        {
            using var response = await Client.PostAsJsonAsync(route, body, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        }

        private void OnProcessExit(object? sender, EventArgs e) => Dispose();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            Client.Dispose();
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(2000);
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            _process.Dispose();
        }
    }
}
