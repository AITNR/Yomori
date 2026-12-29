using System.Runtime.InteropServices;

namespace Yomori.Services;

internal static class SkydiveMicrophone
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
    private delegate int ListItem([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.LPWStr)] string name, int flags);
    private delegate int ListDevices(ListItem item);
    internal delegate int Consume(IntPtr pcm, uint count);
    internal delegate int Capture([MarshalAs(UnmanagedType.LPWStr)] string id, Consume callback, int allowLine);

    internal static Task<SkyAudioInput[]> ListAsync() => Task.Run(() =>
    {
        using var native = SkydiveLive.Verified("YomoriSkydive.dll", "SkydiveNativeHash");
        var lib = NativeLibrary.Load(native.Name, typeof(SkydiveMicrophone).Assembly, DllImportSearchPath.System32);
        try
        {
            var list = Marshal.GetDelegateForFunctionPointer<ListDevices>(NativeLibrary.GetExport(lib, "sky_microphones"));
            var devices = new List<SkyAudioInput>();
            int result = list((id, name, flags) =>
            {
                if (flags is >= 0 and <= 7 && id.Length is > 0 and <= 512 && !id.Any(char.IsControl) && name.Length is > 0 and <= 256)
                    devices.Add(new(id, name, flags));
                return 1;
            });
            if (result < 0) throw new CodexFailure("无法枚举主控麦克风，请检查设备及 Windows 隐私设置。");
            return devices.OrderByDescending(x => x.SystemDefault).ThenByDescending(x => x.Communications).ToArray();
        }
        finally { NativeLibrary.Free(lib); }
    });

    internal static async Task RunAsync(SkyRunControl control, Capture capture, Func<byte[], Task> send,
        Action<string> status, CancellationTokenSource session)
    {
        var gate = control.Voice;
        var token = session.Token;
        using var revoke = token.Register(gate.Disconnect);
        Task<int>? worker = null;
        long epoch = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                control.CheckMic(Environment.TickCount64);
                if (worker?.IsCompleted == true)
                {
                    int hr = await worker;
                    worker = null;
                    // A previous worker can return late after mute/reopen. It must
                    // neither close the new generation nor disable text sharing.
                    if (!token.IsCancellationRequested && gate.Current(epoch))
                    {
                        control.MicError(hr);
                        FailureLog.Write("sky.mic-capture", code: hr, localOnly: true, level: FailureLog.Level.Warning);
                        if (!control.LocalConsole)
                        {
                            control.VoiceFailure = true;
                            session.Cancel();
                            return;
                        }
                        status("麦克风不可用，已静音。请核对录音设备和权限，仍可发文字。");
                    }
                    if (gate.ActiveEpoch == 0) control.Changed?.Invoke();
                }
                long active = gate.ActiveEpoch;
                if (worker == null && (control.LocalConsole || control.MediaReady) && active > 0)
                {
                    epoch = active;
                    long generation = epoch;
                    worker = Task.Factory.StartNew(() => capture(control.DeviceId,
                        (ptr, n) => !token.IsCancellationRequested && gate.Push(generation, ptr, n) ? 1 : 0, control.LineInput ? 1 : 0),
                        CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                }
                if (gate.Take() is { } frame)
                {
                    try { await send(frame); }
                    finally { Array.Clear(frame); }
                }
                else await Task.Delay(8, token);
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested && ex is (OperationCanceledException or IOException or ObjectDisposedException))
        {
            FailureLog.Write("sky.mic-closed", code: 0, level: FailureLog.Level.Info, localOnly: true);
        }
        catch (Exception)
        {
            FailureLog.Write("sky.mic-stopped", code: (int)CodexIssue.Protocol, level: FailureLog.Level.Warning, localOnly: true);
            session.Cancel();
            throw;
        }
        finally
        {
            gate.Disconnect();
            // Native code and callbacks must never outlive the verified DLL handle.
            if (worker != null) await worker;
        }
    }
}
