// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Yomori.Services;

/// <summary>
/// 按**进程**静音：找到该进程的 WASAPI 音频会话并置静音位。
///
/// <para><b>为什么现在才可行：</b>WASAPI 的音频会话按进程归属。以前一路 mstscax 跑在主控进程里，
/// 两路共用一个会话，静一路等于全静，所以这个需求一直搁置。
/// 改成「一通道一宿主进程」之后，每个宿主有自己的音频会话，按 PID 就能单独静音。</para>
///
/// <para><b>实现走 CoreAudio 的 ISimpleAudioVolume</b>：这是系统音量合成器用的同一套接口，
/// 静音是会话级的，不改变远端是否发声（远端照常播，只是这台机器不出声）。</para>
/// </summary>
internal static class ProcessAudioMute
{
    private static readonly Guid IidAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    /// <summary>
    /// 静音**本进程自己**的音频会话。
    ///
    /// <para><b>为什么用这个而不是按 PID 枚举：</b><c>IAudioSessionManager2.GetAudioSessionControl</c>
    /// 传入空 GUID 时，返回的就是调用方进程的默认会话 —— 这是系统给「应用控制自己音频」准备的入口，
    /// 不需要枚举全系统会话、不需要匹配 PID，也不受设备选择影响。</para>
    ///
    /// <para>在宿主进程内调用它，正好对应「一路通道一个进程、一份音频会话」的模型。</para>
    /// </summary>
    public static bool SetOwnMute(bool muted, out string error, string? channelId = null) =>
        ApplyOwnMute(muted, onlyIfMuted: false, out _, out error, channelId);

    /// <summary>
    /// 若本进程默认 WASAPI 音频会话处于系统静音状态，则恢复为未静音。
    ///
    /// <para><b>为什么需要：</b><c>Yomori.exe --rdp-host</c> 与主控共用同一个可执行文件路径，
    /// 宿主通过默认会话（空 GUID）静音时，Windows 会把 <c>Mute=true</c> 按 exe 路径持久化到音量合成器
    /// 注册表。切到 <c>embedded</c> / <c>direct_gpu</c> 后，主控内嵌 FreeRDP 改由原生 <c>rdpsnd</c>
    /// 按单路会话清零 PCM 实现静音，必须清除残留的进程级系统静音，否则所有通道都会整机无声。</para>
    /// </summary>
    public static bool ClearOwnMuteIfMuted(out bool wasMuted, out string error, string? channelId = null) =>
        ApplyOwnMute(false, onlyIfMuted: true, out wasMuted, out error, channelId);

