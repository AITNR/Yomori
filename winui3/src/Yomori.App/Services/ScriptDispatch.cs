using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Yomori.Services;

// Only embedded code is executed. Neither the request nor any discovered name enters the shell command line.
internal static class ScriptDispatch
{
    private const string Bootstrap = "[Console]::InputEncoding=[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);$packet=[Console]::In.ReadToEnd()|ConvertFrom-Json;$request=$packet.request;$operation=$packet.operation;& ([scriptblock]::Create($packet.code))";
    private static readonly Lazy<string> Code = new(() =>
    {
        using var stream = typeof(ScriptDispatch).Assembly.GetManifestResourceStream("Yomori.ScriptDispatch.ps1")
            ?? throw new InvalidOperationException("缺少脚本执行组件。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    internal static async Task<JsonElement> InvokeAsync(string json, bool probe, int seconds, CancellationToken stop, string? attempt = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(probe ? 15 : seconds > 0 ? Math.Min(seconds, 2592000) : 86400));
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", Bootstrap }) info.ArgumentList.Add(arg);
        var request = JsonSerializer.Deserialize<JsonElement>(json);
        var cooperative = !probe && request.GetProperty("kind").GetString() == "sra";
        var packet = JsonSerializer.Serialize(new { attempt, operation = probe ? "probe" : "run", request, code = Code.Value });
        stop.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException("无法启动脚本执行组件。");
        using var cancel = deadline.Token.Register(() =>
        {
            try
            {
                if (cooperative && EventWaitHandle.TryOpenExisting($"Yomori.Dispatch.{process.Id}", out var signal))
                {
                    using (signal) signal.Set();
                    return;
                }
                process.Kill();
            }
            catch (InvalidOperationException ex) { FailureLog.Write("dispatch.process-exited", code: ex.HResult); }
            catch (System.ComponentModel.Win32Exception ex) { FailureLog.Write("dispatch.kill", code: ex.NativeErrorCode); }
        });
        var stdout = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(packet).ConfigureAwait(false);
        process.StandardInput.Close();
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            FailureLog.Write("dispatch.cancel-wait", code: stop.IsCancellationRequested ? 1 : 0);
            await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(3500)).ConfigureAwait(false);
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        await errors.ConfigureAwait(false);
        if (deadline.IsCancellationRequested) throw new InvalidOperationException("已取消或超时，外部任务可能仍在运行，请先核对状态。");
        var result = JsonSerializer.Deserialize<JsonElement>(await stdout.ConfigureAwait(false));
        if (result.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetString());
        return result;
    }
}
