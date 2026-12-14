using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Yomori.Services;

internal sealed class GuiReplayErrorCapture
{
    private const int FinalDrainLimit = 64 * 1024;
    private readonly string _correlation;
    private readonly int _pid;
    private readonly Task _reader;
    private int _finishing;

    internal GuiReplayErrorCapture(Process process, string correlation)
    {
        _correlation = correlation;
        _pid = process.Id;
        var stderr = process.StandardError;
        _reader = Task.Run(() => DrainAsync(stderr));
    }

    internal async Task FinishAsync()
    {
        Volatile.Write(ref _finishing, 1);
        try { await _reader.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
        catch (TimeoutException ex) { FailureLog.Write("gui-replay.stderr-wait-timeout", ex, _correlation, _pid); }
    }

    private async Task DrainAsync(StreamReader stderr)
    {
        var summary = new GuiReplayErrorSummary(_correlation);
        var buffer = new byte[4096];
        var finalBytes = 0;
        try
        {
            using (stderr)
            {
                if (stderr.BaseStream is not FileStream file)
                {
                    FailureLog.Write("gui-replay.stderr-pipe-unavailable", correlation: _correlation, code: _pid);
                    return;
                }

                var handle = file.SafeFileHandle;
                while (true)
                {
                    var finishing = Volatile.Read(ref _finishing) != 0;
                    if (!PeekNamedPipe(handle, IntPtr.Zero, 0, IntPtr.Zero, out var available, IntPtr.Zero))
                    {
                        RecordPipeError("gui-replay.stderr-peek");
                        break;
                    }
                    if (available == 0)
                    {
                        if (finishing) break;
                        await Task.Delay(25).ConfigureAwait(false);
                        continue;
                    }
                    if (finishing && finalBytes == FinalDrainLimit)
                    {
                        FailureLog.Write("gui-replay.stderr-drain-limit", correlation: _correlation, code: _pid);
                        break;
                    }

                    // Read only bytes already available. A descendant may keep stderr open after PowerShell exits.
                    var capacity = finishing ? Math.Min(buffer.Length, FinalDrainLimit - finalBytes) : buffer.Length;
                    var requested = Math.Min(available, (uint)capacity);
                    if (!ReadFile(handle, buffer, requested, out var read, IntPtr.Zero))
                    {
                        RecordPipeError("gui-replay.stderr-read");
                        break;
                    }
                    if (read == 0) break;
                    summary.Append(buffer.AsSpan(0, (int)read));
                    if (finishing) finalBytes += (int)read;
                }
            }
        }
        catch (Exception ex) { FailureLog.Write("gui-replay.stderr-capture", ex, _correlation, _pid); }
        finally
        {
            summary.EndLine();
            if (summary.ScriptEntered)
                FailureLog.Write("gui-replay.script-entered", correlation: _correlation, code: _pid, level: FailureLog.Level.Info);
            for (var index = 0; index < GuiReplayErrorSummary.Categories.Length; index++)
            {
                var count = summary.Count(index);
                if (count > 0)
                    FailureLog.Write("gui-replay.stderr-" + GuiReplayErrorSummary.Categories[index], correlation: _correlation,
                        code: _pid, level: FailureLog.Level.Warning, observations: count);
            }
            if (summary.Bytes > 0)
                FailureLog.Write("gui-replay.stderr-bytes", correlation: _correlation, code: _pid, level: FailureLog.Level.Info,
                    observations: (int)Math.Min(summary.Bytes, int.MaxValue));
        }
    }

    private void RecordPipeError(string operation)
    {
        var error = Marshal.GetLastPInvokeError();
        if (error is 109 or 232 or 233) return; // The child closed the write end.
        FailureLog.Write(operation, new System.ComponentModel.Win32Exception(error), _correlation, _pid);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekNamedPipe(SafeFileHandle pipe, IntPtr buffer, uint bufferSize, IntPtr bytesRead,
        out uint totalBytesAvailable, IntPtr bytesLeftThisMessage);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] buffer, uint count, out uint bytesRead, IntPtr overlapped);
}

/// <summary>Retains only fixed PowerShell error categories and byte totals.</summary>
internal sealed class GuiReplayErrorSummary(string correlation)
{
    private static readonly string[] s_categories = ["parser", "permission", "arguments", "not-found", "other",
        "expected-expression", "unexpected-token", "missing-closing-brace", "missing-string-terminator"];
    internal static ReadOnlySpan<string> Categories => s_categories;
    private readonly int[] _counts = new int[s_categories.Length];
    private readonly byte[] _prefix = new byte[128];
    private readonly string _entryMarker = "[Yomori-GuiReplay] entered " + correlation;
    private int _length;

    internal long Bytes { get; private set; }
    internal bool ScriptEntered { get; private set; }
    internal int Count(int index) => _counts[index];

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        Bytes += bytes.Length;
        foreach (var value in bytes)
        {
            if (value == '\n') EndLine();
            else if (_length < _prefix.Length) _prefix[_length++] = value;
        }
    }

    internal void EndLine()
    {
        var line = Encoding.ASCII.GetString(_prefix, 0, _length).AsSpan().Trim();
        _length = 0;
        if (line.Equals(_entryMarker, StringComparison.Ordinal))
        {
            ScriptEntered = true;
            return;
        }
        const string errorIdHeader = "+ FullyQualifiedErrorId";
        if (line.StartsWith(errorIdHeader, StringComparison.Ordinal))
        {
            var detail = line[errorIdHeader.Length..].TrimStart();
            if (detail.IsEmpty || detail[0] != ':') return;
            var errorId = detail[1..].Trim();
            var index = errorId switch
            {
                "ExpectedValueExpression" => 5,
                "UnexpectedToken" => 6,
                "MissingEndCurlyBrace" => 7,
                "TerminatorExpectedAtEndOfString" => 8,
                _ => -1,
            };
            if (index >= 0 && _counts[index] < int.MaxValue) _counts[index]++;
            return;
        }
        const string header = "+ CategoryInfo";
        if (!line.StartsWith(header, StringComparison.Ordinal)) return;
        line = line[header.Length..].TrimStart();
        if (line.IsEmpty || line[0] != ':') return;
        line = line[1..].TrimStart();
        var categoryEnd = line.IndexOf(':');
        if (categoryEnd <= 0) return;

        var category = line[..categoryEnd] switch
        {
            "ParserError" => 0,
            "SecurityError" or "PermissionDenied" => 1,
            "InvalidArgument" or "InvalidData" => 2,
            "ObjectNotFound" or "ResourceUnavailable" => 3,
            _ => 4,
        };
        if (_counts[category] < int.MaxValue) _counts[category]++;
    }
}