    private static bool ApplyOwnMute(bool muted, bool onlyIfMuted, out bool wasMuted, out string error, string? channelId)
    {
        wasMuted = false;
        error = string.Empty;
        var needUninit = false;
        var stage = "rdp-audio.initialize-com";
        try
        {
            needUninit = InitializeCom();
            stage = "rdp-audio.create-endpoint-enumerator";
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCoClass();
            stage = "rdp-audio.get-default-endpoint";
            CheckResult(enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out var device), "GetDefaultAudioEndpoint");

            stage = "rdp-audio.activate-session-manager";
            CheckResult(device.Activate(IidAudioSessionManager2, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out var managerObj), "IMMDevice.Activate");
            var manager = (IAudioSessionManager2)managerObj;
            // 空 GUID + 0 → 本进程的默认会话
            stage = "rdp-audio.get-current-session";
            CheckResult(manager.GetAudioSessionControl(Guid.Empty, 0, out var controlObj), "GetAudioSessionControl");
            if (controlObj is not ISimpleAudioVolume volume)
            {
                FailureLog.Write("rdp-audio.volume-unavailable", correlation: channelId, level: FailureLog.Level.Warning);
                error = "该会话不支持音量控制（可能还没有音频流）";
                return false;
            }

            if (onlyIfMuted)
            {
                stage = "rdp-audio.get-mute";
                CheckResult(volume.GetMute(out var detectedMuted), "GetMute");
                if (!detectedMuted) return true;
            }
            stage = onlyIfMuted ? "rdp-audio.clear-controller-mute" : muted ? "rdp-audio.set-mute" : "rdp-audio.clear-mute";
            CheckResult(volume.SetMute(muted, IntPtr.Zero), "SetMute");
            wasMuted = onlyIfMuted;
            return true;
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, channelId);
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
        finally
        {
            UninitializeCom(needUninit, channelId);
        }
    }

    /// <summary>把指定进程的所有音频会话设为静音/取消静音。返回是否至少命中一个会话。</summary>
    public static bool TrySetMute(int processId, bool muted, out string error)
    {
        error = string.Empty;
        if (processId <= 0)
        {
            FailureLog.Write("rdp-audio.invalid-target-process", code: processId);
            error = "进程 ID 无效";
            return false;
        }

        var operation = Guid.NewGuid().ToString("N");
        var stage = "rdp-audio.initialize-com";
        var needUninit = false;
        try
        {
            needUninit = InitializeCom();
            stage = "rdp-audio.create-endpoint-enumerator";
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCoClass();

            // 枚举**所有**活动渲染设备，而不是只取默认设备。
            // 只查默认设备在有多块声卡时（HDMI / USB 声卡 / 虚拟声卡）会漏掉真正的播放端，
            // 表现就是「明明有声音，却报没有任何音频会话」。
            stage = "rdp-audio.enumerate-endpoints";
            CheckResult(enumerator.EnumAudioEndpoints(0 /* eRender */, 1 /* DEVICE_STATE_ACTIVE */, out var devices), "EnumAudioEndpoints");
            stage = "rdp-audio.count-endpoints";
            CheckResult(devices.GetCount(out var deviceCount), "IMMDeviceCollection.GetCount");

            var hit = false;
            var seen = new List<int>();
            string? firstFailure = null;

            for (var d = 0; d < deviceCount; d++)
            {
                stage = "rdp-audio.get-endpoint";
                CheckResult(devices.Item(d, out var device), "IMMDeviceCollection.Item");

                stage = "rdp-audio.activate-session-manager";
                var activateHr = device.Activate(IidAudioSessionManager2, 0x17 /* CLSCTX_ALL */, IntPtr.Zero,
                    out var managerObj);
                if (activateHr < 0)
                {
                    FailureLog.Write(stage, correlation: operation, code: activateHr, level: FailureLog.Level.Warning);
                    firstFailure ??= $"激活音频会话管理器失败 0x{activateHr:X8}";
                    continue;
                }

                var manager = (IAudioSessionManager2)managerObj;
                stage = "rdp-audio.enumerate-sessions";
                CheckResult(manager.GetSessionEnumerator(out var sessions), "GetSessionEnumerator");
                stage = "rdp-audio.count-sessions";
                CheckResult(sessions.GetCount(out var count), "IAudioSessionEnumerator.GetCount");

                for (var i = 0; i < count; i++)
                {
                    stage = "rdp-audio.get-session";
                    CheckResult(sessions.GetSession(i, out var controlObj), "IAudioSessionEnumerator.GetSession");
                    // 部分系统音频会话不提供进程标识。
                    if (controlObj is not IAudioSessionControl2 control2) continue;

                    stage = "rdp-audio.get-session-process";
                    CheckResult(control2.GetProcessId(out var pid), "GetProcessId");
                    if (pid != processId)
                    {
                        if (!seen.Contains(pid)) seen.Add(pid);
                        continue;
                    }

                    if (controlObj is not ISimpleAudioVolume volume)
                    {
                        FailureLog.Write("rdp-audio.volume-unavailable", correlation: operation, code: processId);
                        firstFailure ??= "目标音频会话不支持音量控制。";
                        continue;
                    }
                    stage = muted ? "rdp-audio.set-mute" : "rdp-audio.clear-mute";
                    var result = volume.SetMute(muted, IntPtr.Zero);
                    if (result < 0)
                    {
                        FailureLog.Write(stage, correlation: operation, code: result);
                        firstFailure ??= $"SetMute 失败 0x{result:X8}";
                        continue;
                    }
                    hit = true;
                }
            }

            if (!hit)
            {
                // 会话尚未建立很常见（刚启动／远端还没出声），不是错误。
                // 把当前在播的 PID 一并带出去：能直接看出声音究竟落在哪个进程，
                // 是排查「音频到底有没有重定向到本机」最快的线索。
                error = firstFailure ?? (seen.Count == 0
                    ? $"全部 {deviceCount} 块渲染设备上都没有音频会话（本机没有进程在放声音）"
                    : $"该进程（pid={processId}）没有音频会话；当前在播的 PID：{string.Join(", ", seen)}");
            }

            return hit;
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, operation);
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
        finally
        {
            UninitializeCom(needUninit, operation);
        }
    }

    private static bool InitializeCom()
    {
        var hr = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        if (hr == unchecked((int)0x80010106)) return false; // RPC_E_CHANGED_MODE，沿用调用线程已有的 COM 套间。
        CheckResult(hr, "CoInitializeEx");
        return true;
    }

    private static void UninitializeCom(bool initialized, string? correlation)
    {
        if (!initialized) return;
        try { CoUninitialize(); }
        catch (Exception ex) { FailureLog.Write("rdp-audio.uninitialize-com", ex, correlation); }
    }

    private static void CheckResult(int hr, string api)
    {
        if (hr < 0) throw new COMException($"{api} 失败 0x{hr:X8}", hr);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, int coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    // ---------------- COM 声明 ----------------

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCoClass
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        int GetDevice(string id, out IMMDevice device);
        int RegisterEndpointNotificationCallback(IntPtr client);
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out int count);
        [PreserveSig]
        int Item(int index, out IMMDevice device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(in Guid interfaceId, uint classContext, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);
        int OpenPropertyStore(uint access, out IntPtr properties);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetState(out uint state);
    }

    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        // IAudioSessionManager
        [PreserveSig]
        int GetAudioSessionControl(in Guid audioSessionGuid, uint flags,
            [MarshalAs(UnmanagedType.IUnknown)] out object sessionControl);
        int GetSimpleAudioVolume(Guid audioSessionGuid, uint flags,
            [MarshalAs(UnmanagedType.IUnknown)] out object audioVolume);

        // IAudioSessionManager2
        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        int RegisterSessionNotification(IntPtr sessionNotification);
        int UnregisterSessionNotification(IntPtr sessionNotification);
        int RegisterDuckNotification(string sessionId, IntPtr duckNotification);
        int UnregisterDuckNotification(IntPtr duckNotification);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);
        [PreserveSig]
        int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    /// <summary>
    /// IAudioSessionControl2：前 9 个方法来自 IAudioSessionControl，
    /// 声明顺序必须与原生 vtable 完全一致，否则 GetProcessId 会调到别的方法上。
    /// </summary>
    [ComImport]
    [Guid("BFD88492-B6F2-41D3-86B6-EC4EA7AA1E2C")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        int GetState(out int state);
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        int SetDisplayName(string name, ref Guid eventContext);
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        int SetIconPath(string path, ref Guid eventContext);
        int GetGroupingParam(out Guid groupingParam);
        int SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        int RegisterAudioSessionNotification(IntPtr newNotifications);
        int UnregisterAudioSessionNotification(IntPtr newNotifications);

        // IAudioSessionControl2
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig]
        int GetProcessId(out int processId);
        int IsSystemSoundsSession();
        int SetDuckingPreference(bool optOut);
    }

    [ComImport]
    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        int SetMasterVolume(float level, IntPtr eventContext);
        int GetMasterVolume(out float level);
        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr eventContext);
        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
